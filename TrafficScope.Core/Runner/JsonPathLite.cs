using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: send. Spec section 4 (path subset: $.a.b[0].c and $['a b']).

/// <summary>One path step: a property name or an array index.</summary>
public sealed record JsonPathSegment(string? Property, int? Index);

public sealed class JsonPathSelection
{
    public bool Found { get; set; }
    public JsonElement Value { get; set; }
    /// <summary>Path syntax error, or null.</summary>
    public string? Error { get; set; }
}

/// <summary>
/// Minimal, strict JSON path: <c>$</c> followed by <c>.name</c>, <c>['name']</c>, <c>["name"]</c> or <c>[N]</c> steps.
/// No wildcards, filters, slices, recursive descent or negative indexes: anything else is a syntax error (never a guess).
/// Property names are case-sensitive and matched exactly (no trimming, no normalization).
/// </summary>
public static class JsonPathLite
{
    /// <summary>Parses "$", "$.a.b[0].c", "$['a b']", "$[\"a\"]", mixed. Property names case-sensitive.</summary>
    public static bool TryParse(string path, out IReadOnlyList<JsonPathSegment> segments, out string? error)
    {
        var list = new List<JsonPathSegment>();
        segments = list;
        error = null;
        if (string.IsNullOrEmpty(path)) { error = "the JSON path is empty"; return false; }
        if (path[0] != '$') { error = $"the JSON path must start with '$' (for example $.status): {path}"; return false; }

        int i = 1;
        while (i < path.Length)
        {
            char c = path[i];
            if (c == '.')
            {
                i++;
                if (i < path.Length && path[i] == '.') { error = $"recursive descent '..' is not supported: {path}"; return false; }
                int start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                var name = path[start..i];
                if (name.Length == 0) { error = $"empty property name after '.' at position {start}: {path}"; return false; }
                if (name == "*") { error = $"wildcards are not supported: {path}"; return false; }
                if (name.Any(ch => char.IsWhiteSpace(ch) || ch is ']' or '\'' or '"'))
                { error = $"property name '{name}' needs bracket notation, e.g. $['{name}']: {path}"; return false; }
                list.Add(new JsonPathSegment(name, null));
            }
            else if (c == '[')
            {
                i++;
                if (i >= path.Length) { error = $"unterminated '[': {path}"; return false; }
                char q = path[i];
                if (q is '\'' or '"')
                {
                    i++;
                    var sb = new StringBuilder();
                    bool closed = false;
                    while (i < path.Length)
                    {
                        char ch = path[i];
                        if (ch == '\\')
                        {
                            if (i + 1 >= path.Length) break;
                            char nx = path[i + 1];
                            if (nx is '\\' or '\'' or '"') { sb.Append(nx); i += 2; continue; }
                            error = $"unsupported escape '\\{nx}' in a quoted name: {path}"; return false;
                        }
                        if (ch == q) { closed = true; i++; break; }
                        sb.Append(ch); i++;
                    }
                    if (!closed) { error = $"unterminated quoted name: {path}"; return false; }
                    if (i >= path.Length || path[i] != ']') { error = $"expected ']' after a quoted name: {path}"; return false; }
                    i++;
                    list.Add(new JsonPathSegment(sb.ToString(), null));
                }
                else
                {
                    int start = i;
                    while (i < path.Length && path[i] != ']') i++;
                    if (i >= path.Length) { error = $"unterminated '[': {path}"; return false; }
                    var txt = path[start..i];
                    i++;
                    if (txt.Length == 0 || !txt.All(char.IsAsciiDigit))
                    {
                        error = txt == "*" ? $"wildcards are not supported: {path}"
                            : $"array index must be a non-negative integer, or quote a property name like ['{txt}']: {path}";
                        return false;
                    }
                    if (txt.Length > 1 && txt[0] == '0') { error = $"array index with a leading zero: {path}"; return false; }
                    if (!int.TryParse(txt, NumberStyles.None, CultureInfo.InvariantCulture, out var idx)) { error = $"array index too large: {path}"; return false; }
                    list.Add(new JsonPathSegment(null, idx));
                }
            }
            else
            {
                error = $"unexpected '{c}' at position {i}: {path}";
                return false;
            }
        }
        return true;
    }

    /// <summary>False when the path is invalid or the value is missing.</summary>
    public static bool TrySelect(JsonElement root, string path, out JsonElement value)
    {
        var s = Select(root, path);
        value = s.Value;
        return s.Found;
    }

    public static JsonPathSelection Select(JsonElement root, string path)
    {
        if (!TryParse(path, out var segs, out var err)) return new JsonPathSelection { Found = false, Error = err };
        var cur = root;
        foreach (var seg in segs)
        {
            if (seg.Property is not null)
            {
                if (cur.ValueKind != JsonValueKind.Object) return new JsonPathSelection { Found = false };
                // Exact, case-sensitive match. If the object has the name more than once the value is ambiguous: not found.
                JsonElement? hit = null;
                int count = 0;
                foreach (var p in cur.EnumerateObject())
                    if (p.NameEquals(seg.Property)) { count++; hit ??= p.Value; }
                if (count != 1) return new JsonPathSelection { Found = false };
                cur = hit!.Value;
            }
            else
            {
                if (cur.ValueKind != JsonValueKind.Array) return new JsonPathSelection { Found = false };
                int idx = seg.Index!.Value;
                if (idx >= cur.GetArrayLength()) return new JsonPathSelection { Found = false };
                cur = cur[idx];
            }
        }
        return new JsonPathSelection { Found = true, Value = cur };
    }
}
