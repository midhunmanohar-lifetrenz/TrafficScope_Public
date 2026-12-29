using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TrafficScope.Core;

/// <summary>
/// One step on the way to a list inside a JSON body: a property name, or an index in a list.
/// Occurrence tells repeated names in one object apart (valid JSON allows {"Data":[..],"Data":[..]}).
/// </summary>
public sealed record CsvPathSegment(string? Property, int Index, int Occurrence = 1)
{
    public static CsvPathSegment Prop(string name, int occurrence = 1) => new(name, -1, occurrence);
    public static CsvPathSegment At(int index) => new(null, index);
    public bool IsIndex => Property == null;
}

/// <summary>Something in a JSON body that can be downloaded as a table.</summary>
public sealed record CsvSource(IReadOnlyList<CsvPathSegment> Path, bool WholeBody, int Rows, int Fields)
{
    /// <summary>"body.Data", "Data[0].batches", "Whole list", or "Whole response as one row".</summary>
    public string Label => WholeBody ? "Whole body as one row" : Path.Count == 0 ? "Whole list" : CsvExport.Describe(Path);
    public string Detail => WholeBody ? "" : $"{Rows:N0} row{(Rows == 1 ? "" : "s")} · {Fields:N0} field{(Fields == 1 ? "" : "s")}";
}

public sealed record CsvResult(int Rows, int Columns);

/// <summary>What the file will start with: its header and first rows, plus how many rows it will have in all.</summary>
public sealed record CsvPreview(IReadOnlyList<string> Columns, IReadOnlyList<string[]> Rows, int TotalRows);

/// <summary>
/// Turns a list inside a JSON body into a CSV file. The flattening and CSV rules come from JSON Converter Pro:
/// nested objects become dotted columns, lists inside a row are joined with "; ", columns are keyed by their
/// JSON path so two fields never overwrite each other, and text that Excel could run as a formula is neutralised.
/// </summary>
public static class CsvExport
{
    public const string JoinSeparator = "; ";
    const int MaxSources = 12;
    const int MaxDepth = 8;

    public static string Describe(IReadOnlyList<CsvPathSegment> path)
    {
        var sb = new StringBuilder();
        foreach (var s in path)
        {
            if (s.IsIndex) sb.Append('[').Append(s.Index).Append(']');
            else { if (sb.Length > 0) sb.Append('.'); sb.Append(s.Property); if (s.Occurrence > 1) sb.Append(" (").Append(s.Occurrence).Append(')'); }
        }
        return sb.ToString();
    }

    // ---------- finding lists ----------

    /// <summary>
    /// Lists of records reachable through object properties (the usual "body.Data" shape), largest first.
    /// A body with no list is offered whole, as one row. Lists that sit inside another list's items are reached from the tree instead.
    /// Returns nothing when the body is not valid JSON.
    /// </summary>
    public static List<CsvSource> FindSources(byte[]? body)
    {
        var found = new List<CsvSource>();
        if (body is not { Length: > 0 }) return found;
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array) found.Add(Source(root, Array.Empty<CsvPathSegment>()));
            else if (root.ValueKind == JsonValueKind.Object) Walk(root, new List<CsvPathSegment>(), found, 0);
            found = found.Where(s => s.Rows > 0).OrderByDescending(s => s.Rows).ThenBy(s => s.Path.Count).Take(MaxSources).ToList();
            // Only when there is no list at all is the whole body offered, as one row, so the icon still works.
            if (found.Count == 0 && root.ValueKind == JsonValueKind.Object) found.Add(new CsvSource(Array.Empty<CsvPathSegment>(), true, 1, CountFields(root)));
        }
        catch (JsonException) { found.Clear(); }
        return found;
    }

    static void Walk(JsonElement obj, List<CsvPathSegment> path, List<CsvSource> found, int depth)
    {
        if (depth > MaxDepth) return;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject())
        {
            seen[p.Name] = seen.TryGetValue(p.Name, out var k) ? k + 1 : 1;
            path.Add(CsvPathSegment.Prop(p.Name, seen[p.Name]));
            if (p.Value.ValueKind == JsonValueKind.Array && HasObjects(p.Value)) found.Add(Source(p.Value, path.ToArray()));
            else if (p.Value.ValueKind == JsonValueKind.Object) Walk(p.Value, path, found, depth + 1);
            path.RemoveAt(path.Count - 1);
        }
    }

    static bool HasObjects(JsonElement arr)
    {
        foreach (var el in arr.EnumerateArray()) if (el.ValueKind == JsonValueKind.Object) return true;
        return false;
    }

    static CsvSource Source(JsonElement arr, IReadOnlyList<CsvPathSegment> path)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var el in arr.EnumerateArray())
        {
            if (n++ < 500 && el.ValueKind == JsonValueKind.Object) foreach (var p in el.EnumerateObject()) keys.Add(p.Name);
        }
        return new CsvSource(path, false, n, Math.Max(keys.Count, 1));
    }

    static int CountFields(JsonElement obj) { var n = 0; foreach (var _ in obj.EnumerateObject()) n++; return n; }

    /// <summary>The list at a path (from the JSON tree), or null when the path does not lead to a list.</summary>
    public static CsvSource? SourceAt(byte[]? body, IReadOnlyList<CsvPathSegment> path)
    {
        if (body is not { Length: > 0 }) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return Navigate(doc.RootElement, path) is { ValueKind: JsonValueKind.Array } arr ? Source(arr, path) : null;
        }
        catch (JsonException) { return null; }
    }

    static JsonElement? Navigate(JsonElement e, IReadOnlyList<CsvPathSegment> path)
    {
        foreach (var s in path)
        {
            if (s.IsIndex)
            {
                if (e.ValueKind != JsonValueKind.Array || s.Index < 0 || s.Index >= e.GetArrayLength()) return null;
                e = e[s.Index];
            }
            else
            {
                // A repeated property name is reached by its occurrence, so each copy is its own list.
                if (e.ValueKind != JsonValueKind.Object) return null;
                JsonElement? hit = null;
                var n = 0;
                foreach (var p in e.EnumerateObject()) if (p.Name == s.Property && ++n == s.Occurrence) { hit = p.Value; break; }
                if (hit == null) return null;
                e = hit.Value;
            }
        }
        return e;
    }

    /// <summary>The JSON text at a path (an object or list from the tree), indented, for "Copy value".</summary>
    public static string? JsonAt(byte[]? body, IReadOnlyList<CsvPathSegment> path)
    {
        if (body is not { Length: > 0 }) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return Navigate(doc.RootElement, path) is { } e ? CoreJson.Indent(e) : null;
        }
        catch (JsonException) { return null; }
    }

    // ---------- writing ----------

    /// <summary>Flattens the chosen list (or the whole body) into columns and rows, exactly as the file will hold them.</summary>
    static (List<string> Columns, List<List<KeyValuePair<int, Cell>>> Rows) Flatten(byte[] body, CsvSource source)
    {
        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var target = source.WholeBody ? doc.RootElement : Navigate(doc.RootElement, source.Path)
            ?? throw new InvalidOperationException("That list is no longer in the body.");
        var flat = new Flattener();
        var rows = new List<List<KeyValuePair<int, Cell>>>();
        if (!source.WholeBody && target.ValueKind == JsonValueKind.Array)
            foreach (var el in target.EnumerateArray()) rows.Add(flat.Record(el));
        else rows.Add(flat.Record(target));
        return (flat.Columns, rows);
    }

    /// <summary>The header and the first rows as they will appear in the file, for the preview before saving.</summary>
    public static CsvPreview Preview(byte[] body, CsvSource source, int maxRows = 6)
    {
        var (cols, rows) = Flatten(body, source);
        // Same formula protection as the file, so the preview really shows what Excel will open.
        var shown = rows.Take(maxRows).Select(r =>
        {
            var line = new string[cols.Count];
            Array.Fill(line, "");
            foreach (var (col, cell) in r) line[col] = cell.IsText ? ProtectFormula(cell.Text ?? "") : cell.Text ?? "";
            return line;
        }).ToList();
        return new CsvPreview(cols.Select(ProtectFormula).ToList(), shown, rows.Count);
    }

    /// <summary>Writes the chosen list (or the whole body as one row) as CSV: UTF-8 with BOM, CRLF, comma-separated.</summary>
    public static CsvResult Write(byte[] body, CsvSource source, Stream output)
    {
        var (cols, rows) = Flatten(body, source);
        using var w = new StreamWriter(output, new UTF8Encoding(true), 64 * 1024, leaveOpen: true) { NewLine = "\r\n" };
        for (var c = 0; c < cols.Count; c++)
        {
            if (c > 0) w.Write(',');
            w.Write(Escape(ProtectFormula(cols[c])));
        }
        w.Write("\r\n");
        var line = new Cell[cols.Count];
        foreach (var row in rows)
        {
            Array.Clear(line);
            foreach (var (col, cell) in row) line[col] = cell;
            for (var c = 0; c < line.Length; c++)
            {
                if (c > 0) w.Write(',');
                var text = line[c].Text ?? "";
                if (text.Length == 0) continue;
                w.Write(Escape(line[c].IsText ? ProtectFormula(text) : text));
            }
            w.Write("\r\n");
        }
        w.Flush();
        return new CsvResult(rows.Count, cols.Count);
    }

    /// <summary>
    /// The same table as text to paste: tab-separated, so Excel, Numbers and Google Sheets put each value in its own
    /// cell. Same columns, values and formula protection as the file.
    /// </summary>
    public static (string Text, CsvResult Result) ToClipboardText(byte[] body, CsvSource source)
    {
        var (cols, rows) = Flatten(body, source);
        var sb = new StringBuilder();
        for (var c = 0; c < cols.Count; c++) { if (c > 0) sb.Append('\t'); sb.Append(Escape(ProtectFormula(cols[c]), '\t')); }
        sb.Append('\n');
        var line = new Cell[cols.Count];
        foreach (var row in rows)
        {
            Array.Clear(line);
            foreach (var (col, cell) in row) line[col] = cell;
            for (var c = 0; c < line.Length; c++)
            {
                if (c > 0) sb.Append('\t');
                var text = line[c].Text ?? "";
                if (text.Length > 0) sb.Append(Escape(line[c].IsText ? ProtectFormula(text) : text, '\t'));
            }
            sb.Append('\n');
        }
        return (sb.ToString(), new CsvResult(rows.Count, cols.Count));
    }

    /// <summary>"item_master_report-Data.csv": the address's last part, then the list's name.</summary>
    public static string FileName(string url, CsvSource source, bool request, DateTime? at = null)
    {
        var stem = Formatting.NameStem(url);
        var last = source.WholeBody || source.Path.Count == 0 ? (request ? "request" : "response")
            : source.Path.LastOrDefault(s => !s.IsIndex)?.Property ?? "list";
        last = new string(last.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (last.Length == 0) last = "list";
        if (last.Length > 40) last = last[..40];
        return stem + "-" + last + (at is { } t ? Formatting.FileStamp(t) : "") + ".csv";
    }

    // ---------- CSV rules (from JSON Converter Pro's CsvExportService) ----------

    /// <summary>Neutralises spreadsheet formula injection (OWASP "CSV injection") for text values.</summary>
    public static string ProtectFormula(string s)
    {
        if (s.Length == 0) return s;
        var f = s[0];
        if (f is not ('=' or '+' or '-' or '@' or '\t' or '\r')) return s;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return s;   // a real number is not a formula
        if (f is '+' or '-' && IsHarmlessSigned(s)) return s;
        return "'" + s;
    }

    /// <summary>Dashes-only placeholders ("-", "--") and phone-style values ("+91 98765 43210") cannot be read as a formula.</summary>
    static bool IsHarmlessSigned(string s)
    {
        bool onlyDashes = true, digitsAndSpaces = true, anyDigit = false;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch != '-' && ch != ' ') onlyDashes = false;
            if (i > 0)
            {
                if (ch is >= '0' and <= '9') anyDigit = true;
                else if (ch != ' ') digitsAndSpaces = false;
            }
        }
        return onlyDashes || (digitsAndSpaces && anyDigit);
    }

    public static string Escape(string s, char delimiter = ',')
    {
        if (s.Length == 0) return s;
        var needs = s.IndexOf(delimiter) >= 0 || s.IndexOf('"') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0
                    || char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1]);
        return needs ? Quote(s) : s;
    }

    /// <summary>Wraps a field in double quotes, doubling the quotes inside (RFC 4180).</summary>
    internal static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    // ---------- flattening (from JSON Converter Pro's FlattenService, "join lists" mode) ----------

    readonly record struct Cell(string? Text, bool IsText);

    sealed class Flattener
    {
        const char IdSep = '\u001F';
        readonly Dictionary<string, int> _byIdentity = new(StringComparer.Ordinal);
        readonly HashSet<string> _usedNames = new(StringComparer.Ordinal);
        bool _force;
        public List<string> Columns { get; } = new();

        /// <summary>Columns are keyed by JSON path, not display name, so {"a.b":1} and {"a":{"b":2}} stay separate.</summary>
        int Resolve(string identity, string name)
        {
            if (_byIdentity.TryGetValue(identity, out var id)) return id;
            var unique = name; var n = 2;
            while (!_usedNames.Add(unique)) unique = $"{name} ({n++})";
            id = Columns.Count;
            Columns.Add(unique);
            _byIdentity[identity] = id;
            return id;
        }

        public List<KeyValuePair<int, Cell>> Record(JsonElement e)
        {
            var row = new List<KeyValuePair<int, Cell>>();
            if (e.ValueKind == JsonValueKind.Object) Obj(e, "", "", row);
            else Value(e, "value", "value", row);
            return row;
        }

        void Obj(JsonElement obj, string id, string name, List<KeyValuePair<int, Cell>> row)
        {
            var any = false;
            Dictionary<string, int>? seen = null;
            foreach (var p in obj.EnumerateObject())
            {
                any = true;
                seen ??= new Dictionary<string, int>(StringComparer.Ordinal);
                seen.TryGetValue(p.Name, out var k);
                seen[p.Name] = ++k;
                // A repeated property name inside one object gets its own column ("name (2)"), never overwritten.
                var seg = k == 1 ? p.Name : $"{p.Name}\u0001{k}";
                Value(p.Value, id + IdSep + seg, id.Length == 0 ? p.Name : name + "." + p.Name, row);
            }
            if (!any && id.Length > 0) row.Add(new(Resolve(id, name), default));   // keep an empty object's column
        }

        void Value(JsonElement v, string id, string name, List<KeyValuePair<int, Cell>> row)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Object: Obj(v, id, name, row); break;
                case JsonValueKind.Array: Arr(v, id, name, row); break;
                default: row.Add(new(Resolve(id, name), Scalar(v))); break;
            }
        }

        void Arr(JsonElement arr, string id, string name, List<KeyValuePair<int, Cell>> row)
        {
            var len = arr.GetArrayLength();
            if (len == 0) { row.Add(new(Resolve(id, name), default)); return; }
            var allPrim = true;
            foreach (var el in arr.EnumerateArray()) if (el.ValueKind is JsonValueKind.Object or JsonValueKind.Array) { allPrim = false; break; }
            if (allPrim)
            {
                if (len == 1) { row.Add(new(Resolve(id, name), Scalar(arr[0]))); return; }
                var joined = string.Join(JoinSeparator, arr.EnumerateArray().Select(el => Scalar(el).Text ?? ""));
                // A list inside a list of objects is bracketed so its grouping survives the outer join: "[a; b]; c".
                row.Add(new(Resolve(id, name), new Cell(_force ? "[" + joined + "]" : joined, true)));
                return;
            }
            JoinPerField(arr, id, name, len, row);
        }

        /// <summary>A list of objects becomes one column per field, each holding that field's values joined with "; ".</summary>
        void JoinPerField(JsonElement arr, string id, string name, int len, List<KeyValuePair<int, Cell>> row)
        {
            var prev = _force;
            _force = true;
            var tokens = new Dictionary<int, string[]>();
            var order = new List<int>();
            var i = 0;
            try
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var part = new List<KeyValuePair<int, Cell>>();
                    Value(el, id, name, part);
                    if (len == 1) { row.AddRange(part); return; }   // a single item keeps its original cell types
                    foreach (var (col, cell) in part)
                    {
                        if (!tokens.TryGetValue(col, out var t)) { t = new string[len]; Array.Fill(t, ""); tokens[col] = t; order.Add(col); }
                        t[i] = cell.Text ?? "";
                    }
                    i++;
                }
            }
            finally { _force = prev; }
            foreach (var col in order) row.Add(new(col, new Cell(string.Join(JoinSeparator, tokens[col]), true)));
            if (order.Count == 0) row.Add(new(Resolve(id, name), default));
        }

        static Cell Scalar(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.String => new Cell(SafeString(v), true),
            JsonValueKind.Number => new Cell(v.GetRawText(), false),
            JsonValueKind.True => new Cell("true", false),
            JsonValueKind.False => new Cell("false", false),
            _ => default,   // null: blank cell
        };

        static string SafeString(JsonElement v)
        {
            try { return v.GetString() ?? ""; }
            catch (InvalidOperationException)
            {
                // Damaged text (half an emoji, invalid UTF-8): keep the rest instead of failing the whole file.
                var raw = v.GetRawText();
                return raw.Length >= 2 ? raw[1..^1] : raw;
            }
        }
    }
}
