using System.Text;
using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: collections. Spec section 8.

public sealed class FlowToRequestOptions
{
    /// <summary>Replace scheme+host(+port) with {{BaseUrlVariable}} and add that variable.</summary>
    public bool ParameterizeBaseUrl { get; set; }
    public string BaseUrlVariable { get; set; } = "baseUrl";
    /// <summary>Move Authorization into a secret variable {{TokenVariable}} (header becomes "Bearer {{token}}" for bearer, else "{{token}}") and Cookie into {{CookieVariable}}.</summary>
    public bool MoveAuthToSecrets { get; set; }
    public string TokenVariable { get; set; } = "token";
    public string CookieVariable { get; set; } = "cookie";
    /// <summary>Turn top-level JSON body string/number fields into {{field}} placeholders (strings keep quotes; numbers bare with VarType Number).</summary>
    public bool ParameterizeJsonFields { get; set; }
}

public sealed class FlowToRequestResult
{
    public bool Ok { get; set; }
    /// <summary>Clear refusal, e.g. "The request body is binary; only text bodies can be added to a collection."</summary>
    public string? Error { get; set; }
    public RequestItem? Request { get; set; }
    /// <summary>Variables created by the options, with their captured values (secret ones have Secret=true and the raw value in memory).</summary>
    public List<Variable> NewVariables { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>Turns a captured <see cref="Flow"/> into a collection request ("Add to collection").</summary>
public static class FlowToRequest
{
    /// <summary>Headers never copied from a flow.</summary>
    public static readonly IReadOnlySet<string> DroppedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { "Host", "Content-Length", "Connection", "Accept-Encoding", "Transfer-Encoding", "Content-Encoding", "Keep-Alive", "Upgrade", "TE", "Trailer" };

    /// <summary>The capture proxy cuts request bodies at this size (ProxyEngine.MaxBody); a body this long may be truncated.</summary>
    const int CaptureLimitBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Builds a RequestItem from a flow (spec 8): method, URL, headers minus <see cref="DroppedHeaders"/> and any Proxy-*,
    /// body as UTF-8 text (refuses binary / invalid UTF-8 with a clear Error), BodyMode Raw with Language from Content-Type
    /// (json/xml/text) or UrlEncoded fields parsed exactly; SourceFlowId = flow.Id; Name from method + path.
    /// Always unmasked, whatever the app's mask setting. Options as in <see cref="FlowToRequestOptions"/>.
    /// </summary>
    /// <remarks>
    /// Refuses (Ok=false) whenever the captured body might not be the body that was really sent: body not captured,
    /// truncated at the capture limit, shorter/longer than Content-Length, binary, invalid UTF-8, or multipart.
    /// Placeholder names created by the options never collide: a JSON field whose name is already used (or appears twice)
    /// is left as a literal value with a warning, so one variable can never stand for two different captured values.
    /// </remarks>
    public static FlowToRequestResult FromFlow(Flow flow, FlowToRequestOptions? options = null)
    {
        var result = new FlowToRequestResult();
        try
        {
            return Build(flow, options ?? new FlowToRequestOptions(), result);
        }
        catch (Exception ex)
        {
            return Fail(result, "The request could not be added to a collection: " + ex.Message);
        }
    }

    static FlowToRequestResult Fail(FlowToRequestResult r, string error)
    {
        r.Ok = false; r.Error = error; r.Request = null; r.NewVariables.Clear();
        return r;
    }

    static FlowToRequestResult Build(Flow flow, FlowToRequestOptions o, FlowToRequestResult result)
    {
        if (flow is null) return Fail(result, "No request was given.");
        if (flow.IsTunnel) return Fail(result, "This is an encrypted tunnel (CONNECT) that was not decrypted; there is no request to add.");
        var method = flow.Method.Trim();
        if (method.Length == 0) return Fail(result, "The captured request has no method.");
        if (method.Any(c => c <= ' ' || c >= 127 || "()<>@,;:\\\"/[]?={}".Contains(c)))
            return Fail(result, $"The captured method \"{flow.Method}\" is not a valid HTTP method.");
        var url = flow.Url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return Fail(result, $"The captured URL \"{url}\" is not an absolute http(s) URL.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            result.Warnings.Add("The URL contains a user name or password. It was kept as captured; consider moving it into a secret variable.");

        if (flow.Mocked || !string.IsNullOrEmpty(flow.Mapped))
            result.Warnings.Add("This request was answered or redirected by a mock/map rule when it was captured; the URL is the one the app asked for. Check the target before running.");
        if (flow.Edited)
            result.Warnings.Add("This request was edited at a breakpoint when it was captured; check that the copied values are the ones you want.");

        var used = new HashSet<string>(StringComparer.Ordinal);
        var newVars = new List<Variable>();
        string NewName(string baseName)
        {
            if (used.Add(baseName)) return baseName;
            for (int i = 2; ; i++) if (used.Add($"{baseName}_{i}")) return $"{baseName}_{i}";
        }

        // ── URL ──
        string requestUrl = url;
        if (o.ParameterizeBaseUrl)
        {
            var name = o.BaseUrlVariable;
            if (!ValidName(name)) return Fail(result, $"\"{name}\" cannot be used as a variable name.");
            int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            int authEnd = url.IndexOfAny(['/', '?', '#'], schemeEnd + 3);
            var baseUrl = authEnd < 0 ? url : url[..authEnd];
            var actual = NewName(name);
            requestUrl = "{{" + actual + "}}" + (authEnd < 0 ? "" : url[authEnd..]);
            newVars.Add(new Variable(actual, baseUrl));
        }

        // ── headers ──
        var headers = new List<KeyValueItem>();
        string? contentType = null;
        long? contentLength = null;
        bool chunked = false, encoded = false;
        foreach (var h in flow.RequestHeaders)
        {
            var key = h.Key;
            var value = h.Value ?? "";
            if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && long.TryParse(value.Trim(), out var cl)) contentLength = cl;
            if (key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && value.Contains("chunked", StringComparison.OrdinalIgnoreCase)) chunked = true;
            if (key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) && !value.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase) && value.Trim().Length > 0) encoded = true;
            if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) contentType ??= value;
            if (DroppedHeaders.Contains(key) || key.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) || key.StartsWith(':')) continue;
            if (value.IndexOfAny(['\r', '\n', '\0']) >= 0)
                return Fail(result, $"Header \"{key}\" contains a line break or NUL character; it cannot be sent as captured.");
            headers.Add(new KeyValueItem(key, value));
        }

        if (o.MoveAuthToSecrets)
        {
            if (!ValidName(o.TokenVariable)) return Fail(result, $"\"{o.TokenVariable}\" cannot be used as a variable name.");
            if (!ValidName(o.CookieVariable)) return Fail(result, $"\"{o.CookieVariable}\" cannot be used as a variable name.");
            foreach (var h in headers)
            {
                if (h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    var name = NewName(o.TokenVariable);
                    var (prefix, secret) = SplitAuthorization(h.Value);
                    h.Value = prefix + "{{" + name + "}}";
                    newVars.Add(new Variable(name, secret) { Secret = true });
                }
                else if (h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    var name = NewName(o.CookieVariable);
                    newVars.Add(new Variable(name, h.Value) { Secret = true });
                    h.Value = "{{" + name + "}}";
                }
            }
        }

        // ── body ──
        var body = new RequestBody();
        if (flow.RequestBodyNote is { Length: > 0 } note)
            return Fail(result, "The request body was not captured, so it cannot be added: " + note);
        var bytes = flow.RequestBody;
        if (bytes is null || bytes.Length == 0)
        {
            if (contentLength is > 0)
                return Fail(result, $"The request had a {contentLength}-byte body but it was not captured; it cannot be added without its body.");
            if (chunked)
                return Fail(result, "The request had a streamed (chunked) body that was not captured; it cannot be added without its body.");
        }
        else
        {
            if (bytes.Length >= CaptureLimitBytes)
                return Fail(result, $"The captured body is {bytes.Length:N0} bytes, the capture limit; it may be cut short and cannot be added.");
            if (contentLength is { } expected && expected != bytes.Length && !encoded)
                return Fail(result, $"The captured body is {bytes.Length:N0} bytes but the request said {expected:N0} (Content-Length); it may be incomplete and cannot be added.");
            if (encoded)
                result.Warnings.Add("The request body was compressed (Content-Encoding); it will be sent uncompressed and without that header.");

            var ct = (contentType ?? "").ToLowerInvariant();
            if (ct.Contains("multipart/"))
                return Fail(result, "The request body is multipart/form-data; form-data bodies cannot be added to a collection yet.");
            if (ct.StartsWith("image/") || ct.StartsWith("audio/") || ct.StartsWith("video/") || ct.Contains("octet-stream")
                || ct.Contains("zip") || ct.Contains("protobuf") || ct.Contains("pdf") || ct.Contains("font"))
                return Fail(result, "The request body is binary; only text bodies can be added to a collection.");
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException)
            {
                return Fail(result, "The request body is binary or not UTF-8 text; only text bodies can be added to a collection.");
            }
            if (text.Contains('\0')) return Fail(result, "The request body is binary; only text bodies can be added to a collection.");

            if (ct.Contains("x-www-form-urlencoded"))
            {
                if (TryParseForm(text, out var fields)) body = new RequestBody { Mode = BodyMode.UrlEncoded, Fields = fields };
                else
                {
                    body = new RequestBody { Mode = BodyMode.Raw, Raw = text, Language = "text" };
                    result.Warnings.Add("The form body could not be split into fields exactly; it was kept as raw text.");
                }
            }
            else
            {
                string language = ct.Contains("json") ? "json" : ct.Contains("xml") ? "xml" : ct.Contains("html") ? "html" : ct.Contains("javascript") ? "javascript" : "text";
                if (contentType is null) result.Warnings.Add("The request had no Content-Type; the body was kept as plain text.");
                body = new RequestBody { Mode = BodyMode.Raw, Raw = text, Language = language };
                if (o.ParameterizeJsonFields)
                {
                    if (language != "json") result.Warnings.Add("Fields were not turned into variables because the body is not JSON.");
                    else body.Raw = ParameterizeJson(bytes, text, used, newVars, result.Warnings);
                }
            }
        }

        if (ContainsPlaceholderText(url) || flow.RequestHeaders.Any(h => ContainsPlaceholderText(h.Value)) ||
            (flow.RequestBody is { Length: > 0 } && ContainsPlaceholderText(Encoding.UTF8.GetString(flow.RequestBody))))
            result.Warnings.Add("The captured request already contains \"{{\" text; it will be read as a variable placeholder when the request is run. Check it before running.");

        var path = uri.AbsolutePath;
        if (path.Length > 80) path = "…" + path[^79..];
        result.Request = new RequestItem
        {
            Name = $"{method} {path}",
            Method = method,
            Url = requestUrl,
            Headers = headers,
            Body = body,
            SourceFlowId = flow.Id,
        };
        result.NewVariables = newVars;
        result.Ok = true;
        return result;
    }

    /// <summary>True when the text is a JSON object.</summary>
    public static bool IsJsonObject(string? text)
    {
        try { using var d = JsonDocument.Parse(text ?? ""); return d.RootElement.ValueKind == JsonValueKind.Object; }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// The JSON body with its top-level text, number and true/false fields named in <paramref name="names"/> as
    /// {{field}} placeholders of the same JSON type, and one variable per field with the value it had. No variables =
    /// nothing to replace (not a JSON object, or no such field); the body is then unchanged.
    /// </summary>
    public static (string Body, IReadOnlyList<Variable> Variables) FieldsAsVariables(string? body, IReadOnlySet<string> names)
    {
        var vars = new List<Variable>();
        // A placeholder without quotes ("qty": {{qty}}) is no JSON: it is held as a text of its own while the fields are read.
        var held = new List<(string Text, string Stand)>();
        var json = body ?? "";
        if (json.Contains("{{", StringComparison.Ordinal))
        {
            var found = VariableResolver.FindPlaceholders(json);
            var sites = RequestPreparer.JsonTemplate.Analyze(json, found);
            var mark = "held-" + Guid.NewGuid().ToString("N");
            foreach (var ph in found.Where(p => !sites[p.Start].InString).Reverse())
            {
                var stand = $"\"{{{{{mark}-{held.Count}}}}}\"";
                held.Add((json.Substring(ph.Start, ph.Length), stand));
                json = json[..ph.Start] + stand + json[(ph.Start + ph.Length)..];
            }
        }
        if (!IsJsonObject(json)) return (body ?? "", vars);
        var text = ParameterizeJson(Encoding.UTF8.GetBytes(json), json, new(StringComparer.Ordinal), vars, new(), names);
        if (vars.Count == 0) return (body ?? "", vars);
        foreach (var (was, stand) in held) text = text.Replace(stand, was, StringComparison.Ordinal);
        return (text, vars);
    }

    static bool ContainsPlaceholderText(string? s) => s is not null && s.Contains("{{", StringComparison.Ordinal);

    /// <summary>Variable name allowed by the {{name}} syntax and not a dynamic variable.</summary>
    static bool ValidName(string? name) =>
        !string.IsNullOrEmpty(name) && !name.Contains('{') && !name.Contains('}') && !name.StartsWith('$');

    /// <summary>"Bearer abc" -> ("Bearer ", "abc") keeping the exact separator; anything else -> ("", whole value).</summary>
    static (string Prefix, string Secret) SplitAuthorization(string value)
    {
        int i = 0;
        while (i < value.Length && value[i] != ' ' && value[i] != '\t') i++;
        var scheme = value[..i];
        if (i == value.Length || !scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) return ("", value);
        int j = i;
        while (j < value.Length && (value[j] == ' ' || value[j] == '\t')) j++;
        if (j == value.Length) return ("", value);
        return (value[..j], value[j..]);
    }

    /// <summary>
    /// Splits a form body into fields only when the split is exact: every part is key=value, percent escapes are valid
    /// and decode to valid UTF-8. Otherwise false (the caller keeps the raw text).
    /// </summary>
    static bool TryParseForm(string text, out List<KeyValueItem> fields)
    {
        fields = new List<KeyValueItem>();
        if (text.Length == 0) return false;
        foreach (var part in text.Split('&'))
        {
            int eq = part.IndexOf('=');
            if (part.Length == 0 || eq <= 0) return false;
            if (Decode(part[..eq]) is not { } k || Decode(part[(eq + 1)..]) is not { } v) return false;
            fields.Add(new KeyValueItem(k, v));
        }
        return true;

        static string? Decode(string s)
        {
            var buf = new List<byte>(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '+') buf.Add((byte)' ');
                else if (c == '%')
                {
                    if (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2])) return null;
                    buf.Add(Convert.ToByte(s.Substring(i + 1, 2), 16));
                    i += 2;
                }
                else if (c > 127) return null; // raw non-ASCII in a form body: not exact
                else buf.Add((byte)c);
            }
            try { return new UTF8Encoding(false, true).GetString(buf.ToArray()); }
            catch (DecoderFallbackException) { return null; }
        }
    }

    /// <summary>
    /// Replaces top-level string/number values of a JSON object body with placeholders, splicing the original text so
    /// everything else (spacing, order, escapes) stays byte-for-byte. Strings keep their quotes; numbers become bare
    /// placeholders with a Number variable holding the exact number text. <paramref name="only"/> limits it to these
    /// fields and then also takes true/false (bare, Boolean) and empty text; a value that already holds a placeholder stays.
    /// </summary>
    static string ParameterizeJson(byte[] bytes, string text, HashSet<string> used, List<Variable> newVars, List<string> warnings, IReadOnlySet<string>? only = null)
    {
        int bomSkip = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var span = bytes.AsSpan(bomSkip);
        try { using var _ = JsonDocument.Parse(bytes.AsMemory(bomSkip)); }
        catch (JsonException) { warnings.Add("The body is not valid JSON; fields were not turned into variables."); return text; }

        var reader = new Utf8JsonReader(span, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            warnings.Add("The JSON body is not an object; fields were not turned into variables.");
            return text;
        }

        // First pass: count property names so duplicates are never parameterized.
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var replacements = new List<(int Start, int Length, string Name, string Value, bool IsString, JsonTokenType Token)>();
        {
            var r = new Utf8JsonReader(span);
            r.Read();
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                var n = r.GetString()!;
                counts[n] = counts.GetValueOrDefault(n) + 1;
                r.Read();
                r.Skip();
            }
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            reader.Read();
            int start = (int)reader.TokenStartIndex;
            if (reader.TokenType is JsonTokenType.String or JsonTokenType.Number || only is not null && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                if (only is not null && !only.Contains(name)) continue;
                bool isString = reader.TokenType == JsonTokenType.String;
                // token length in bytes: for strings ValueSpan excludes the quotes and is the escaped form
                int length = reader.HasValueSequence ? (int)reader.ValueSequence.Length : reader.ValueSpan.Length;
                if (isString) length += 2;
                string value = isString ? reader.GetString()! : Encoding.UTF8.GetString(reader.ValueSpan);
                string? skip = null;
                if (counts[name] > 1) skip = "the field appears more than once in the body";
                else if (!ValidName(name)) skip = "its name cannot be used as a variable name";
                else if (used.Contains(name)) skip = "a variable with that name already exists";
                else if (isString && value.Length == 0 && only is null) skip = "its value is empty";
                else if (only is not null && ContainsPlaceholderText(value)) skip = "it already uses a variable";
                if (skip is not null) warnings.Add($"Field \"{name}\" was left as captured: {skip}.");
                else
                {
                    used.Add(name);
                    replacements.Add((start, length, name, value, isString, reader.TokenType));
                }
            }
            else reader.Skip();
        }

        if (replacements.Count == 0) return text;
        var output = new List<byte>(bytes.Length + replacements.Count * 8);
        output.AddRange(bytes.AsSpan(0, bomSkip).ToArray());
        int pos = 0;
        foreach (var rep in replacements)
        {
            output.AddRange(span[pos..rep.Start].ToArray());
            var placeholder = rep.IsString ? "\"{{" + rep.Name + "}}\"" : "{{" + rep.Name + "}}";
            output.AddRange(Encoding.UTF8.GetBytes(placeholder));
            pos = rep.Start + rep.Length;
            newVars.Add(new Variable(rep.Name, rep.Value, rep.IsString ? VarType.Text : rep.Token == JsonTokenType.Number ? VarType.Number : VarType.Boolean));
        }
        output.AddRange(span[pos..].ToArray());
        return new UTF8Encoding(false, true).GetString(output.ToArray());
    }
}
