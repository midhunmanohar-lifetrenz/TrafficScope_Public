using System.Text.RegularExpressions;

namespace TrafficScope.Core.Runner;

// Owner group: render. Spec section 2 (cell checks, used by Preflight).

public static class CellChecks
{
    static readonly Regex ExcelScientific = new(@"^\d(\.\d+)?E\+\d+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    static readonly Regex Digits = new(@"^[+-]?\d+$", RegexOptions.CultureInvariant);
    static readonly Regex LeadingZero = new(@"^-?0\d", RegexOptions.CultureInvariant);
    static readonly Regex Numeric = new(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$", RegexOptions.CultureInvariant);
    static readonly Regex AmbiguousDate = new(@"^(\d{1,2})[/.\-](\d{1,2})[/.\-](\d{2}|\d{4})$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Checks every cell; returns issues with Row, Line and Column set. Column type comes from the mapping
    /// (unmapped = Text). Rules: leading/trailing whitespace (Warning), non-breaking space (Warning), Excel
    /// scientific damage ^\d(\.\d+)?E\+\d+$ (Error when the column is Text, Warning otherwise), more than 15 digits
    /// (Info: kept exact), leading zeros in a Number column (Warning), formula prefix = + - @ (Info),
    /// ambiguous dates like 03/04/2025 (Info). Never changes values.
    /// </summary>
    public static List<DataIssue> Check(DataFile file, IReadOnlyList<ColumnMapping>? mapping = null)
    {
        var issues = new List<DataIssue>();
        if (file is null) return issues;
        var types = new VarType[file.Columns.Count];
        for (int c = 0; c < types.Length; c++)
        {
            var m = mapping?.FirstOrDefault(x => x is not null && string.Equals(x.Column, file.Columns[c], StringComparison.Ordinal));
            types[c] = m?.Type ?? VarType.Text;
        }
        foreach (var row in file.Rows)
            for (int c = 0; c < file.Columns.Count && c < row.Cells.Count; c++)
                issues.AddRange(CheckCell(row.Cells[c], types[c], file.Columns[c], row.Number, row.Line));
        return issues;
    }

    /// <summary>Same rules for one cell (Row/Line/Column copied into the issues).</summary>
    public static List<DataIssue> CheckCell(string? value, VarType type, string column, int row, int line)
    {
        var list = new List<DataIssue>();
        if (string.IsNullOrEmpty(value)) return list;
        void Add(IssueSeverity s, string code, string msg) => list.Add(new DataIssue(s, code, $"Row {row}, \"{column}\": {msg}", row, line, column));

        if (value != value.Trim() || (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))))
            Add(IssueSeverity.Warning, "whitespace", "the value has leading or trailing spaces; it is sent exactly as written.");
        if (value.IndexOfAny(['\u00A0', '\u202F', '\u2007']) >= 0)
            Add(IssueSeverity.Warning, "nbsp", "the value contains a non-breaking space; it is sent exactly as written.");
        if (ExcelScientific.IsMatch(value))
        {
            if (type == VarType.Text)
                Add(IssueSeverity.Error, "excel-scientific",
                    $"\"{value}\" looks like a code that a spreadsheet program turned into scientific notation; the original digits are lost. Re-export the column as text.");
            else
                Add(IssueSeverity.Warning, "excel-scientific",
                    $"\"{value}\" is in scientific notation; a spreadsheet program may have rounded the original number.");
        }
        if (Digits.IsMatch(value) && value.Count(char.IsAsciiDigit) > 15)
            Add(IssueSeverity.Info, "long-number", "the number has more than 15 digits; it is kept exactly as text.");
        if (type == VarType.Number && LeadingZero.IsMatch(value))
            Add(IssueSeverity.Warning, "leading-zero",
                $"\"{value}\" has a leading zero in a Number column; it is not a valid JSON number. If it is a code, make the column Text and quote it.");
        char f = value[0];
        if (f is '=' or '@' || (f is '+' or '-' && !Numeric.IsMatch(value)))
            Add(IssueSeverity.Info, "formula-prefix", $"the value starts with '{f}' (looks like a spreadsheet formula); it is sent as text.");
        var d = AmbiguousDate.Match(value);
        if (d.Success && int.Parse(d.Groups[1].Value) is >= 1 and <= 12 && int.Parse(d.Groups[2].Value) is >= 1 and <= 12
            && d.Groups[1].Value != d.Groups[2].Value)
            Add(IssueSeverity.Info, "ambiguous-date", $"\"{value}\" could be day/month or month/day; it is sent exactly as written.");
        return list;
    }
}
