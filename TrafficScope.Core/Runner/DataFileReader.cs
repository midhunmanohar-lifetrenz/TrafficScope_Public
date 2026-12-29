using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrafficScope.Core.Runner;

// Owner group: render. Spec section 2.

/// <summary>Reads CSV / JSON data files. Every value is kept as exact text (spec 0.1). Never throws for bad input.</summary>
public static class DataFileReader
{
    public const long MaxBytes = 50L * 1024 * 1024;
    public const int MaxRows = 100_000;
    public const int MaxColumns = 1_000;

    const string SaveAsCsv = "Save the file as \"CSV UTF-8\" and load it again.";

    /// <summary>Reads the file (size checked before reading). I/O errors become DataFile.Errors.</summary>
    public static DataFile Read(string path)
    {
        var name = "";
        try { name = System.IO.Path.GetFileName(path ?? ""); } catch { }
        try
        {
            var fi = new FileInfo(path!);
            if (!fi.Exists)
                return Failed(name, "missing", $"The data file was not found: {path}");
            if (fi.Length > MaxBytes)
                return Failed(name, "cap", $"The data file is {fi.Length / (1024 * 1024)} MB; the limit is {MaxBytes / (1024 * 1024)} MB. Split it into smaller files.");
            var bytes = File.ReadAllBytes(path!);
            return Read(bytes, name);
        }
        catch (Exception ex)
        {
            return Failed(name, "io", $"Could not read the data file: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses bytes; format from the extension of <paramref name="fileName"/> (.json = JSON array of flat objects; anything
    /// else = CSV; .xlsx/.xls = error "save the file as CSV UTF-8"). Sets FileName, Sha256 (raw bytes), RawBytes, Format.
    /// CSV: RFC 4180 (quotes, "" escapes, CR/LF inside quotes, CRLF or LF), UTF-8 BOM stripped, delimiter ',' or ';' or tab
    /// detected from the header line, first record = header. Strict UTF-8: invalid -> Error "…save the file as CSV UTF-8".
    /// Header: empty or duplicate names = Error; untrimmed names and case-only clashes = Warning (names kept as-is).
    /// Ragged record -> DataRow.Errors (row kept, cells as read). Fully blank records skipped with one Warning listing lines.
    /// Warn on U+FFFD and on '?' runs replacing letters in otherwise non-ASCII columns. ZWJ/ZWNJ and all chars kept.
    /// JSON: numbers/bools keep GetRawText(), strings unescaped, null -> null cell (Kind Null), nested -> raw JSON (Kind Json);
    /// columns = union of keys in first-seen order; a key missing in a row = row error. Caps -> Error.
    /// DataRow.Columns is set to the file's Columns list.
    /// </summary>
    public static DataFile Read(byte[] bytes, string fileName)
    {
        fileName ??= "";
        bytes ??= Array.Empty<byte>();
        var file = new DataFile
        {
            FileName = fileName,
            RawBytes = bytes,
            Sha256 = Hashing.Sha256Hex(bytes),
        };
        try
        {
            var ext = System.IO.Path.GetExtension(fileName).ToLowerInvariant();
            file.Format = ext == ".json" ? DataFormat.Json : DataFormat.Csv;

            if (bytes.LongLength > MaxBytes)
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "cap",
                    $"The data file is larger than {MaxBytes / (1024 * 1024)} MB. Split it into smaller files."));
                return file;
            }
            bool zip = bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04;
            bool ole = bytes.Length >= 8 && bytes[0] == 0xD0 && bytes[1] == 0xCF && bytes[2] == 0x11 && bytes[3] == 0xE0;
            if (ext is ".xlsx" or ".xls" or ".xlsm" or ".xlsb" or ".ods" || zip || ole)
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "encoding",
                    $"Spreadsheet files are not supported. {SaveAsCsv}"));
                return file;
            }

            // UTF-16/32 BOMs: refuse with the same advice (never guess an encoding).
            if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "encoding", $"The file is UTF-16 encoded. {SaveAsCsv}"));
                return file;
            }

            int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
            }
            catch (DecoderFallbackException ex)
            {
                var at = ex.Index >= 0 ? $" (byte {ex.Index + offset})" : "";
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "encoding",
                    $"The file is not valid UTF-8{at}; it was probably saved as ANSI/Windows-1252. {SaveAsCsv}"));
                return file;
            }

            if (file.Format == DataFormat.Json) ReadJson(file, text);
            else ReadCsv(file, text);

            foreach (var r in file.Rows) r.Columns = file.Columns;
            if (file.Errors.Count == 0) DamageWarnings(file);
        }
        catch (Exception ex)
        {
            file.Errors.Add(new DataIssue(IssueSeverity.Error, "other", $"Could not read the data file: {ex.Message}"));
        }
        return file;
    }

    static DataFile Failed(string name, string code, string message)
    {
        var f = new DataFile { FileName = name };
        f.Errors.Add(new DataIssue(IssueSeverity.Error, code, message));
        return f;
    }

    // ───────────────────────── CSV ─────────────────────────

    sealed record Record(List<string> Cells, int Line, List<bool> Quoted);

    static void ReadCsv(DataFile file, string text)
    {
        if (text.Length == 0)
        {
            file.Errors.Add(new DataIssue(IssueSeverity.Error, "empty", "The data file is empty (no header row)."));
            return;
        }
        var delim = DetectDelimiter(text, out var delimError);
        file.Delimiter = delim;
        if (delimError is not null)
        {
            file.Errors.Add(new DataIssue(IssueSeverity.Error, "delimiter", delimError));
            return;
        }

        var records = new List<Record>();
        string? parseError = null;
        int recordCount = 0;
        foreach (var rec in ParseCsv(text, delim, e => parseError = e))
        {
            records.Add(rec);
            recordCount++;
            if (recordCount > MaxRows + 1)
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "cap", $"The data file has more than {MaxRows:N0} rows. Split it into smaller files."));
                return;
            }
        }
        if (parseError is not null)
        {
            file.Errors.Add(new DataIssue(IssueSeverity.Error, "quotes", parseError));
            return;
        }
        if (records.Count == 0)
        {
            file.Errors.Add(new DataIssue(IssueSeverity.Error, "empty", "The data file is empty (no header row)."));
            return;
        }

        var header = records[0];
        if (header.Cells.Count > MaxColumns)
        {
            file.Errors.Add(new DataIssue(IssueSeverity.Error, "cap", $"The data file has {header.Cells.Count:N0} columns; the limit is {MaxColumns:N0}."));
            return;
        }
        if (!CheckHeader(file, header.Cells)) return;
        file.Columns = header.Cells;

        var blankLines = new List<int>();
        for (int k = 1; k < records.Count; k++)
        {
            var rec = records[k];
            int number = k;
            if (rec.Cells.All(c => c.Length == 0))
            {
                blankLines.Add(rec.Line);
                continue;
            }
            var row = new DataRow { Number = number, Line = rec.Line, Cells = rec.Cells.Cast<string?>().ToList() };
            if (rec.Cells.Count != file.Columns.Count)
                row.Errors.Add($"Row {number} (line {rec.Line}) has {rec.Cells.Count} cells but the header has {file.Columns.Count} columns. Fix the row (a stray delimiter or missing quotes?) and load the file again.");
            file.Rows.Add(row);
        }
        if (blankLines.Count > 0)
            file.Warnings.Add(new DataIssue(IssueSeverity.Warning, "blank-rows",
                $"{(blankLines.Count == 1 ? "1 blank row skipped at line" : $"{blankLines.Count} blank rows skipped at lines")} {ListPreview(blankLines)}."));
    }

    static char DetectDelimiter(string text, out string? error)
    {
        error = null;
        int comma = 0, semi = 0, tab = 0;
        bool inQ = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"') { inQ = !inQ; continue; }
            if (inQ) continue;
            if (c is '\r' or '\n') break;
            if (c == ',') comma++;
            else if (c == ';') semi++;
            else if (c == '\t') tab++;
        }
        int max = Math.Max(comma, Math.Max(semi, tab));
        if (max == 0) return ',';
        int ties = (comma == max ? 1 : 0) + (semi == max ? 1 : 0) + (tab == max ? 1 : 0);
        if (ties > 1)
        {
            error = "Cannot tell the column delimiter from the header row (it has the same number of commas, semicolons or tabs). " + SaveAsCsv;
            return ',';
        }
        return comma == max ? ',' : semi == max ? ';' : '\t';
    }

    /// <summary>RFC 4180 records. A quote that is not closed before the end of the file is a fatal error.</summary>
    static IEnumerable<Record> ParseCsv(string text, char delim, Action<string> fail)
    {
        int i = 0, line = 1, n = text.Length;
        while (i < n)
        {
            var cells = new List<string>();
            var quoted = new List<bool>();
            int recLine = line;
            var sb = new StringBuilder();
            bool endOfRecord = false;
            while (!endOfRecord)
            {
                sb.Clear();
                bool isQuoted = false;
                if (i < n && text[i] == '"')
                {
                    isQuoted = true;
                    int qLine = line;
                    i++;
                    while (true)
                    {
                        if (i >= n)
                        {
                            fail($"A quoted value that starts on line {qLine} is never closed (missing \"). Fix the file and load it again.");
                            yield break;
                        }
                        char c = text[i];
                        if (c == '"')
                        {
                            if (i + 1 < n && text[i + 1] == '"') { sb.Append('"'); i += 2; continue; }
                            i++;
                            break;
                        }
                        if (c == '\r')
                        {
                            sb.Append(c); i++;
                            if (i < n && text[i] == '\n') { sb.Append('\n'); i++; }
                            line++;
                            continue;
                        }
                        if (c == '\n') line++;
                        sb.Append(c); i++;
                    }
                    // after the closing quote: delimiter, line end or EOF only
                    if (i < n && text[i] != delim && text[i] != '\r' && text[i] != '\n')
                    {
                        fail($"Line {line}: text after a closing quote (\"...\"x). Quote the whole value and double any quotes inside it.");
                        yield break;
                    }
                }
                else
                {
                    while (i < n && text[i] != delim && text[i] != '\r' && text[i] != '\n') { sb.Append(text[i]); i++; }
                }
                cells.Add(sb.ToString());
                quoted.Add(isQuoted);
                if (i >= n) { endOfRecord = true; }
                else if (text[i] == delim) { i++; if (i >= n) { cells.Add(""); quoted.Add(false); endOfRecord = true; } }
                else
                {
                    // line end: CRLF, LF or lone CR
                    if (text[i] == '\r' && i + 1 < n && text[i + 1] == '\n') i += 2; else i++;
                    line++;
                    endOfRecord = true;
                }
            }
            yield return new Record(cells, recLine, quoted);
        }
    }

    static bool CheckHeader(DataFile file, List<string> header)
    {
        bool ok = true;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenCi = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < header.Count; c++)
        {
            var h = header[c];
            if (h.Length == 0 || h.Trim().Length == 0)
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "header-empty", $"Column {c + 1} of the header row has no name. Every column needs a unique name.", column: h));
                ok = false;
                continue;
            }
            if (seen.TryGetValue(h, out var prev))
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "header-duplicate", $"The header has the column name \"{h}\" twice (columns {prev + 1} and {c + 1}). Column names must be unique.", column: h));
                ok = false;
                continue;
            }
            seen[h] = c;
            if (h != h.Trim())
                file.Warnings.Add(new DataIssue(IssueSeverity.Warning, "header-trim", $"Column name \"{h}\" has leading or trailing spaces; it is used exactly as written.", column: h));
            if (seenCi.TryGetValue(h, out var other))
                file.Warnings.Add(new DataIssue(IssueSeverity.Warning, "header-case", $"Column names \"{other}\" and \"{h}\" differ only in letter case; variables are case-sensitive.", column: h));
            else seenCi[h] = h;
        }
        return ok;
    }

    // ───────────────────────── JSON ─────────────────────────

    static void ReadJson(DataFile file, string text)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException ex)
        {
            file.Errors.Add(new DataIssue(IssueSeverity.Error, "json", $"The JSON data file is not valid JSON: {ex.Message}"));
            return;
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "json", "The JSON data file must be an array of objects: [ {\"col\": \"value\"}, ... ]."));
                return;
            }
            int count = doc.RootElement.GetArrayLength();
            if (count > MaxRows)
            {
                file.Errors.Add(new DataIssue(IssueSeverity.Error, "cap", $"The data file has more than {MaxRows:N0} rows. Split it into smaller files."));
                return;
            }

            // columns: union of keys in first-seen order
            var columns = new List<string>();
            var colSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                foreach (var p in el.EnumerateObject())
                    if (colSet.Add(p.Name)) columns.Add(p.Name);
                if (columns.Count > MaxColumns)
                {
                    file.Errors.Add(new DataIssue(IssueSeverity.Error, "cap", $"The data file has more than {MaxColumns:N0} columns."));
                    return;
                }
            }
            if (!CheckHeader(file, columns)) return;
            file.Columns = columns;

            int index = 0;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                index++;
                var cells = new string?[columns.Count];
                var kinds = new CellKind[columns.Count];
                for (int c = 0; c < kinds.Length; c++) kinds[c] = CellKind.Null;
                var row = new DataRow { Number = index, Line = index };
                if (el.ValueKind != JsonValueKind.Object)
                {
                    row.Errors.Add($"Row {index} is a JSON {el.ValueKind.ToString().ToLowerInvariant()}, not an object.");
                }
                else
                {
                    var present = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var p in el.EnumerateObject())
                    {
                        int ci = columns.IndexOf(p.Name);
                        if (!present.Add(p.Name))
                        {
                            row.Errors.Add($"Row {index} has the key \"{p.Name}\" more than once.");
                            continue;
                        }
                        var (val, kind, err) = Cell(p.Value);
                        cells[ci] = val;
                        kinds[ci] = kind;
                        if (err is not null) row.Errors.Add($"Row {index}, \"{p.Name}\": {err}");
                    }
                    var missing = columns.Where(c => !present.Contains(c)).ToList();
                    if (missing.Count > 0)
                        row.Errors.Add($"Row {index} has no value for {string.Join(", ", missing.Select(m => "\"" + m + "\""))} (a missing key is not the same as null or \"\"). Add the key to the row.");
                }
                row.Cells = cells;
                row.Kinds = kinds;
                file.Rows.Add(row);
            }
        }
    }

    static (string? Value, CellKind Kind, string? Error) Cell(JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
                string s;
                try { s = v.GetString()!; }
                catch (Exception ex) { return (v.GetRawText(), CellKind.Text, "invalid text: " + ex.Message); }
                if (HasLoneSurrogate(s)) return (s, CellKind.Text, "the text contains an invalid unicode escape (unpaired surrogate).");
                return (s, CellKind.Text, null);
            case JsonValueKind.Number: return (v.GetRawText(), CellKind.Number, null);
            case JsonValueKind.True:
            case JsonValueKind.False: return (v.GetRawText(), CellKind.Boolean, null);
            case JsonValueKind.Null: return (null, CellKind.Null, null);
            default: return (v.GetRawText(), CellKind.Json, null);
        }
    }

    internal static bool HasLoneSurrogate(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { i++; continue; }
                return true;
            }
            if (char.IsLowSurrogate(s[i])) return true;
        }
        return false;
    }

    // ───────────────────────── damage warnings ─────────────────────────

    static readonly Regex QuestionDamage = new(@"\?\?|\p{L}\?\p{L}|\p{L}\?(?=\s|$)|(?<=^|\s)\?\p{L}", RegexOptions.CultureInvariant);

    static void DamageWarnings(DataFile file)
    {
        for (int c = 0; c < file.Columns.Count; c++)
        {
            var fffd = new List<int>();
            var qrows = new List<int>();
            bool nonAscii = false;
            foreach (var r in file.Rows)
            {
                if (c >= r.Cells.Count) continue;
                var v = r.Cells[c];
                if (v is null) continue;
                if (v.Contains('\uFFFD')) fffd.Add(r.Number);
                if (!nonAscii) foreach (var ch in v) if (ch > 0x7F && ch != '\uFFFD') { nonAscii = true; break; }
            }
            if (nonAscii)
                foreach (var r in file.Rows)
                {
                    if (c >= r.Cells.Count) continue;
                    var v = r.Cells[c];
                    if (v is not null && v.Contains('?') && QuestionDamage.IsMatch(v)) qrows.Add(r.Number);
                }
            var col = file.Columns[c];
            if (fffd.Count > 0)
                file.Warnings.Add(new DataIssue(IssueSeverity.Warning, "replacement-char",
                    $"Column \"{col}\" has the replacement character \uFFFD in {(fffd.Count == 1 ? "row" : "rows")} {ListPreview(fffd)}: letters were lost when the file was saved. Check the original data.",
                    fffd[0], column: col));
            if (qrows.Count > 0)
                file.Warnings.Add(new DataIssue(IssueSeverity.Warning, "question-run",
                    $"Column \"{col}\" has '?' where letters are expected in {(qrows.Count == 1 ? "row" : "rows")} {ListPreview(qrows)} (other rows have accented/non-Latin letters): the file may have been saved as ANSI. Check the original data.",
                    qrows[0], column: col));
        }
    }

    static string ListPreview(List<int> items) =>
        items.Count <= 10 ? string.Join(", ", items) : string.Join(", ", items.Take(10)) + $" and {items.Count - 10} more";
}
