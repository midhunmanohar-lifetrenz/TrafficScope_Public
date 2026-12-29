using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TrafficScope.Core.Runner;

// Owner group: collections. Spec section 8.

public sealed class PostmanImportResult
{
    public bool Ok { get; set; }
    /// <summary>Why the import failed (invalid JSON, not a v2.0/v2.1 collection…). Collection is null then.</summary>
    public string? Error { get; set; }
    public RunCollection? Collection { get; set; }
    /// <summary>Scripts dropped, formdata file fields dropped, unsupported auth types, etc.</summary>
    public List<string> Warnings { get; set; } = new();
    /// <summary>Rules converted from simple test scripts. Suggestions only: never applied to the collection.</summary>
    public List<RuleSuggestion> RuleSuggestions { get; set; } = new();
}

public sealed class RuleSuggestion
{
    public Guid RequestId { get; set; }
    public string RequestName { get; set; } = "";
    public SuccessRule Rule { get; set; } = new();
    /// <summary>Script lines that were converted.</summary>
    public List<string> Converted { get; set; } = new();
    /// <summary>Script lines that were not understood (shown as "not run here").</summary>
    public List<string> NotConverted { get; set; } = new();
}

public sealed class PostmanEnvironmentImportResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public RunEnvironment? Environment { get; set; }
    public List<string> Warnings { get; set; } = new();
}

public sealed class PostmanExportOptions
{
    /// <summary>When false (default) secret variable values are exported blank.</summary>
    public bool IncludeSecrets { get; set; }
    /// <summary>Store used to read secret references when IncludeSecrets is true.</summary>
    public ISecretStore? Secrets { get; set; }
}

/// <summary>Postman v2.0/v2.1 collection and environment import/export. No network calls.</summary>
public static class PostmanCollectionFormat
{
    public const string SchemaV21 = "https://schema.getpostman.com/json/collection/v2.1.0/collection.json";

    /// <summary>
    /// Private extension property written on exported items, variables and environments so that fields Postman has
    /// no place for (success rule, notes, source flow id, variable type/required/empty policy, production flags)
    /// survive Import(Export(x)). Postman ignores unknown properties.
    /// </summary>
    public const string ExtensionProperty = "_tapline";
    /// <summary>Written before the rename; still read, so an older export keeps its rules and production mark.</summary>
    public const string OldExtensionProperty = "_trafficscope";

    static bool TryGetExtension(JsonElement e, out JsonElement ext) =>
        e.TryGetProperty(ExtensionProperty, out ext) || e.TryGetProperty(OldExtensionProperty, out ext);

    static readonly JsonDocumentOptions DocOptions = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 256 };

    // ───────────────────────────── Import ─────────────────────────────

    /// <summary>
    /// Imports a v2.0/v2.1 collection (spec 8): nested folders; url as string or object (use raw; query[].disabled kept in
    /// RequestItem.DisabledQuery and removed from Url); header[].disabled -> Enabled=false; body modes raw (keep
    /// options.raw.language), urlencoded (with disabled), formdata (text fields; type:file -> warning, field dropped),
    /// graphql (as raw JSON {"query","variables"}, Language json), none; auth bearer/basic/apikey/noauth/inherit at
    /// collection, folder and request level (other types -> warning, AuthType.None); variable[]; event[] scripts ->
    /// UnsupportedScripts + warning (never run). Simple tests pm.response.to.have.status(N) and
    /// pm.expect(jsonData.a.b).to.eql(V) become RuleSuggestions. Values are kept as text exactly. Never throws.
    /// </summary>
    /// <remarks>
    /// The collection always gets a NEW <see cref="RunCollection.Id"/> (the Postman id is kept in PostmanId), so importing
    /// the same file twice can never overwrite an existing collection on disk. Item ids are kept when they are GUIDs and
    /// unique within the file; duplicates get a new id (with a warning) so a run can never target the wrong request.
    /// A body that cannot be represented (mode file, unknown mode) is imported as an empty FormData body, which the
    /// renderer refuses to send (UnsupportedBody), instead of silently sending no body.
    /// </remarks>
    public static PostmanImportResult Import(string json)
    {
        var result = new PostmanImportResult();
        try
        {
            if (string.IsNullOrWhiteSpace(json)) return Fail(result, "The file is empty.");
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json, DocOptions); }
            catch (JsonException ex) { return Fail(result, "The file is not valid JSON: " + ex.Message); }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Fail(result, "The file is not a Postman collection (expected a JSON object).");
                if (!root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
                {
                    if (root.TryGetProperty("values", out _) && !root.TryGetProperty("item", out _))
                        return Fail(result, "This looks like a Postman environment, not a collection. Import it as an environment.");
                    if (root.TryGetProperty("requests", out _) || root.TryGetProperty("order", out _))
                        return Fail(result, "This is a Postman v1 collection. Export it from Postman as Collection v2.1 and import that file.");
                    return Fail(result, "The file is not a Postman collection (no \"info\" object).");
                }
                var schema = Str(info, "schema") ?? "";
                bool v21 = schema.Contains("/v2.1", StringComparison.OrdinalIgnoreCase);
                bool v20 = schema.Contains("/v2.0", StringComparison.OrdinalIgnoreCase);
                if (!v21 && !v20)
                    return Fail(result, schema.Length == 0
                        ? "The file has no Postman schema; only Postman Collection v2.0/v2.1 files can be imported."
                        : $"Unsupported Postman schema \"{schema}\"; only Collection v2.0/v2.1 files can be imported.");

                var ctx = new ImportContext(result.Warnings);
                var c = new RunCollection
                {
                    Id = Guid.NewGuid(),
                    Name = Str(info, "name") is { Length: > 0 } n ? n : "Imported collection",
                    Description = Description(info),
                    PostmanId = Str(info, "_postman_id"),
                };
                if (Str(info, "name") is not { Length: > 0 }) ctx.Warn("The collection has no name; it was named \"Imported collection\".");

                c.Variables = ParseVariables(root, "variable", "collection", ctx);
                if (root.TryGetProperty("auth", out var ca)) c.Auth = ParseAuth(ca, "collection", ctx);
                c.UnsupportedScripts = ParseEvents(root, "collection", ctx, out _);
                if (root.TryGetProperty("item", out var items))
                {
                    if (items.ValueKind == JsonValueKind.Array) c.Items = ParseItems(items, "", ctx, result.RuleSuggestions);
                    else ctx.Warn("The collection's \"item\" is not a list; no requests were imported.");
                }
                c.Updated = DateTime.UtcNow;
                result.Collection = c;
                result.Ok = true;
                return result;
            }
        }
        catch (Exception ex)
        {
            return Fail(result, "The collection could not be imported: " + ex.Message);
        }

        static PostmanImportResult Fail(PostmanImportResult r, string e)
        {
            r.Ok = false; r.Error = e; r.Collection = null; r.RuleSuggestions.Clear();
            return r;
        }
    }

    /// <summary>Imports a Postman environment (values[] with enabled; type "secret" -> Variable.Secret with the raw value in memory). Never throws.</summary>
    public static PostmanEnvironmentImportResult ImportEnvironment(string json)
    {
        var result = new PostmanEnvironmentImportResult();
        try
        {
            if (string.IsNullOrWhiteSpace(json)) return Fail(result, "The file is empty.");
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json, DocOptions); }
            catch (JsonException ex) { return Fail(result, "The file is not valid JSON: " + ex.Message); }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Fail(result, "The file is not a Postman environment (expected a JSON object).");
                if (root.TryGetProperty("info", out _) && root.TryGetProperty("item", out _))
                    return Fail(result, "This is a Postman collection, not an environment. Import it as a collection.");
                if (!root.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array)
                    return Fail(result, "The file is not a Postman environment (no \"values\" list).");
                var scope = Str(root, "_postman_variable_scope");
                if (scope is not null && scope != "environment")
                    return Fail(result, $"The file is a Postman \"{scope}\" export, not an environment.");

                var ctx = new ImportContext(result.Warnings);
                // Always a new id: importing the same environment twice must never overwrite the first copy on disk.
                var env = new RunEnvironment
                {
                    Id = Guid.NewGuid(),
                    Name = Str(root, "name") is { Length: > 0 } n ? n : "Imported environment",
                };
                if (Str(root, "name") is not { Length: > 0 }) ctx.Warn("The environment has no name; it was named \"Imported environment\".");
                env.Variables = ParseVariables(root, "values", "environment", ctx);
                if (TryGetExtension(root, out var ext) && ext.ValueKind == JsonValueKind.Object)
                {
                    if (ext.TryGetProperty("isProduction", out var p) && p.ValueKind == JsonValueKind.True) env.IsProduction = true;
                    if (ext.TryGetProperty("productionHosts", out var hosts) && hosts.ValueKind == JsonValueKind.Array)
                        foreach (var h in hosts.EnumerateArray())
                            if (h.ValueKind == JsonValueKind.String && h.GetString() is { Length: > 0 } hs) env.ProductionHosts.Add(hs);
                }
                env.Updated = DateTime.UtcNow;
                result.Environment = env;
                result.Ok = true;
                return result;
            }
        }
        catch (Exception ex)
        {
            return Fail(result, "The environment could not be imported: " + ex.Message);
        }

        static PostmanEnvironmentImportResult Fail(PostmanEnvironmentImportResult r, string e)
        {
            r.Ok = false; r.Error = e; r.Environment = null;
            return r;
        }
    }

    sealed class ImportContext(List<string> warnings)
    {
        public readonly List<string> Warnings = warnings;
        public readonly HashSet<Guid> SeenIds = new();
        public void Warn(string w) => Warnings.Add(w);

        public Guid NodeId(JsonElement item, string where)
        {
            var raw = Str(item, "id") ?? Str(item, "_postman_id");
            if (raw is not null && Guid.TryParse(raw, out var g) && g != Guid.Empty)
            {
                if (SeenIds.Add(g)) return g;
                Warn($"{where}: its id {g} is used by another item in the file; it was given a new id.");
            }
            Guid fresh;
            do fresh = Guid.NewGuid(); while (!SeenIds.Add(fresh));
            return fresh;
        }
    }

    static List<CollectionNode> ParseItems(JsonElement items, string parentPath, ImportContext ctx, List<RuleSuggestion> suggestions)
    {
        var list = new List<CollectionNode>();
        int index = 0;
        foreach (var it in items.EnumerateArray())
        {
            index++;
            if (it.ValueKind != JsonValueKind.Object) { ctx.Warn($"{Where(parentPath, $"item #{index}")}: not an object; skipped."); continue; }
            var name = Str(it, "name") ?? "";
            var path = Where(parentPath, name.Length > 0 ? name : $"item #{index}");
            bool isFolder = it.TryGetProperty("item", out var sub);
            bool isRequest = it.TryGetProperty("request", out var req);
            if (isFolder && isRequest) ctx.Warn($"{path}: has both \"item\" and \"request\"; imported as a folder and its request was ignored.");
            if (isFolder)
            {
                var f = new CollectionFolder { Id = ctx.NodeId(it, path), Name = name, Description = Description(it) };
                if (it.TryGetProperty("auth", out var fa)) f.Auth = ParseAuth(fa, path, ctx);
                f.UnsupportedScripts = ParseEvents(it, path, ctx, out _);
                if (it.TryGetProperty("variable", out var fv) && fv.ValueKind == JsonValueKind.Array && fv.GetArrayLength() > 0)
                    ctx.Warn($"{path}: folder variables are not supported and were not imported.");
                if (sub.ValueKind == JsonValueKind.Array) f.Items = ParseItems(sub, path, ctx, suggestions);
                else ctx.Warn($"{path}: its \"item\" is not a list; the folder is empty.");
                list.Add(f);
            }
            else if (isRequest)
            {
                var r = ParseRequest(it, req, name, path, ctx);
                r.UnsupportedScripts = ParseEvents(it, path, ctx, out var testScripts);
                foreach (var script in testScripts)
                {
                    var s = SuggestRule(script);
                    if (s is null) continue;
                    s.RequestId = r.Id;
                    s.RequestName = r.Name;
                    suggestions.Add(s);
                }
                list.Add(r);
            }
            else ctx.Warn($"{path}: neither a folder nor a request; skipped.");
        }
        return list;
    }

    static string Where(string parent, string name) => parent.Length == 0 ? $"\"{name}\"" : $"{parent} / \"{name}\"";

    static RequestItem ParseRequest(JsonElement item, JsonElement req, string name, string path, ImportContext ctx)
    {
        var r = new RequestItem { Id = ctx.NodeId(item, path), Name = name, Description = Description(item) };
        if (req.ValueKind == JsonValueKind.String)
        {
            r.Method = "GET";
            r.Url = req.GetString() ?? "";
            ApplyExtension(item, r, path, ctx);
            return r;
        }
        if (req.ValueKind != JsonValueKind.Object)
        {
            ctx.Warn($"{path}: the request is not an object; it was imported with an empty URL.");
            return r;
        }
        r.Description ??= Description(req);
        r.Method = Str(req, "method") is { Length: > 0 } m ? m : "GET";

        if (req.TryGetProperty("url", out var url)) ParseUrl(url, r, path, ctx);
        else ctx.Warn($"{path}: the request has no URL.");

        if (req.TryGetProperty("header", out var hdr))
        {
            if (hdr.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hdr.EnumerateArray())
                {
                    if (h.ValueKind != JsonValueKind.Object) continue;
                    var key = Str(h, "key");
                    if (key is null) { ctx.Warn($"{path}: a header without a name was skipped."); continue; }
                    r.Headers.Add(new KeyValueItem(key, Str(h, "value") ?? "", !IsTrue(h, "disabled")) { Description = Description(h) });
                }
            }
            else if (hdr.ValueKind == JsonValueKind.String)
            {
                // v2.0 allows "Key: Value\nKey2: Value2".
                foreach (var line in (hdr.GetString() ?? "").Split('\n'))
                {
                    var l = line.TrimEnd('\r');
                    if (l.Trim().Length == 0) continue;
                    int colon = l.IndexOf(':');
                    if (colon <= 0) { ctx.Warn($"{path}: header line \"{l}\" has no name; skipped."); continue; }
                    r.Headers.Add(new KeyValueItem(l[..colon].Trim(), l[(colon + 1)..].TrimStart(' ', '\t')));
                }
            }
        }

        if (req.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object) r.Body = ParseBody(body, path, ctx);
        if (req.TryGetProperty("auth", out var auth)) r.Auth = ParseAuth(auth, path, ctx);
        ApplyExtension(item, r, path, ctx);
        return r;
    }

    static void ApplyExtension(JsonElement item, RequestItem r, string path, ImportContext ctx)
    {
        if (!TryGetExtension(item, out var ext) || ext.ValueKind != JsonValueKind.Object) return;
        try
        {
            if (ext.TryGetProperty("successRule", out var rule) && rule.ValueKind == JsonValueKind.Object)
                r.SuccessRule = RunJson.Deserialize<SuccessRule>(rule.GetRawText());
            if (ext.TryGetProperty("notes", out var notes) && notes.ValueKind == JsonValueKind.String) r.Notes = notes.GetString();
            if (ext.TryGetProperty("sourceFlowId", out var sf) && sf.ValueKind == JsonValueKind.Number && sf.TryGetInt64(out var id)) r.SourceFlowId = id;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            r.SuccessRule = null;
            ctx.Warn($"{path}: its saved success rule could not be read ({ex.Message}); no rule was imported.");
        }
    }

    static void ParseUrl(JsonElement url, RequestItem r, string path, ImportContext ctx)
    {
        if (url.ValueKind == JsonValueKind.String) { r.Url = url.GetString() ?? ""; return; }
        if (url.ValueKind != JsonValueKind.Object) { ctx.Warn($"{path}: the URL is not text or an object; it was left empty."); return; }

        var enabled = new List<(string Key, string? Value)>();
        var all = new List<(string Key, string? Value)>();
        bool hasQueryList = false;
        if (url.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.Array)
        {
            hasQueryList = true;
            foreach (var p in q.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                var key = Str(p, "key") ?? "";
                var value = Str(p, "value");
                all.Add((key, value));
                if (IsTrue(p, "disabled")) r.DisabledQuery.Add(new KeyValueItem(key, value ?? "", false) { Description = Description(p) });
                else enabled.Add((key, value));
            }
        }

        var raw = Str(url, "raw");
        if (raw is null)
        {
            raw = BuildUrlFromParts(url, enabled);
            ctx.Warn($"{path}: the URL had no \"raw\" text; it was rebuilt from its parts as {raw}.");
        }
        else if (hasQueryList)
        {
            var (head, rawQuery, hash) = SplitQuery(raw);
            string enabledText = RenderQuery(enabled), allText = RenderQuery(all);
            if ((rawQuery ?? "") != enabledText)
            {
                if (r.DisabledQuery.Count > 0 && (rawQuery ?? "") == allText)
                {
                    raw = head + (enabledText.Length > 0 ? "?" + enabledText : "") + (hash is null ? "" : "#" + hash);
                    ctx.Warn($"{path}: disabled query parameters were removed from the URL.");
                }
                else
                    ctx.Warn($"{path}: the URL text and its query parameter list disagree; the URL text \"{raw}\" was used. Check the query before running.");
            }
        }

        // Postman path variables (":id" segments with values in url.variable[]).
        if (url.TryGetProperty("variable", out var pv) && pv.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in pv.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                var key = Str(v, "key");
                if (string.IsNullOrEmpty(key)) continue;
                var value = Str(v, "value");
                if (string.IsNullOrEmpty(value))
                {
                    // An empty path variable is filled per run in Postman. As {{key}} it binds to a data column or a
                    // variable, and an unresolved one blocks the row, instead of posting to a literal ":key" path.
                    if (ReplacePathVariable(raw, key, "{{" + key + "}}") is { } withPlaceholder)
                    {
                        raw = withPlaceholder;
                        ctx.Warn($"{path}: path variable :{key} has no value; it was changed to {{{{{key}}}}} (a data column or variable must supply it).");
                    }
                    else ctx.Warn($"{path}: path variable :{key} is not in the URL path; it was ignored.");
                    continue;
                }
                if (ReplacePathVariable(raw, key, value) is { } replaced) raw = replaced;
                else ctx.Warn($"{path}: path variable :{key} is not in the URL path; it was ignored.");
            }
        }
        r.Url = raw;
    }

    static string? ReplacePathVariable(string url, string key, string value)
    {
        var parts = ParseUrlParts(url);
        int pathStart = parts.PathStart, pathEnd = parts.PathEnd;
        if (pathStart < 0) return null;
        var pathText = url[pathStart..pathEnd];
        var segs = pathText.Split('/');
        bool found = false;
        for (int i = 0; i < segs.Length; i++)
            if (segs[i] == ":" + key) { segs[i] = value; found = true; }
        return found ? url[..pathStart] + string.Join('/', segs) + url[pathEnd..] : null;
    }

    static string RenderQuery(List<(string Key, string? Value)> q) =>
        string.Join("&", q.Select(p => p.Value is null ? p.Key : p.Key + "=" + p.Value));

    static string BuildUrlFromParts(JsonElement url, List<(string Key, string? Value)> enabled)
    {
        var sb = new StringBuilder();
        if (Str(url, "protocol") is { Length: > 0 } proto) sb.Append(proto).Append("://");
        if (url.TryGetProperty("host", out var host))
            sb.Append(host.ValueKind == JsonValueKind.Array ? string.Join('.', host.EnumerateArray().Select(PartText)) : PartText(host));
        if (Str(url, "port") is { Length: > 0 } port) sb.Append(':').Append(port);
        if (url.TryGetProperty("path", out var p))
        {
            var pathText = p.ValueKind == JsonValueKind.Array ? string.Join('/', p.EnumerateArray().Select(PartText)) : PartText(p);
            if (pathText.Length > 0) sb.Append(pathText.StartsWith('/') ? "" : "/").Append(pathText);
        }
        if (enabled.Count > 0) sb.Append('?').Append(RenderQuery(enabled));
        if (Str(url, "hash") is { Length: > 0 } hash) sb.Append('#').Append(hash);
        return sb.ToString();

        static string PartText(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => e.GetString() ?? "",
            JsonValueKind.Object => Str(e, "value") ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => e.GetRawText(),
            _ => "",
        };
    }

    static RequestBody ParseBody(JsonElement b, string path, ImportContext ctx)
    {
        var mode = Str(b, "mode");
        if (IsTrue(b, "disabled"))
        {
            ctx.Warn($"{path}: the body is disabled in Postman; it was not imported.");
            return new RequestBody();
        }
        switch (mode)
        {
            case null or "" or "none":
                return new RequestBody();
            case "raw":
            {
                var body = new RequestBody { Mode = BodyMode.Raw, Raw = Str(b, "raw") ?? "" };
                if (b.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Object
                    && o.TryGetProperty("raw", out var ro) && ro.ValueKind == JsonValueKind.Object)
                    body.Language = Str(ro, "language");
                return body;
            }
            case "urlencoded":
                return new RequestBody { Mode = BodyMode.UrlEncoded, Fields = Fields(b, "urlencoded", path, ctx) };
            case "formdata":
            {
                var body = new RequestBody { Mode = BodyMode.FormData, Fields = Fields(b, "formdata", path, ctx) };
                ctx.Warn($"{path}: form-data bodies cannot be sent by the runner yet; this request will be blocked until its body is changed.");
                return body;
            }
            case "graphql":
            {
                string query = "", variables = "";
                if (b.TryGetProperty("graphql", out var g) && g.ValueKind == JsonValueKind.Object)
                {
                    query = Str(g, "query") ?? "";
                    variables = Str(g, "variables") ?? "";
                }
                var vars = variables.Trim().Length == 0 ? "{}" : variables;
                var raw = "{\"query\":" + RunJson.Serialize(query) + ",\"variables\":" + vars + "}";
                ctx.Warn($"{path}: the GraphQL body was converted to a raw JSON body.");
                return new RequestBody { Mode = BodyMode.Raw, Raw = raw, Language = "json" };
            }
            default:
                // file (binary) or an unknown mode: we cannot represent it. An empty FormData body is refused by the
                // renderer (UnsupportedBody), so the request can never go out without its body by accident.
                ctx.Warn($"{path}: body mode \"{mode}\" is not supported; the body was not imported and the request will be blocked until a body is set.");
                return new RequestBody { Mode = BodyMode.FormData };
        }
    }

    static List<KeyValueItem> Fields(JsonElement b, string prop, string path, ImportContext ctx)
    {
        var list = new List<KeyValueItem>();
        if (!b.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var f in arr.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object) continue;
            var key = Str(f, "key") ?? "";
            if (Str(f, "type") == "file")
            {
                ctx.Warn($"{path}: file field \"{key}\" was dropped (file uploads are not supported).");
                continue;
            }
            list.Add(new KeyValueItem(key, Str(f, "value") ?? "", !IsTrue(f, "disabled")) { Description = Description(f) });
        }
        return list;
    }

    static AuthSpec? ParseAuth(JsonElement a, string where, ImportContext ctx)
    {
        if (a.ValueKind == JsonValueKind.Null) return null;
        if (a.ValueKind != JsonValueKind.Object) { ctx.Warn($"{where}: auth is not an object; it was ignored (inherits)."); return null; }
        var type = Str(a, "type")?.Trim().ToLowerInvariant();
        switch (type)
        {
            case null or "":
                ctx.Warn($"{where}: auth has no type; it was ignored (inherits).");
                return null;
            case "noauth": return new AuthSpec { Type = AuthType.None };
            case "inherit": return new AuthSpec { Type = AuthType.Inherit };
            case "bearer" or "basic" or "apikey":
            {
                var spec = new AuthSpec { Type = type switch { "bearer" => AuthType.Bearer, "basic" => AuthType.Basic, _ => AuthType.ApiKey } };
                if (a.TryGetProperty(type, out var vals))
                {
                    if (vals.ValueKind == JsonValueKind.Array) // v2.1: [{key, value, type}]
                    {
                        foreach (var kv in vals.EnumerateArray())
                            if (kv.ValueKind == JsonValueKind.Object && Str(kv, "key") is { } k)
                                spec.Values[k] = Str(kv, "value") ?? "";
                    }
                    else if (vals.ValueKind == JsonValueKind.Object) // v2.0: {token: "..."}
                    {
                        foreach (var p in vals.EnumerateObject())
                            if (ScalarText(p.Value) is { } v) spec.Values[p.Name] = v;
                    }
                }
                if (spec.Type == AuthType.ApiKey)
                {
                    var inn = spec.Get(AuthSpec.In);
                    if (inn is null) spec.Values[AuthSpec.In] = "header";
                    else if (inn != "header" && inn != "query")
                        ctx.Warn($"{where}: API key location \"{inn}\" is not supported (header or query).");
                }
                return spec;
            }
            default:
                // Kept as Unsupported (not None): None would silently send without auth and stop inheritance.
                ctx.Warn($"{where}: auth type \"{type}\" is not supported; the request cannot be sent until you set a supported auth.");
                return new AuthSpec { Type = AuthType.Unsupported, Values = { [AuthSpec.PostmanType] = type } };
        }
    }

    /// <summary>Scripts of an item: each non-empty event becomes "listen: script". Test scripts are returned for rule suggestions.</summary>
    static List<string> ParseEvents(JsonElement owner, string where, ImportContext ctx, out List<string> testScripts)
    {
        var list = new List<string>();
        testScripts = new List<string>();
        if (!owner.TryGetProperty("event", out var events) || events.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in events.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var listen = Str(e, "listen") ?? "script";
            string text = "";
            if (e.TryGetProperty("script", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("exec", out var exec))
                text = exec.ValueKind switch
                {
                    JsonValueKind.Array => string.Join("\n", exec.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.GetRawText())),
                    JsonValueKind.String => exec.GetString() ?? "",
                    _ => "",
                };
            if (text.Trim().Length == 0) continue;
            if (IsTrue(e, "disabled"))
            {
                ctx.Warn($"{where}: a disabled {listen} script was ignored.");
                continue;
            }
            list.Add($"{listen}: {text}");
            ctx.Warn($"{where}: has a {(listen == "prerequest" ? "pre-request" : listen)} script; scripts are never run here.");
            if (listen == "test") testScripts.Add(text);
        }
        return list;
    }

    static List<Variable> ParseVariables(JsonElement owner, string prop, string where, ImportContext ctx)
    {
        var list = new List<Variable>();
        if (!owner.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in arr.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Object) continue;
            var key = Str(v, "key") ?? Str(v, "id");
            if (string.IsNullOrEmpty(key)) { ctx.Warn($"{where}: a variable without a name was skipped."); continue; }
            string value = "";
            if (v.TryGetProperty("value", out var val)) value = ScalarText(val) ?? (val.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? val.GetRawText() : "");
            var type = Str(v, "type")?.ToLowerInvariant();
            var variable = new Variable(key, value)
            {
                Secret = type == "secret",
                Type = type switch { "number" => VarType.Number, "boolean" => VarType.Boolean, _ => VarType.Text },
                Description = Description(v),
            };
            // Environments use "enabled", collections use "disabled".
            if (v.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False) variable.Enabled = false;
            if (IsTrue(v, "disabled")) variable.Enabled = false;
            if (TryGetExtension(v, out var ext) && ext.ValueKind == JsonValueKind.Object)
            {
                if (Str(ext, "type") is { } t && Enum.TryParse<VarType>(t, true, out var vt)) variable.Type = vt;
                if (Str(ext, "empty") is { } em && Enum.TryParse<EmptyPolicy>(em, true, out var ep)) variable.Empty = ep;
                if (ext.TryGetProperty("required", out var rq) && rq.ValueKind == JsonValueKind.True) variable.Required = true;
                if (ext.TryGetProperty("secret", out var sc) && sc.ValueKind == JsonValueKind.True) variable.Secret = true;
            }
            if (SecretRefs.IsRef(variable.Value))
            {
                // A reference only makes sense inside this app's own store; never import it as a value to send.
                ctx.Warn($"{where}: variable \"{key}\" holds a secret reference, not a value; its value was left empty. Set it again.");
                variable.Value = "";
            }
            if (!seen.Add(key))
                ctx.Warn($"{where}: variable \"{key}\" is defined more than once; only one value can be used. Remove the duplicate before running.");
            list.Add(variable);
        }
        return list;
    }

    // ─────────────────────── Test script -> rule suggestion ───────────────────────

    const string Ident = @"[A-Za-z_$][\w$]*";
    const string JsString = @"(?:'[^'\\\r\n]*'|""[^""\\\r\n]*"")";
    static readonly Regex StatusRe = new(@"^pm\.response\.to\.have\.status\(\s*(\d{3})\s*\)\s*;?$", RegexOptions.CultureInvariant);
    static readonly Regex CodeRe = new(@"^pm\.expect\(\s*pm\.response\.code\s*\)\.to\.(?:eql|equal|eq)\(\s*(\d{3})\s*\)\s*;?$", RegexOptions.CultureInvariant);
    static readonly Regex LegacyStatusRe = new(@"^tests\[\s*" + JsString + @"\s*\]\s*=\s*responseCode\.code\s*===?\s*(\d{3})\s*;?$", RegexOptions.CultureInvariant);
    static readonly Regex JsonDeclRe = new(@"^(?:var|let|const)\s+(" + Ident + @")\s*=\s*(?:pm\.response\.json\(\)|JSON\.parse\(\s*responseBody\s*\))\s*;?$", RegexOptions.CultureInvariant);
    static readonly Regex ExpectRe = new(
        @"^pm\.expect\(\s*(?<root>pm\.response\.json\(\)|" + Ident + @")(?<path>(?:\." + Ident + @"|\[\d+\]|\[\s*" + JsString + @"\s*\])+)\s*\)" +
        @"\.to\.(?:eql|equal|eq|deep\.equal)\(\s*(?<lit>-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?|true|false|null|" + JsString + @")\s*\)\s*;?$",
        RegexOptions.CultureInvariant);
    static readonly Regex PathPartRe = new(@"\.(" + Ident + @")|\[(\d+)\]|\[\s*(" + JsString + @")\s*\]", RegexOptions.CultureInvariant);
    static readonly Regex TestOpenRe = new(@"^pm\.test\(\s*" + JsString + @"\s*,\s*(?:function\s*\(\s*\)|\(\s*\)\s*=>)\s*\{$", RegexOptions.CultureInvariant);
    static readonly Regex TestOneLineRe = new(@"^pm\.test\(\s*" + JsString + @"\s*,\s*(?:function\s*\(\s*\)|\(\s*\)\s*=>)\s*\{(?<body>.*)\}\s*\)\s*;?$", RegexOptions.CultureInvariant);
    static readonly Regex TestCloseRe = new(@"^\}\s*\)\s*;?$", RegexOptions.CultureInvariant);
    static readonly Regex ControlFlowRe = new(@"\b(if|else|for|while|do|switch|case|try|catch|finally|return|throw|setNextRequest|skipRequest)\b|\?|\|\||&&", RegexOptions.CultureInvariant);

    /// <summary>
    /// Converts a simple Postman test script into a rule suggestion. Conservative: only exact known statement forms at the
    /// top level of pm.test blocks are converted; any control flow (if, loops, ternaries, early return…) means nothing is
    /// converted, because an assertion inside a branch does not mean "always". Returns null when nothing was converted.
    /// </summary>
    internal static RuleSuggestion? SuggestRule(string script)
    {
        var s = new RuleSuggestion();
        var statuses = new List<(int Code, string Line)>();
        var conditions = new List<(Condition Cond, string Line)>();
        bool controlFlow = false;
        int depth = 0, block = 0, blocks = 0;

        // (statement, scope): 0 = top level, n = the n-th pm.test callback (its own function scope)
        var statements = new List<(string Text, int Scope)>();
        foreach (var rawLine in script.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (TestOneLineRe.Match(line) is { Success: true } one && depth == 0)
            {
                int scope = ++blocks;
                var parts = one.Groups["body"].Value.Split(';').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                foreach (var p in parts) statements.Add((p, scope));
                continue;
            }
            if (TestOpenRe.IsMatch(line))
            {
                if (depth != 0) controlFlow = true; // nested tests: not simple
                depth++;
                if (depth == 1) block = ++blocks;
                continue;
            }
            if (TestCloseRe.IsMatch(line) && depth > 0) { depth--; if (depth == 0) block = 0; continue; }
            statements.Add((line, depth == 0 ? 0 : block));
        }
        if (depth != 0) controlFlow = true;

        // JSON variables: declared exactly as "var x = pm.response.json();" in a scope. A name that is assigned,
        // redeclared some other way (e.g. "= pm.response.json().data"), deleted or mutated anywhere is not trusted at
        // all: its conditions would test a different field than the script did.
        var declared = new HashSet<(string Name, int Scope)>();
        foreach (var (st, scope) in statements)
            if (JsonDeclRe.Match(st) is { Success: true } d) declared.Add((d.Groups[1].Value, scope));
        var names = declared.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var tainted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (st, _) in statements)
        {
            if (JsonDeclRe.IsMatch(st)) continue;
            foreach (var n in names)
                if (ChangesVariable(st, n)) tainted.Add(n);
        }

        foreach (var (st, scope) in statements)
        {
            Match m;
            if ((m = StatusRe.Match(st)).Success || (m = CodeRe.Match(st)).Success || (m = LegacyStatusRe.Match(st)).Success)
            {
                statuses.Add((int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), st));
                continue;
            }
            if ((m = JsonDeclRe.Match(st)).Success)
            {
                if (tainted.Contains(m.Groups[1].Value)) s.NotConverted.Add(st);
                else s.Converted.Add(st);
                continue;
            }
            if ((m = ExpectRe.Match(st)).Success)
            {
                var root = m.Groups["root"].Value;
                bool known = root == "pm.response.json()"
                             || (!tainted.Contains(root) && (declared.Contains((root, scope)) || declared.Contains((root, 0))));
                if (!known) { s.NotConverted.Add(st); continue; }
                var path = ToJsonPath(m.Groups["path"].Value);
                var lit = ToJsonLiteral(m.Groups["lit"].Value);
                if (path is null || lit is null) { s.NotConverted.Add(st); continue; }
                conditions.Add((Condition.JsonEquals(path, lit), st));
                continue;
            }
            if (ControlFlowRe.IsMatch(st)) controlFlow = true;
            s.NotConverted.Add(st);
        }

        if (controlFlow)
        {
            // Nothing is safe to convert: report everything as not converted.
            var all = new List<string>(s.Converted);
            all.AddRange(statuses.Select(x => x.Line));
            all.AddRange(conditions.Select(x => x.Line));
            all.AddRange(s.NotConverted);
            return all.Count == 0 ? null : new RuleSuggestion { NotConverted = all };
        }

        var distinct = statuses.Select(x => x.Code).Distinct().ToList();
        if (distinct.Count == 1)
        {
            s.Rule.StatusMin = s.Rule.StatusMax = distinct[0];
            s.Converted.AddRange(statuses.Select(x => x.Line));
        }
        else s.NotConverted.AddRange(statuses.Select(x => x.Line)); // conflicting status checks cannot all hold

        foreach (var (cond, line) in conditions)
        {
            s.Rule.All.Add(cond);
            s.Converted.Add(line);
        }
        bool any = distinct.Count == 1 || conditions.Count > 0;
        if (!any)
        {
            if (s.NotConverted.Count == 0) return null;
            // Only declarations were "converted": they mean nothing on their own.
            s.NotConverted.InsertRange(0, s.Converted);
            s.Converted.Clear();
            return new RuleSuggestion { NotConverted = s.NotConverted };
        }
        return s;
    }

    /// <summary>True when the statement assigns, redeclares, deletes or mutates variable <paramref name="name"/> (or a part of it).</summary>
    static bool ChangesVariable(string statement, string name)
    {
        var n = Regex.Escape(name);
        const string Path = @"(?:\s*(?:\.\s*[A-Za-z_$][\w$]*|\[[^\]]*\]))*";
        return Regex.IsMatch(statement, @"\b(?:var|let|const)\s+" + n + @"(?![\w$])", RegexOptions.CultureInvariant)
               || Regex.IsMatch(statement, @"(?<![\w$.])" + n + Path + @"\s*(?:[-+*/%&|^]|\*\*|<<|>>>?|\?\?|\|\||&&)?=(?!=)", RegexOptions.CultureInvariant)
               || Regex.IsMatch(statement, @"(?:\+\+|--)\s*" + n + @"(?![\w$])|(?<![\w$.])" + n + Path + @"\s*(?:\+\+|--)", RegexOptions.CultureInvariant)
               || Regex.IsMatch(statement, @"\bdelete\s+" + n + @"(?![\w$])", RegexOptions.CultureInvariant)
               || Regex.IsMatch(statement, @"(?<![\w$.])" + n + Path + @"\s*\.\s*(?:push|pop|shift|unshift|splice|sort|reverse|fill|copyWithin)\s*\(", RegexOptions.CultureInvariant)
               || Regex.IsMatch(statement, @"Object\.(?:assign|defineProperty|defineProperties|setPrototypeOf)\s*\(\s*" + n + @"(?![\w$])", RegexOptions.CultureInvariant);
    }

    /// <summary>JS property names that are not JSON fields (e.g. arrays and strings have .length).</summary>
    static readonly HashSet<string> JsOnlyProperties = new(StringComparer.Ordinal) { "length", "constructor", "prototype", "__proto__" };

    static string? ToJsonPath(string jsPath)
    {
        var sb = new StringBuilder("$");
        int pos = 0;
        foreach (Match p in PathPartRe.Matches(jsPath))
        {
            if (p.Index != pos) return null;
            pos = p.Index + p.Length;
            if (p.Groups[1].Success && JsOnlyProperties.Contains(p.Groups[1].Value)) return null; // .length is not a field
            if (p.Groups[1].Success) sb.Append('.').Append(p.Groups[1].Value);
            else if (p.Groups[2].Success) sb.Append('[').Append(p.Groups[2].Value).Append(']');
            else
            {
                var name = p.Groups[3].Value[1..^1];
                if (name.Contains('\'')) return null;
                sb.Append("['").Append(name).Append("']");
            }
        }
        return pos == jsPath.Length ? sb.ToString() : null;
    }

    static string? ToJsonLiteral(string js)
    {
        if (js is "true" or "false" or "null") return js;
        if (js.Length >= 2 && (js[0] == '\'' || js[0] == '"'))
            return RunJson.Serialize(js[1..^1]);
        return Regex.IsMatch(js, @"^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$") ? js : null;
    }

    // ───────────────────────────── Export ─────────────────────────────

    /// <summary>
    /// Exports v2.1 (spec 8): info{name,_postman_id (PostmanId or Id),schema}, folders, url as raw + parsed host/path/query
    /// (disabled query items included as disabled), headers with disabled, body, auth, variable[] (secrets blank unless
    /// IncludeSecrets), event[] (scripts, kept so they are never lost silently). Import(Export(c)) must equal c for supported fields (ids may differ only
    /// where Postman has no id). Indented JSON.
    /// </summary>
    /// <exception cref="InvalidOperationException">IncludeSecrets is set and a secret value cannot be read from the store
    /// (an export that silently blanks a secret the user asked to include would be wrong).</exception>
    public static string Export(RunCollection collection, PostmanExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(collection);
        options ??= new PostmanExportOptions();
        var info = new JsonObject
        {
            ["_postman_id"] = collection.PostmanId ?? collection.Id.ToString(),
            ["name"] = collection.Name,
        };
        if (collection.Description is not null) info["description"] = collection.Description;
        info["schema"] = SchemaV21;

        var root = new JsonObject { ["info"] = info, ["item"] = ExportItems(collection.Items) };
        if (ExportAuth(collection.Auth) is { } auth) root["auth"] = auth;
        if (ExportEvents(collection.UnsupportedScripts) is { } ev) root["event"] = ev;
        if (collection.Variables.Count > 0) root["variable"] = ExportVariables(collection.Variables, options, isEnvironment: false);
        return root.ToJsonString(RunJson.Indented);
    }

    /// <summary>Exports an environment as a Postman environment file (secrets blank unless IncludeSecrets).</summary>
    public static string ExportEnvironment(RunEnvironment environment, PostmanExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        options ??= new PostmanExportOptions();
        var root = new JsonObject
        {
            ["id"] = environment.Id.ToString(),
            ["name"] = environment.Name,
            ["values"] = ExportVariables(environment.Variables, options, isEnvironment: true),
            ["_postman_variable_scope"] = "environment",
        };
        if (environment.IsProduction || environment.ProductionHosts.Count > 0)
            root[ExtensionProperty] = new JsonObject
            {
                ["isProduction"] = environment.IsProduction,
                ["productionHosts"] = new JsonArray(environment.ProductionHosts.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray()),
            };
        return root.ToJsonString(RunJson.Indented);
    }

    static JsonArray ExportItems(List<CollectionNode> items)
    {
        var arr = new JsonArray();
        foreach (var n in items)
        {
            if (n is CollectionFolder f)
            {
                var o = new JsonObject { ["id"] = f.Id.ToString(), ["name"] = f.Name };
                if (f.Description is not null) o["description"] = f.Description;
                o["item"] = ExportItems(f.Items);
                if (ExportAuth(f.Auth) is { } fa) o["auth"] = fa;
                if (ExportEvents(f.UnsupportedScripts) is { } fe) o["event"] = fe;
                arr.Add((JsonNode)o);
            }
            else if (n is RequestItem r) arr.Add((JsonNode)ExportRequest(r));
        }
        return arr;
    }

    static JsonObject ExportRequest(RequestItem r)
    {
        var headers = new JsonArray();
        foreach (var h in r.Headers) headers.Add((JsonNode)KeyValue(h));
        var req = new JsonObject
        {
            ["method"] = r.Method,
            ["header"] = headers,
        };
        if (ExportBody(r.Body) is { } body) req["body"] = body;
        req["url"] = ExportUrl(r.Url, r.DisabledQuery);
        if (ExportAuth(r.Auth) is { } auth) req["auth"] = auth;
        if (r.Description is not null) req["description"] = r.Description;

        var item = new JsonObject { ["id"] = r.Id.ToString(), ["name"] = r.Name, ["request"] = req, ["response"] = new JsonArray() };
        if (ExportEvents(r.UnsupportedScripts) is { } ev) item["event"] = ev;
        if (r.SuccessRule is not null || r.Notes is not null || r.SourceFlowId is not null)
        {
            var ext = new JsonObject();
            if (r.SuccessRule is not null) ext["successRule"] = JsonNode.Parse(RunJson.Serialize(r.SuccessRule));
            if (r.Notes is not null) ext["notes"] = r.Notes;
            if (r.SourceFlowId is not null) ext["sourceFlowId"] = r.SourceFlowId.Value;
            item[ExtensionProperty] = ext;
        }
        return item;
    }

    /// <summary>
    /// Scripts ("listen: text", as imported) back to Postman event[] entries, so they survive a round trip (and the
    /// "scripts will NOT be run" acknowledgement stays in force on the re-imported copy). Null when there are none.
    /// </summary>
    static JsonArray? ExportEvents(List<string>? scripts)
    {
        if (scripts is null || scripts.Count == 0) return null;
        var arr = new JsonArray();
        foreach (var sc in scripts)
        {
            if (string.IsNullOrEmpty(sc)) continue;
            int colon = sc.IndexOf(": ", StringComparison.Ordinal);
            var listen = colon > 0 ? sc[..colon] : "script";
            var text = colon > 0 ? sc[(colon + 2)..] : sc;
            var exec = new JsonArray(text.Split('\n').Select(l => (JsonNode?)JsonValue.Create(l)).ToArray());
            arr.Add((JsonNode)new JsonObject { ["listen"] = listen, ["script"] = new JsonObject { ["type"] = "text/javascript", ["exec"] = exec } });
        }
        return arr.Count == 0 ? null : arr;
    }

    static JsonObject KeyValue(KeyValueItem kv)
    {
        var o = new JsonObject { ["key"] = kv.Key, ["value"] = kv.Value, ["type"] = "text" };
        if (!kv.Enabled) o["disabled"] = true;
        if (kv.Description is not null) o["description"] = kv.Description;
        return o;
    }

    static JsonObject? ExportBody(RequestBody b)
    {
        switch (b.Mode)
        {
            case BodyMode.Raw:
            {
                var o = new JsonObject { ["mode"] = "raw", ["raw"] = b.Raw ?? "" };
                if (b.Language is not null) o["options"] = new JsonObject { ["raw"] = new JsonObject { ["language"] = b.Language } };
                return o;
            }
            case BodyMode.UrlEncoded:
                return new JsonObject { ["mode"] = "urlencoded", ["urlencoded"] = new JsonArray(b.Fields.Select(f => (JsonNode?)KeyValue(f)).ToArray()) };
            case BodyMode.FormData:
                return new JsonObject { ["mode"] = "formdata", ["formdata"] = new JsonArray(b.Fields.Select(f => (JsonNode?)KeyValue(f)).ToArray()) };
            default:
                return null;
        }
    }

    static JsonObject? ExportAuth(AuthSpec? a)
    {
        if (a is null || a.Type == AuthType.Inherit) return null; // absent auth = inherit in Postman v2.1
        if (a.Type == AuthType.None) return new JsonObject { ["type"] = "noauth" };
        if (a.Type == AuthType.Unsupported) return new JsonObject { ["type"] = a.Get(AuthSpec.PostmanType) ?? "unsupported" };
        var type = a.Type switch { AuthType.Bearer => "bearer", AuthType.Basic => "basic", _ => "apikey" };
        var values = new JsonArray();
        foreach (var (k, v) in a.Values) values.Add((JsonNode)new JsonObject { ["key"] = k, ["value"] = v, ["type"] = "string" });
        return new JsonObject { ["type"] = type, [type] = values };
    }

    static JsonArray ExportVariables(List<Variable> vars, PostmanExportOptions options, bool isEnvironment)
    {
        var arr = new JsonArray();
        foreach (var v in vars)
        {
            string value;
            if (v.Secret)
            {
                if (!options.IncludeSecrets) value = "";
                else if (v.IsSecretRef)
                {
                    var name = SecretRefs.NameOf(v.Value)!;
                    if (options.Secrets is null)
                        throw new InvalidOperationException($"Cannot include the value of secret variable \"{v.Key}\": no secret store was given.");
                    value = options.Secrets.Get(name)
                        ?? throw new InvalidOperationException($"Cannot include the value of secret variable \"{v.Key}\": it is not in the secret store.");
                }
                else value = v.Value ?? "";
            }
            else value = v.Value ?? "";

            var o = new JsonObject { ["key"] = v.Key, ["value"] = value };
            if (isEnvironment)
            {
                o["type"] = v.Secret ? "secret" : "default";
                o["enabled"] = v.Enabled;
            }
            else
            {
                o["type"] = v.Secret ? "secret" : v.Type switch { VarType.Number => "number", VarType.Boolean => "boolean", VarType.Json => "any", _ => "string" };
                if (!v.Enabled) o["disabled"] = true;
            }
            if (v.Description is not null) o["description"] = v.Description;
            if (v.Type != VarType.Text || v.Required || v.Empty != EmptyPolicy.Block || v.Secret)
                o[ExtensionProperty] = new JsonObject
                {
                    ["type"] = v.Type.ToString(),
                    ["required"] = v.Required,
                    ["empty"] = v.Empty.ToString(),
                    ["secret"] = v.Secret,
                };
            arr.Add((JsonNode)o);
        }
        return arr;
    }

    static JsonObject ExportUrl(string raw, List<KeyValueItem> disabledQuery)
    {
        var p = ParseUrlParts(raw);
        var o = new JsonObject { ["raw"] = raw };
        if (p.Protocol is not null) o["protocol"] = p.Protocol;
        if (p.Host.Count > 0) o["host"] = new JsonArray(p.Host.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray());
        if (p.Port is not null) o["port"] = p.Port;
        if (p.Path is not null) o["path"] = new JsonArray(p.Path.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        if (p.Query.Count > 0 || disabledQuery.Count > 0)
        {
            var q = new JsonArray();
            foreach (var (k, v) in p.Query) q.Add((JsonNode)new JsonObject { ["key"] = k, ["value"] = v });
            foreach (var d in disabledQuery)
            {
                var item = new JsonObject { ["key"] = d.Key, ["value"] = d.Value, ["disabled"] = true };
                if (d.Description is not null) item["description"] = d.Description;
                q.Add((JsonNode)item);
            }
            o["query"] = q;
        }
        if (p.Hash is not null) o["hash"] = p.Hash;
        return o;
    }

    // ───────────────────────────── URL parts ─────────────────────────────

    /// <summary>Splits raw into (text before '?', query text or null, hash or null). Braces of {{...}} are respected.</summary>
    static (string Head, string? Query, string? Hash) SplitQuery(string raw)
    {
        int hashAt = IndexOutsideBraces(raw, '#', 0);
        var beforeHash = hashAt < 0 ? raw : raw[..hashAt];
        string? hash = hashAt < 0 ? null : raw[(hashAt + 1)..];
        int q = IndexOutsideBraces(beforeHash, '?', 0);
        return q < 0 ? (beforeHash, null, hash) : (beforeHash[..q], beforeHash[(q + 1)..], hash);
    }

    internal static PostmanUrlParts ParseUrlParts(string raw)
    {
        var p = new PostmanUrlParts();
        var (head, query, hash) = SplitQuery(raw);
        p.Hash = hash;
        if (query is not null && query.Length > 0)
            foreach (var part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                p.Query.Add(eq < 0 ? (part, null) : (part[..eq], part[(eq + 1)..]));
            }

        int start = 0;
        int scheme = head.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0 && IndexOutsideBraces(head[..scheme], '/', 0) < 0 && !head[..scheme].Contains("{{"))
        {
            p.Protocol = head[..scheme];
            start = scheme + 3;
        }
        int slash = IndexOutsideBraces(head, '/', start);
        var authority = slash < 0 ? head[start..] : head[start..slash];
        if (slash >= 0)
        {
            p.PathStart = slash + 1;
            p.PathEnd = head.Length;
            p.Path = head[(slash + 1)..].Split('/').ToList();
        }

        // userinfo is kept inside the first host label so that nothing is lost (Postman has no field for it)
        string hostPart = authority;
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close > 0)
            {
                hostPart = authority[..(close + 1)];
                if (close + 1 < authority.Length && authority[close + 1] == ':') p.Port = authority[(close + 2)..];
            }
            if (hostPart.Length > 0) p.Host.Add(hostPart);
            return p;
        }
        int colon = LastIndexOutsideBraces(authority, ':');
        int at = authority.LastIndexOf('@');
        if (colon > at && colon >= 0)
        {
            p.Port = authority[(colon + 1)..];
            hostPart = authority[..colon];
        }
        if (hostPart.Length > 0) p.Host.AddRange(SplitOutsideBraces(hostPart, '.'));
        return p;
    }

    static int IndexOutsideBraces(string s, char ch, int start)
    {
        int depth = 0;
        for (int i = start; i < s.Length; i++)
        {
            if (i + 1 < s.Length && s[i] == '{' && s[i + 1] == '{') { depth++; i++; continue; }
            if (i + 1 < s.Length && s[i] == '}' && s[i + 1] == '}' && depth > 0) { depth--; i++; continue; }
            if (depth == 0 && s[i] == ch) return i;
        }
        return -1;
    }

    static int LastIndexOutsideBraces(string s, char ch)
    {
        int last = -1, i = 0;
        while ((i = IndexOutsideBraces(s, ch, i)) >= 0) { last = i; i++; }
        return last;
    }

    static List<string> SplitOutsideBraces(string s, char ch)
    {
        var list = new List<string>();
        int start = 0, i;
        while ((i = IndexOutsideBraces(s, ch, start)) >= 0) { list.Add(s[start..i]); start = i + 1; }
        list.Add(s[start..]);
        return list;
    }

    // ───────────────────────────── helpers ─────────────────────────────

    static string? Str(JsonElement e, string prop) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v) ? ScalarText(v) : null;

    /// <summary>Text of a scalar exactly as written (numbers keep their raw text: 1.50 stays 1.50).</summary>
    static string? ScalarText(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
        _ => null,
    };

    static bool IsTrue(JsonElement e, string prop) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase)));

    static string? Description(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("description", out var d)) return null;
        return d.ValueKind switch
        {
            JsonValueKind.String => d.GetString(),
            JsonValueKind.Object => Str(d, "content"),
            _ => null,
        };
    }
}

/// <summary>A URL template split the way Postman v2.1 stores it (host labels, port, path segments, query, hash). {{...}} placeholders are never split.</summary>
public sealed class PostmanUrlParts
{
    public string? Protocol { get; set; }
    public List<string> Host { get; set; } = new();
    public string? Port { get; set; }
    /// <summary>Null when the URL has no path at all.</summary>
    public List<string>? Path { get; set; }
    /// <summary>Raw (not decoded) query items; Value null for "key" without "=".</summary>
    public List<(string Key, string? Value)> Query { get; set; } = new();
    public string? Hash { get; set; }
    /// <summary>Start/end of the path text in the raw URL (after the authority, before ? or #); -1 when no path.</summary>
    public int PathStart { get; set; } = -1;
    public int PathEnd { get; set; } = -1;

    public static PostmanUrlParts Parse(string raw) => PostmanCollectionFormat.ParseUrlParts(raw);
}

/// <summary>Converts simple Postman test scripts into success-rule suggestions (never applied automatically; spec 8).</summary>
public static class PostmanTestScripts
{
    /// <summary>
    /// Suggestion for one test script, or null when the script holds nothing to report. Only exact simple forms are
    /// converted (pm.response.to.have.status(N), pm.expect(pm.response.code).to.eql(N), pm.expect(json.a.b).to.eql(V));
    /// any control flow means nothing is converted.
    /// </summary>
    public static RuleSuggestion? SuggestRule(string testScript) => PostmanCollectionFormat.SuggestRule(testScript ?? "");
}
