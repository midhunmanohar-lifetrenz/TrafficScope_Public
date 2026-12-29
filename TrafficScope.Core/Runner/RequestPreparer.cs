using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrafficScope.Core.Runner;

// Owner group: render. Spec sections 0.2, 0.3 and 3.

internal enum UrlPart { Authority, Path, Query, Fragment }

/// <summary>
/// THE render function (spec 0.2): preview, preflight, dry run, send and resend all use <see cref="Prepare"/>.
/// Never sends anything and never throws for bad input: everything wrong becomes a Problem.
/// </summary>
public sealed class RequestPreparer
{
    readonly ISecretStore _secrets;
    readonly IClock _clock;

    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    static readonly Regex JsonNumber = new(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant);
    const string TChars = "!#$%&'*+-.^_`|~";

    public RequestPreparer(ISecretStore secrets, IClock clock)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// Renders <paramref name="request"/> (spec 3). URL: path-segment / query-component percent-encoding of values; the
    /// host part may not come from a Data-scope variable (HostFromDataColumn); must be absolute http(s) (InvalidUrl).
    /// Method: non-empty token (InvalidMethod). Headers (enabled only): values as-is, CR/LF/NUL = problem; Host and
    /// Content-Length dropped. Body: JSON-context-aware for raw JSON (Language json, or Content-Type json, or parses as
    /// JSON with placeholders): inside strings JSON-escape (incl. U+2028/9); bare positions by VarType (Number = exact JSON
    /// number grammar verbatim; Boolean true/false; Json must parse; Text = BareTextValue problem); empty/null by
    /// EmptyPolicy (Block problem; EmptyString ""; Null -> null in bare position, problem inside a string); result must
    /// parse with JsonDocument. UrlEncoded: form-encode; FormData text fields -> multipart is NOT supported in phase 1
    /// (UnsupportedBody problem); other raw: as-is. Auth from collection.EffectiveAuth (Bearer/Basic/ApiKey header or query).
    /// Required variables missing -> RequiredMissing. Leftover {{ or }} anywhere -> LeftoverPlaceholder. Body encoded UTF-8
    /// without BOM; JSON Content-Type defaults to "application/json; charset=utf-8" when absent.
    /// <paramref name="dynamicValues"/> are reused (resend); <paramref name="edit"/> replaces body/headers (then validated).
    /// Fills Dynamic, SecretValues, Row.
    /// </summary>
    public PreparedRequest Prepare(RunCollection collection, RequestItem request, VariableScopes scopes,
        IReadOnlyDictionary<string, string>? dynamicValues = null, RowOverride? edit = null, int? row = null)
    {
        var pr = new PreparedRequest { Row = row };
        var resolver = new VariableResolver(scopes ?? new VariableScopes(), _secrets, _clock, dynamicValues);
        var extraSecrets = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (request is null)
            {
                pr.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Request, "No request to render."));
                return pr;
            }
            collection ??= new RunCollection();
            var ctx = new Ctx(pr, resolver, extraSecrets);

            pr.Method = RenderMethod(request.Method, pr.Problems);

            // auth first: it may add a header or a query parameter
            var auth = EffectiveAuth(collection, request);
            var (authHeader, authQuery) = RenderAuth(auth, ctx);

            var urlText = RenderUrl(request.Url ?? "", ctx);
            if (authQuery is { } q)
            {
                int hash = urlText.IndexOf('#');
                string frag = hash >= 0 ? urlText[hash..] : "";
                string head = hash >= 0 ? urlText[..hash] : urlText;
                urlText = head + (head.Contains('?') ? (head.EndsWith('?') || head.EndsWith('&') ? "" : "&") : "?")
                          + EscapeComponent(q.Key, ctx, ProblemPart.Auth) + "=" + EscapeComponent(q.Value, ctx, ProblemPart.Auth) + frag;
            }
            pr.Url = urlText;
            ValidateUrl(pr, urlText);

            var rendered = RenderHeaders(request.Headers ?? new(), ctx);
            if (authHeader is { } ah)
            {
                if (rendered.Any(h => string.Equals(h.Key, ah.Key, StringComparison.OrdinalIgnoreCase)))
                    pr.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Auth,
                        $"The {ah.Key} header is set both in the headers and by the request's auth. Remove one of them.", detail: ah.Key));
                else rendered.Add(ah);
            }

            List<KeyValuePair<string, string>> headers;
            if (edit?.Headers is not null)
                headers = EditedHeaders(edit.Headers, rendered, ctx);
            else headers = rendered;

            // body
            var explicitCts = headers.Where(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).ToList();
            if (explicitCts.Count > 1)
                pr.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Header, "The request has more than one Content-Type header.", detail: "Content-Type"));
            string? explicitCt = explicitCts.Count > 0 ? explicitCts[0].Value : null;

            var (bodyText, defaultCt) = RenderBody(request.Body ?? new RequestBody(), explicitCt, edit?.Body, ctx);
            if (bodyText is not null)
            {
                try { pr.Body = StrictUtf8.GetBytes(bodyText); }
                catch (EncoderFallbackException)
                {
                    pr.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Body, "The body contains invalid unicode text (an unpaired surrogate)."));
                    pr.Body = Encoding.UTF8.GetBytes(bodyText);
                }
                if (explicitCt is null && defaultCt is not null)
                {
                    headers.Add(new("Content-Type", defaultCt));
                    explicitCt = defaultCt;
                }
            }
            pr.ContentType = explicitCt;
            pr.Headers = headers;

            // required variables
            foreach (var name in resolver.RequiredNames())
            {
                var v = resolver.Peek(name);
                if (v is null || v.IsEmpty)
                    pr.Problems.Add(new Problem(ProblemCode.RequiredMissing, ProblemPart.Request,
                        $"{{{{{name}}}}} is required but has no value.", name));
            }

            // scripts are never run
            var scripts = collection.ScriptsAffecting(request.Id);
            if (scripts.Count > 0)
                pr.Warnings.Add(scripts.Count == 1 ? "1 Postman script applies to this request; it is NOT run by the runner." : $"{scripts.Count} Postman scripts apply to this request; they are NOT run by the runner.");

            // leftovers anywhere
            CheckLeftover(pr.Url, ProblemPart.Url, braceClose: true, pr.Problems);
            foreach (var h in pr.Headers)
            {
                CheckLeftover(h.Key, ProblemPart.Header, true, pr.Problems, h.Key);
                CheckLeftover(h.Value, ProblemPart.Header, true, pr.Problems, h.Key);
            }
            if (bodyText is not null) CheckLeftover(bodyText, ProblemPart.Body, braceClose: false, pr.Problems);
        }
        catch (Exception ex)
        {
            pr.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Request, $"Internal error while rendering the request ({ex.GetType().Name}). It will not be sent."));
        }
        finally
        {
            pr.Dynamic = new Dictionary<string, string>(resolver.Dynamic, StringComparer.Ordinal);
            var secrets = new HashSet<string>(resolver.SecretValuesUsed, StringComparer.Ordinal);
            secrets.UnionWith(extraSecrets);
            pr.SecretValues = secrets;
        }
        return pr;
    }

    /// <summary>Prepare for one data row of a plan (scopes from VariableResolver.ScopesFor; row errors become DataRowError problems; edit defaults to plan.RowOverrides[row]).</summary>
    public PreparedRequest PrepareRow(RunPlan plan, DataRow row, IReadOnlyDictionary<string, string>? dynamicValues = null, RowOverride? edit = null)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (row is null) throw new ArgumentNullException(nameof(row));
        // Rows deserialized from JSON have no Columns (not serialized): bind them to the file's header.
        if (row.Columns.Count == 0 && plan.DataFile?.Columns.Count > 0) row.Columns = plan.DataFile.Columns;

        var request = plan.Request;
        if (request is null)
        {
            var bad = new PreparedRequest { Row = row.Number };
            bad.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Request, "The plan's request was not found in the collection."));
            return bad;
        }
        if (edit is null && plan.RowOverrides is not null && plan.RowOverrides.TryGetValue(row.Number, out var o)) edit = o;
        var scopes = VariableResolver.ScopesFor(plan, row);
        var pr = Prepare(plan.Collection, request, scopes, dynamicValues, edit, row.Number);
        if (plan.DataFile is { Ok: false })
            pr.Problems.Add(new Problem(ProblemCode.DataRowError, ProblemPart.Row, "The data file has errors; no row can be sent."));
        foreach (var e in row.Errors)
            pr.Problems.Add(new Problem(ProblemCode.DataRowError, ProblemPart.Row, e));
        return pr;
    }

    // ───────────────────────── context ─────────────────────────

    sealed class Ctx(PreparedRequest pr, VariableResolver resolver, HashSet<string> extraSecrets)
    {
        public PreparedRequest Pr { get; } = pr;
        public List<Problem> Problems => Pr.Problems;
        public VariableResolver Resolver { get; } = resolver;
        public HashSet<string> ExtraSecrets { get; } = extraSecrets;
    }

    static string Show(ResolvedVariable v)
    {
        if (v.Secret) return "";
        var s = v.Value ?? "null";
        if (s.Length > 40) s = s[..40] + "…";
        return $" (\"{s}\")";
    }

    /// <summary>Empty/null handling outside JSON: Block and Null are problems; EmptyString gives "". Returns true when handled.</summary>
    static bool EmptyOutsideJson(ResolvedVariable v, ProblemPart part, string where, List<Problem> problems, out string? replacement)
    {
        replacement = null;
        if (!v.IsEmpty) return false;
        switch (v.Empty)
        {
            case EmptyPolicy.EmptyString:
                replacement = "";
                return true;
            case EmptyPolicy.Null:
                problems.Add(new Problem(ProblemCode.EmptyValueBlocked, part,
                    $"{{{{{v.Name}}}}} is empty; its empty policy is Null, which only applies to bare JSON body values, not the {where}.", v.Name));
                return true;
            default:
                problems.Add(new Problem(ProblemCode.EmptyValueBlocked, part,
                    $"{{{{{v.Name}}}}} is empty in the {where}. Fill it in, or set its empty policy to send an empty value.", v.Name));
                return true;
        }
    }

    // ───────────────────────── method ─────────────────────────

    static string RenderMethod(string? method, List<Problem> problems)
    {
        var m = (method ?? "").Trim();
        if (m.Length == 0)
        {
            problems.Add(new Problem(ProblemCode.InvalidMethod, ProblemPart.Method, "The request has no HTTP method."));
            return m;
        }
        if (m.Contains("{{") || !IsToken(m))
        {
            problems.Add(new Problem(ProblemCode.InvalidMethod, ProblemPart.Method, $"\"{m}\" is not a valid HTTP method."));
            return m;
        }
        return m.ToUpperInvariant();
    }

    static bool IsToken(string s)
    {
        if (s.Length == 0) return false;
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || TChars.Contains(c))) return false;
        return true;
    }

    // ───────────────────────── URL ─────────────────────────

    internal static UrlPart PartOf(StringBuilder sb)
    {
        var s = sb.ToString();
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return UrlPart.Authority;
        int start = s.IndexOfAny(['/', '?', '#'], scheme + 3);
        if (start < 0) return UrlPart.Authority;
        if (s.IndexOf('#', start) >= 0) return UrlPart.Fragment;
        if (s.IndexOf('?', start) >= 0) return UrlPart.Query;
        return UrlPart.Path;
    }

    static string RenderUrl(string template, Ctx ctx)
    {
        return ctx.Resolver.SubstituteAt(template, (v, ph, sb) =>
        {
            var part = PartOf(sb);
            if (part == UrlPart.Authority)
            {
                if (v.Scope is VariableScope.Data or VariableScope.Dynamic)
                {
                    ctx.Problems.Add(new Problem(ProblemCode.HostFromDataColumn, ProblemPart.Url,
                        $"{{{{{v.Name}}}}} would set the scheme/host of the URL from a {(v.Scope == VariableScope.Data ? "data column" : "dynamic value")}. " +
                        "The host may only come from an environment or collection variable.", v.Name));
                    return null;
                }
                if (EmptyOutsideJson(v, ProblemPart.Url, "URL host", ctx.Problems, out var r)) return r;
                return v.Value;
            }
            if (EmptyOutsideJson(v, ProblemPart.Url, "URL", ctx.Problems, out var rep)) return rep;
            var value = v.Value!;
            if (part == UrlPart.Path && value is "." or "..")
            {
                ctx.Problems.Add(new Problem(ProblemCode.InvalidUrl, ProblemPart.Url,
                    $"{{{{{v.Name}}}}} is \"{value}\" in the URL path, which would change the path.", v.Name));
                return null;
            }
            if (DataFileReader.HasLoneSurrogate(value))
            {
                ctx.Problems.Add(new Problem(ProblemCode.InvalidUrl, ProblemPart.Url, $"{{{{{v.Name}}}}} contains invalid unicode text.", v.Name));
                return null;
            }
            return Uri.EscapeDataString(value);
        }, ProblemPart.Url, ctx.Problems);
    }

    static string EscapeComponent(string s, Ctx ctx, ProblemPart part)
    {
        if (DataFileReader.HasLoneSurrogate(s))
        {
            ctx.Problems.Add(new Problem(ProblemCode.Other, part, "A value contains invalid unicode text."));
            return s;
        }
        return Uri.EscapeDataString(s);
    }

    static void ValidateUrl(PreparedRequest pr, string urlText)
    {
        if (urlText.Length == 0)
        {
            pr.Problems.Add(new Problem(ProblemCode.InvalidUrl, ProblemPart.Url, "The request has no URL."));
            return;
        }
        if (urlText.Any(c => char.IsControl(c)))
        {
            pr.Problems.Add(new Problem(ProblemCode.InvalidUrl, ProblemPart.Url, "The URL contains control characters (line breaks or tabs)."));
            return;
        }
        if (!Uri.TryCreate(urlText, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host)
            || !urlText.TrimStart().StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase))
        {
            pr.Problems.Add(new Problem(ProblemCode.InvalidUrl, ProblemPart.Url,
                "The URL is not an absolute http:// or https:// address" + (urlText.Contains("{{") ? " (it still has a {{placeholder}})." : ".")));
            return;
        }
        pr.Uri = uri;
    }

    // ───────────────────────── headers ─────────────────────────

    static List<KeyValuePair<string, string>> RenderHeaders(List<KeyValueItem> items, Ctx ctx)
    {
        var list = new List<KeyValuePair<string, string>>();
        foreach (var h in items)
        {
            if (h is null || !h.Enabled) continue;
            var label = h.Key ?? "";
            var name = ctx.Resolver.Substitute(h.Key ?? "", v =>
                EmptyOutsideJson(v, ProblemPart.Header, "header name", ctx.Problems, out var r) ? r : v.Value, ProblemPart.Header, ctx.Problems, label);
            var value = ctx.Resolver.Substitute(h.Value ?? "", v =>
                EmptyOutsideJson(v, ProblemPart.Header, $"{label} header", ctx.Problems, out var r) ? r : v.Value, ProblemPart.Header, ctx.Problems, label);
            AddHeader(list, name, value, ctx);
        }
        return list;
    }

    static void AddHeader(List<KeyValuePair<string, string>> list, string name, string value, Ctx ctx)
    {
        if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Pr.Warnings.Add($"The {name} header is set automatically and was left out.");
            return;
        }
        if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase))
        {
            // HttpSender decides connection handling itself (a fresh connection per send); keep the preview truthful.
            ctx.Pr.Warnings.Add($"The {name} header is controlled by the runner and was left out.");
            return;
        }
        if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Expect", StringComparison.OrdinalIgnoreCase) || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase))
        {
            // HttpSender refuses these at send time; block the row in preflight instead of ending it NotSent mid-run.
            ctx.Problems.Add(new Problem(ProblemCode.InvalidHeaderName, ProblemPart.Header,
                $"The {name} header changes how the request is framed on the wire and is not allowed in a runner request. Remove it.", detail: name));
            return;
        }
        if (!IsToken(name))
        {
            if (!name.Contains("{{"))
                ctx.Problems.Add(new Problem(ProblemCode.InvalidHeaderName, ProblemPart.Header, $"\"{name}\" is not a valid header name.", detail: name));
        }
        CheckHeaderValue(name, value, ctx.Problems);
        list.Add(new(name, value));
    }

    static void CheckHeaderValue(string name, string value, List<Problem> problems)
    {
        foreach (var c in value)
        {
            if (c is '\r' or '\n' or '\0')
            {
                problems.Add(new Problem(ProblemCode.HeaderInvalidCharacter, ProblemPart.Header,
                    $"The {name} header value contains a line break or NUL character.", detail: name));
                return;
            }
            if ((c < 0x20 && c != '\t') || c == 0x7F)
            {
                problems.Add(new Problem(ProblemCode.HeaderInvalidCharacter, ProblemPart.Header,
                    $"The {name} header value contains a control character.", detail: name));
                return;
            }
            if (c > 0x7E)
            {
                problems.Add(new Problem(ProblemCode.HeaderInvalidCharacter, ProblemPart.Header,
                    $"The {name} header value contains non-ASCII characters; HTTP headers cannot carry them reliably. Send the value in the body or encode it.", detail: name));
                return;
            }
        }
    }

    static List<KeyValuePair<string, string>> EditedHeaders(List<KeyValueItem> edited, List<KeyValuePair<string, string>> rendered, Ctx ctx)
    {
        var list = new List<KeyValuePair<string, string>>();
        foreach (var h in edited)
        {
            if (h is null || !h.Enabled) continue;
            var name = h.Key ?? "";
            var value = h.Value ?? "";
            if (value.Contains(Redaction.Mask, StringComparison.Ordinal))
            {
                var same = rendered.Where(r => r.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (value == Redaction.Mask && same.Count == 1) value = same[0].Value; // "keep the hidden value"
                else
                {
                    ctx.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Header,
                        $"The edited {name} header contains masked text ({Redaction.Mask}). Enter the real value, or leave the value exactly {Redaction.Mask} to keep the current one.", detail: name));
                }
            }
            AddHeader(list, name, value, ctx);
        }
        return list;
    }

    // ───────────────────────── auth ─────────────────────────

    static AuthSpec? EffectiveAuth(RunCollection collection, RequestItem request)
    {
        if (collection.FindRequest(request.Id) is not null) return collection.EffectiveAuth(request.Id);
        // request not in this collection (ad-hoc render): own auth, else the collection's
        AuthSpec? a = request.Auth is { Type: not AuthType.Inherit } ? request.Auth : collection.Auth is { Type: not AuthType.Inherit } ? collection.Auth : null;
        return a is null || a.Type == AuthType.None ? null : a;
    }

    static (KeyValuePair<string, string>? Header, KeyValuePair<string, string>? Query) RenderAuth(AuthSpec? auth, Ctx ctx)
    {
        if (auth is null) return (null, null);
        string R(string? template, string what)
        {
            var s = ctx.Resolver.Substitute(template ?? "", v =>
                EmptyOutsideJson(v, ProblemPart.Auth, what, ctx.Problems, out var r) ? r : v.Value, ProblemPart.Auth, ctx.Problems, what);
            return s;
        }
        switch (auth.Type)
        {
            case AuthType.Bearer:
            {
                var token = R(auth.Get(AuthSpec.Token), "bearer token");
                if (token.Length == 0)
                {
                    ctx.Problems.Add(new Problem(ProblemCode.EmptyValueBlocked, ProblemPart.Auth, "The bearer token is empty."));
                    return (null, null);
                }
                ctx.ExtraSecrets.Add(token);
                return (new("Authorization", "Bearer " + token), null);
            }
            case AuthType.Basic:
            {
                var user = R(auth.Get(AuthSpec.Username), "basic auth username");
                var pass = R(auth.Get(AuthSpec.Password), "basic auth password");
                if (user.Length == 0)
                    ctx.Problems.Add(new Problem(ProblemCode.EmptyValueBlocked, ProblemPart.Auth, "The basic auth username is empty."));
                if (user.Contains(':'))
                    ctx.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Auth, "The basic auth username contains ':', which basic auth cannot carry."));
                if (pass.Length > 0) ctx.ExtraSecrets.Add(pass);
                string encoded;
                try { encoded = Convert.ToBase64String(StrictUtf8.GetBytes(user + ":" + pass)); }
                catch (EncoderFallbackException)
                {
                    ctx.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Auth, "The basic auth credentials contain invalid unicode text."));
                    return (null, null);
                }
                ctx.ExtraSecrets.Add(encoded);
                return (new("Authorization", "Basic " + encoded), null);
            }
            case AuthType.ApiKey:
            {
                var key = R(auth.Get(AuthSpec.Key), "API key name");
                var value = R(auth.Get(AuthSpec.Value), "API key value");
                var where = (auth.Get(AuthSpec.In) ?? "header").Trim().ToLowerInvariant();
                if (key.Length == 0)
                {
                    ctx.Problems.Add(new Problem(ProblemCode.EmptyValueBlocked, ProblemPart.Auth, "The API key name is empty."));
                    return (null, null);
                }
                if (value.Length == 0)
                    ctx.Problems.Add(new Problem(ProblemCode.EmptyValueBlocked, ProblemPart.Auth, "The API key value is empty."));
                if (value.Length > 0) ctx.ExtraSecrets.Add(value);
                if (where is "" or "header") return (new(key, value), null);
                if (where == "query") return (null, new(key, value));
                ctx.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Auth, $"API key location \"{where}\" is not supported (use header or query)."));
                return (null, null);
            }
            case AuthType.Unsupported:
                ctx.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Auth,
                    $"The request uses Postman auth type \"{auth.Get(AuthSpec.PostmanType) ?? "unknown"}\", which the runner does not support; " +
                    "it would be sent without authentication. Set Bearer, Basic or API key auth (or No auth) before running."));
                return (null, null);
            default:
                ctx.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Auth, $"Auth type {auth.Type} is not supported."));
                return (null, null);
        }
    }

    // ───────────────────────── body ─────────────────────────

    internal static bool IsJsonContentType(string? ct)
    {
        if (string.IsNullOrWhiteSpace(ct)) return false;
        var media = ct.Split(';')[0].Trim().ToLowerInvariant();
        return media == "application/json" || media.EndsWith("/json", StringComparison.Ordinal) || media.EndsWith("+json", StringComparison.Ordinal);
    }

    internal static bool IsFormContentType(string? ct) =>
        !string.IsNullOrWhiteSpace(ct) && ct.Split(';')[0].Trim().Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    static bool IsJsonLanguage(string? lang) => string.Equals(lang?.Trim(), "json", StringComparison.OrdinalIgnoreCase);

    static string DefaultRawContentType(string? lang) => (lang ?? "").Trim().ToLowerInvariant() switch
    {
        "xml" => "application/xml",
        "html" => "text/html",
        "javascript" => "application/javascript",
        _ => "text/plain; charset=utf-8",
    };

    /// <summary>Returns the body text (null = no body) and the default Content-Type to use when none is set.</summary>
    static (string? Body, string? DefaultCt) RenderBody(RequestBody body, string? explicitCt, string? editedBody, Ctx ctx)
    {
        if (body.Mode == BodyMode.FormData)
        {
            ctx.Problems.Add(new Problem(ProblemCode.UnsupportedBody, ProblemPart.Body,
                "form-data (multipart) bodies are not supported by the runner yet. Use a raw JSON or x-www-form-urlencoded body."));
            return (null, null);
        }

        if (editedBody is not null)
        {
            if (editedBody.Contains(Redaction.Mask, StringComparison.Ordinal))
                ctx.Problems.Add(new Problem(ProblemCode.Other, ProblemPart.Body,
                    $"The edited body contains masked text ({Redaction.Mask}). Enter the real values before sending."));
            if (body.Mode == BodyMode.UrlEncoded)
                return (editedBody, "application/x-www-form-urlencoded");
            bool declaredJson = IsJsonLanguage(body.Language) || IsJsonContentType(explicitCt);
            bool parses = TryParseJson(editedBody, out var err);
            bool otherLanguage = !string.IsNullOrWhiteSpace(body.Language) && !IsJsonLanguage(body.Language);
            if (declaredJson || (!otherLanguage && parses))
            {
                if (!parses)
                    ctx.Problems.Add(new Problem(ProblemCode.InvalidJsonBody, ProblemPart.Body, $"The edited body is not valid JSON: {err}"));
                return (editedBody, "application/json; charset=utf-8");
            }
            return (editedBody, DefaultRawContentType(body.Language));
        }

        switch (body.Mode)
        {
            case BodyMode.None:
                return (null, null);
            case BodyMode.UrlEncoded:
            {
                var parts = new List<string>();
                foreach (var f in body.Fields)
                {
                    if (f is null || !f.Enabled) continue;
                    var label = f.Key ?? "";
                    var k = ctx.Resolver.Substitute(f.Key ?? "", v =>
                        EmptyOutsideJson(v, ProblemPart.Body, "form field name", ctx.Problems, out var r) ? r : v.Value, ProblemPart.Body, ctx.Problems, label);
                    var val = ctx.Resolver.Substitute(f.Value ?? "", v =>
                        EmptyOutsideJson(v, ProblemPart.Body, $"form field {label}", ctx.Problems, out var r) ? r : v.Value, ProblemPart.Body, ctx.Problems, label);
                    CheckLeftover(k, ProblemPart.Body, true, ctx.Problems, label);
                    CheckLeftover(val, ProblemPart.Body, true, ctx.Problems, label);
                    parts.Add(FormEncode(k, ctx) + "=" + FormEncode(val, ctx));
                }
                return (string.Join("&", parts), "application/x-www-form-urlencoded");
            }
            case BodyMode.Raw:
            {
                var template = body.Raw ?? "";
                if (template.Length == 0) return (null, null);
                bool otherLanguage = !string.IsNullOrWhiteSpace(body.Language) && !IsJsonLanguage(body.Language);
                bool hasPlaceholders = VariableResolver.FindPlaceholders(template).Count > 0;
                // Spec 3: JSON context when the language is json, OR the Content-Type is json, OR the body parses as
                // JSON with its placeholders. A "text" language (Postman's default raw type) does not switch the
                // parse rule off: a JSON body would otherwise get values pasted in unescaped (a quote or backslash in a
                // cell silently changes the value or adds fields).
                bool parsesAsJson = JsonTemplate.LooksLikeJson(template);
                bool isJson = IsJsonLanguage(body.Language) || IsJsonContentType(explicitCt) || parsesAsJson;
                if (hasPlaceholders && JsonTemplate.HasJsonComments(template))
                {
                    // Comments are not JSON: we can neither escape values safely nor validate the result.
                    ctx.Problems.Add(new Problem(ProblemCode.InvalidJsonBody, ProblemPart.Body,
                        "The body is JSON with comments (// or /* */). Comments are not valid JSON, so values cannot be inserted safely. Remove the comments."));
                    return (template, isJson && !otherLanguage ? "application/json; charset=utf-8" : DefaultRawContentType(body.Language));
                }
                if (isJson)
                {
                    var rendered = JsonTemplate.Render(template, ctx.Resolver, ctx.Problems);
                    if (otherLanguage && !IsJsonContentType(explicitCt))
                    {
                        // Keep the Content-Type the collection asked for (as Postman sends it); only the values are JSON-escaped.
                        if (hasPlaceholders)
                            ctx.Pr.Warnings.Add($"The body is JSON but its language is \"{body.Language}\": values were JSON-escaped and the body checked as JSON. Set the language to JSON so the Content-Type says so.");
                        return (rendered, DefaultRawContentType(body.Language));
                    }
                    return (rendered, "application/json; charset=utf-8");
                }
                if (IsFormContentType(explicitCt))
                {
                    // A raw body declared as x-www-form-urlencoded: values must be form-encoded, or '&', '=', '+', '%'
                    // and spaces in a cell would split or change the fields the server decodes.
                    var form = ctx.Resolver.Substitute(template, v =>
                        EmptyOutsideJson(v, ProblemPart.Body, "body", ctx.Problems, out var r) ? r : FormEncode(v.Value!, ctx), ProblemPart.Body, ctx.Problems);
                    return (form, DefaultRawContentType(body.Language));
                }
                var text = ctx.Resolver.Substitute(template, v =>
                    EmptyOutsideJson(v, ProblemPart.Body, "body", ctx.Problems, out var r) ? r : v.Value, ProblemPart.Body, ctx.Problems);
                return (text, DefaultRawContentType(body.Language));
            }
            default:
                ctx.Problems.Add(new Problem(ProblemCode.UnsupportedBody, ProblemPart.Body, $"Body mode {body.Mode} is not supported."));
                return (null, null);
        }
    }

    static string FormEncode(string s, Ctx ctx) => EscapeComponent(s, ctx, ProblemPart.Body).Replace("%20", "+", StringComparison.Ordinal);

    internal static bool TryParseJson(string text, out string? error)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    static void CheckLeftover(string text, ProblemPart part, bool braceClose, List<Problem> problems, string? detail = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        bool open = text.Contains("{{", StringComparison.Ordinal);
        bool close = braceClose && text.Contains("}}", StringComparison.Ordinal);
        if (!open && !close) return;
        // one problem per part is enough when an unresolved variable is already reported for it
        if (problems.Any(p => p.Part == part && p.Code is ProblemCode.UnresolvedVariable or ProblemCode.UnknownDynamicVariable
                or ProblemCode.MissingSecret or ProblemCode.LeftoverPlaceholder or ProblemCode.EmptyValueBlocked
                or ProblemCode.BareTextValue or ProblemCode.TypeMismatch or ProblemCode.NullInsideString or ProblemCode.HostFromDataColumn
                && (detail is null || p.Detail == detail)))
            return;
        problems.Add(new Problem(ProblemCode.LeftoverPlaceholder, part,
            $"The {PartName(part)}{(detail is null ? "" : " (" + detail + ")")} still contains \"{(open ? "{{" : "}}")}\" after rendering. Fix the template or the value.", detail: detail));
    }

    static string PartName(ProblemPart p) => p switch
    {
        ProblemPart.Url => "URL",
        ProblemPart.Header => "header",
        ProblemPart.Body => "body",
        ProblemPart.Auth => "auth",
        _ => "request",
    };

    // ───────────────────────── JSON with placeholders ─────────────────────────

    /// <summary>Hand-written lexer for JSON templates containing {{placeholders}} (spec 3).</summary>
    internal static class JsonTemplate
    {
        internal readonly record struct Site(bool InString, bool AfterBackslash, char Prev, char Next);

        /// <summary>
        /// Context of each placeholder: inside a string literal or in a bare position, plus the previous and next
        /// significant characters for bare ones ('\0' = start/end of text, 'P' = another placeholder).
        /// </summary>
        internal static Dictionary<int, Site> Analyze(string template, IReadOnlyList<Placeholder> phs)
        {
            var sites = new Dictionary<int, Site>();
            bool inStr = false, esc = false;
            char prev = '\0';
            int pos = 0;
            var starts = new HashSet<int>(phs.Select(p => p.Start));
            foreach (var ph in phs)
            {
                for (int i = pos; i < ph.Start; i++)
                {
                    char c = template[i];
                    if (inStr)
                    {
                        if (esc) esc = false;
                        else if (c == '\\') esc = true;
                        else if (c == '"') { inStr = false; prev = '"'; }
                    }
                    else if (c == '"') inStr = true;
                    else if (!IsJsonWs(c)) prev = c;
                }
                char next = '\0';
                if (!inStr)
                {
                    int j = ph.Start + ph.Length;
                    while (j < template.Length && IsJsonWs(template[j])) j++;
                    next = j >= template.Length ? '\0' : starts.Contains(j) ? 'P' : template[j];
                }
                sites[ph.Start] = new Site(inStr, inStr && esc, prev, next);
                if (inStr) esc = false;
                else prev = 'P';
                pos = ph.Start + ph.Length;
            }
            return sites;
        }

        static bool IsJsonWs(char c) => c is ' ' or '\t' or '\r' or '\n';

        /// <summary>True when the template is JSON once bare placeholders are read as values and quoted ones as text.</summary>
        internal static bool LooksLikeJson(string template)
        {
            var t = template.TrimStart();
            if (t.Length == 0) return false;
            var phs = VariableResolver.FindPlaceholders(template);
            var sites = Analyze(template, phs);
            var sb = new StringBuilder(template.Length);
            int pos = 0;
            foreach (var ph in phs)
            {
                sb.Append(template, pos, ph.Start - pos);
                sb.Append(sites[ph.Start].InString ? "" : "0");
                pos = ph.Start + ph.Length;
            }
            sb.Append(template, pos, template.Length - pos);
            return TryParseJson(sb.ToString(), out _);
        }

        /// <summary>
        /// True when the template has a // or /* comment outside string literals and, once the comments are removed, is
        /// JSON (with its placeholders): a commented JSON body (Postman allows comments in JSON bodies).
        /// </summary>
        internal static bool HasJsonComments(string template)
        {
            var sb = new StringBuilder(template.Length);
            bool inStr = false, esc = false, found = false;
            for (int i = 0; i < template.Length; i++)
            {
                char c = template[i];
                if (inStr)
                {
                    sb.Append(c);
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; sb.Append(c); continue; }
                if (c == '/' && i + 1 < template.Length && template[i + 1] == '/')
                {
                    found = true;
                    while (i < template.Length && template[i] != '\n') i++;
                    sb.Append('\n');
                    continue;
                }
                if (c == '/' && i + 1 < template.Length && template[i + 1] == '*')
                {
                    found = true;
                    int end = template.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? template.Length : end + 1;
                    sb.Append(' ');
                    continue;
                }
                sb.Append(c);
            }
            return found && LooksLikeJson(sb.ToString());
        }

        internal static string Render(string template, VariableResolver resolver, List<Problem> problems)
        {
            var phs = VariableResolver.FindPlaceholders(template);
            var sites = Analyze(template, phs);
            int before = problems.Count;
            var text = resolver.SubstituteAt(template, (v, ph, _) => Encode(v, sites[ph.Start], problems), ProblemPart.Body, problems);
            if (problems.Skip(before).All(p => p.Part != ProblemPart.Body) && !TryParseJson(text, out var err))
                problems.Add(new Problem(ProblemCode.InvalidJsonBody, ProblemPart.Body, $"The rendered body is not valid JSON: {err}"));
            return text;
        }

        static string? Encode(ResolvedVariable v, Site site, List<Problem> problems)
        {
            var n = v.Name;
            if (site.InString)
            {
                if (site.AfterBackslash)
                {
                    problems.Add(new Problem(ProblemCode.InvalidJsonBody, ProblemPart.Body, $"{{{{{n}}}}} directly follows a backslash inside a JSON string.", n));
                    return null;
                }
                if (v.IsEmpty)
                {
                    switch (v.Empty)
                    {
                        case EmptyPolicy.EmptyString: return "";
                        case EmptyPolicy.Null:
                            problems.Add(new Problem(ProblemCode.NullInsideString, ProblemPart.Body,
                                $"{{{{{n}}}}} is empty and its empty policy is Null, but it is inside quotes. Remove the quotes around it to send null.", n));
                            return null;
                        default:
                            problems.Add(new Problem(ProblemCode.EmptyValueBlocked, ProblemPart.Body,
                                $"{{{{{n}}}}} is empty in the body. Fill it in, or set its empty policy to send an empty value.", n));
                            return null;
                    }
                }
                if (DataFileReader.HasLoneSurrogate(v.Value!))
                {
                    problems.Add(new Problem(ProblemCode.InvalidJsonBody, ProblemPart.Body, $"{{{{{n}}}}} contains invalid unicode text.", n));
                    return null;
                }
                return Escape(v.Value!);
            }

            // bare position: the placeholder must be a whole JSON value
            if (site.Prev is not ('\0' or ':' or '[' or ',' or '{') || site.Next is not ('\0' or ',' or ']' or '}' or ':'))
            {
                problems.Add(new Problem(ProblemCode.InvalidJsonBody, ProblemPart.Body,
                    $"{{{{{n}}}}} is next to other text outside quotes; a bare placeholder must be a whole JSON value.", n));
                return null;
            }
            if (v.IsEmpty)
            {
                switch (v.Empty)
                {
                    case EmptyPolicy.EmptyString: return "\"\"";
                    case EmptyPolicy.Null: return "null";
                    default:
                        problems.Add(new Problem(ProblemCode.EmptyValueBlocked, ProblemPart.Body,
                            $"{{{{{n}}}}} is empty in the body. Fill it in, or set its empty policy to send \"\" or null.", n));
                        return null;
                }
            }
            var value = v.Value!;
            switch (v.Type)
            {
                case VarType.Number:
                    if (JsonNumber.IsMatch(value)) return value;
                    problems.Add(new Problem(ProblemCode.TypeMismatch, ProblemPart.Body,
                        $"{{{{{n}}}}}{Show(v)} is not a valid JSON number (no leading zeros, spaces, commas or '+'). If it is a code, put quotes around {{{{{n}}}}} and make it Text.", n));
                    return null;
                case VarType.Boolean:
                    if (value is "true" or "false") return value;
                    problems.Add(new Problem(ProblemCode.TypeMismatch, ProblemPart.Body,
                        $"{{{{{n}}}}}{Show(v)} must be exactly true or false.", n));
                    return null;
                case VarType.Json:
                    if (TryParseJson(value, out _)) return value;
                    problems.Add(new Problem(ProblemCode.TypeMismatch, ProblemPart.Body,
                        $"{{{{{n}}}}} is not valid JSON.", n));
                    return null;
                default:
                    problems.Add(new Problem(ProblemCode.BareTextValue, ProblemPart.Body,
                        $"{{{{{n}}}}} is text in a bare JSON position. Put quotes around {{{{{n}}}}} or set its type (Number, Boolean or Json).", n));
                    return null;
            }
        }

        /// <summary>JSON string escaping: quote, backslash, control characters and U+2028/U+2029.</summary>
        internal static string Escape(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\u2028': sb.Append("\\u2028"); break;
                    case '\u2029': sb.Append("\\u2029"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
