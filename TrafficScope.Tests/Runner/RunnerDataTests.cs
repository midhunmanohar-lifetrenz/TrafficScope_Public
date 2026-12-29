using System.Text;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

/// <summary>DataFileReader + CellChecks (spec 0.1, 2). Values must come back exactly as written.</summary>
public class RunnerDataTests
{
    static DataFile Csv(string text, string name = "data.csv") => DataFileReader.Read(Encoding.UTF8.GetBytes(text), name);
    static DataFile Json(string text) => DataFileReader.Read(Encoding.UTF8.GetBytes(text), "data.json");

    // ───────────── CSV fidelity ─────────────

    [Fact]
    public void Csv_values_are_kept_exactly_as_text()
    {
        var f = Csv("code,price,sci,damaged,id,neg\n007731,1.50,1e5,1.23E+15,12345678901234567890,-0.0\n");
        Assert.True(f.Ok, string.Join("; ", f.Errors));
        Assert.Equal(DataFormat.Csv, f.Format);
        Assert.Equal(',', f.Delimiter);
        Assert.Equal(["code", "price", "sci", "damaged", "id", "neg"], f.Columns);
        var r = Assert.Single(f.Rows);
        Assert.Equal("007731", r.Get("code"));
        Assert.Equal("1.50", r.Get("price"));
        Assert.Equal("1e5", r.Get("sci"));
        Assert.Equal("1.23E+15", r.Get("damaged"));
        Assert.Equal("12345678901234567890", r.Get("id"));
        Assert.Equal("-0.0", r.Get("neg"));
        Assert.Null(r.Kinds); // CSV: all text
        Assert.Equal(CellKind.Text, r.KindAt(0));
    }

    [Fact]
    public void Csv_never_trims_values_or_headers()
    {
        var f = Csv(" name ,x\n  padded  ,\t tab\n");
        Assert.True(f.Ok);
        Assert.Equal(" name ", f.Columns[0]);
        Assert.Equal("  padded  ", f.Rows[0].Get(" name "));
        Assert.Equal("\t tab", f.Rows[0].Get("x"));
        Assert.Contains(f.Warnings, w => w.Code == "header-trim" && w.Column == " name ");
    }

    [Fact]
    public void Csv_quotes_escapes_and_embedded_newlines()
    {
        var text = "id,note,other\r\n" +
                   "1,\"a \"\"quoted\"\" value, with comma\",x\r\n" +
                   "2,\"line1\r\nline2\nline3\",y\r\n" +
                   "3,\"\",\"\"\"\"\r\n";
        var f = Csv(text);
        Assert.True(f.Ok, string.Join("; ", f.Errors));
        Assert.Equal(3, f.Rows.Count);
        Assert.Equal("a \"quoted\" value, with comma", f.Rows[0].Get("note"));
        Assert.Equal("line1\r\nline2\nline3", f.Rows[1].Get("note")); // embedded CRLF and LF kept exactly
        Assert.Equal("", f.Rows[2].Get("note"));
        Assert.Equal("\"", f.Rows[2].Get("other"));
        // line numbers: row 2 starts on line 3, row 3 on line 6 (row 2 spans three lines)
        Assert.Equal(2, f.Rows[0].Line);
        Assert.Equal(3, f.Rows[1].Line);
        Assert.Equal(6, f.Rows[2].Line);
        Assert.Equal([1, 2, 3], f.Rows.Select(r => r.Number));
    }

    [Fact]
    public void Csv_bom_is_stripped_and_crlf_lf_and_no_final_newline_give_same_cells()
    {
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        var withBom = DataFileReader.Read(bom.Concat(Encoding.UTF8.GetBytes("id,name\r\n1,a\r\n2,b\r\n")).ToArray(), "x.csv");
        var lf = Csv("id,name\n1,a\n2,b\n");
        var noFinal = Csv("id,name\n1,a\n2,b");
        foreach (var f in new[] { withBom, lf, noFinal })
        {
            Assert.True(f.Ok);
            Assert.Equal(["id", "name"], f.Columns); // no \uFEFF on "id"
            Assert.Equal(2, f.Rows.Count);
            Assert.Equal("1", f.Rows[0].Get("id"));
            Assert.Equal("b", f.Rows[1].Get("name"));
        }
        // SHA-256 is of the raw bytes, BOM included
        Assert.Equal(Hashing.Sha256Hex(withBom.RawBytes!), withBom.Sha256);
        Assert.NotEqual(lf.Sha256, withBom.Sha256);
        Assert.Same(withBom.Columns, withBom.Rows[0].Columns);
    }

    [Fact]
    public void Csv_keeps_zwj_zwnj_and_every_other_character()
    {
        var s = "क्\u200Dष|کی\u200Cشود|👩\u200D💻|é (e\u0301)|\u00A0nbsp|tab\tin";
        var f = Csv("v\n\"" + s + "\"\n");
        Assert.True(f.Ok);
        Assert.Equal(s, f.Rows[0].Get("v"));
        Assert.Contains("\u200D", f.Rows[0].Get("v"));
        Assert.Contains("\u200C", f.Rows[0].Get("v"));
        Assert.Contains("e\u0301", f.Rows[0].Get("v")); // not NFC-normalized
    }

    [Fact]
    public void Csv_trailing_empty_cell_is_kept()
    {
        var f = Csv("a,b\n1,\n2,x");
        Assert.True(f.Ok);
        Assert.Equal("", f.Rows[0].Get("b"));
        Assert.Empty(f.Rows[0].Errors);
        Assert.Equal("x", f.Rows[1].Get("b"));
    }

    [Fact]
    public void Csv_ragged_rows_are_row_errors_not_padded()
    {
        var f = Csv("a,b,c\n1,2,3\n1,2\n1,2,3,4\n");
        Assert.True(f.Ok); // file-level OK; the rows are blocked
        Assert.Empty(f.Rows[0].Errors);
        Assert.Single(f.Rows[1].Errors);
        Assert.Single(f.Rows[2].Errors);
        Assert.Equal(2, f.Rows[1].Cells.Count); // as read, not padded
        Assert.Equal(4, f.Rows[2].Cells.Count);
        Assert.Contains("2 cells", f.Rows[1].Errors[0]);
    }

    [Fact]
    public void Csv_blank_rows_are_skipped_with_a_warning_and_keep_numbering()
    {
        var f = Csv("a,b\n1,x\n\n,\n2,y\r\n\r\n");
        Assert.True(f.Ok);
        Assert.Equal(2, f.Rows.Count);
        Assert.Equal(1, f.Rows[0].Number);
        Assert.Equal(4, f.Rows[1].Number); // blank records 2 and 3 still consume numbers
        Assert.Equal(5, f.Rows[1].Line);
        var w = Assert.Single(f.Warnings, w => w.Code == "blank-rows");
        Assert.Contains("3, 4, 6", w.Message);
    }

    [Fact]
    public void Csv_whitespace_only_row_is_not_blank()
    {
        var f = Csv("a\n1\n \n");
        Assert.Equal(2, f.Rows.Count);
        Assert.Equal(" ", f.Rows[1].Get("a"));
    }

    [Theory]
    [InlineData("a,a\n1,2\n", "header-duplicate")]
    [InlineData("a,,b\n1,2,3\n", "header-empty")]
    [InlineData("a, \n1,2\n", "header-empty")]
    [InlineData("", "empty")]
    public void Csv_bad_headers_are_fatal(string text, string code)
    {
        var f = Csv(text);
        Assert.False(f.Ok);
        Assert.Contains(f.Errors, e => e.Code == code);
    }

    [Fact]
    public void Csv_case_only_header_clash_is_a_warning_and_names_are_kept()
    {
        var f = Csv("Code,code\n1,2\n");
        Assert.True(f.Ok);
        Assert.Equal(["Code", "code"], f.Columns);
        Assert.Contains(f.Warnings, w => w.Code == "header-case");
        Assert.Equal("1", f.Rows[0].Get("Code"));
        Assert.Equal("2", f.Rows[0].Get("code"));
    }

    [Fact]
    public void Csv_semicolon_and_tab_delimiters_are_detected()
    {
        var semi = Csv("a;b\n1,5;x\n");
        Assert.Equal(';', semi.Delimiter);
        Assert.Equal("1,5", semi.Rows[0].Get("a"));
        var tab = Csv("a\tb\n1,5\t\"x\ty\"\n");
        Assert.Equal('\t', tab.Delimiter);
        Assert.Equal("1,5", tab.Rows[0].Get("a"));
        Assert.Equal("x\ty", tab.Rows[0].Get("b"));
        var quotedComma = Csv("\"a,1\";b\n1;2\n");
        Assert.Equal(';', quotedComma.Delimiter); // commas inside quotes do not count
        Assert.Equal("a,1", quotedComma.Columns[0]);
    }

    [Fact]
    public void Csv_ambiguous_delimiter_is_refused()
    {
        var f = Csv("a;b,c\n1;2,3\n");
        Assert.False(f.Ok);
        Assert.Contains(f.Errors, e => e.Code == "delimiter");
    }

    [Fact]
    public void Csv_invalid_utf8_is_refused_not_guessed()
    {
        var bytes = Encoding.ASCII.GetBytes("name\nJos").Concat(new byte[] { 0xE9 }).Concat(Encoding.ASCII.GetBytes("\n")).ToArray(); // Windows-1252 é
        var f = DataFileReader.Read(bytes, "people.csv");
        Assert.False(f.Ok);
        var e = Assert.Single(f.Errors);
        Assert.Equal("encoding", e.Code);
        Assert.Contains("CSV UTF-8", e.Message);
        Assert.Empty(f.Rows);
        Assert.Equal(Hashing.Sha256Hex(bytes), f.Sha256);
    }

    [Fact]
    public void Csv_utf16_and_xlsx_are_refused()
    {
        var utf16 = DataFileReader.Read(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("a\n1\n")).ToArray(), "x.csv");
        Assert.False(utf16.Ok);
        Assert.Contains("CSV UTF-8", utf16.Errors[0].Message);

        var xlsx = DataFileReader.Read([0x50, 0x4B, 0x03, 0x04, 1, 2, 3], "book.xlsx");
        Assert.False(xlsx.Ok);
        Assert.Contains("CSV UTF-8", xlsx.Errors[0].Message);

        var zipNamedCsv = DataFileReader.Read([0x50, 0x4B, 0x03, 0x04, 1, 2, 3], "book.csv");
        Assert.False(zipNamedCsv.Ok);
    }

    [Fact]
    public void Csv_unterminated_quote_is_fatal()
    {
        var f = Csv("a,b\n1,\"never closed\n2,3\n");
        Assert.False(f.Ok);
        Assert.Contains(f.Errors, e => e.Code == "quotes" && e.Message.Contains("line 2"));
    }

    [Fact]
    public void Csv_text_after_closing_quote_is_fatal()
    {
        var f = Csv("a,b\n\"x\"y,2\n");
        Assert.False(f.Ok);
        Assert.Contains(f.Errors, e => e.Code == "quotes");
    }

    [Fact]
    public void Csv_quote_inside_unquoted_value_is_kept_literally()
    {
        var f = Csv("h\n5'10\"\n");
        Assert.True(f.Ok);
        Assert.Equal("5'10\"", f.Rows[0].Get("h"));
    }

    [Fact]
    public void Caps_columns_rows_and_bytes()
    {
        var cols = string.Join(",", Enumerable.Range(0, DataFileReader.MaxColumns + 1).Select(i => "c" + i));
        var wide = Csv(cols + "\n");
        Assert.False(wide.Ok);
        Assert.Contains(wide.Errors, e => e.Code == "cap");

        var sb = new StringBuilder("a\n");
        for (int i = 0; i < DataFileReader.MaxRows + 1; i++) sb.Append("1\n");
        var tall = Csv(sb.ToString());
        Assert.False(tall.Ok);
        Assert.Contains(tall.Errors, e => e.Code == "cap");

        var okRows = new StringBuilder("a\n");
        for (int i = 0; i < DataFileReader.MaxRows; i++) okRows.Append("1\n");
        Assert.True(Csv(okRows.ToString()).Ok);

        var big = new byte[DataFileReader.MaxBytes + 1];
        var huge = DataFileReader.Read(big, "big.csv");
        Assert.False(huge.Ok);
        Assert.Contains(huge.Errors, e => e.Code == "cap");
    }

    [Fact]
    public void Read_from_path_reports_missing_file_and_never_throws()
    {
        var f = DataFileReader.Read(Path.Combine(Path.GetTempPath(), "no-such-dir-" + Guid.NewGuid(), "x.csv"));
        Assert.False(f.Ok);

        var path = Path.Combine(Path.GetTempPath(), "ts-data-" + Guid.NewGuid() + ".csv");
        File.WriteAllText(path, "a\n007\n", new UTF8Encoding(false));
        try
        {
            var ok = DataFileReader.Read(path);
            Assert.True(ok.Ok);
            Assert.Equal(Path.GetFileName(path), ok.FileName);
            Assert.Equal("007", ok.Rows[0].Get("a"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Replacement_char_and_question_mark_damage_are_warned()
    {
        var f = Csv("name,code\nJosé,A?1\nJos\uFFFD,B\nJos?,C\n");
        Assert.True(f.Ok);
        Assert.Contains(f.Warnings, w => w.Code == "replacement-char" && w.Column == "name");
        Assert.Contains(f.Warnings, w => w.Code == "question-run" && w.Column == "name");
        Assert.DoesNotContain(f.Warnings, w => w.Code == "question-run" && w.Column == "code"); // ASCII-only column
        Assert.Equal("Jos?", f.Rows[2].Get("name")); // warned, never changed
    }

    // ───────────── JSON data ─────────────

    [Fact]
    public void Json_numbers_keep_raw_text_and_null_differs_from_empty()
    {
        var f = Json("""
            [
              {"price": 1.50, "id": 12345678901234567890, "sci": 1e5, "flag": true, "n": null, "e": "", "code": "007", "esc": "a\"b\u00e9\n"},
              {"price": 2, "id": 1, "sci": -0.0, "flag": false, "n": "x", "e": null, "code": "1", "esc": ""}
            ]
            """);
        Assert.True(f.Ok, string.Join("; ", f.Errors));
        Assert.Equal(DataFormat.Json, f.Format);
        Assert.Null(f.Delimiter);
        var r = f.Rows[0];
        Assert.Equal("1.50", r.Get("price"));
        Assert.Equal("12345678901234567890", r.Get("id"));
        Assert.Equal("1e5", r.Get("sci"));
        Assert.Equal("true", r.Get("flag"));
        Assert.Null(r.Get("n"));
        Assert.Equal("", r.Get("e"));
        Assert.Equal("007", r.Get("code"));
        Assert.Equal("a\"bé\n", r.Get("esc"));
        Assert.Equal(CellKind.Number, r.KindAt(f.ColumnIndex("price")));
        Assert.Equal(CellKind.Boolean, r.KindAt(f.ColumnIndex("flag")));
        Assert.Equal(CellKind.Null, r.KindAt(f.ColumnIndex("n")));
        Assert.Equal(CellKind.Text, r.KindAt(f.ColumnIndex("e")));
        Assert.Equal("-0.0", f.Rows[1].Get("sci"));
        Assert.NotEqual(f.Rows[0].RowHash(), Json("""[{"price": 1.50, "id": 12345678901234567890, "sci": 1e5, "flag": true, "n": "", "e": "", "code": "007", "esc": "a\"b\u00e9\n"}]""").Rows[0].RowHash());
    }

    [Fact]
    public void Json_nested_values_are_raw_json_text()
    {
        var f = Json("""[{"obj": {"a": [1, 2.50, "x"]}, "arr": [ ], "s": "t"}]""");
        Assert.True(f.Ok);
        Assert.Equal("""{"a": [1, 2.50, "x"]}""", f.Rows[0].Get("obj"));
        Assert.Equal("[ ]", f.Rows[0].Get("arr"));
        Assert.Equal(CellKind.Json, f.Rows[0].KindAt(0));
        Assert.Equal(CellKind.Json, f.Rows[0].KindAt(1));
    }

    [Fact]
    public void Json_columns_are_union_and_missing_keys_are_row_errors()
    {
        var f = Json("""[{"a": 1, "b": 2}, {"a": 3, "c": 4}, 5, {"a":1,"a":2,"b":1,"c":1}]""");
        Assert.True(f.Ok);
        Assert.Equal(["a", "b", "c"], f.Columns);
        Assert.Contains(f.Rows[0].Errors, e => e.Contains("\"c\""));
        Assert.Contains(f.Rows[1].Errors, e => e.Contains("\"b\""));
        Assert.NotEmpty(f.Rows[2].Errors); // not an object
        Assert.Contains(f.Rows[3].Errors, e => e.Contains("more than once"));
        Assert.Equal(4, f.Rows[3].Number);
    }

    [Theory]
    [InlineData("""{"a": 1}""")]
    [InlineData("""[{"a": 1},]""")]
    [InlineData("[{\"a\": 1} // c\n]")]
    [InlineData("not json")]
    public void Json_invalid_files_are_fatal(string text)
    {
        Assert.False(Json(text).Ok);
    }

    [Fact]
    public void Json_lone_surrogate_escape_is_a_row_error()
    {
        var f = Json("""[{"a": "x\ud800y"}]""");
        Assert.True(f.Ok);
        Assert.NotEmpty(f.Rows[0].Errors);
    }

    [Fact]
    public void Json_bom_is_stripped()
    {
        var f = DataFileReader.Read(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("""[{"a":"1"}]""")).ToArray(), "d.json");
        Assert.True(f.Ok);
        Assert.Equal("1", f.Rows[0].Get("a"));
    }

    // ───────────── Cell checks ─────────────

    static List<DataIssue> Cell(string? v, VarType t = VarType.Text) => CellChecks.CheckCell(v, t, "col", 3, 4);

    [Fact]
    public void Excel_scientific_damage_is_an_error_in_text_columns_and_warning_otherwise()
    {
        var text = Assert.Single(Cell("1.23E+15"), i => i.Code == "excel-scientific");
        Assert.Equal(IssueSeverity.Error, text.Severity);
        Assert.Equal(3, text.Row);
        Assert.Equal(4, text.Line);
        Assert.Equal("col", text.Column);
        Assert.Equal(IssueSeverity.Warning, Assert.Single(Cell("1E+15", VarType.Number), i => i.Code == "excel-scientific").Severity);
        Assert.DoesNotContain(Cell("1e5"), i => i.Code == "excel-scientific");
        Assert.DoesNotContain(Cell("1.23E-15"), i => i.Code == "excel-scientific");
    }

    [Fact]
    public void Cell_rules()
    {
        Assert.Contains(Cell(" x"), i => i.Code == "whitespace" && i.Severity == IssueSeverity.Warning);
        Assert.Contains(Cell("x\t"), i => i.Code == "whitespace");
        Assert.Contains(Cell("a\u00A0b"), i => i.Code == "nbsp" && i.Severity == IssueSeverity.Warning);
        Assert.Contains(Cell("1234567890123456"), i => i.Code == "long-number" && i.Severity == IssueSeverity.Info);
        Assert.DoesNotContain(Cell("123456789012345"), i => i.Code == "long-number");
        Assert.Contains(Cell("007", VarType.Number), i => i.Code == "leading-zero" && i.Severity == IssueSeverity.Warning);
        Assert.DoesNotContain(Cell("007"), i => i.Code == "leading-zero");
        Assert.DoesNotContain(Cell("0.5", VarType.Number), i => i.Code == "leading-zero");
        Assert.Contains(Cell("=SUM(A1)"), i => i.Code == "formula-prefix" && i.Severity == IssueSeverity.Info);
        Assert.Contains(Cell("@user"), i => i.Code == "formula-prefix");
        Assert.Contains(Cell("+cmd"), i => i.Code == "formula-prefix");
        Assert.DoesNotContain(Cell("-5", VarType.Number), i => i.Code == "formula-prefix");
        Assert.Contains(Cell("03/04/2025"), i => i.Code == "ambiguous-date" && i.Severity == IssueSeverity.Info);
        Assert.DoesNotContain(Cell("13/04/2025"), i => i.Code == "ambiguous-date");
        Assert.DoesNotContain(Cell("2025-04-03"), i => i.Code == "ambiguous-date");
        Assert.Empty(Cell(null));
        Assert.Empty(Cell(""));
        Assert.Empty(Cell("ABC-123"));
    }

    [Fact]
    public void Check_uses_mapping_types_and_never_changes_values()
    {
        var f = Csv("code,qty\n1.23E+15,007\n");
        var before = f.Rows[0].Cells.ToList();
        var issues = CellChecks.Check(f, [new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number }]);
        Assert.Contains(issues, i => i.Code == "excel-scientific" && i.Severity == IssueSeverity.Error && i.Column == "code" && i.Row == 1 && i.Line == 2);
        Assert.Contains(issues, i => i.Code == "leading-zero" && i.Column == "qty");
        Assert.Equal(before, f.Rows[0].Cells);
    }
}
