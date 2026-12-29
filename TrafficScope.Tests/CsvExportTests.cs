using System.Text;
using TrafficScope.Core;

namespace TrafficScope.Tests;

public class CsvExportTests
{
    /// <summary>Reads CSV the way Excel does (RFC 4180), so the tests check what a user will see.</summary>
    public static List<List<string>> ReadCsv(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        var rows = new List<List<string>>(); var row = new List<string>(); var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new(); i++; }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    static (CsvResult R, List<List<string>> Rows, byte[] Bytes) Export(string json, CsvSource src)
    {
        using var ms = new MemoryStream();
        var r = CsvExport.Write(Encoding.UTF8.GetBytes(json), src, ms);
        var bytes = ms.ToArray();
        return (r, ReadCsv(bytes), bytes);
    }

    /// <summary>The shape of a report screen: a head object and body.Data with many rows of many fields.</summary>
    public static string Report(int rows, int fields)
    {
        var sb = new StringBuilder("{\"head\":{\"StatusValue\":200,\"StatusText\":\"Success\"},\"body\":{\"Data\":[");
        for (var r = 0; r < rows; r++)
        {
            sb.Append(r == 0 ? "{" : ",{");
            for (var c = 0; c < fields; c++) sb.Append(c == 0 ? "" : ",").Append("\"field_").Append(c).Append("\":\"value ").Append(r).Append('-').Append(c).Append('"');
            sb.Append(",\"batches\":[{\"no\":\"B1\",\"qty\":5},{\"no\":\"B2\",\"qty\":3}]}");
        }
        return sb.Append("],\"RecordCount\":").Append(rows).Append("}}").ToString();
    }

    [Fact]
    public void FindsTheReportListAndOffersTheWholeBodyOnlyWithoutAList()
    {
        var found = CsvExport.FindSources(Encoding.UTF8.GetBytes(Report(1000, 70)));
        var only = Assert.Single(found);                                       // just the list: no "whole body" choice
        Assert.Equal("body.Data", only.Label);
        Assert.Equal("1,000 rows · 71 fields", only.Detail);                   // 70 fields + batches
        var whole = Assert.Single(CsvExport.FindSources(Encoding.UTF8.GetBytes("{\"head\":{\"StatusValue\":200},\"tags\":[\"a\",\"b\"]}")));
        Assert.True(whole.WholeBody);                                          // no list of records: the body as one row
        Assert.Empty(CsvExport.FindSources(Encoding.UTF8.GetBytes("not json")));
        Assert.Empty(CsvExport.FindSources(null));
        var root = Assert.Single(CsvExport.FindSources(Encoding.UTF8.GetBytes("[{\"a\":1},{\"a\":2}]")));
        Assert.Equal("Whole list", root.Label);
        Assert.Equal(2, root.Rows);
    }

    [Fact]
    public void ThousandRowReportBecomesAThousandCsvRows()
    {
        var src = CsvExport.FindSources(Encoding.UTF8.GetBytes(Report(1000, 70)))[0];
        var (r, rows, bytes) = Export(Report(1000, 70), src);
        Assert.Equal(new CsvResult(1000, 72), r);                              // 70 fields + batches.no + batches.qty
        Assert.Equal(1001, rows.Count);
        Assert.Equal(new[] { "field_0", "field_1" }, rows[0].Take(2));
        Assert.Equal(new[] { "batches.no", "batches.qty" }, rows[0].Skip(70));
        Assert.Equal("value 999-69", rows[1000][69]);
        Assert.Equal(new[] { "B1; B2", "5; 3" }, rows[1].Skip(70));            // a list of objects inside a row: one column per field
        Assert.All(rows, row => Assert.Equal(72, row.Count));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);             // BOM, so Excel reads UTF-8
        Assert.Contains("\r\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void NestedFieldsListsNullsAndDuplicatesFlattenLikeJsonConverterPro()
    {
        const string json = """
        {"Data":[
          {"id":1,"name":"Strip, 10s","uom":{"name":"Box","size":{"w":2}},"tags":["OPD","IPD"],"note":null,"ok":true,"empty":[],"blank":{},"a.b":"dot"},
          {"id":2,"name":"Say \"hi\"\nnext","extra":"only here","uom":{"name":"Strip"},"a":{"b":"nested"},"one":["solo"]}
        ]}
        """;
        var src = CsvExport.FindSources(Encoding.UTF8.GetBytes(json))[0];
        var (r, rows, _) = Export(json, src);
        var h = rows[0];
        Assert.Equal(new[] { "id", "name", "uom.name", "uom.size.w", "tags", "note", "ok", "empty", "blank", "a.b", "extra", "a.b (2)", "one" }, h);
        string Cell(int row, string col) => rows[row][h.IndexOf(col)];
        Assert.Equal("Strip, 10s", Cell(1, "name"));
        Assert.Equal("Say \"hi\"\nnext", Cell(2, "name"));                    // quotes and line breaks survive
        Assert.Equal("Box", Cell(1, "uom.name"));
        Assert.Equal("2", Cell(1, "uom.size.w"));
        Assert.Equal("OPD; IPD", Cell(1, "tags"));
        Assert.Equal("", Cell(1, "note"));                                     // null is blank
        Assert.Equal("true", Cell(1, "ok"));
        Assert.Equal("dot", Cell(1, "a.b"));                                   // {"a.b":..} and {"a":{"b":..}} stay separate
        Assert.Equal("nested", Cell(2, "a.b (2)"));
        Assert.Equal("only here", Cell(2, "extra"));
        Assert.Equal("", Cell(1, "extra"));
        Assert.Equal("solo", Cell(2, "one"));
        Assert.Equal(2, r.Rows);
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-5", "-5")]                                                   // a real number
    [InlineData("+91 98765 43210", "+91 98765 43210")]                          // a phone number
    [InlineData("--", "--")]                                                   // a placeholder
    [InlineData("plain", "plain")]
    public void TextThatExcelCouldRunAsAFormulaIsNeutralised(string value, string expected)
    {
        var json = "{\"Data\":[{\"v\":\"" + value + "\",\"n\":-3}]}";
        var (_, rows, _) = Export(json, CsvExport.FindSources(Encoding.UTF8.GetBytes(json))[0]);
        Assert.Equal(expected, rows[1][0]);
        Assert.Equal("-3", rows[1][1]);                                        // numbers are never changed
    }

    [Fact]
    public void ListsInsideARowCanBeDownloadedFromTheTree()
    {
        var json = Report(3, 2);
        var path = new[] { CsvPathSegment.Prop("body"), CsvPathSegment.Prop("Data"), CsvPathSegment.At(1), CsvPathSegment.Prop("batches") };
        var src = CsvExport.SourceAt(Encoding.UTF8.GetBytes(json), path)!;
        Assert.Equal("body.Data[1].batches", src.Label);
        var (r, rows, _) = Export(json, src);
        Assert.Equal(new CsvResult(2, 2), r);
        Assert.Equal(new[] { "no", "qty" }, rows[0]);
        Assert.Equal(new[] { "B2", "3" }, rows[2]);
        Assert.Null(CsvExport.SourceAt(Encoding.UTF8.GetBytes(json), new[] { CsvPathSegment.Prop("head") }));
        Assert.Null(CsvExport.SourceAt(Encoding.UTF8.GetBytes(json), new[] { CsvPathSegment.Prop("body"), CsvPathSegment.Prop("Data"), CsvPathSegment.At(9) }));
    }

    [Fact]
    public void WholeBodyBecomesOneRowAndFileNamesAreSensible()
    {
        const string plain = """{"head":{"StatusValue":200},"tags":["a","b"],"total":2}""";
        var whole = Assert.Single(CsvExport.FindSources(Encoding.UTF8.GetBytes(plain)));
        var (r, rows, _) = Export(plain, whole);
        Assert.Equal(1, r.Rows);
        Assert.Equal(new[] { "head.StatusValue", "tags", "total" }, rows[0]);
        Assert.Equal(new[] { "200", "a; b", "2" }, rows[1]);
        var list = CsvExport.FindSources(Encoding.UTF8.GetBytes(Report(2, 1)))[0];
        Assert.Equal("item_master_report-Data.csv", CsvExport.FileName("https://x.test/app/services/item_master_report.php", list, false));
        Assert.Equal("item_master_report-response.csv", CsvExport.FileName("https://x.test/app/services/item_master_report.php", whole, false));
        Assert.Equal("orders-request.csv", CsvExport.FileName("https://x.test/v2/orders", whole, true));
    }

    [Fact]
    public void RepeatedPropertyNamesAreSeparateLists()
    {
        const string json = """{"Data":[{"a":1},{"a":2},{"a":3}],"Data":[{"b":9}]}""";
        var body = Encoding.UTF8.GetBytes(json);
        var found = CsvExport.FindSources(body).Where(s => !s.WholeBody).ToList();
        Assert.Equal(new[] { "Data", "Data (2)" }, found.Select(s => s.Label));
        var (r1, rows1, _) = Export(json, found[0]);
        Assert.Equal(new CsvResult(3, 1), r1); Assert.Equal("a", rows1[0][0]);
        var (r2, rows2, _) = Export(json, found[1]);
        Assert.Equal(new CsvResult(1, 1), r2); Assert.Equal("b", rows2[0][0]);
        Assert.Equal(3, CsvExport.SourceAt(body, new[] { CsvPathSegment.Prop("Data") })!.Rows);
        Assert.Equal(1, CsvExport.SourceAt(body, new[] { CsvPathSegment.Prop("Data", 2) })!.Rows);
        Assert.Null(CsvExport.SourceAt(body, new[] { CsvPathSegment.Prop("Data", 3) }));
    }

    [Fact]
    public void PreviewShowsExactlyWhatTheFileHolds()
    {
        const string json = """{"Data":[{"@id":"=1+1","n":-3,"phone":"+91 98765 43210"}]}""";
        var body = Encoding.UTF8.GetBytes(json);
        var src = CsvExport.FindSources(body)[0];
        var p = CsvExport.Preview(body, src);
        var (_, rows, _) = Export(json, src);
        Assert.Equal(rows[0], p.Columns);
        Assert.Equal(rows[1], p.Rows[0]);
        Assert.Equal("'@id", p.Columns[0]); Assert.Equal("'=1+1", p.Rows[0][0]); Assert.Equal("-3", p.Rows[0][1]);
    }

    [Fact]
    public void JsonAtReturnsTheTextOfAListOrObject()
    {
        var body = Encoding.UTF8.GetBytes(Report(2, 1));
        var json = CsvExport.JsonAt(body, new[] { CsvPathSegment.Prop("body"), CsvPathSegment.Prop("Data"), CsvPathSegment.At(1), CsvPathSegment.Prop("batches") })!;
        Assert.StartsWith("[", json); Assert.Contains("\"no\": \"B1\"", json); Assert.Contains("\n", json);
        Assert.Null(CsvExport.JsonAt(body, new[] { CsvPathSegment.Prop("nope") }));
        Assert.Null(CsvExport.JsonAt(Encoding.UTF8.GetBytes("not json"), Array.Empty<CsvPathSegment>()));
    }

    [Theory]
    [InlineData("https://x.test/shop/web/index.php/stock/master/item/list/search/get", "item_list_search_get")]
    [InlineData("https://x.test/app/services/item_master_report.php", "item_master_report")]
    [InlineData("https://x.test/v2/orders/88", "orders_88")]
    [InlineData("https://x.test/v2/orders/", "orders")]
    [InlineData("https://x.test/", "body")]
    [InlineData("https://x.test/api/v1/get", "api_v1_get")]
    public void FileNamesUseTheMeaningfulEndOfTheAddress(string url, string stem) => Assert.Equal(stem, Formatting.NameStem(url));

    [Fact]
    public void SavedFileNamesCarryDateAndTime()
    {
        var at = new DateTime(2026, 12, 23, 17, 22, 10);
        var list = CsvExport.FindSources(Encoding.UTF8.GetBytes(Report(2, 1)))[0];
        Assert.Equal("item_list_search_get-Data_20261223_172210.csv",
            CsvExport.FileName("https://x.test/shop/web/index.php/stock/master/item/list/search/get", list, false, at));
        Assert.Equal("orders-response_20261223_172210.json", Formatting.BodyFileName("https://x.test/v2/orders", "application/json", false, at));
        Assert.NotEqual(CsvExport.FileName("https://x.test/a", list, false, at), CsvExport.FileName("https://x.test/a", list, false, at.AddSeconds(1)));
    }

    [Fact]
    public void ClipboardTextMatchesTheFileButWithTabs()
    {
        const string json = """{"Data":[{"name":"Strip, 10s","note":"tab\there","f":"=1+1","n":5}]}""";
        var body = Encoding.UTF8.GetBytes(json);
        var src = CsvExport.FindSources(body)[0];
        var (text, r) = CsvExport.ToClipboardText(body, src);
        Assert.Equal(new CsvResult(1, 4), r);
        var lines = text.Split('\n');
        Assert.Equal("name\tnote\tf\tn", lines[0]);
        Assert.Equal("Strip, 10s\t\"tab\there\"\t'=1+1\t5", lines[1]);   // commas stay as they are; a tab is quoted
    }
}
