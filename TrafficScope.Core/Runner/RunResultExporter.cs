using System.Globalization;
using System.Text;

namespace TrafficScope.Core.Runner;

// Owner group: run. Spec section 7.

public static class RunResultExporter
{
    public static readonly IReadOnlyList<string> ResultColumns = ["_row", "_status", "_http", "_reason", "_ms", "_attempts", "_created_id"];

    /// <summary>
    /// CSV: original data columns verbatim (no trimming, no formula protection; JSON null -> empty), then ResultColumns
    /// (_status = Outcome name). A re-loaded export's old result columns are replaced, not repeated; a data column named
    /// like a result column throws InvalidOperationException (WriteFile returns it as an error). UTF-8 with BOM, CRLF, RFC 4180 quoting. Rows in data order filtered by filter.Includes.
    /// Re-reading with DataFileReader gives the same cell values. Returns rows written.
    /// </summary>
    public static int Write(DataFile data, RunState state, ExportFilter filter, Stream output) => Write(data, state, (_, o) => filter.Includes(o), output);

    static int Write(DataFile data, RunState state, Func<int, Outcome, bool> include, Stream output)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(output);
        var sb = new StringBuilder();
        int n = 0;
        foreach (var fields in Records(data, state, include))
        {
            sb.Append(string.Join(",", fields.Select(CsvField))).Append("\r\n");
            n++;
        }
        n--; // header line
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble()
            .Concat(new UTF8Encoding(false).GetBytes(sb.ToString())).ToArray();
        output.Write(bytes, 0, bytes.Length);
        output.Flush();
        return n;
    }

    public static OpResult<int> WriteFile(DataFile data, RunState state, ExportFilter filter, string path) => WriteFile(data, state, (_, o) => filter.Includes(o), path);

    /// <summary>Exactly these data rows (for example what a filtered or searched list shows), in data order.</summary>
    public static OpResult<int> WriteFile(DataFile data, RunState state, IReadOnlySet<int> rows, string path) => WriteFile(data, state, (n, _) => rows.Contains(n), path);

    static OpResult<int> WriteFile(DataFile data, RunState state, Func<int, Outcome, bool> include, string path)
    {
        try
        {
            using var ms = new MemoryStream();
            int n = Write(data, state, include, ms);
            var w = AtomicFile.WriteAllBytes(path, ms.ToArray());
            return w.Ok ? OpResult<int>.Success(n) : OpResult<int>.Fail(w.Error!);
        }
        catch (Exception ex)
        {
            return OpResult<int>.Fail($"Could not export to {path}: {ex.Message}");
        }
    }

    /// <summary>Same rows/columns as tab-separated text (header line first).</summary>
    public static string ToClipboardText(DataFile data, RunState state, ExportFilter filter) => ToClipboardText(data, state, (_, o) => filter.Includes(o));

    /// <summary>Exactly these data rows, in data order.</summary>
    public static string ToClipboardText(DataFile data, RunState state, IReadOnlySet<int> rows) => ToClipboardText(data, state, (n, _) => rows.Contains(n));

    static string ToClipboardText(DataFile data, RunState state, Func<int, Outcome, bool> include)
    {
        var sb = new StringBuilder();
        foreach (var fields in Records(data, state, include))
            sb.Append(string.Join("\t", fields.Select(TsvField))).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>"&lt;stem&gt;_&lt;filter.FileTag()&gt;_&lt;yyyyMMdd_HHmmss&gt;.csv", then _2, _3… while exists(name) is true. Stem = file-name-safe request name.</summary>
    public static string FileName(string requestName, ExportFilter filter, DateTime at, Func<string, bool> exists) => FileName(requestName, filter.FileTag(), at, exists);

    /// <summary>The same with another word in place of the filter's tag.</summary>
    public static string FileName(string requestName, string tag, DateTime at, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);
        var stem = SafeStem(requestName);
        var baseName = $"{stem}_{tag}{Formatting.FileStamp(at)}";
        var name = baseName + ".csv";
        for (int i = 2; exists(name); i++)
        {
            if (i > 100_000) throw new IOException("Could not find a free export file name.");
            name = $"{baseName}_{i}.csv";
        }
        return name;
    }

    static string SafeStem(string? requestName)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };
        var sb = new StringBuilder();
        foreach (var ch in (requestName ?? "").Trim())
        {
            if (invalid.Contains(ch) || char.IsControl(ch) || char.IsWhiteSpace(ch)) sb.Append('_');
            else sb.Append(ch);
        }
        var s = sb.ToString();
        while (s.Contains("__")) s = s.Replace("__", "_");
        s = s.Trim('_', '.', ' ');
        if (s.Length > 60) s = s[..60].TrimEnd('_', '.', ' ');
        return s.Length == 0 ? "run" : s;
    }

    /// <summary>
    /// Data columns of an export: when the data file is itself a re-loaded export (header ends with ResultColumns),
    /// its old result columns are replaced by the new ones instead of repeated (a repeated header name could not be read
    /// back). A data column that uses a result column name anywhere else is refused.
    /// </summary>
    static int DataColumnCount(DataFile data)
    {
        int n = DataRow.IdentityColumnCount(data.Columns);
        var clash = data.Columns.Take(n).FirstOrDefault(c => ResultColumns.Contains(c, StringComparer.Ordinal));
        if (clash is not null)
            throw new InvalidOperationException($"The data file has a column named \"{clash}\", which is reserved for export results. Rename the column.");
        return n;
    }

    static IEnumerable<string[]> Records(DataFile data, RunState state, Func<int, Outcome, bool> include)
    {
        int dataCols = DataColumnCount(data);
        yield return data.Columns.Take(dataCols).Concat(ResultColumns).ToArray();
        foreach (var row in data.Rows.OrderBy(r => r.Number))
        {
            var rs = state.Get(row.Number);
            var outcome = rs?.State ?? Outcome.Pending;
            if (!include(row.Number, outcome)) continue;
            var fields = new string[dataCols + ResultColumns.Count];
            for (int i = 0; i < dataCols; i++)
                fields[i] = i < row.Cells.Count ? row.Cells[i] ?? "" : "";
            int k = dataCols;
            fields[k++] = row.Number.ToString(CultureInfo.InvariantCulture);
            fields[k++] = outcome.ToString();
            fields[k++] = rs?.Status?.ToString(CultureInfo.InvariantCulture) ?? "";
            fields[k++] = rs?.Reason ?? (outcome == Outcome.Skipped ? rs?.SkipReason ?? "" : "");
            fields[k++] = rs?.Ms?.ToString(CultureInfo.InvariantCulture) ?? "";
            fields[k++] = (rs?.Attempts ?? 0).ToString(CultureInfo.InvariantCulture);
            fields[k] = rs?.CreatedId ?? "";
            yield return fields;
        }
    }

    static string CsvField(string v)
    {
        // ';' and tab are quoted too so a reader that sniffs the delimiter cannot pick the wrong one.
        return v.IndexOfAny([',', '"', '\r', '\n', ';', '\t']) < 0 ? v : CsvExport.Quote(v);
    }

    static string TsvField(string v)
    {
        return v.IndexOfAny(['\t', '"', '\r', '\n']) < 0 ? v : CsvExport.Quote(v);
    }
}
