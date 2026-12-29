using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: send. Spec section 4.

public static class SuccessRuleEvaluator
{
    const int ReasonBodyChars = 200;

    /// <summary>
    /// Order (spec 4): Transport NotSent/Unknown -> same outcome (reason = Error); 401/403 -> Failed + AuthFailure;
    /// 408/502/504 on a write (HttpMethods.IsWrite) -> Unknown; 429/503 with Retry-After -> Failed + PauseFor;
    /// AlreadyExists condition matches -> AlreadyExists; status in [StatusMin,StatusMax] and all conditions true -> Success
    /// (CreatedId from CreatedIdPath); a JSON condition on a non-JSON/empty body -> Failed "response was not JSON";
    /// else Failed. Failed reason: value at ErrorMessagePath when present, else "HTTP &lt;status&gt;: " + first 200 chars of body.
    /// </summary>
    /// <remarks>
    /// Extra safety rules (a wrong Success or a wrong Failed can both duplicate production data):
    /// an invalid rule, a "responded" result with no status, or a body too large to check (BodyTruncated) never gives
    /// Success; when the server did respond but the outcome cannot be judged, the result is Unknown (never resent
    /// automatically) rather than Failed (which a rerun-of-failed would resend).
    /// </remarks>
    public static RuleEvaluation Evaluate(SendResult result, SuccessRule rule, string method, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(result);
        rule ??= new SuccessRule();
        method ??= "";
        var ev = new RuleEvaluation();

        switch (result.Transport)
        {
            case TransportOutcome.NotSent:
                ev.Outcome = Outcome.NotSent;
                ev.Reason = result.Error ?? "not sent";
                return ev;
            case TransportOutcome.Unknown:
                ev.Outcome = Outcome.Unknown;
                ev.Reason = result.Error ?? "outcome unknown";
                return ev;
            case TransportOutcome.Responded:
                break;
            default:
                ev.Outcome = Outcome.Unknown;
                ev.Reason = $"unexpected transport state {result.Transport}";
                return ev;
        }

        if (result.Status is not int status || status < 100 || status > 999)
        {
            ev.Outcome = Outcome.Unknown;
            ev.Reason = "a response arrived without a valid HTTP status";
            return ev;
        }

        bool isWrite = HttpMethods.IsWrite(method);
        var body = ParseBody(result);
        try
        {
            if (status is 401 or 403)
            {
                ev.Outcome = Outcome.Failed;
                ev.AuthFailure = true;
                ev.Reason = FailureReason(result, rule, body, status, status == 401 ? "not authorized (401)" : "forbidden (403)");
                return ev;
            }

            if (isWrite && status is 408 or 502 or 504)
            {
                ev.Outcome = Outcome.Unknown;
                ev.Reason = $"HTTP {status} on a {method.Trim().ToUpperInvariant()}: a gateway/timeout answer, the server may still have applied it" + BodyTail(result);
                return ev;
            }

            if (status is 429 or 503)
            {
                var pause = ParseRetryAfter(result.Headers, nowUtc);
                if (pause is not null)
                {
                    ev.Outcome = Outcome.Failed;
                    ev.PauseFor = pause;
                    ev.Reason = FailureReason(result, rule, body.Doc, status, null) + $" (Retry-After {pause.Value.TotalSeconds:0.#} s)";
                    return ev;
                }
            }

            var ruleErrors = Validate(rule);
            if (ruleErrors.Count > 0)
            {
                // The server answered but we cannot judge it: Unknown so nobody resends blindly.
                ev.Outcome = Outcome.Unknown;
                ev.Reason = $"HTTP {status}, but the success rule is invalid: {string.Join("; ", ruleErrors)}";
                return ev;
            }

            if (rule.AlreadyExists is { } ae)
            {
                var r = EvaluateWithBodyState(ae, result, body);
                ev.Details.Add(Prefixed("already exists: ", r));
                if (r.Passed)
                {
                    ev.Outcome = Outcome.AlreadyExists;
                    ev.Reason = $"already exists (HTTP {status}: {ae})";
                    ev.CreatedId = CreatedId(rule, body.Doc);
                    return ev;
                }
            }

            bool inRange = status >= rule.StatusMin && status <= rule.StatusMax;
            var results = rule.All.Select(c => EvaluateWithBodyState(c, result, body)).ToList();
            ev.Details.AddRange(results);

            if (inRange && results.All(r => r.Passed))
            {
                ev.Outcome = Outcome.Success;
                ev.CreatedId = CreatedId(rule, body.Doc);
                ev.Reason = null;
                return ev;
            }

            if (inRange && result.BodyTruncated
                && rule.All.Zip(results).Where(x => !x.Second.Passed).All(x => x.First.IsJsonCondition || x.First.Kind == ConditionKind.BodyNotContains))
            {
                // The server answered with a success status, but the body was cut at MaxStoredBodyBytes, so the rule
                // was never judged. Failed would let a re-run of failed rows post it again: Unknown, check the server.
                ev.Outcome = Outcome.Unknown;
                ev.Reason = $"HTTP {status}, but the response was too large to check ({result.BodyLength} bytes, " +
                            $"more than the {result.Body.Length} kept); check the server before resending.";
                return ev;
            }

            ev.Outcome = Outcome.Failed;
            if (!inRange)
            {
                ev.Reason = FailureReason(result, rule, body, status, null);
            }
            else
            {
                string? detail;
                if (rule.All.Any(c => c.IsJsonCondition) && body.Doc is null)
                    detail = body.Truncated ? "response too large to check" : "response was not JSON";
                else
                {
                    var firstFail = results.First(r => !r.Passed);
                    detail = $"failed: {firstFail.Condition}" + (firstFail.Actual is null ? "" : $" (actual {firstFail.Actual})");
                }
                ev.Reason = FailureReason(result, rule, body, status, detail);
            }
            return ev;
        }
        finally
        {
            body.Doc?.Dispose();
        }
    }

    /// <summary>Rule errors (invalid JSON path, JsonEquals value not a JSON literal, StatusMin &gt; StatusMax, empty text…). Empty = valid.</summary>
    public static List<string> Validate(SuccessRule rule)
    {
        var errors = new List<string>();
        if (rule is null) { errors.Add("no success rule"); return errors; }
        if (rule.StatusMin < 100 || rule.StatusMin > 599) errors.Add($"StatusMin {rule.StatusMin} is not an HTTP status (100–599)");
        if (rule.StatusMax < 100 || rule.StatusMax > 599) errors.Add($"StatusMax {rule.StatusMax} is not an HTTP status (100–599)");
        if (rule.StatusMin > rule.StatusMax) errors.Add($"StatusMin {rule.StatusMin} is greater than StatusMax {rule.StatusMax}");
        if (rule.All is null) errors.Add("the condition list is missing");
        else
            for (int i = 0; i < rule.All.Count; i++)
            {
                if (rule.All[i] is null) { errors.Add($"condition {i + 1} is empty"); continue; }
                foreach (var e in ValidateCondition(rule.All[i])) errors.Add($"condition {i + 1} ({rule.All[i]}): {e}");
            }
        if (rule.AlreadyExists is { } ae)
        {
            foreach (var e in ValidateCondition(ae)) errors.Add($"already-exists condition ({ae}): {e}");
            if (ae.Kind == ConditionKind.BodyNotContains)
                errors.Add("the already-exists condition cannot be 'body does not contain' (it would match almost every response)");
        }
        if (rule.ErrorMessagePath is not null && !JsonPathLite.TryParse(rule.ErrorMessagePath, out _, out var e1)) errors.Add($"error message path: {e1}");
        if (rule.CreatedIdPath is not null && !JsonPathLite.TryParse(rule.CreatedIdPath, out _, out var e2)) errors.Add($"created id path: {e2}");
        return errors;
    }

    static IEnumerable<string> ValidateCondition(Condition c)
    {
        switch (c.Kind)
        {
            case ConditionKind.JsonEquals:
                if (PathError(c.Path) is { } pe) yield return pe;
                if (c.Value is null) yield return "expected value is missing";
                else if (!IsJsonLiteral(c.Value)) yield return $"expected value {c.Value} is not a JSON value (put text in quotes, e.g. \"OK\")";
                break;
            case ConditionKind.JsonContains:
                if (PathError(c.Path) is { } pe2) yield return pe2;
                if (string.IsNullOrEmpty(c.Value)) yield return "the text to look for is empty";
                break;
            case ConditionKind.BodyNotContains:
                if (string.IsNullOrEmpty(c.Value)) yield return "the text to look for is empty";
                break;
            case ConditionKind.HeaderEquals:
                if (string.IsNullOrWhiteSpace(c.Header)) yield return "header name is missing";
                else if (c.Header.Any(ch => ch <= ' ' || ch >= 0x7f || ch == ':')) yield return $"'{c.Header}' is not a valid header name";
                if (c.Value is null) yield return "expected header value is missing";
                break;
            default:
                yield return $"unknown condition kind {c.Kind}";
                break;
        }
    }

    static string? PathError(string? path)
    {
        if (path is null) return "JSON path is missing";
        return JsonPathLite.TryParse(path, out _, out var e) ? null : e ?? "invalid JSON path";
    }

    static bool IsJsonLiteral(string text)
    {
        try { using var d = JsonDocument.Parse(text, StrictJson); return true; }
        catch (JsonException) { return false; }
    }

    /// <summary>One condition against a response. <paramref name="body"/> is null when the body is not JSON.</summary>
    public static ConditionResult EvaluateCondition(Condition condition, SendResult result, JsonDocument? body)
    {
        var name = condition.ToString();
        switch (condition.Kind)
        {
            case ConditionKind.JsonEquals:
            case ConditionKind.JsonContains:
            {
                if (body is null) return new ConditionResult { Condition = name, Passed = false, Actual = result.BodyTruncated ? "response too large to check" : "response was not JSON" };
                if (condition.Path is null) return new ConditionResult { Condition = name, Passed = false, Actual = "no JSON path" };
                var sel = JsonPathLite.Select(body.RootElement, condition.Path);
                if (sel.Error is not null) return new ConditionResult { Condition = name, Passed = false, Actual = "invalid path: " + sel.Error };
                if (!sel.Found) return new ConditionResult { Condition = name, Passed = false, Actual = "missing" };
                var actual = sel.Value.GetRawText();
                if (condition.Kind == ConditionKind.JsonEquals)
                    return new ConditionResult { Condition = name, Passed = condition.Value is not null && JsonValueEquals(sel.Value, condition.Value), Actual = actual };
                var text = sel.Value.ValueKind == JsonValueKind.String ? sel.Value.GetString()! : actual;
                bool ok = !string.IsNullOrEmpty(condition.Value) && text.Contains(condition.Value, StringComparison.Ordinal);
                return new ConditionResult { Condition = name, Passed = ok, Actual = actual };
            }
            case ConditionKind.BodyNotContains:
            {
                if (string.IsNullOrEmpty(condition.Value)) return new ConditionResult { Condition = name, Passed = false, Actual = "no text given" };
                if (result.BodyTruncated) return new ConditionResult { Condition = name, Passed = false, Actual = "response too large to check" };
                var text = BodyText(result.Body);
                bool contains = text.Contains(condition.Value, StringComparison.Ordinal);
                return new ConditionResult { Condition = name, Passed = !contains, Actual = contains ? "found" : "not found" };
            }
            case ConditionKind.HeaderEquals:
            {
                if (string.IsNullOrEmpty(condition.Header)) return new ConditionResult { Condition = name, Passed = false, Actual = "no header name" };
                var values = result.Headers.Where(h => string.Equals(h.Key, condition.Header, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
                if (values.Count == 0) return new ConditionResult { Condition = name, Passed = false, Actual = "missing" };
                bool ok = condition.Value is not null && values.Any(v => string.Equals(v, condition.Value, StringComparison.Ordinal));
                return new ConditionResult { Condition = name, Passed = ok, Actual = string.Join(", ", values) };
            }
            default:
                return new ConditionResult { Condition = name, Passed = false, Actual = $"unknown condition kind {condition.Kind}" };
        }
    }

    /// <summary>Numbers compare numerically when both are numbers (200 == 200.0, exact decimal compare, no double rounding); strings ordinal; true/false/null by kind; objects/arrays by raw text.</summary>
    /// <remarks>Objects and arrays are compared structurally with the same rules (arrays in order, objects by property
    /// name regardless of order; an object with a duplicated name never equals anything).</remarks>
    public static bool JsonValueEquals(JsonElement actual, string expectedJsonLiteral)
    {
        if (expectedJsonLiteral is null) return false;
        JsonDocument expected;
        try { expected = JsonDocument.Parse(expectedJsonLiteral, StrictJson); }
        catch (JsonException) { return false; }
        using (expected) return ElementEquals(actual, expected.RootElement);
    }

    static bool ElementEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case JsonValueKind.Number:
                return NumberEquals(a.GetRawText(), b.GetRawText());
            case JsonValueKind.String:
                return string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal);
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.Array:
            {
                int n = a.GetArrayLength();
                if (n != b.GetArrayLength()) return false;
                for (int i = 0; i < n; i++) if (!ElementEquals(a[i], b[i])) return false;
                return true;
            }
            case JsonValueKind.Object:
            {
                var da = ObjectMap(a); var db = ObjectMap(b);
                if (da is null || db is null || da.Count != db.Count) return false;
                foreach (var (k, v) in da)
                    if (!db.TryGetValue(k, out var w) || !ElementEquals(v, w)) return false;
                return true;
            }
            default:
                return false;
        }
    }

    static Dictionary<string, JsonElement>? ObjectMap(JsonElement o)
    {
        var d = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in o.EnumerateObject()) if (!d.TryAdd(p.Name, p.Value)) return null;
        return d;
    }

    /// <summary>Exact decimal equality of two JSON number tokens (arbitrary precision; 200 == 200.0 == 2e2; -0 == 0).</summary>
    static bool NumberEquals(string x, string y)
    {
        var a = Canonical(x); var b = Canonical(y);
        return a is not null && b is not null && a.Value.Neg == b.Value.Neg && a.Value.Digits == b.Value.Digits && a.Value.Exp == b.Value.Exp;
    }

    /// <summary>value = (Neg ? -1 : 1) * 0.Digits... represented as Digits (no leading/trailing zeros) * 10^Exp. Zero = ("", 0, false).</summary>
    static (bool Neg, string Digits, BigInteger Exp)? Canonical(string token)
    {
        int i = 0;
        bool neg = false;
        if (i < token.Length && token[i] == '-') { neg = true; i++; }
        var digits = new StringBuilder();
        BigInteger exp = 0;
        int intStart = i;
        while (i < token.Length && char.IsAsciiDigit(token[i])) digits.Append(token[i++]);
        if (i == intStart) return null;
        if (i < token.Length && token[i] == '.')
        {
            i++;
            int fs = i;
            while (i < token.Length && char.IsAsciiDigit(token[i])) { digits.Append(token[i++]); exp -= 1; }
            if (i == fs) return null;
        }
        if (i < token.Length && (token[i] == 'e' || token[i] == 'E'))
        {
            i++;
            bool eneg = false;
            if (i < token.Length && (token[i] == '+' || token[i] == '-')) { eneg = token[i] == '-'; i++; }
            int es = i;
            while (i < token.Length && char.IsAsciiDigit(token[i])) i++;
            if (i == es) return null;
            var e = BigInteger.Parse(token.AsSpan(es, i - es), NumberStyles.None, CultureInfo.InvariantCulture);
            exp += eneg ? -e : e;
        }
        if (i != token.Length) return null;
        var d = digits.ToString().TrimStart('0');
        if (d.Length == 0) return (false, "", 0);
        int trailing = d.Length - d.TrimEnd('0').Length;
        d = d[..^trailing];
        exp += trailing;
        return (neg, d, exp);
    }

    /// <summary>Retry-After as seconds or HTTP-date relative to <paramref name="nowUtc"/>; null when absent/invalid.</summary>
    public static TimeSpan? ParseRetryAfter(IEnumerable<KeyValuePair<string, string>> headers, DateTime nowUtc)
    {
        if (headers is null) return null;
        string? raw = null;
        foreach (var h in headers)
            if (string.Equals(h.Key, "Retry-After", StringComparison.OrdinalIgnoreCase)) { raw = h.Value; break; }
        if (raw is null) return null;
        var v = raw.Trim();
        if (v.Length == 0) return null;
        if (v.All(char.IsAsciiDigit))
        {
            if (v.Length > 9) return null; // > ~31 years: not a real hint
            return TimeSpan.FromSeconds(long.Parse(v, NumberStyles.None, CultureInfo.InvariantCulture));
        }
        string[] formats = ["r", "dddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy", "ddd MMM  d HH:mm:ss yyyy"];
        if (DateTime.TryParseExact(v, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when))
        {
            var now = nowUtc.Kind == DateTimeKind.Local ? nowUtc.ToUniversalTime() : nowUtc;
            var d = when - now;
            return d < TimeSpan.Zero ? TimeSpan.Zero : d;
        }
        return null;
    }

    // ───────────────────────── helpers ─────────────────────────

    static readonly JsonDocumentOptions StrictJson = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 256,
        AllowDuplicateProperties = false,
    };

    sealed class ParsedBody
    {
        public JsonDocument? Doc;
        public bool Truncated;
        public static implicit operator JsonDocument?(ParsedBody b) => b.Doc;
    }

    static ParsedBody ParseBody(SendResult result)
    {
        var pb = new ParsedBody { Truncated = result.BodyTruncated };
        // A truncated body is never judged (it could hide anything). Duplicate property names make the response ambiguous: not JSON.
        if (result.BodyTruncated || result.Body is not { Length: > 0 }) return pb;
        ReadOnlyMemory<byte> bytes = result.Body;
        if (bytes.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..];
        try { pb.Doc = JsonDocument.Parse(bytes, StrictJson); }
        catch (JsonException) { pb.Doc = null; }
        catch (ArgumentException) { pb.Doc = null; }
        return pb;
    }

    static ConditionResult EvaluateWithBodyState(Condition c, SendResult result, ParsedBody body) => EvaluateCondition(c, result, body.Doc);

    static ConditionResult Prefixed(string prefix, ConditionResult r) => new() { Condition = prefix + r.Condition, Passed = r.Passed, Actual = r.Actual };

    static string? CreatedId(SuccessRule rule, JsonDocument? doc)
    {
        if (rule.CreatedIdPath is null || doc is null) return null;
        if (!JsonPathLite.TrySelect(doc.RootElement, rule.CreatedIdPath, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null => null,
            _ => v.GetRawText(),
        };
    }

    static string FailureReason(SendResult result, SuccessRule rule, JsonDocument? body, int status, string? detail)
    {
        var sb = new StringBuilder();
        string? serverMessage = null;
        if (rule.ErrorMessagePath is not null && body is not null && JsonPathLite.TrySelect(body.RootElement, rule.ErrorMessagePath, out var m)
            && m.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            serverMessage = m.ValueKind == JsonValueKind.String ? m.GetString() : m.GetRawText();
            if (string.IsNullOrWhiteSpace(serverMessage)) serverMessage = null;
        }

        if (serverMessage is not null)
        {
            sb.Append(Clip(serverMessage, 500)).Append(" (HTTP ").Append(status);
            if (detail is not null) sb.Append("; ").Append(detail);
            sb.Append(')');
        }
        else
        {
            sb.Append("HTTP ").Append(status);
            if (status is >= 300 and < 400)
            {
                var loc = result.Headers.FirstOrDefault(h => string.Equals(h.Key, "Location", StringComparison.OrdinalIgnoreCase)).Value;
                sb.Append(": redirect").Append(loc is null ? "" : " to " + loc).Append(" (redirects are not followed)");
            }
            if (detail is not null) sb.Append(": ").Append(detail);
            var snippet = Snippet(result);
            if (snippet.Length > 0) sb.Append(": ").Append(snippet);
            else if (!string.IsNullOrEmpty(result.ReasonPhrase) && detail is null && status is < 300 or >= 400) sb.Append(' ').Append(result.ReasonPhrase);
        }
        return sb.ToString();
    }

    static string BodyTail(SendResult result)
    {
        var s = Snippet(result);
        return s.Length == 0 ? "" : ": " + s;
    }

    static string Snippet(SendResult result)
    {
        if (result.Body is not { Length: > 0 }) return "";
        var text = BodyText(result.Body.Length > 4096 ? result.Body[..4096] : result.Body);
        if (text.Contains('\0')) return $"<{result.BodyLength} bytes, not text>";
        var collapsed = new StringBuilder(text.Length);
        bool ws = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) { if (!ws && collapsed.Length > 0) collapsed.Append(' '); ws = true; }
            else { collapsed.Append(ch); ws = false; }
        }
        return Clip(collapsed.ToString().TrimEnd(), ReasonBodyChars);
    }

    static string Clip(string s, int max)
    {
        if (s.Length <= max) return s;
        int n = max;
        if (char.IsHighSurrogate(s[n - 1])) n--;
        return s[..n] + "…";
    }

    static string BodyText(byte[] body)
    {
        ReadOnlySpan<byte> b = body;
        if (b.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) b = b[3..];
        return Encoding.UTF8.GetString(b);
    }
}
