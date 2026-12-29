using System.Text;
using System.Text.Json;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

/// <summary>VariableResolver, RequestPreparer and Preflight (spec 0.2, 0.3, 3, 5 ledger skip).</summary>
public class RunnerRenderTests
{
    sealed class FixedClock(DateTime utc) : IClock
    {
        public DateTime UtcNow { get; set; } = utc;
        public Task Delay(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;
    }

    static readonly DateTime T0 = new(2026, 12, 1, 10, 20, 30, 456, DateTimeKind.Utc);

    readonly InMemorySecretStore _secrets = new();
    readonly FixedClock _clock = new(T0);
    RequestPreparer Preparer => new(_secrets, _clock);

    static RequestItem Req(string url, string? body = null, string method = "POST", string? lang = "json", params (string, string)[] headers) => new()
    {
        Name = "Create item",
        Method = method,
        Url = url,
        Headers = headers.Select(h => new KeyValueItem(h.Item1, h.Item2)).ToList(),
        Body = body is null ? new RequestBody() : new RequestBody { Mode = BodyMode.Raw, Raw = body, Language = lang },
    };

    static RunCollection Coll(RequestItem r, params Variable[] vars) => new() { Name = "C", Items = { r }, Variables = vars.ToList() };

    static VariableScopes Scopes(List<Variable>? data = null, List<Variable>? env = null, List<Variable>? coll = null, List<Variable>? glob = null) =>
        new() { Data = data ?? new(), Environment = env ?? new(), Collection = coll ?? new(), Global = glob ?? new() };

    static Variable V(string k, string? v, VarType t = VarType.Text, EmptyPolicy e = EmptyPolicy.Block) => new(k, v, t) { Empty = e };

    PreparedRequest Render(string body, params Variable[] vars)
    {
        var r = Req("https://api.shop.test/items", body);
        return Preparer.Prepare(Coll(r), r, Scopes(coll: vars.ToList()));
    }

    static string BodyText(PreparedRequest p) => p.Body is null ? "" : Encoding.UTF8.GetString(p.Body);
    static string Codes(PreparedRequest p) => string.Join(",", p.Problems.Select(x => x.Code));

    // ───────────── placeholders ─────────────

    [Fact]
    public void FindPlaceholders_innermost_and_untrimmed()
    {
        var p = VariableResolver.FindPlaceholders("a{{x}}b{{{y}}}c{{ z }}{{}}{{a{{b}}");
        Assert.Equal(["x", "y", " z ", "b"], p.Select(x => x.Name));
        Assert.Equal(1, p[0].Start);
        Assert.Equal(5, p[0].Length);
        Assert.Equal("{{y}}", "a{{x}}b{{{y}}}c{{ z }}{{}}{{a{{b}}".Substring(p[1].Start, p[1].Length));
        Assert.Empty(VariableResolver.FindPlaceholders("{ {x} }"));
        Assert.Empty(VariableResolver.FindPlaceholders(""));
    }

    // ───────────── JSON context ─────────────

    [Fact]
    public void Json_string_context_escapes_quote_backslash_controls_and_line_separators()
    {
        var nasty = "a\"b\\c\nd\re\tf\u0001g\u2028h\u2029i</script>é😀";
        var p = Render("""{"name":"{{v}}","pre":"x-{{v}}-y"}""", V("v", nasty));
        Assert.True(p.CanSend, Codes(p));
        var body = BodyText(p);
        Assert.Contains("\\u2028", body);
        Assert.Contains("\\u2029", body);
        Assert.DoesNotContain('\n', body);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(nasty, doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("x-" + nasty + "-y", doc.RootElement.GetProperty("pre").GetString());
        Assert.Equal("application/json; charset=utf-8", p.ContentType);
        Assert.Contains(p.Headers, h => h.Key == "Content-Type" && h.Value == "application/json; charset=utf-8");
        Assert.False(p.Body!.Length >= 3 && p.Body[0] == 0xEF && p.Body[1] == 0xBB, "no BOM");
    }

    [Fact]
    public void Json_string_value_cannot_inject_fields()
    {
        var p = Render("""{"name":"{{v}}","admin":false}""", V("v", "x\",\"admin\":true,\"y\":\""));
        Assert.True(p.CanSend);
        using var doc = JsonDocument.Parse(BodyText(p));
        Assert.False(doc.RootElement.GetProperty("admin").GetBoolean());
        Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
    }

    [Theory]
    [InlineData("1.50")]
    [InlineData("1e5")]
    [InlineData("-0")]
    [InlineData("0")]
    [InlineData("-12.5E-3")]
    [InlineData("12345678901234567890123")]
    public void Json_bare_number_is_inserted_verbatim(string n)
    {
        var p = Render("""{"qty": {{q}} }""", V("q", n, VarType.Number));
        Assert.True(p.CanSend, Codes(p));
        Assert.Equal($$"""{"qty": {{n}} }""", BodyText(p));
        using var doc = JsonDocument.Parse(BodyText(p));
        Assert.Equal(n, doc.RootElement.GetProperty("qty").GetRawText());
    }

    [Theory]
    [InlineData("007")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1,5")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("0x10")]
    [InlineData("1e")]
    public void Json_bare_number_rejects_anything_outside_the_json_grammar(string n)
    {
        var p = Render("""{"qty": {{q}}}""", V("q", n, VarType.Number));
        Assert.False(p.CanSend);
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.TypeMismatch && x.Variable == "q");
    }

    [Fact]
    public void Json_number_inside_quotes_is_a_string()
    {
        var p = Render("""{"code":"{{c}}"}""", V("c", "007", VarType.Number));
        Assert.True(p.CanSend);
        Assert.Equal("""{"code":"007"}""", BodyText(p));
    }

    [Fact]
    public void Json_bare_text_is_a_problem()
    {
        var p = Render("""{"name": {{n}}}""", V("n", "Bob"));
        var pr = Assert.Single(p.Problems);
        Assert.Equal(ProblemCode.BareTextValue, pr.Code);
        Assert.Contains("put quotes", pr.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(p.CanSend);
    }

    [Fact]
    public void Json_bare_text_that_looks_numeric_is_still_a_problem()
    {
        // a CSV column without a declared type is Text: "1.50" must not silently become a number
        var p = Render("""{"price": {{p}}}""", V("p", "1.50"));
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.BareTextValue);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", true)]
    [InlineData("True", false)]
    [InlineData("1", false)]
    [InlineData("yes", false)]
    [InlineData(" true", false)]
    public void Json_bare_boolean(string v, bool ok)
    {
        var p = Render("""{"active":{{b}}}""", V("b", v, VarType.Boolean));
        Assert.Equal(ok, p.CanSend);
        if (ok) Assert.Equal($$"""{"active":{{v}}}""", BodyText(p));
        else Assert.Contains(p.Problems, x => x.Code == ProblemCode.TypeMismatch);
    }

    [Fact]
    public void Json_bare_json_type()
    {
        var ok = Render("""{"tags":{{t}},"x":1}""", V("t", """["a", {"b": 1.50}]""", VarType.Json));
        Assert.True(ok.CanSend);
        Assert.Equal("""{"tags":["a", {"b": 1.50}],"x":1}""", BodyText(ok));

        var bad = Render("""{"tags":{{t}}}""", V("t", "{a:1}", VarType.Json));
        Assert.Contains(bad.Problems, x => x.Code == ProblemCode.TypeMismatch);

        var fragment = Render("""{"tags":{{t}}}""", V("t", "1, \"y\": 2", VarType.Json));
        Assert.Contains(fragment.Problems, x => x.Code == ProblemCode.TypeMismatch);

        var whole = Render("{{payload}}", V("payload", """{"a":1}""", VarType.Json));
        Assert.True(whole.CanSend, Codes(whole));
        Assert.Equal("""{"a":1}""", BodyText(whole));
    }

    [Fact]
    public void Json_empty_policies()
    {
        // Block (default)
        Assert.Contains(Render("""{"a":"{{v}}"}""", V("v", "")).Problems, x => x.Code == ProblemCode.EmptyValueBlocked);
        Assert.Contains(Render("""{"a":{{v}}}""", V("v", "", VarType.Number)).Problems, x => x.Code == ProblemCode.EmptyValueBlocked);
        Assert.Contains(Render("""{"a":"{{v}}"}""", V("v", null)).Problems, x => x.Code == ProblemCode.EmptyValueBlocked);
        // EmptyString
        Assert.Equal("""{"a":"","b":""}""", BodyText(Render("""{"a":"{{v}}","b":{{v}}}""", V("v", "", VarType.Number, EmptyPolicy.EmptyString))));
        Assert.Equal("""{"a":"pre-"}""", BodyText(Render("""{"a":"pre-{{v}}"}""", V("v", null, VarType.Text, EmptyPolicy.EmptyString))));
        // Null
        Assert.Equal("""{"a":null}""", BodyText(Render("""{"a":{{v}}}""", V("v", "", VarType.Number, EmptyPolicy.Null))));
        Assert.Equal("""{"a":null}""", BodyText(Render("""{"a":{{v}}}""", V("v", null, VarType.Text, EmptyPolicy.Null))));
        var inStr = Render("""{"a":"{{v}}"}""", V("v", null, VarType.Text, EmptyPolicy.Null));
        Assert.Contains(inStr.Problems, x => x.Code == ProblemCode.NullInsideString);
        Assert.False(inStr.CanSend);
    }

    [Theory]
    [InlineData("""{"a": 1{{v}}}""")]
    [InlineData("""{"a": {{v}}0}""")]
    [InlineData("""{"a": -{{v}}}""")]
    [InlineData("""{"a": {{v}}{{v}}}""")]
    [InlineData("""{"a": "x" {{v}}}""")]
    public void Json_bare_placeholder_must_be_a_whole_value(string template)
    {
        // "1" + "0" would silently become 10
        var p = Render(template, V("v", "0", VarType.Number));
        Assert.False(p.CanSend);
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.InvalidJsonBody);
    }

    [Fact]
    public void Json_placeholder_after_backslash_in_string_is_refused()
    {
        var p = Render("""{"a":"\{{v}}"}""", V("v", "n"));
        Assert.False(p.CanSend);
        // escaped backslash before a placeholder is fine
        var ok = Render("""{"a":"\\{{v}}"}""", V("v", "n"));
        Assert.True(ok.CanSend, Codes(ok));
        Assert.Equal("\\n", JsonDocument.Parse(BodyText(ok)).RootElement.GetProperty("a").GetString());
    }

    [Fact]
    public void Json_rendered_body_must_parse()
    {
        var r = Req("https://api.shop.test/x", """{"a": "{{v}}",}""", lang: "json");
        var p = Preparer.Prepare(Coll(r), r, Scopes(coll: [V("v", "1")]));
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.InvalidJsonBody);
        Assert.False(p.CanSend);
    }

    [Fact]
    public void Json_is_detected_by_content_type_or_by_parsing()
    {
        // language text but Content-Type json -> JSON rules apply
        var r = Req("https://api.shop.test/x", """{"n": {{n}}}""", lang: "text", headers: [("Content-Type", "application/vnd.api+json")]);
        var p = Preparer.Prepare(Coll(r), r, Scopes(coll: [V("n", "x")]));
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.BareTextValue);
        Assert.Equal("application/vnd.api+json", p.ContentType);

        // no language, parses as JSON with placeholders -> JSON rules (escape inside strings)
        var r2 = Req("https://api.shop.test/x", """{"s": "{{n}}"}""", lang: null);
        var p2 = Preparer.Prepare(Coll(r2), r2, Scopes(coll: [V("n", "a\"b")]));
        Assert.True(p2.CanSend);
        Assert.Equal("""{"s": "a\"b"}""", BodyText(p2));
        Assert.Equal("application/json; charset=utf-8", p2.ContentType);

        // explicit text language: inserted as-is
        var r3 = Req("https://api.shop.test/x", "Hello {{n}}", lang: "text");
        var p3 = Preparer.Prepare(Coll(r3), r3, Scopes(coll: [V("n", "a\"b")]));
        Assert.True(p3.CanSend);
        Assert.Equal("Hello a\"b", BodyText(p3));
        Assert.Equal("text/plain; charset=utf-8", p3.ContentType);
    }

    // ───────────── fuzz: JSON-with-placeholders tokenizer ─────────────

    abstract record Node;
    sealed record ObjNode(List<(string Key, Node Value)> Props) : Node;
    sealed record ArrNode(List<Node> Items) : Node;
    sealed record StrNode(string Expected) : Node;
    sealed record RawNode(string ExpectedRaw) : Node;

    sealed class Gen(Random rnd)
    {
        public readonly List<Variable> Vars = new();
        static readonly string[] Pool = ["a", "Z", " ", "\"", "\\", "\n", "\r", "\t", "\u0000", "\u001f", "\u2028", "\u2029", "/", "'", "}", "}}", ":", ",", "[", "]", "é", "😀", "\u200d", "1.50", "007", "{"];
        static readonly string[] Numbers = ["0", "-0", "1.50", "1e5", "-12.5E-3", "12345678901234567890", "3.14159265358979323846264338327950288"];

        string RandText(int max, bool allowOpenBrace)
        {
            var sb = new StringBuilder();
            int n = rnd.Next(0, max);
            for (int i = 0; i < n; i++)
            {
                var piece = Pool[rnd.Next(Pool.Length)];
                if (!allowOpenBrace && piece.Contains('{')) continue;
                sb.Append(piece);
            }
            var s = sb.ToString();
            while (s.Contains("{{")) s = s.Replace("{{", "{a");
            return s;
        }

        string Ws() => rnd.Next(4) switch { 0 => "", 1 => " ", 2 => "\n  ", _ => "\t" };

        string NewVar(string? value, VarType type, EmptyPolicy empty = EmptyPolicy.Block)
        {
            var name = "v" + Vars.Count + (rnd.Next(3) == 0 ? " sp" : "");
            Vars.Add(new Variable(name, value, type) { Empty = empty });
            return "{{" + name + "}}";
        }

        public (string Template, Node Expected) Value(int depth)
        {
            int pick = rnd.Next(depth >= 3 ? 7 : 9);
            switch (pick)
            {
                case 0: // literal string
                {
                    var t = RandText(4, true);
                    return (JsonSerializer.Serialize(t), new StrNode(t));
                }
                case 1: // placeholder inside a string, with literal prefix/suffix
                {
                    var pre = RandText(3, true);
                    var suf = RandText(3, false);
                    var val = RandText(6, false);
                    // a value must not complete a "{{" with the literal prefix
                    var empty = val.Length == 0 ? EmptyPolicy.EmptyString : EmptyPolicy.Block;
                    var preJ = JsonSerializer.Serialize(pre)[1..^1];
                    var sufJ = JsonSerializer.Serialize(suf)[1..^1];
                    if (preJ.EndsWith('{') && val.StartsWith('{')) val = "x" + val;
                    var ph = NewVar(val, (VarType)rnd.Next(4), empty);
                    return ("\"" + preJ + ph + sufJ + "\"", new StrNode(pre + val + suf));
                }
                case 2: // bare number
                {
                    var n = Numbers[rnd.Next(Numbers.Length)];
                    return (NewVar(n, VarType.Number), new RawNode(n));
                }
                case 3: // bare boolean
                {
                    var b = rnd.Next(2) == 0 ? "true" : "false";
                    return (NewVar(b, VarType.Boolean), new RawNode(b));
                }
                case 4: // bare empty with Null / EmptyString policy
                {
                    if (rnd.Next(2) == 0) return (NewVar(rnd.Next(2) == 0 ? "" : null, VarType.Number, EmptyPolicy.Null), new RawNode("null"));
                    return (NewVar("", VarType.Text, EmptyPolicy.EmptyString), new StrNode(""));
                }
                case 5: // bare Json value
                {
                    var t = RandText(4, false);
                    var json = JsonSerializer.Serialize(new object[] { t, 1.5m, new Dictionary<string, string> { ["k"] = t } });
                    return (NewVar(json, VarType.Json), new RawNode(json));
                }
                case 6: // literal number / bool / null
                {
                    var lit = new[] { "1.50", "true", "null", "-3e-2", "false" }[rnd.Next(5)];
                    return (lit, new RawNode(lit));
                }
                case 7: // object
                {
                    int n = rnd.Next(0, 4);
                    var props = new List<(string, Node)>();
                    var sb = new StringBuilder("{" + Ws());
                    for (int i = 0; i < n; i++)
                    {
                        if (i > 0) sb.Append(Ws() + "," + Ws());
                        var key = "k" + i + RandText(2, true);
                        var (t, node) = Value(depth + 1);
                        sb.Append(JsonSerializer.Serialize(key)).Append(Ws()).Append(':').Append(Ws()).Append(t);
                        props.Add((key, node));
                    }
                    sb.Append(Ws() + "}");
                    return (sb.ToString(), new ObjNode(props));
                }
                default: // array
                {
                    int n = rnd.Next(0, 4);
                    var items = new List<Node>();
                    var sb = new StringBuilder("[" + Ws());
                    for (int i = 0; i < n; i++)
                    {
                        if (i > 0) sb.Append(Ws() + "," + Ws());
                        var (t, node) = Value(depth + 1);
                        sb.Append(t);
                        items.Add(node);
                    }
                    sb.Append(Ws() + "]");
                    return (sb.ToString(), new ArrNode(items));
                }
            }
        }
    }

    static void AssertMatches(Node expected, JsonElement actual, string path)
    {
        switch (expected)
        {
            case StrNode s:
                Assert.True(actual.ValueKind == JsonValueKind.String, $"{path}: expected string, got {actual.ValueKind}");
                Assert.Equal(s.Expected, actual.GetString());
                break;
            case RawNode r:
                Assert.Equal(r.ExpectedRaw, actual.GetRawText());
                break;
            case ArrNode a:
                Assert.Equal(JsonValueKind.Array, actual.ValueKind);
                var items = actual.EnumerateArray().ToList();
                Assert.Equal(a.Items.Count, items.Count);
                for (int i = 0; i < items.Count; i++) AssertMatches(a.Items[i], items[i], $"{path}[{i}]");
                break;
            case ObjNode o:
                Assert.Equal(JsonValueKind.Object, actual.ValueKind);
                var props = actual.EnumerateObject().ToList();
                Assert.Equal(o.Props.Count, props.Count);
                for (int i = 0; i < props.Count; i++)
                {
                    Assert.Equal(o.Props[i].Key, props[i].Name);
                    AssertMatches(o.Props[i].Value, props[i].Value, $"{path}.{o.Props[i].Key}");
                }
                break;
        }
    }

    [Fact]
    public void Fuzz_json_templates_always_render_to_valid_json_with_exact_values()
    {
        var rnd = new Random(20261223);
        int placeholders = 0;
        for (int iter = 0; iter < 500; iter++)
        {
            var gen = new Gen(rnd);
            // top level is an object or array most of the time, sometimes a bare value
            var v = gen.Value(0);
            if (iter % 10 != 0 && v.Expected is not (ObjNode or ArrNode)) v = WrapObject(v);
            var (template, expected) = v;
            placeholders += gen.Vars.Count;
            var r = Req("https://api.shop.test/x", template, lang: iter % 3 == 0 ? null : "json");
            var p = Preparer.Prepare(Coll(r), r, Scopes(coll: gen.Vars));
            Assert.True(p.Problems.Count == 0, $"iter {iter}: {Codes(p)} {string.Join(" | ", p.Problems.Select(x => x.Message))}\n{template}");
            var body = BodyText(p);
            using var doc = JsonDocument.Parse(body);
            AssertMatches(expected, doc.RootElement, "$");
        }
        Assert.True(placeholders > 300, $"only {placeholders} placeholders generated");

        static (string, Node) WrapObject((string Template, Node Expected) v) =>
            ("{\"root\": " + v.Template + "}", new ObjNode([("root", v.Expected)]));
    }

    [Fact]
    public void Fuzz_bare_text_never_renders()
    {
        var rnd = new Random(7);
        for (int i = 0; i < 200; i++)
        {
            var value = new string(Enumerable.Range(0, rnd.Next(1, 8)).Select(_ => "ab1.0\"{}[], "[rnd.Next(12)]).ToArray());
            var p = Render("""{"a": {{v}}}""", V("v", value));
            Assert.False(p.CanSend);
        }
    }

    // ───────────── URL ─────────────

    [Fact]
    public void Url_path_and_query_values_are_percent_encoded()
    {
        var r = Req("{{baseUrl}}/items/{{code}}/x?q={{q}}&lit=1", method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes(
            data: [V("code", "a/b c?d#e%"), V("q", "x&admin=true +é")],
            env: [V("baseUrl", "https://api.shop.test/v1")]));
        Assert.True(p.CanSend, Codes(p));
        Assert.Equal("https://api.shop.test/v1/items/a%2Fb%20c%3Fd%23e%25/x?q=x%26admin%3Dtrue%20%2B%C3%A9&lit=1", p.Uri!.AbsoluteUri);
        Assert.Equal("/v1/items/a%2Fb%20c%3Fd%23e%25/x", p.Uri.AbsolutePath);
        Assert.Equal("api.shop.test", p.Host);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    public void Url_dot_segments_from_values_are_refused(string v)
    {
        var r = Req("https://api.shop.test/items/{{id}}/delete", method: "POST");
        var p = Preparer.Prepare(Coll(r), r, Scopes(data: [V("id", v)]));
        Assert.False(p.CanSend);
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.InvalidUrl);
    }

    [Theory]
    [InlineData("{{baseUrl}}/items")]
    [InlineData("https://{{baseUrl}}/items")]
    [InlineData("https://api.{{baseUrl}}/items")]
    [InlineData("https://api.shop.test:{{baseUrl}}/items")]
    public void Url_host_from_data_column_is_refused(string url)
    {
        var r = Req(url, method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes(
            data: [V("baseUrl", "evil.test")],
            env: [V("baseUrl", "https://api.shop.test")]));
        Assert.False(p.CanSend);
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.HostFromDataColumn && x.Variable == "baseUrl");
    }

    [Fact]
    public void Url_host_from_environment_or_collection_is_allowed()
    {
        var r = Req("https://{{tenant}}.shop.test/items", method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes(env: [V("tenant", "acme")]));
        Assert.True(p.CanSend);
        Assert.Equal("acme.shop.test", p.Host);

        var r2 = Req("{{base}}{{path}}", method: "GET");
        var p2 = Preparer.Prepare(Coll(r2), r2, Scopes(data: [V("path", "/x")], coll: [V("base", "https://api.shop.test")]));
        Assert.Contains(p2.Problems, x => x.Code == ProblemCode.HostFromDataColumn); // data right after host could change it
    }

    [Theory]
    [InlineData("api.shop.test/items")]
    [InlineData("ftp://api.shop.test/items")]
    [InlineData("/items")]
    [InlineData("")]
    [InlineData("http:/api.shop.test")]
    [InlineData("https://api.shop.test/a\nb")]
    public void Url_must_be_absolute_http(string url)
    {
        var r = Req(url, method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes());
        Assert.False(p.CanSend);
        Assert.Null(p.Uri);
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.InvalidUrl);
    }

    [Fact]
    public void Url_empty_value_follows_policy()
    {
        var r = Req("https://api.shop.test/items?x={{v}}", method: "GET");
        Assert.Contains(Preparer.Prepare(Coll(r), r, Scopes(data: [V("v", "")])).Problems, x => x.Code == ProblemCode.EmptyValueBlocked);
        var ok = Preparer.Prepare(Coll(r), r, Scopes(data: [V("v", "", e: EmptyPolicy.EmptyString)]));
        Assert.True(ok.CanSend);
        Assert.EndsWith("?x=", ok.Uri!.AbsoluteUri);
    }

    // ───────────── headers ─────────────

    [Theory]
    [InlineData("a\r\nX-Admin: true")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a\0b")]
    [InlineData("a\u0007b")]
    [InlineData("José")]
    public void Header_values_with_cr_lf_nul_control_or_non_ascii_are_refused(string value)
    {
        var r = Req("https://api.shop.test/x", method: "GET", headers: [("X-Name", "{{v}}")]);
        var p = Preparer.Prepare(Coll(r), r, Scopes(data: [V("v", value)]));
        Assert.False(p.CanSend);
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.HeaderInvalidCharacter && x.Detail == "X-Name");
    }

    [Fact]
    public void Headers_host_and_content_length_are_dropped_disabled_ignored_and_names_checked()
    {
        var r = Req("https://api.shop.test/x", "{}", headers: [("Host", "evil.test"), ("Content-Length", "5"), ("X-Ok", "1\t2")]);
        r.Headers.Add(new KeyValueItem("X-Off", "{{missing}}", enabled: false));
        var p = Preparer.Prepare(Coll(r), r, Scopes());
        Assert.True(p.CanSend, Codes(p));
        Assert.DoesNotContain(p.Headers, h => h.Key is "Host" or "Content-Length" or "X-Off");
        Assert.Contains(p.Headers, h => h.Key == "X-Ok" && h.Value == "1\t2");
        Assert.Equal(2, p.Warnings.Count);

        var bad = Req("https://api.shop.test/x", method: "GET", headers: [("Bad Name", "1")]);
        Assert.Contains(Preparer.Prepare(Coll(bad), bad, Scopes()).Problems, x => x.Code == ProblemCode.InvalidHeaderName);
    }

    // ───────────── leftovers / unresolved ─────────────

    [Fact]
    public void Unresolved_and_leftover_placeholders_block()
    {
        var r = Req("https://api.shop.test/{{missing}}", method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes());
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.UnresolvedVariable && x.Variable == "missing");
        Assert.False(p.CanSend);

        var empty = Render("""{"a":"{{}}"}""");
        Assert.Contains(empty.Problems, x => x.Code == ProblemCode.LeftoverPlaceholder);

        var half = Req("https://api.shop.test/x", method: "GET", headers: [("X-A", "{{abc")]);
        Assert.Contains(Preparer.Prepare(Coll(half), half, Scopes()).Problems, x => x.Code == ProblemCode.LeftoverPlaceholder);

        var close = Req("https://api.shop.test/x}}", method: "GET");
        Assert.Contains(Preparer.Prepare(Coll(close), close, Scopes()).Problems, x => x.Code == ProblemCode.LeftoverPlaceholder);

        // a value that itself contains a placeholder is not resolved again, and blocks
        var inner = Render("""{"a":"{{v}}"}""", V("v", "{{other}}"));
        Assert.Contains(inner.Problems, x => x.Code == ProblemCode.LeftoverPlaceholder);
        Assert.False(inner.CanSend);

        // nested JSON objects end in "}}" and are fine
        var nested = Render("""{"a":{"b":{{v}}}}""", V("v", "1", VarType.Number));
        Assert.True(nested.CanSend, Codes(nested));
    }

    [Fact]
    public void Unknown_dynamic_variable_is_a_problem()
    {
        var p = Render("""{"a":"{{$randomEmail}}"}""");
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.UnknownDynamicVariable);
    }

    // ───────────── dynamic variables ─────────────

    [Fact]
    public void Dynamic_values_are_generated_once_per_row_and_reused_when_passed_back()
    {
        var r = Req("https://api.shop.test/items/{{$guid}}?t={{$timestamp}}", """{"id":"{{$guid}}","again":"{{$guid}}","n":"{{$randomInt}}","at":"{{$isoTimestamp}}"}""");
        var c = Coll(r);
        var p1 = Preparer.Prepare(c, r, Scopes());
        Assert.True(p1.CanSend, Codes(p1));
        var guid = p1.Dynamic["$guid"];
        Assert.True(Guid.TryParse(guid, out _));
        using (var doc = JsonDocument.Parse(BodyText(p1)))
        {
            Assert.Equal(guid, doc.RootElement.GetProperty("id").GetString());
            Assert.Equal(guid, doc.RootElement.GetProperty("again").GetString());
            Assert.Equal("2026-12-01T10:20:30.456Z", doc.RootElement.GetProperty("at").GetString());
            var n = int.Parse(doc.RootElement.GetProperty("n").GetString()!);
            Assert.InRange(n, 0, 1000);
        }
        Assert.Contains(guid, p1.Uri!.AbsoluteUri);
        Assert.Equal(new DateTimeOffset(T0).ToUnixTimeSeconds().ToString(), p1.Dynamic["$timestamp"]);
        Assert.Equal(4, p1.Dynamic.Count);

        var p2 = Preparer.Prepare(c, r, Scopes());
        Assert.NotEqual(guid, p2.Dynamic["$guid"]); // new row, new values
        Assert.NotEqual(p1.RequestHash, p2.RequestHash);

        _clock.UtcNow = T0.AddHours(5); // a resend later reuses the journaled values
        var again = Preparer.Prepare(c, r, Scopes(), p1.Dynamic);
        Assert.Equal(p1.RequestHash, again.RequestHash);
        Assert.Equal(BodyText(p1), BodyText(again));
        Assert.Equal(p1.Dynamic, again.Dynamic);
    }

    // ───────────── precedence / scopes ─────────────

    [Fact]
    public void Precedence_is_data_then_environment_then_collection_then_global_and_disabled_are_ignored()
    {
        var r = Req("https://api.shop.test/x?a={{a}}&b={{b}}&c={{c}}&d={{d}}", method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes(
            data: [V("a", "data")],
            env: [V("a", "env"), V("b", "env"), new Variable("c", "env-off") { Enabled = false }],
            coll: [V("a", "coll"), V("b", "coll"), V("c", "coll"), V("d", "coll")],
            glob: [V("a", "glob"), V("b", "glob"), V("c", "glob"), V("d", "glob")]));
        Assert.True(p.CanSend, Codes(p));
        Assert.EndsWith("?a=data&b=env&c=coll&d=coll", p.Uri!.AbsoluteUri);

        var resolver = new VariableResolver(Scopes(glob: [V("g", "1")]), _secrets, _clock);
        Assert.Equal(VariableScope.Global, resolver.Peek("g")!.Scope);
        Assert.Null(resolver.Peek("G")); // case-sensitive
    }

    [Fact]
    public void Conflicting_duplicate_definitions_in_one_scope_are_refused()
    {
        var r = Req("https://api.shop.test/x?a={{a}}", method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes(env: [V("a", "1"), V("a", "2")]));
        Assert.False(p.CanSend);
        var same = Preparer.Prepare(Coll(r), r, Scopes(env: [V("a", "1"), V("a", "1")]));
        Assert.True(same.CanSend);
    }

    [Fact]
    public void Required_variable_without_value_blocks()
    {
        var r = Req("https://api.shop.test/x", method: "GET");
        var p = Preparer.Prepare(Coll(r), r, Scopes(env: [new Variable("tenant", "") { Required = true }]));
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.RequiredMissing && x.Variable == "tenant");
    }

    [Fact]
    public void DataVariables_follow_mapping_and_declared_types()
    {
        var file = DataFileReader.Read(Encoding.UTF8.GetBytes("""[{"qty": 1.50, "code": "007", "price": "2.0", "n": null}]"""), "d.json");
        var declared = Scopes(coll: [new Variable("price", "", VarType.Number) { Empty = EmptyPolicy.Null, Required = true }]);
        var vars = VariableResolver.DataVariables(file.Rows[0], [new ColumnMapping { Column = "code", Variable = "productCode", Type = VarType.Text }], declared);
        var qty = vars.Single(v => v.Key == "qty");
        Assert.Equal(VarType.Number, qty.Type); // from the JSON cell kind
        Assert.Equal("1.50", qty.Value);
        Assert.Equal("007", vars.Single(v => v.Key == "productCode").Value);
        Assert.DoesNotContain(vars, v => v.Key == "code");
        var price = vars.Single(v => v.Key == "price");
        Assert.Equal(VarType.Number, price.Type);
        Assert.Equal(EmptyPolicy.Null, price.Empty);
        Assert.True(price.Required);
        Assert.Null(vars.Single(v => v.Key == "n").Value);
    }

    // ───────────── secrets / auth / redaction ─────────────

    [Fact]
    public void Secrets_are_resolved_from_the_store_and_masked_by_Redacted()
    {
        var envId = Guid.NewGuid();
        var store = SecretRefs.NameFor(envId, "apiKey");
        _secrets.Set(store, "S3cr3t-Value");
        var r = Req("https://api.shop.test/x?k={{apiKey}}", """{"key":"{{apiKey}}"}""", headers: [("X-Key", "{{apiKey}}")]);
        var env = new List<Variable> { new("apiKey", SecretRefs.MakeRef(store)) { Secret = true } };
        var p = Preparer.Prepare(Coll(r), r, Scopes(env: env));
        Assert.True(p.CanSend, Codes(p));
        Assert.Contains("S3cr3t-Value", BodyText(p));
        Assert.Contains("S3cr3t-Value", p.SecretValues);
        var red = p.Redacted();
        var json = RunJson.Serialize(red);
        Assert.DoesNotContain("S3cr3t", json);
        Assert.Contains(Redaction.Mask, red.Url);
        Assert.Equal(Redaction.Mask, red.Headers.Single(h => h.Key == "X-Key").Value);
        Assert.Equal(p.RequestHash, red.RequestHash);

        _secrets.Delete(store);
        var missing = Preparer.Prepare(Coll(r), r, Scopes(env: env));
        Assert.Contains(missing.Problems, x => x.Code == ProblemCode.MissingSecret);
        Assert.DoesNotContain(missing.Problems, x => x.Message.Contains("secret-ref:"));
    }

    [Fact]
    public void Bearer_basic_and_apikey_auth_are_rendered_inherited_and_masked()
    {
        _secrets.Set("tok", "tok-123456");
        var r = Req("https://api.shop.test/x", method: "GET");
        var folder = new CollectionFolder { Name = "F", Items = { r }, Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "{{token}}" } } };
        var c = new RunCollection
        {
            Items = { folder },
            Auth = new AuthSpec { Type = AuthType.Basic, Values = { [AuthSpec.Username] = "u", [AuthSpec.Password] = "p" } },
        };
        r.Auth = new AuthSpec { Type = AuthType.Inherit };
        var env = new List<Variable> { new("token", SecretRefs.MakeRef("tok")) { Secret = true } };
        var p = Preparer.Prepare(c, r, Scopes(env: env));
        Assert.True(p.CanSend, Codes(p));
        Assert.Contains(p.Headers, h => h.Key == "Authorization" && h.Value == "Bearer tok-123456");
        Assert.DoesNotContain("tok-123456", RunJson.Serialize(p.Redacted()));

        folder.Auth = null; // collection Basic
        var b = Preparer.Prepare(c, r, Scopes());
        Assert.Contains(b.Headers, h => h.Key == "Authorization" && h.Value == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("u:p")));

        r.Auth = new AuthSpec { Type = AuthType.ApiKey, Values = { [AuthSpec.Key] = "api_key", [AuthSpec.Value] = "{{token}}", [AuthSpec.In] = "query" } };
        var q = Preparer.Prepare(c, r, Scopes(env: env));
        Assert.True(q.CanSend, Codes(q));
        Assert.EndsWith("?api_key=tok-123456", q.Uri!.AbsoluteUri);
        Assert.DoesNotContain("tok-123456", RunJson.Serialize(q.Redacted()));

        r.Auth = new AuthSpec { Type = AuthType.ApiKey, Values = { [AuthSpec.Key] = "X-Api-Key", [AuthSpec.Value] = "literal-key-value" } };
        var h = Preparer.Prepare(c, r, Scopes());
        Assert.Contains(h.Headers, x => x.Key == "X-Api-Key" && x.Value == "literal-key-value");
        Assert.DoesNotContain("literal-key-value", RunJson.Serialize(h.Redacted())); // auth values are always masked

        r.Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "" } };
        Assert.False(Preparer.Prepare(c, r, Scopes()).CanSend);
    }

    [Fact]
    public void Auth_header_conflicting_with_explicit_header_is_refused()
    {
        var r = Req("https://api.shop.test/x", method: "GET", headers: [("Authorization", "Bearer other")]);
        r.Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "abc" } };
        var p = Preparer.Prepare(Coll(r), r, Scopes());
        Assert.False(p.CanSend);
    }

    // ───────────── other bodies / method ─────────────

    [Fact]
    public void UrlEncoded_body_is_form_encoded_and_formdata_is_unsupported()
    {
        var r = Req("https://api.shop.test/x");
        r.Body = new RequestBody { Mode = BodyMode.UrlEncoded, Fields = { new("name", "{{n}}"), new("off", "x", enabled: false), new("k y", "1") } };
        var p = Preparer.Prepare(Coll(r), r, Scopes(data: [V("n", "a b&c=d+é")]));
        Assert.True(p.CanSend, Codes(p));
        Assert.Equal("name=a+b%26c%3Dd%2B%C3%A9&k+y=1", BodyText(p));
        Assert.Equal("application/x-www-form-urlencoded", p.ContentType);

        r.Body = new RequestBody { Mode = BodyMode.FormData, Fields = { new("a", "1") } };
        Assert.Contains(Preparer.Prepare(Coll(r), r, Scopes()).Problems, x => x.Code == ProblemCode.UnsupportedBody);
    }

    [Fact]
    public void Method_is_validated_and_upper_cased()
    {
        var r = Req("https://api.shop.test/x", method: " post ");
        Assert.Equal("POST", Preparer.Prepare(Coll(r), r, Scopes()).Method);
        r.Method = "PO ST";
        Assert.Contains(Preparer.Prepare(Coll(r), r, Scopes()).Problems, x => x.Code == ProblemCode.InvalidMethod);
        r.Method = "";
        Assert.Contains(Preparer.Prepare(Coll(r), r, Scopes()).Problems, x => x.Code == ProblemCode.InvalidMethod);
    }

    [Fact]
    public void Request_hash_is_stable_and_sensitive_to_values()
    {
        var r = Req("https://api.shop.test/x/{{c}}", """{"c":"{{c}}"}""");
        var a = Preparer.Prepare(Coll(r), r, Scopes(data: [V("c", "A1")]));
        var b = Preparer.Prepare(Coll(r), r, Scopes(data: [V("c", "A1")]));
        var c = Preparer.Prepare(Coll(r), r, Scopes(data: [V("c", "A2")]));
        Assert.Equal(a.RequestHash, b.RequestHash);
        Assert.NotEqual(a.RequestHash, c.RequestHash);
        Assert.Equal(64, a.RequestHash.Length);
    }

    // ───────────── edits ─────────────

    [Fact]
    public void Row_override_body_and_headers_are_validated()
    {
        var r = Req("https://api.shop.test/x", """{"a":"{{v}}"}""", headers: [("X-Key", "{{key}}")]);
        var c = Coll(r);
        var s = Scopes(data: [V("v", "1")], env: [V("key", "k-1")]);

        var edited = Preparer.Prepare(c, r, s, edit: new RowOverride { Body = """{"a":"edited {{not substituted}}"}""" });
        Assert.Contains(edited.Problems, x => x.Code == ProblemCode.LeftoverPlaceholder);

        var ok = Preparer.Prepare(c, r, s, edit: new RowOverride { Body = """{"a":"edited"}""" });
        Assert.True(ok.CanSend, Codes(ok));
        Assert.Equal("""{"a":"edited"}""", BodyText(ok));

        var badJson = Preparer.Prepare(c, r, s, edit: new RowOverride { Body = "{\"a\":\"" });
        Assert.Contains(badJson.Problems, x => x.Code == ProblemCode.InvalidJsonBody);

        var masked = Preparer.Prepare(c, r, s, edit: new RowOverride { Body = $$"""{"a":"{{Redaction.Mask}}"}""" });
        Assert.False(masked.CanSend); // the user copied a masked preview: never send the mask

        var keep = Preparer.Prepare(c, r, s, edit: new RowOverride { Headers = [new("X-Key", Redaction.Mask), new("X-New", "n")] });
        Assert.True(keep.CanSend, Codes(keep));
        Assert.Contains(keep.Headers, h => h.Key == "X-Key" && h.Value == "k-1");
        Assert.Contains(keep.Headers, h => h.Key == "X-New");

        var partMask = Preparer.Prepare(c, r, s, edit: new RowOverride { Headers = [new("X-Key", "Bearer " + Redaction.Mask)] });
        Assert.False(partMask.CanSend);

        var crlf = Preparer.Prepare(c, r, s, edit: new RowOverride { Headers = [new("X-A", "a\r\nb")] });
        Assert.Contains(crlf.Problems, x => x.Code == ProblemCode.HeaderInvalidCharacter);
    }

    // ───────────── PrepareRow ─────────────

    static RunPlan Plan(string csv, RequestItem r, RunEnvironment? env = null, string fileName = "d.csv")
    {
        var c = Coll(r);
        return new RunPlan
        {
            Collection = c,
            RequestId = r.Id,
            Environment = env ?? new RunEnvironment { Name = "Prod", Variables = { V("baseUrl", "https://api.shop.test") } },
            DataFile = DataFileReader.Read(Encoding.UTF8.GetBytes(csv), fileName),
        };
    }

    static RequestItem ItemReq() => Req("{{baseUrl}}/items/{{code}}", """{"code":"{{code}}","qty":{{qty}}}""");

    [Fact]
    public void PrepareRow_uses_plan_scopes_overrides_and_row_errors()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\n007,1.50\nB2,2\nC3\n", r);
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        var prep = Preparer;

        var p1 = prep.PrepareRow(plan, plan.DataFile.Rows[0]);
        Assert.True(p1.CanSend, Codes(p1));
        Assert.Equal(1, p1.Row);
        Assert.Equal("""{"code":"007","qty":1.50}""", BodyText(p1));
        Assert.Equal("https://api.shop.test/items/007", p1.Uri!.AbsoluteUri);

        plan.RowOverrides[2] = new RowOverride { Body = """{"code":"B2","qty":3}""" };
        Assert.Equal("""{"code":"B2","qty":3}""", BodyText(prep.PrepareRow(plan, plan.DataFile.Rows[1])));

        var ragged = prep.PrepareRow(plan, plan.DataFile.Rows[2]);
        Assert.Contains(ragged.Problems, x => x.Code == ProblemCode.DataRowError);
        Assert.False(ragged.CanSend);
    }

    // ───────────── Preflight ─────────────

    static Preflight NewPreflight(RequestPreparer p, RunLedger? ledger = null) => new(p, ledger);

    /// <summary>A real ledger file in a fresh temp folder holding <paramref name="entries"/>.</summary>
    static RunLedger LedgerWith(params LedgerEntry[] entries)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-render-ledger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var ledger = RunLedger.ForDataDir(dir);
        foreach (var e in entries) Assert.True(ledger.Append(e).Ok);
        return ledger;
    }

    [Fact]
    public void An_ignored_column_fills_no_variable_so_another_column_can_take_its_name()
    {
        var plan = Plan("code,real,qty\nA1,R1,1\nA2,R2,2\n", ItemReq());
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        plan.Mapping.Add(new ColumnMapping { Column = "real", Variable = "code" });
        // both columns would fill {{code}}: refused, never guessed
        Assert.All(NewPreflight(Preparer).Check(plan).Rows, r => Assert.Equal(RowCheckStatus.Blocked, r.Status));

        plan.Mapping.Add(new ColumnMapping { Column = "code", Ignore = true });
        var rep = NewPreflight(Preparer).Check(plan);
        Assert.Empty(rep.PlanErrors);
        Assert.Equal(2, rep.ReadyCount);
        Assert.Equal("""{"code":"R1","qty":1}""", BodyText(rep.Rows[0].Request!));
        Assert.DoesNotContain(rep.Warnings, w => w.Contains("set to not used"));

        // ignored and filled by nothing else: blocked when undefined, and the check says why
        plan.Mapping.RemoveAll(m => m.Column == "real");
        rep = NewPreflight(Preparer).Check(plan);
        Assert.Equal(0, rep.ReadyCount);
        Assert.Contains(rep.Warnings, w => w.Contains("\"code\" is set to not used"));
        Assert.True(RunJson.Clone(plan.Mapping).Single(m => m.Column == "code").Ignore);
    }

    [Fact]
    public void An_excluded_row_keeps_the_reason_it_was_left_out_and_is_never_included_by_it()
    {
        var plan = Plan("code,qty\nA1,1\nA2,2\nA3,3\n", ItemReq());
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        plan.RowsIncluded = [1];
        plan.ExcludedReasons = new() { [1] = "ignored, this row is included", [2] = "Blocked: qty is wrong" };
        var rep = NewPreflight(Preparer).Check(RunEngine.Freeze(plan));
        Assert.Equal(RowCheckStatus.Ready, rep.Row(1)!.Status);
        Assert.Empty(rep.Row(1)!.Reasons);
        Assert.Equal(RowCheckStatus.Skipped, rep.Row(2)!.Status);
        Assert.Equal(["Blocked: qty is wrong"], rep.Row(2)!.Reasons);
        Assert.Equal(["excluded"], rep.Row(3)!.Reasons);
    }

    [Fact]
    public void Preflight_statuses_ready_blocked_skipped_and_duplicate_keys()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\nA1,1\nA2,x\nA1,3\nA4,4\nA5,5\n1.23E+15,6\n,7\n", r);
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        plan.BusinessKeyColumns.Add("code");
        plan.RowsIncluded = [1, 2, 3, 4, 6, 7];
        var rep = NewPreflight(Preparer).Check(plan);

        Assert.Empty(rep.PlanErrors);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(1)!.Status);
        Assert.Equal(RowCheckStatus.Blocked, rep.Row(2)!.Status); // "x" is not a number
        Assert.Contains(rep.Row(2)!.Problems, x => x.Code == ProblemCode.TypeMismatch);
        Assert.Equal(RowCheckStatus.Skipped, rep.Row(3)!.Status);
        Assert.Contains("duplicate key of row 1", rep.Row(3)!.Reasons[0]);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(4)!.Status);
        Assert.Equal(RowCheckStatus.Skipped, rep.Row(5)!.Status);
        Assert.Equal("excluded", rep.Row(5)!.Reasons[0]);
        Assert.Equal(RowCheckStatus.Blocked, rep.Row(6)!.Status); // Excel-damaged code in a Text column
        Assert.Contains(rep.Row(6)!.Problems, x => x.Code == ProblemCode.CellError);
        Assert.Equal(RowCheckStatus.Blocked, rep.Row(7)!.Status); // empty business key
        Assert.Equal(2, rep.ReadyCount);
        Assert.Equal(3, rep.BlockedCount);
        Assert.Equal(2, rep.SkippedCount);
        Assert.Equal("api.shop.test", rep.Host);
        Assert.Equal("2 rows to api.shop.test", rep.ExpectedConfirmation);
        Assert.Equal(rep.Row(1)!.Request!.RequestHash, rep.Row(1)!.RequestHash);
        Assert.NotNull(rep.Row(1)!.KeyHash);
    }

    [Fact]
    public void Preflight_identical_rows_without_key_are_duplicates()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\nA1,1\nA1,1\nA1,2\n", r);
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        var rep = NewPreflight(Preparer).Check(plan);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(1)!.Status);
        Assert.Equal(RowCheckStatus.Skipped, rep.Row(2)!.Status);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(3)!.Status);
        Assert.Null(rep.Row(1)!.KeyHash);
    }

    LedgerEntry Sent(RunPlan plan, int row, string host = "api.shop.test", string? template = null, bool withKey = true) => new()
    {
        Host = host,
        RequestTemplateHash = template ?? Hashing.TemplateHash(plan.Request!),
        KeyHash = withKey ? plan.DataFile.Row(row)!.KeyHash(plan.BusinessKeyColumns) : null,
        RowHash = plan.DataFile.Row(row)!.RowHash(),
        RunId = "20261201-101010-abcd",
        Row = row,
        At = new DateTime(2026, 12, 1, 10, 10, 10, DateTimeKind.Utc),
        FileSha256 = plan.DataFile.Sha256,
        Outcome = Outcome.Success,
    };

    [Fact]
    public void Preflight_skips_rows_already_in_the_ledger_unless_included_again()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\nA1,1\nA2,2\nA3,3\nA4,4\n", r);
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        plan.BusinessKeyColumns.Add("code");
        var ledger = LedgerWith(
            Sent(plan, 1),
            Sent(plan, 2),
            Sent(plan, 3, host: "other.shop.test"),       // different host: not this target
            Sent(plan, 4, template: new string('0', 64))  // different request template
        );
        plan.IncludeAlreadySent.Add(2);
        var rep = NewPreflight(Preparer, ledger).Check(plan);

        Assert.Equal(RowCheckStatus.Skipped, rep.Row(1)!.Status);
        Assert.Equal("sent OK on 2026-12-01 in run 20261201-101010-abcd", rep.Row(1)!.Reasons[0]);
        Assert.NotNull(rep.Row(1)!.LedgerMatch);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(2)!.Status);
        Assert.Contains("sending again", rep.Row(2)!.Reasons[0]);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(3)!.Status);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(4)!.Status);
        Assert.Contains(rep.Warnings, w => w.Contains("sent to api.shop.test before"));
    }

    [Fact]
    public void Preflight_ledger_matches_same_key_even_when_other_columns_changed_and_same_row_without_key()
    {
        var r = ItemReq();
        var first = Plan("code,qty\nA1,1\n", r);
        first.BusinessKeyColumns.Add("code");
        var entry = Sent(first, 1);
        var second = Plan("code,qty\nA1,99\n", r); // same key, edited qty
        second.BusinessKeyColumns.Add("code");
        second.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        Assert.Equal(RowCheckStatus.Skipped, NewPreflight(Preparer, LedgerWith(entry)).Check(second).Row(1)!.Status);

        // earlier run had no key columns; this run has one: identical row still recognised by row hash
        var noKey = Sent(first, 1, withKey: false);
        var third = Plan("code,qty\nA1,1\n", r);
        third.BusinessKeyColumns.Add("code");
        third.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        Assert.Equal(RowCheckStatus.Skipped, NewPreflight(Preparer, LedgerWith(noKey)).Check(third).Row(1)!.Status);
    }


    [Fact]
    public void Preflight_unreadable_ledger_blocks_the_plan()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\nA1,1\n", r);
        // ledger path is a folder: unusable, must not look like an empty ledger
        var dir = Path.Combine(Path.GetTempPath(), "ts-render-ledger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "ledger.jsonl"));
        Assert.Contains(NewPreflight(Preparer, RunLedger.ForDataDir(dir)).Check(plan).PlanErrors, e => e.Contains("is a folder"));

        // a damaged (terminated, non-JSON) line in the middle
        var bad = LedgerWith(Sent(plan, 1));
        File.AppendAllText(bad.Path, "not JSON\n");
        Assert.Contains(NewPreflight(Preparer, bad).Check(plan).PlanErrors, e => e.Contains("line 2"));
    }

    [Fact]
    public void Preflight_plan_errors()
    {
        var r = ItemReq();
        r.UnsupportedScripts.Add("pm.test('x', () => {})");
        var plan = Plan("code,qty\nA1,1\n", r);
        plan.BusinessKeyColumns.Add("nope");
        plan.Mapping.Add(new ColumnMapping { Column = "ghost", Variable = "g" });
        plan.RowsIncluded = [1, 9];
        plan.SuccessRule = new SuccessRule { All = [Condition.JsonEquals("bad path", "1")] };
        var rep = new Preflight(Preparer, null).Check(plan);
        Assert.Contains(rep.PlanErrors, e => e.Contains("script"));
        Assert.Contains(rep.PlanErrors, e => e.Contains("\"nope\""));
        Assert.Contains(rep.PlanErrors, e => e.Contains("\"ghost\""));
        Assert.Contains(rep.PlanErrors, e => e.Contains("Row 9"));
        Assert.Contains(rep.PlanErrors, e => e.Contains("bad path"));

        plan.AcknowledgeUnsupportedScripts = true;
        Assert.DoesNotContain(NewPreflight(Preparer).Check(plan).PlanErrors, e => e.Contains("script"));

        var broken = Plan("a,a\n1,2\n", r);
        Assert.NotEmpty(NewPreflight(Preparer).Check(broken).PlanErrors);
        var empty = Plan("code,qty\n", r);
        Assert.Contains(NewPreflight(Preparer).Check(empty).PlanErrors, e => e.Contains("no rows"));

        var missingReq = Plan("code,qty\nA1,1\n", r);
        missingReq.RequestId = Guid.NewGuid();
        Assert.Contains(NewPreflight(Preparer).Check(missingReq).PlanErrors, e => e.Contains("not found"));
    }

    [Fact]
    public void Preflight_sets_production_flag_from_environment()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\nA1,1\n", r, new RunEnvironment { Variables = { V("baseUrl", "https://api.shop.test") }, ProductionHosts = { "API.shop.test" } });
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        var rep = NewPreflight(Preparer).Check(plan);
        Assert.True(rep.IsProduction);
        var plan2 = Plan("code,qty\nA1,1\n", r, new RunEnvironment { Variables = { V("baseUrl", "https://api.shop.test") } });
        Assert.False(NewPreflight(Preparer).Check(plan2).IsProduction);
    }

    [Fact]
    public void Preflight_without_keepRequests_still_classifies()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\nA1,1\nA2,2\n", r);
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        var rep = NewPreflight(Preparer).Check(plan, keepRequests: false);
        Assert.All(rep.Rows, x => Assert.Null(x.Request));
        Assert.Equal(2, rep.ReadyCount);
        Assert.Equal("api.shop.test", rep.Host);
    }

    [Fact]
    public void Diff_vs_first_row_reports_changed_parts_and_masks_secrets()
    {
        _secrets.Set("k", "very-secret-key");
        var r = Req("{{baseUrl}}/items/{{code}}", """{"code":"{{code}}","qty":{{qty}},"same":1,"key":"{{apiKey}}"}""", headers: [("X-Code", "{{code}}"), ("X-Key", "{{apiKey}}")]);
        var plan = Plan("code,qty\nA1,1\nB2,1\nA1,2\n", r);
        plan.Environment!.Variables.Add(new Variable("apiKey", SecretRefs.MakeRef("k")) { Secret = true });
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        var rep = NewPreflight(Preparer).Check(plan);
        Assert.Equal(3, rep.ReadyCount);

        var d2 = Preflight.DiffVsFirst(rep, 2);
        Assert.Equal(["url", "header:X-Code", "body:$.code"], d2.Select(d => d.Part));
        Assert.Equal("\"A1\"", d2.Single(d => d.Part == "body:$.code").First);
        Assert.Equal("\"B2\"", d2.Single(d => d.Part == "body:$.code").Other);
        var d3 = Preflight.DiffVsFirst(rep, 3);
        Assert.Equal(["body:$.qty"], d3.Select(d => d.Part));
        Assert.Empty(Preflight.DiffVsFirst(rep, 1));
        Assert.DoesNotContain("very-secret-key", RunJson.Serialize(d2));

        var other = rep.Row(2)!.Request!;
        var changed = Preparer.Prepare(plan.Collection, r, ScopesOf(plan, 2), edit: new RowOverride { Body = "plain" });
        var dt = Preflight.Diff(rep.Row(1)!.Request!, changed);
        Assert.Contains(dt, d => d.Part == "body");
        _ = other;
    }

    [Fact]
    public void Json_data_file_end_to_end_keeps_numbers_codes_and_nulls_exact()
    {
        var r = Req("{{baseUrl}}/items", """{"code":"{{code}}","qty":{{qty}},"id":{{id}},"meta":{{meta}},"note":{{note}}}""");
        var plan = Plan("""[{"code":"007","qty":1.50,"id":12345678901234567890,"meta":{"a":[1,2.0]},"note":null}]""", r, fileName: "d.json");
        plan.Collection.Variables.Add(new Variable("note", "") { Empty = EmptyPolicy.Null });
        var p = Preparer.PrepareRow(plan, plan.DataFile.Rows[0]);
        Assert.True(p.CanSend, Codes(p));
        Assert.Equal("""{"code":"007","qty":1.50,"id":12345678901234567890,"meta":{"a":[1,2.0]},"note":null}""", BodyText(p));
    }

    [Fact]
    public void Csv_cell_in_bare_position_without_a_type_is_blocked_not_guessed()
    {
        var r = ItemReq();
        var plan = Plan("code,qty\nA1,1.50\n", r);
        var p = Preparer.PrepareRow(plan, plan.DataFile.Rows[0]);
        Assert.False(p.CanSend);
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.BareTextValue && x.Variable == "qty");
    }

    [Fact]
    public void Problem_messages_never_contain_secret_values()
    {
        _secrets.Set("n", "007-secret");
        var r = Req("https://api.shop.test/x", """{"n":{{num}}}""");
        var p = Preparer.Prepare(Coll(r), r, Scopes(env: [new Variable("num", SecretRefs.MakeRef("n"), VarType.Number) { Secret = true }]));
        Assert.Contains(p.Problems, x => x.Code == ProblemCode.TypeMismatch);
        Assert.DoesNotContain(p.Problems, x => x.Message.Contains("007-secret"));
    }

    [Fact]
    public void Text_body_with_placeholders_that_is_not_json_is_inserted_as_is()
    {
        var r = Req("https://api.shop.test/x", "{{a}} and {{b}}", lang: null);
        var p = Preparer.Prepare(Coll(r), r, Scopes(data: [V("a", "x\"y"), V("b", "{z")]));
        Assert.True(p.CanSend, Codes(p));
        Assert.Equal("x\"y and {z", BodyText(p));
    }

    [Fact]
    public void Prepare_never_throws_on_garbage()
    {
        var r = new RequestItem { Method = null!, Url = null!, Headers = { null!, new KeyValueItem(null!, null!) }, Body = new RequestBody { Mode = BodyMode.Raw, Raw = "{{{{{{" } };
        var p = Preparer.Prepare(null!, r, null!);
        Assert.False(p.CanSend);
        Assert.NotEmpty(p.Problems);
    }

    static VariableScopes ScopesOf(RunPlan plan, int row) => VariableResolver.ScopesFor(plan, plan.DataFile.Row(row));
}
