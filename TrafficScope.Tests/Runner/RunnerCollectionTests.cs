using System.Text;
using System.Text.Json;
using TrafficScope.Core;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

// Group "collections": PostmanCollectionFormat, FlowToRequest, CollectionStore (spec sections 1, 5, 8).
public class RunnerCollectionTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ts-coll-" + Guid.NewGuid().ToString("N"));

    public RunnerCollectionTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ───────────────────────── fixtures ─────────────────────────

    const string FolderId = "0b6a7c1e-1111-4a2b-9c3d-000000000001";
    const string CreateId = "0b6a7c1e-1111-4a2b-9c3d-000000000002";
    const string FormId = "0b6a7c1e-1111-4a2b-9c3d-000000000003";
    const string UploadId = "0b6a7c1e-1111-4a2b-9c3d-000000000004";
    const string SubFolderId = "0b6a7c1e-1111-4a2b-9c3d-000000000005";
    const string LookupId = "0b6a7c1e-1111-4a2b-9c3d-000000000006";

    /// <summary>A realistic Postman v2.1 export (shape as produced by the Postman app).</summary>
    internal static readonly string V21Fixture = $$$"""
    {
      "info": {
        "_postman_id": "5f0e2d4c-aaaa-bbbb-cccc-1234567890ab",
        "name": "Shop master data",
        "description": "Item master upload",
        "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json",
        "_exporter_id": "123456"
      },
      "item": [
        {
          "id": "{{{FolderId}}}",
          "name": "Items",
          "description": "Item endpoints",
          "auth": { "type": "bearer", "bearer": [ { "key": "token", "value": "{{token}}", "type": "string" } ] },
          "item": [
            {
              "id": "{{{CreateId}}}",
              "name": "Create item",
              "event": [
                {
                  "listen": "test",
                  "script": {
                    "exec": [
                      "pm.test(\"Status code is 201\", function () {",
                      "    pm.response.to.have.status(201);",
                      "});",
                      "var jsonData = pm.response.json();",
                      "pm.test(\"status OK\", function () {",
                      "    pm.expect(jsonData.status).to.eql(\"OK\");",
                      "    pm.expect(jsonData.data[0].qty).to.eql(1.50);",
                      "});",
                      "pm.environment.set(\"lastId\", jsonData.data[0].id);"
                    ],
                    "type": "text/javascript"
                  }
                },
                {
                  "listen": "prerequest",
                  "script": { "exec": [ "" ], "type": "text/javascript" }
                }
              ],
              "request": {
                "method": "POST",
                "header": [
                  { "key": "Content-Type", "value": "application/json", "type": "text" },
                  { "key": "X-Debug", "value": "1", "type": "text", "disabled": true, "description": "only for tests" },
                  { "key": "X-Tenant", "value": "{{tenant}}" }
                ],
                "body": {
                  "mode": "raw",
                  "raw": "{\n  \"code\": \"{{code}}\",\n  \"qty\": {{qty}},\n  \"name\": \"5\\\" Bandage\"\n}",
                  "options": { "raw": { "language": "json" } }
                },
                "url": {
                  "raw": "{{baseUrl}}/api/v1/items?branch={{branch}}&mode=strict",
                  "host": [ "{{baseUrl}}" ],
                  "path": [ "api", "v1", "items" ],
                  "query": [
                    { "key": "branch", "value": "{{branch}}" },
                    { "key": "debug", "value": "true", "disabled": true, "description": "off" },
                    { "key": "mode", "value": "strict" }
                  ]
                },
                "description": "Creates one item"
              },
              "response": []
            },
            {
              "id": "{{{SubFolderId}}}",
              "name": "Lookups",
              "auth": { "type": "noauth" },
              "event": [ { "listen": "prerequest", "script": { "exec": [ "console.log('folder');" ] } } ],
              "item": [
                {
                  "id": "{{{LookupId}}}",
                  "name": "Get item",
                  "request": {
                    "method": "GET",
                    "header": [],
                    "url": {
                      "raw": "{{baseUrl}}/api/v1/items/:code",
                      "host": [ "{{baseUrl}}" ],
                      "path": [ "api", "v1", "items", ":code" ],
                      "variable": [ { "key": "code", "value": "{{code}}" } ]
                    }
                  }
                }
              ]
            }
          ]
        },
        {
          "id": "{{{FormId}}}",
          "name": "Update price (form)",
          "request": {
            "auth": { "type": "apikey", "apikey": [ { "key": "key", "value": "X-Api-Key" }, { "key": "value", "value": "{{apiKey}}" }, { "key": "in", "value": "header" } ] },
            "method": "PUT",
            "header": [],
            "body": {
              "mode": "urlencoded",
              "urlencoded": [
                { "key": "code", "value": "{{code}}", "type": "text" },
                { "key": "price", "value": "1.50", "type": "text" },
                { "key": "note", "value": "x", "type": "text", "disabled": true }
              ]
            },
            "url": "https://api.shop.test/api/v1/prices"
          }
        },
        {
          "id": "{{{UploadId}}}",
          "name": "Upload image",
          "request": {
            "method": "POST",
            "header": [],
            "body": {
              "mode": "formdata",
              "formdata": [
                { "key": "code", "value": "007731", "type": "text" },
                { "key": "file", "type": "file", "src": "/Users/someone/pic.png" }
              ]
            },
            "url": { "raw": "https://api.shop.test/upload", "protocol": "https", "host": [ "api", "shop", "test" ], "path": [ "upload" ] }
          }
        }
      ],
      "auth": { "type": "apikey", "apikey": [ { "key": "key", "value": "X-Key" }, { "key": "value", "value": "{{apiKey}}" } ] },
      "event": [ { "listen": "prerequest", "script": { "type": "text/javascript", "exec": [ "pm.variables.set('x', 1);" ] } } ],
      "variable": [
        { "key": "baseUrl", "value": "https://api.shop.test", "type": "string" },
        { "key": "qtyDefault", "value": 1.50, "type": "number" },
        { "key": "bigId", "value": 12345678901234567890 },
        { "key": "old", "value": "x", "disabled": true },
        { "key": "apiKey", "value": "k-12345678-secret", "type": "secret" }
      ]
    }
    """;

    static RunCollection ImportFixture(out PostmanImportResult r)
    {
        r = PostmanCollectionFormat.Import(V21Fixture);
        Assert.True(r.Ok, r.Error);
        return r.Collection!;
    }

    /// <summary>Canonical JSON of a collection for "equal for supported fields" comparisons.</summary>
    static string Canon(RunCollection c)
    {
        var x = RunJson.Clone(c);
        x.Id = Guid.Empty;
        x.Updated = default;
        x.PostmanId = null;
        x.UnsupportedScripts.Clear();
        void Strip(List<CollectionNode> items)
        {
            foreach (var n in items)
            {
                n.UnsupportedScripts.Clear();
                if (n is CollectionFolder f) Strip(f.Items);
            }
        }
        Strip(x.Items);
        return RunJson.Serialize(x, indented: true);
    }

    // ───────────────────────── Postman import ─────────────────────────

    [Fact]
    public void Import_v21_fixture_keeps_structure_values_and_flags()
    {
        var c = ImportFixture(out var r);

        Assert.Equal("Shop master data", c.Name);
        Assert.Equal("Item master upload", c.Description);
        Assert.Equal("5f0e2d4c-aaaa-bbbb-cccc-1234567890ab", c.PostmanId);
        Assert.NotEqual(Guid.Parse("5f0e2d4c-aaaa-bbbb-cccc-1234567890ab"), c.Id);

        // nested folders, ids kept
        var folder = Assert.IsType<CollectionFolder>(c.Items[0]);
        Assert.Equal(Guid.Parse(FolderId), folder.Id);
        Assert.Equal("Item endpoints", folder.Description);
        var sub = Assert.IsType<CollectionFolder>(folder.Items[1]);
        Assert.Equal(Guid.Parse(SubFolderId), sub.Id);
        Assert.Equal(4, c.AllRequests().Count());

        // request: method, url (disabled query removed), headers incl. disabled
        var create = c.FindRequest(Guid.Parse(CreateId))!;
        Assert.Equal("POST", create.Method);
        Assert.Equal("{{baseUrl}}/api/v1/items?branch={{branch}}&mode=strict", create.Url);
        var dq = Assert.Single(create.DisabledQuery);
        Assert.Equal(("debug", "true", false, "off"), (dq.Key, dq.Value, dq.Enabled, dq.Description));
        Assert.Equal(3, create.Headers.Count);
        Assert.False(create.Headers[1].Enabled);
        Assert.Equal("only for tests", create.Headers[1].Description);
        Assert.True(create.Headers[2].Enabled);
        Assert.Equal("Creates one item", create.Description);

        // raw JSON body kept byte-exact with language
        Assert.Equal(BodyMode.Raw, create.Body.Mode);
        Assert.Equal("json", create.Body.Language);
        Assert.Equal("{\n  \"code\": \"{{code}}\",\n  \"qty\": {{qty}},\n  \"name\": \"5\\\" Bandage\"\n}", create.Body.Raw);

        // auth: request inherits folder bearer; sub folder noauth; collection apikey defaults in=header
        Assert.Null(create.Auth);
        Assert.Equal(AuthType.Bearer, c.EffectiveAuth(create.Id)!.Type);
        Assert.Equal("{{token}}", c.EffectiveAuth(create.Id)!.Get(AuthSpec.Token));
        var lookup = c.FindRequest(Guid.Parse(LookupId))!;
        Assert.Null(c.EffectiveAuth(lookup.Id));
        Assert.Equal(AuthType.ApiKey, c.Auth!.Type);
        Assert.Equal("header", c.Auth.Get(AuthSpec.In));

        // path variable :code replaced by its value (never sent literally)
        Assert.Equal("{{baseUrl}}/api/v1/items/{{code}}", lookup.Url);

        // urlencoded with disabled
        var form = c.FindRequest(Guid.Parse(FormId))!;
        Assert.Equal("https://api.shop.test/api/v1/prices", form.Url);
        Assert.Equal(BodyMode.UrlEncoded, form.Body.Mode);
        Assert.Equal(new[] { "code", "price", "note" }, form.Body.Fields.Select(f => f.Key));
        Assert.Equal("1.50", form.Body.Fields[1].Value);
        Assert.False(form.Body.Fields[2].Enabled);
        Assert.Equal(AuthType.ApiKey, form.Auth!.Type);
        Assert.Equal("X-Api-Key", form.Auth.Get(AuthSpec.Key));

        // formdata: text kept, file dropped with a warning
        var upload = c.FindRequest(Guid.Parse(UploadId))!;
        Assert.Equal(BodyMode.FormData, upload.Body.Mode);
        var f0 = Assert.Single(upload.Body.Fields);
        Assert.Equal(("code", "007731"), (f0.Key, f0.Value));
        Assert.Contains(r.Warnings, w => w.Contains("file field \"file\" was dropped"));

        // variables: numbers keep their raw text, disabled kept, secret flagged with raw value in memory
        Assert.Equal("https://api.shop.test", c.Variables[0].Value);
        Assert.Equal("1.50", c.Variables[1].Value);
        Assert.Equal(VarType.Number, c.Variables[1].Type);
        Assert.Equal("12345678901234567890", c.Variables[2].Value);
        Assert.False(c.Variables[3].Enabled);
        Assert.True(c.Variables[4].Secret);
        Assert.Equal("k-12345678-secret", c.Variables[4].Value);

        // scripts flagged, never applied; empty scripts ignored
        Assert.Single(create.UnsupportedScripts);
        Assert.StartsWith("test: ", create.UnsupportedScripts[0]);
        Assert.Single(sub.UnsupportedScripts);
        Assert.Single(c.UnsupportedScripts);
        Assert.Equal(2, c.ScriptsAffecting(lookup.Id).Count); // collection + "Lookups" folder
        Assert.Contains(r.Warnings, w => w.Contains("Create item") && w.Contains("test script"));
        Assert.DoesNotContain(r.Warnings, w => w.Contains("Create item") && w.Contains("pre-request"));
    }

    [Fact]
    public void Import_turns_simple_tests_into_a_suggestion_but_never_applies_it()
    {
        var c = ImportFixture(out var r);
        var create = c.FindRequest(Guid.Parse(CreateId))!;
        Assert.Null(create.SuccessRule);

        var s = Assert.Single(r.RuleSuggestions);
        Assert.Equal(create.Id, s.RequestId);
        Assert.Equal("Create item", s.RequestName);
        Assert.Equal(201, s.Rule.StatusMin);
        Assert.Equal(201, s.Rule.StatusMax);
        Assert.Equal(2, s.Rule.All.Count);
        Assert.Equal(ConditionKind.JsonEquals, s.Rule.All[0].Kind);
        Assert.Equal("$.status", s.Rule.All[0].Path);
        Assert.Equal("\"OK\"", s.Rule.All[0].Value);
        Assert.Equal("$.data[0].qty", s.Rule.All[1].Path);
        Assert.Equal("1.50", s.Rule.All[1].Value); // number literal text kept
        Assert.True(s.Rule.HasBodyCondition);
        Assert.Contains("pm.environment.set(\"lastId\", jsonData.data[0].id);", s.NotConverted);
        Assert.Contains("pm.response.to.have.status(201);", s.Converted);
    }

    [Theory]
    [InlineData("if (pm.response.code === 201) {\n pm.expect(jsonData.status).to.eql('OK');\n}\nvar jsonData = pm.response.json();")]
    [InlineData("var jsonData = pm.response.json();\npm.expect(jsonData.ok ? 1 : 0).to.eql(1);\npm.response.to.have.status(200);")]
    [InlineData("var jsonData = pm.response.json();\nif (jsonData.x) return;\npm.expect(jsonData.status).to.eql('OK');")]
    public void Suggestion_is_refused_when_script_has_control_flow(string script)
    {
        var s = PostmanTestScripts.SuggestRule(script);
        Assert.NotNull(s);
        Assert.Empty(s!.Converted);
        Assert.Empty(s.Rule.All);
        Assert.Equal(200, s.Rule.StatusMin);
        Assert.Equal(299, s.Rule.StatusMax);
        Assert.NotEmpty(s.NotConverted);
    }

    [Fact]
    public void Suggestion_edge_cases_are_conservative()
    {
        // conflicting statuses cannot both hold: not converted
        var s1 = PostmanTestScripts.SuggestRule("pm.response.to.have.status(200);\npm.response.to.have.status(201);");
        Assert.NotNull(s1);
        Assert.Equal(200, s1!.Rule.StatusMin);
        Assert.Equal(299, s1.Rule.StatusMax);
        Assert.Equal(2, s1.NotConverted.Count);

        // undeclared variable / negation / include: not converted
        var s2 = PostmanTestScripts.SuggestRule("pm.expect(data.status).to.eql('OK');\nvar j = pm.response.json();\npm.expect(j.a).to.not.eql(1);\npm.expect(j.b).to.include('x');");
        Assert.NotNull(s2);
        Assert.Empty(s2!.Rule.All);
        Assert.Empty(s2.Converted);

        // one-line pm.test, bracket path, pm.response.json() root, booleans/null, legacy tests[]
        var s3 = PostmanTestScripts.SuggestRule(
            "pm.test('ok', () => { pm.expect(pm.response.json()['item code']).to.eql(\"007\"); pm.response.to.have.status(200); });\n" +
            "var d = JSON.parse(responseBody);\npm.expect(d.flag).to.equal(true);\npm.expect(d.err).to.eql(null);\n" +
            "tests[\"Status code is 200\"] = responseCode.code === 200;");
        Assert.NotNull(s3);
        Assert.Equal(200, s3!.Rule.StatusMin);
        Assert.Equal(200, s3.Rule.StatusMax);
        Assert.Equal(new[] { "$['item code']", "$.flag", "$.err" }, s3.Rule.All.Select(c => c.Path));
        Assert.Equal(new[] { "\"007\"", "true", "null" }, s3.Rule.All.Select(c => c.Value));

        // invalid JSON number forms are not converted
        var s4 = PostmanTestScripts.SuggestRule("var j = pm.response.json();\npm.expect(j.a).to.eql(007);\npm.expect(j.b).to.eql(.5);");
        Assert.NotNull(s4);
        Assert.Empty(s4!.Rule.All);

        // nothing at all
        Assert.Null(PostmanTestScripts.SuggestRule("// just a comment\n\n"));
    }

    [Fact]
    public void Import_export_import_round_trip_is_lossless()
    {
        var first = ImportFixture(out _);
        var exported = PostmanCollectionFormat.Export(first, new PostmanExportOptions { IncludeSecrets = true });
        var second = PostmanCollectionFormat.Import(exported);
        Assert.True(second.Ok, second.Error);
        Assert.Equal(Canon(first), Canon(second.Collection!));
        // and once more: stable
        var third = PostmanCollectionFormat.Import(PostmanCollectionFormat.Export(second.Collection!, new PostmanExportOptions { IncludeSecrets = true }));
        Assert.Equal(Canon(first), Canon(third.Collection!));
        Assert.Equal("5f0e2d4c-aaaa-bbbb-cccc-1234567890ab", second.Collection!.PostmanId);
    }

    [Fact]
    public void Export_then_import_keeps_our_own_fields()
    {
        var req = new RequestItem
        {
            Name = "Create", Method = "POST",
            Url = "{{baseUrl}}/items/{{code}}?a=1&b&c=&d={{q}}#frag",
            DisabledQuery = { new KeyValueItem("dbg", "1", false) },
            Headers = { new KeyValueItem("Content-Type", "application/json"), new KeyValueItem("X-Off", "1", false) },
            Body = new RequestBody { Mode = BodyMode.Raw, Language = "json", Raw = "{\"code\":\"{{code}}\",\"qty\":{{qty}}}" },
            Auth = new AuthSpec { Type = AuthType.Basic, Values = { [AuthSpec.Username] = "{{user}}", [AuthSpec.Password] = "{{pass}}" } },
            SourceFlowId = 42, Notes = "from capture",
            SuccessRule = new SuccessRule { StatusMin = 201, StatusMax = 201, All = { Condition.JsonEqualsText("$.status", "OK"), Condition.BodyNotContains("error") }, CreatedIdPath = "$.id", ErrorMessagePath = "$.message", AlreadyExists = Condition.JsonContains("$.message", "exists") },
        };
        var c = new RunCollection
        {
            Name = "Ours",
            Variables =
            {
                new Variable("baseUrl", "https://api.shop.test:8443"),
                new Variable("qty", "1.50", VarType.Number) { Required = true, Empty = EmptyPolicy.Null },
                new Variable("payload", "{}", VarType.Json),
                new Variable("flag", "true", VarType.Boolean) { Enabled = false, Description = "d" },
            },
            Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "{{token}}" } },
            Items =
            {
                new CollectionFolder { Name = "F", Auth = new AuthSpec { Type = AuthType.None }, Items = { req } },
                new RequestItem { Name = "Form", Method = "PUT", Url = "https://api.shop.test/x", Body = new RequestBody { Mode = BodyMode.UrlEncoded, Fields = { new("a", "1"), new("b", "2", false) } } },
                new RequestItem { Name = "Empty folderless", Url = "http://127.0.0.1:5000" },
                new CollectionFolder { Name = "Empty folder" },
            },
        };
        var r = PostmanCollectionFormat.Import(PostmanCollectionFormat.Export(c));
        Assert.True(r.Ok, r.Error);
        Assert.Equal(Canon(c), Canon(r.Collection!));
        Assert.Equal(c.Id.ToString(), r.Collection!.PostmanId); // our id becomes _postman_id
    }

    [Fact]
    public void Export_writes_v21_structure_with_parsed_url_and_disabled_query()
    {
        var c = new RunCollection
        {
            Name = "X",
            Items = { new RequestItem { Name = "R", Method = "GET", Url = "https://api.shop.test:8443/a/{{b}}/c?x=1&y={{y}}", DisabledQuery = { new KeyValueItem("z", "9", false) } } },
        };
        using var doc = JsonDocument.Parse(PostmanCollectionFormat.Export(c));
        var root = doc.RootElement;
        Assert.Equal(PostmanCollectionFormat.SchemaV21, root.GetProperty("info").GetProperty("schema").GetString());
        Assert.Equal("X", root.GetProperty("info").GetProperty("name").GetString());
        var url = root.GetProperty("item")[0].GetProperty("request").GetProperty("url");
        Assert.Equal("https://api.shop.test:8443/a/{{b}}/c?x=1&y={{y}}", url.GetProperty("raw").GetString());
        Assert.Equal("https", url.GetProperty("protocol").GetString());
        Assert.Equal(new[] { "api", "shop", "test" }, url.GetProperty("host").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("8443", url.GetProperty("port").GetString());
        Assert.Equal(new[] { "a", "{{b}}", "c" }, url.GetProperty("path").EnumerateArray().Select(e => e.GetString()));
        var q = url.GetProperty("query").EnumerateArray().ToList();
        Assert.Equal(3, q.Count);
        Assert.Equal("z", q[2].GetProperty("key").GetString());
        Assert.True(q[2].GetProperty("disabled").GetBoolean());
        Assert.False(root.TryGetProperty("event", out _));

        // placeholder base URL
        var parts = PostmanUrlParts.Parse("{{baseUrl}}/items?code={{code}}");
        Assert.Null(parts.Protocol);
        Assert.Equal(new[] { "{{baseUrl}}" }, parts.Host);
        Assert.Equal(new[] { "items" }, parts.Path!);
    }

    [Fact]
    public void Export_blanks_secrets_unless_asked_and_refuses_to_blank_silently()
    {
        var store = new InMemorySecretStore();
        var owner = Guid.NewGuid();
        var name = SecretRefs.NameFor(owner, "token");
        store.Set(name, "tok-abcdefgh-123");
        var c = new RunCollection
        {
            Id = owner, Name = "S",
            Variables = { new Variable("token", SecretRefs.MakeRef(name)) { Secret = true }, new Variable("raw", "raw-secret-xyz") { Secret = true } },
        };

        var plain = PostmanCollectionFormat.Export(c);
        Assert.DoesNotContain("tok-abcdefgh-123", plain);
        Assert.DoesNotContain("raw-secret-xyz", plain);
        Assert.DoesNotContain(SecretRefs.Prefix, plain); // never leak our store names either

        var full = PostmanCollectionFormat.Export(c, new PostmanExportOptions { IncludeSecrets = true, Secrets = store });
        Assert.Contains("tok-abcdefgh-123", full);
        Assert.Contains("raw-secret-xyz", full);
        var back = PostmanCollectionFormat.Import(full).Collection!;
        Assert.True(back.Variables[0].Secret);
        Assert.Equal("tok-abcdefgh-123", back.Variables[0].Value);

        // asked to include, but the value is not available: refuse instead of writing a blank
        store.Delete(name);
        Assert.Throws<InvalidOperationException>(() => PostmanCollectionFormat.Export(c, new PostmanExportOptions { IncludeSecrets = true, Secrets = store }));
        Assert.Throws<InvalidOperationException>(() => PostmanCollectionFormat.Export(c, new PostmanExportOptions { IncludeSecrets = true }));
    }

    [Fact]
    public void Import_v20_auth_objects_and_header_string()
    {
        var json = """
        {
          "info": { "name": "Old", "schema": "https://schema.getpostman.com/json/collection/v2.0.0/collection.json" },
          "item": [ {
            "name": "R",
            "request": {
              "method": "POST",
              "header": "Content-Type: application/json\nX-Code:  007\n",
              "auth": { "type": "basic", "basic": { "username": "{{u}}", "password": "{{p}}", "showPassword": false } },
              "url": "https://api.shop.test/x",
              "body": { "mode": "raw", "raw": "{}" }
            }
          } ]
        }
        """;
        var r = PostmanCollectionFormat.Import(json);
        Assert.True(r.Ok, r.Error);
        var req = r.Collection!.AllRequests().Single();
        Assert.Equal(new[] { ("Content-Type", "application/json"), ("X-Code", "007") }, req.Headers.Select(h => (h.Key, h.Value)));
        Assert.Equal(AuthType.Basic, req.Auth!.Type);
        Assert.Equal("{{u}}", req.Auth.Get(AuthSpec.Username));
        Assert.Equal("false", req.Auth.Get("showPassword"));
        Assert.Null(req.Body.Language);
    }

    [Fact]
    public void Import_graphql_becomes_raw_json_and_file_body_is_blocked_not_dropped()
    {
        var json = """
        {
          "info": { "name": "G", "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
          "item": [
            { "name": "Q", "request": { "method": "POST", "url": "https://api.shop.test/graphql",
              "body": { "mode": "graphql", "graphql": { "query": "query { item(code: \"007\") { id } }", "variables": "{\"a\": 1.50}" } } } },
            { "name": "Bin", "request": { "method": "POST", "url": "https://api.shop.test/bin",
              "body": { "mode": "file", "file": { "src": "/tmp/x.bin" } } } },
            { "name": "Weird", "request": { "method": "POST", "url": "https://api.shop.test/w", "body": { "mode": "telepathy" } } }
          ]
        }
        """;
        var r = PostmanCollectionFormat.Import(json);
        Assert.True(r.Ok, r.Error);
        var reqs = r.Collection!.AllRequests().ToList();
        Assert.Equal(BodyMode.Raw, reqs[0].Body.Mode);
        Assert.Equal("json", reqs[0].Body.Language);
        using (var d = JsonDocument.Parse(reqs[0].Body.Raw!))
        {
            Assert.Equal("query { item(code: \"007\") { id } }", d.RootElement.GetProperty("query").GetString());
            Assert.Equal("1.50", d.RootElement.GetProperty("variables").GetProperty("a").GetRawText());
        }
        // an unrepresentable body must not become "no body" (that would POST an empty request)
        Assert.Equal(BodyMode.FormData, reqs[1].Body.Mode);
        Assert.Empty(reqs[1].Body.Fields);
        Assert.Equal(BodyMode.FormData, reqs[2].Body.Mode);
        Assert.Contains(r.Warnings, w => w.Contains("\"file\" is not supported"));
        Assert.Contains(r.Warnings, w => w.Contains("GraphQL"));
    }

    [Fact]
    public void Import_assigns_unique_ids_and_a_new_collection_id_every_time()
    {
        var dupId = Guid.NewGuid();
        var json = $$$"""
        {
          "info": { "name": "D", "_postman_id": "{{{dupId}}}", "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
          "item": [
            { "id": "{{{dupId}}}", "name": "A", "request": { "method": "POST", "url": "https://api.shop.test/a" } },
            { "id": "{{{dupId}}}", "name": "B", "request": { "method": "DELETE", "url": "https://api.shop.test/b" } },
            { "id": "not-a-guid", "name": "C", "request": "https://api.shop.test/c" }
          ]
        }
        """;
        var a = PostmanCollectionFormat.Import(json);
        var b = PostmanCollectionFormat.Import(json);
        Assert.True(a.Ok, a.Error);
        var ids = a.Collection!.AllRequests().Select(x => x.Id).ToList();
        Assert.Equal(3, ids.Distinct().Count());
        Assert.Equal(dupId, ids[0]);
        Assert.Contains(a.Warnings, w => w.Contains("\"B\"") && w.Contains("new id"));
        Assert.NotEqual(a.Collection.Id, b.Collection!.Id); // re-import never overwrites the first copy
        Assert.NotEqual(dupId, a.Collection.Id);
        var c = a.Collection.AllRequests().Last();
        Assert.Equal(("GET", "https://api.shop.test/c"), (c.Method, c.Url));
    }

    [Fact]
    public void Import_warns_on_disagreeing_url_and_unsupported_auth_and_duplicate_variables()
    {
        var json = """
        {
          "info": { "name": "W", "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
          "item": [
            { "name": "Mismatch", "request": { "method": "POST", "auth": { "type": "oauth2", "oauth2": [] },
              "url": { "raw": "https://api.shop.test/a?x=1", "query": [ { "key": "x", "value": "2" } ] } } },
            { "name": "DisabledInRaw", "request": { "method": "POST",
              "url": { "raw": "https://api.shop.test/a?x=1&dbg=1", "query": [ { "key": "x", "value": "1" }, { "key": "dbg", "value": "1", "disabled": true } ] } } },
            { "name": "NoRaw", "request": { "method": "GET",
              "url": { "protocol": "https", "host": [ "api", "shop", "test" ], "port": "8443", "path": [ "a", "b" ], "query": [ { "key": "q", "value": "1" }, { "key": "off", "value": "1", "disabled": true } ] } } },
            { "name": "PathVarEmpty", "request": { "method": "GET", "url": { "raw": "https://api.shop.test/items/:id", "variable": [ { "key": "id", "value": "" } ] } } }
          ],
          "variable": [ { "key": "a", "value": "1" }, { "key": "a", "value": "2" }, { "key": "ref", "value": "secret-ref:runner.x.y" } ]
        }
        """;
        var r = PostmanCollectionFormat.Import(json);
        Assert.True(r.Ok, r.Error);
        var reqs = r.Collection!.AllRequests().ToList();
        Assert.Equal("https://api.shop.test/a?x=1", reqs[0].Url);
        Assert.Contains(r.Warnings, w => w.Contains("Mismatch") && w.Contains("disagree"));
        Assert.Equal(AuthType.Unsupported, reqs[0].Auth!.Type); // never None: that would send without auth (postman-api-7)
        Assert.Equal("oauth2", reqs[0].Auth!.Get(AuthSpec.PostmanType));
        Assert.Contains(r.Warnings, w => w.Contains("oauth2"));
        Assert.Equal("https://api.shop.test/a?x=1", reqs[1].Url);
        Assert.Single(reqs[1].DisabledQuery);
        Assert.Equal("https://api.shop.test:8443/a/b?q=1", reqs[2].Url);
        Assert.Equal("https://api.shop.test/items/{{id}}", reqs[3].Url); // binds to data; unresolved blocks (postman-api-6)
        Assert.Contains(r.Warnings, w => w.Contains(":id has no value"));
        Assert.Contains(r.Warnings, w => w.Contains("\"a\" is defined more than once"));
        Assert.Equal("", r.Collection.Variables[2].Value); // a foreign store reference is never kept as a value
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"info\":{\"name\":\"x\"},\"item\":[]}")]
    [InlineData("{\"info\":{\"name\":\"x\",\"schema\":\"https://schema.getpostman.com/json/collection/v1.0.0/collection.json\"},\"item\":[]}")]
    [InlineData("{\"id\":\"x\",\"name\":\"v1\",\"order\":[],\"requests\":[]}")]
    [InlineData("{\"name\":\"env\",\"values\":[]}")]
    [InlineData("{\"info\":\"string\"}")]
    public void Import_refuses_bad_input_without_throwing(string json)
    {
        var r = PostmanCollectionFormat.Import(json);
        Assert.False(r.Ok);
        Assert.Null(r.Collection);
        Assert.False(string.IsNullOrWhiteSpace(r.Error));
    }

    [Fact]
    public void Import_never_throws_on_mangled_fixture()
    {
        var rnd = new Random(1234);
        for (int i = 0; i < 400; i++)
        {
            var chars = V21Fixture.ToCharArray();
            int cut = rnd.Next(chars.Length);
            string mangled = (i % 3) switch
            {
                0 => V21Fixture[..cut],
                1 => new string(chars.Select((ch, k) => k % 97 == i % 97 ? "{}[]\",:x"[rnd.Next(8)] : ch).ToArray()),
                _ => V21Fixture.Replace("\"item\"", i % 2 == 0 ? "\"item\": 5, \"x\"" : "\"request\": [], \"y\""),
            };
            var ex = Record.Exception(() => PostmanCollectionFormat.Import(mangled));
            Assert.Null(ex);
            var ex2 = Record.Exception(() => PostmanCollectionFormat.ImportEnvironment(mangled));
            Assert.Null(ex2);
        }
        // weird but valid shapes
        var weird = """
        {"info":{"name":5,"schema":"https://schema.getpostman.com/json/collection/v2.1.0/collection.json","description":{"content":"c"}},
         "item":[1,"x",null,{"name":"n"},{"name":"f","item":"no"},{"name":"r","request":{"method":null,"url":5,"header":[1,{"value":"v"}],"body":{"mode":"raw","raw":null},"auth":{"type":"bearer","bearer":{"token":5}}}}],
         "variable":[1,{"value":"no key"},{"key":"o","value":{"a":[1,2]}}],"auth":"x","event":"y"}
        """;
        var r = PostmanCollectionFormat.Import(weird);
        Assert.True(r.Ok, r.Error);
        Assert.Equal("5", r.Collection!.Name);
        Assert.Equal("{\"a\":[1,2]}", r.Collection.Variables.Single().Value);
        var req = r.Collection.AllRequests().Single();
        Assert.Equal("5", req.Auth!.Get(AuthSpec.Token));
        Assert.Equal("", req.Body.Raw);
    }

    // ───────────────────────── Postman environments ─────────────────────────

    const string EnvFixture = """
    {
      "id": "8d2c7b9a-0000-4000-8000-000000000123",
      "name": "Shop PROD",
      "values": [
        { "key": "baseUrl", "value": "https://api.shop.test", "type": "default", "enabled": true },
        { "key": "token", "value": "eyJhbGciOi.abc.def", "type": "secret", "enabled": true },
        { "key": "branch", "value": "007", "type": "default", "enabled": false },
        { "key": "rate", "value": 1.50, "enabled": true },
        { "key": "noFlag", "value": "x" }
      ],
      "_postman_variable_scope": "environment",
      "_postman_exported_at": "2026-11-02T10:00:00.000Z",
      "_postman_exported_using": "Postman/11.0.0"
    }
    """;

    [Fact]
    public void ImportEnvironment_reads_secret_type_enabled_and_exact_values()
    {
        var r = PostmanCollectionFormat.ImportEnvironment(EnvFixture);
        Assert.True(r.Ok, r.Error);
        var env = r.Environment!;
        Assert.Equal("Shop PROD", env.Name);
        Assert.NotEqual(Guid.Parse("8d2c7b9a-0000-4000-8000-000000000123"), env.Id);
        Assert.False(env.IsProduction); // never guessed from the name
        Assert.Equal(5, env.Variables.Count);
        var token = env.Variables[1];
        Assert.True(token.Secret);
        Assert.Equal("eyJhbGciOi.abc.def", token.Value);
        Assert.False(token.IsSecretRef);
        Assert.False(env.Variables[2].Enabled);
        Assert.Equal("007", env.Variables[2].Value);
        Assert.Equal("1.50", env.Variables[3].Value);
        Assert.True(env.Variables[4].Enabled);
        Assert.False(env.Variables[0].Secret);
    }

    [Fact]
    public void Environment_export_blanks_secrets_and_round_trips_production_flags()
    {
        var env = PostmanCollectionFormat.ImportEnvironment(EnvFixture).Environment!;
        env.IsProduction = true;
        env.ProductionHosts.Add("api.shop.test");
        env.Variables[3].Type = VarType.Number;

        var plain = PostmanCollectionFormat.ExportEnvironment(env);
        Assert.DoesNotContain("eyJhbGciOi.abc.def", plain);
        var back = PostmanCollectionFormat.ImportEnvironment(plain);
        Assert.True(back.Ok, back.Error);
        Assert.True(back.Environment!.IsProduction);
        Assert.Equal(new[] { "api.shop.test" }, back.Environment.ProductionHosts);
        Assert.True(back.Environment.Variables[1].Secret);
        Assert.Equal("", back.Environment.Variables[1].Value);
        Assert.Equal(VarType.Number, back.Environment.Variables[3].Type);
        Assert.False(back.Environment.Variables[2].Enabled);

        var full = PostmanCollectionFormat.ImportEnvironment(PostmanCollectionFormat.ExportEnvironment(env, new PostmanExportOptions { IncludeSecrets = true })).Environment!;
        var a = RunJson.Clone(env); a.Id = Guid.Empty; a.Updated = default;
        var b = RunJson.Clone(full); b.Id = Guid.Empty; b.Updated = default;
        Assert.Equal(RunJson.Serialize(a), RunJson.Serialize(b));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"name\":\"x\"}")]
    [InlineData("{\"values\":{}}")]
    [InlineData("{\"values\":[],\"_postman_variable_scope\":\"globals\"}")]
    public void ImportEnvironment_refuses_bad_input(string json)
    {
        var r = PostmanCollectionFormat.ImportEnvironment(json);
        Assert.False(r.Ok);
        Assert.Null(r.Environment);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void ImportEnvironment_refuses_a_collection_and_Import_refuses_an_environment()
    {
        Assert.Contains("collection", PostmanCollectionFormat.ImportEnvironment(V21Fixture).Error);
        Assert.Contains("environment", PostmanCollectionFormat.Import(EnvFixture).Error);
    }

    // ───────────────────────── FlowToRequest ─────────────────────────

    static Flow MakeFlow(string method, string url, string? body, params (string, string)[] headers) => new()
    {
        Id = 77, Method = method, Url = url, Host = new Uri(url).Host, Path = new Uri(url).PathAndQuery,
        RequestHeaders = headers.Select(h => new KeyValuePair<string, string>(h.Item1, h.Item2)).ToList(),
        RequestBody = body is null ? null : Encoding.UTF8.GetBytes(body),
    };

    [Fact]
    public void FromFlow_copies_request_and_drops_hop_by_hop_headers()
    {
        var body = "{\"code\":\"007731\",\"qty\":1.50}";
        var f = MakeFlow("POST", "https://api.shop.test:8443/api/v1/items?branch=01&x=a%20b", body,
            ("Host", "api.shop.test:8443"), ("Content-Type", "application/json"), ("Content-Length", Encoding.UTF8.GetByteCount(body).ToString()),
            ("Connection", "keep-alive"), ("Accept-Encoding", "gzip, br"), ("Proxy-Connection", "keep-alive"), ("Proxy-Authorization", "Basic cHJveHk="),
            ("Keep-Alive", "timeout=5"), ("TE", "trailers"), ("Upgrade", "h2c"), ("Trailer", "X"), (":authority", "api.shop.test"),
            ("Authorization", "Bearer eyJ.real.token"), ("X-Tenant", "a"), ("X-Tenant", "b"), ("Cookie", "sid=abc; lang=en"));
        var r = FlowToRequest.FromFlow(f);
        Assert.True(r.Ok, r.Error);
        var req = r.Request!;
        Assert.Equal("POST", req.Method);
        Assert.Equal("https://api.shop.test:8443/api/v1/items?branch=01&x=a%20b", req.Url);
        Assert.Equal(77, req.SourceFlowId);
        Assert.Equal("POST /api/v1/items", req.Name);
        Assert.Equal(
            new[] { ("Content-Type", "application/json"), ("Authorization", "Bearer eyJ.real.token"), ("X-Tenant", "a"), ("X-Tenant", "b"), ("Cookie", "sid=abc; lang=en") },
            req.Headers.Select(h => (h.Key, h.Value)));
        Assert.Equal(BodyMode.Raw, req.Body.Mode);
        Assert.Equal("json", req.Body.Language);
        Assert.Equal(body, req.Body.Raw);
        Assert.Empty(r.NewVariables); // no options: nothing parameterized, values unmasked
        foreach (var name in new[] { "Host", "Content-Length", "Connection", "Accept-Encoding", "Transfer-Encoding", "Content-Encoding", "Keep-Alive", "Upgrade", "TE", "Trailer" })
            Assert.Contains(name, FlowToRequest.DroppedHeaders);
    }

    [Fact]
    public void FromFlow_parameterizes_base_url_and_moves_auth_and_cookies_into_secrets()
    {
        var f = MakeFlow("GET", "https://api.shop.test:8443/api/items?q=1", null,
            ("Authorization", "Bearer  eyJ.real.token"), ("Cookie", "sid=abc"), ("Cookie", "lang=en"), ("X-Api", "1"));
        var r = FlowToRequest.FromFlow(f, new FlowToRequestOptions { ParameterizeBaseUrl = true, MoveAuthToSecrets = true });
        Assert.True(r.Ok, r.Error);
        var req = r.Request!;
        Assert.Equal("{{baseUrl}}/api/items?q=1", req.Url);
        Assert.Equal("Bearer  {{token}}", req.Headers[0].Value); // exact separator kept
        Assert.Equal("{{cookie}}", req.Headers[1].Value);
        Assert.Equal("{{cookie_2}}", req.Headers[2].Value); // HTTP/2 split cookies keep separate exact values
        Assert.Equal("1", req.Headers[3].Value);

        var vars = r.NewVariables.ToDictionary(v => v.Key);
        Assert.Equal("https://api.shop.test:8443", vars["baseUrl"].Value);
        Assert.False(vars["baseUrl"].Secret);
        Assert.True(vars["token"].Secret);
        Assert.Equal("eyJ.real.token", vars["token"].Value);
        Assert.Equal("Bearer  eyJ.real.token", "Bearer  " + vars["token"].Value);
        Assert.True(vars["cookie"].Secret);
        Assert.Equal("sid=abc", vars["cookie"].Value);
        Assert.Equal("lang=en", vars["cookie_2"].Value);

        // non-bearer auth: whole value becomes the secret
        var basic = FlowToRequest.FromFlow(MakeFlow("GET", "http://127.0.0.1:5000", null, ("Authorization", "Basic dXNlcjpwYXNz")),
            new FlowToRequestOptions { MoveAuthToSecrets = true, ParameterizeBaseUrl = true });
        Assert.True(basic.Ok, basic.Error);
        Assert.Equal("{{token}}", basic.Request!.Headers[0].Value);
        Assert.Equal("Basic dXNlcjpwYXNz", basic.NewVariables.Single(v => v.Key == "token").Value);
        Assert.Equal("{{baseUrl}}", basic.Request.Url);
        Assert.Equal("http://127.0.0.1:5000", basic.NewVariables.Single(v => v.Key == "baseUrl").Value);
    }

    [Fact]
    public void FromFlow_json_fields_strings_keep_quotes_numbers_are_bare_Number()
    {
        var body = "{ \"code\" : \"007731\", \"qty\": 1.50, \"big\": 12345678901234567890, \"exp\": 1e5,\n  \"name\": \"5\\\" Bandage \\u00e9\", \"nested\": {\"a\": 1}, \"list\": [1], \"flag\": true, \"none\": null, \"blank\": \"\" }";
        var f = MakeFlow("POST", "https://api.shop.test/items", body, ("Content-Type", "application/json; charset=utf-8"));
        var r = FlowToRequest.FromFlow(f, new FlowToRequestOptions { ParameterizeJsonFields = true });
        Assert.True(r.Ok, r.Error);
        Assert.Equal(
            "{ \"code\" : \"{{code}}\", \"qty\": {{qty}}, \"big\": {{big}}, \"exp\": {{exp}},\n  \"name\": \"{{name}}\", \"nested\": {\"a\": 1}, \"list\": [1], \"flag\": true, \"none\": null, \"blank\": \"\" }",
            r.Request!.Body.Raw);
        var v = r.NewVariables.ToDictionary(x => x.Key);
        Assert.Equal(("007731", VarType.Text), (v["code"].Value, v["code"].Type));
        Assert.Equal(("1.50", VarType.Number), (v["qty"].Value, v["qty"].Type));
        Assert.Equal(("12345678901234567890", VarType.Number), (v["big"].Value, v["big"].Type));
        Assert.Equal(("1e5", VarType.Number), (v["exp"].Value, v["exp"].Type));
        Assert.Equal("5\" Bandage é", v["name"].Value);
        Assert.False(v.ContainsKey("blank"));
        Assert.False(v.ContainsKey("flag"));
        Assert.All(r.NewVariables, x => Assert.False(x.Secret));
        Assert.Contains(r.Warnings, w => w.Contains("\"blank\""));

        // putting the values back (strings JSON-escaped, numbers verbatim) gives the same JSON as captured
        var rebuilt = r.Request.Body.Raw!;
        foreach (var x in r.NewVariables)
            rebuilt = x.Type == VarType.Number
                ? rebuilt.Replace("{{" + x.Key + "}}", x.Value)
                : rebuilt.Replace("\"{{" + x.Key + "}}\"", JsonSerializer.Serialize(x.Value));
        using var a = JsonDocument.Parse(body);
        using var b = JsonDocument.Parse(rebuilt);
        Assert.Equal(Canonical(a.RootElement), Canonical(b.RootElement));
    }

    static string Canonical(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().Select(p => p.Name + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Canonical)) + "]",
        JsonValueKind.String => "s:" + e.GetString(),
        _ => e.GetRawText(),
    };

    [Fact]
    public void FromFlow_never_lets_one_placeholder_stand_for_two_values()
    {
        // duplicate key in the body, and a field named like the token variable
        var body = "{\"code\":\"A\",\"code\":\"B\",\"token\":\"field-value\",\"baseUrl\":\"x\",\"$guid\":\"g\",\"a{b\":\"c\",\"ok\":\"y\"}";
        var f = MakeFlow("POST", "https://api.shop.test/items", body, ("Content-Type", "application/json"), ("Authorization", "Bearer real"));
        var r = FlowToRequest.FromFlow(f, new FlowToRequestOptions { ParameterizeJsonFields = true, MoveAuthToSecrets = true, ParameterizeBaseUrl = true });
        Assert.True(r.Ok, r.Error);
        Assert.Equal("{\"code\":\"A\",\"code\":\"B\",\"token\":\"field-value\",\"baseUrl\":\"x\",\"$guid\":\"g\",\"a{b\":\"c\",\"ok\":\"{{ok}}\"}", r.Request!.Body.Raw);
        Assert.Equal(r.NewVariables.Count, r.NewVariables.Select(v => v.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("real", r.NewVariables.Single(v => v.Key == "token").Value);
        Assert.True(r.Warnings.Count(w => w.StartsWith("Field ")) >= 5);
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF, 0xFE }, "application/json")]
    [InlineData(new byte[] { 0x7B, 0x00, 0x7D }, "application/json")]
    [InlineData(new byte[] { 0x41, 0x42 }, "application/octet-stream")]
    [InlineData(new byte[] { 0x41, 0x42 }, "image/png")]
    [InlineData(new byte[] { 0x1F, 0x8B, 0x08, 0x00 }, null)]
    public void FromFlow_refuses_binary_bodies(byte[] bytes, string? contentType)
    {
        var f = MakeFlow("POST", "https://api.shop.test/x", null);
        f.RequestBody = bytes;
        if (contentType is not null) f.RequestHeaders.Add(new("Content-Type", contentType));
        var r = FlowToRequest.FromFlow(f);
        Assert.False(r.Ok);
        Assert.Null(r.Request);
        Assert.Contains("binary", r.Error);
    }

    [Fact]
    public void FromFlow_refuses_when_the_captured_body_may_not_be_what_was_sent()
    {
        // body not captured (note)
        var f1 = MakeFlow("POST", "https://api.shop.test/x", null, ("Content-Type", "application/json"));
        f1.RequestBodyNote = "Body not captured: 9 MB is over the 8 MB limit.";
        Assert.Contains("not captured", FlowToRequest.FromFlow(f1).Error);

        // Content-Length says there was a body, none captured
        var f2 = MakeFlow("POST", "https://api.shop.test/x", null, ("Content-Length", "15"));
        Assert.False(FlowToRequest.FromFlow(f2).Ok);

        // chunked body not captured
        var f3 = MakeFlow("POST", "https://api.shop.test/x", null, ("Transfer-Encoding", "chunked"));
        Assert.False(FlowToRequest.FromFlow(f3).Ok);

        // captured body shorter than Content-Length (truncated)
        var f4 = MakeFlow("POST", "https://api.shop.test/x", "{\"a\":1}", ("Content-Type", "application/json"), ("Content-Length", "500"));
        Assert.Contains("Content-Length", FlowToRequest.FromFlow(f4).Error);

        // at the capture limit: may be cut short
        var f5 = MakeFlow("POST", "https://api.shop.test/x", null, ("Content-Type", "text/plain"));
        f5.RequestBody = Enumerable.Repeat((byte)'a', 8 * 1024 * 1024).ToArray();
        Assert.Contains("capture limit", FlowToRequest.FromFlow(f5).Error);

        // multipart
        var f6 = MakeFlow("POST", "https://api.shop.test/x", "--b\r\n\r\nx\r\n--b--", ("Content-Type", "multipart/form-data; boundary=b"));
        Assert.Contains("multipart", FlowToRequest.FromFlow(f6).Error);

        // CR/LF in a header value
        var f7 = MakeFlow("GET", "https://api.shop.test/x", null, ("X-Evil", "a\r\nX-Injected: 1"));
        Assert.False(FlowToRequest.FromFlow(f7).Ok);

        // tunnel, non-http URL, empty method
        var f8 = MakeFlow("CONNECT", "https://api.shop.test:443", null); f8.IsTunnel = true;
        Assert.False(FlowToRequest.FromFlow(f8).Ok);
        var f9 = new Flow { Method = "GET", Url = "ftp://api.shop.test/x" };
        Assert.False(FlowToRequest.FromFlow(f9).Ok);
        var f10 = new Flow { Method = "GET", Url = "/relative" };
        Assert.False(FlowToRequest.FromFlow(f10).Ok);
        var f11 = new Flow { Method = " ", Url = "https://api.shop.test/x" };
        Assert.False(FlowToRequest.FromFlow(f11).Ok);
        Assert.False(FlowToRequest.FromFlow(null!).Ok);

        // a matching Content-Length is fine; an empty GET is fine
        var ok = MakeFlow("POST", "https://api.shop.test/x", "{\"a\":1}", ("Content-Type", "application/json"), ("Content-Length", "7"));
        Assert.True(FlowToRequest.FromFlow(ok).Ok);
        var get = FlowToRequest.FromFlow(MakeFlow("GET", "https://api.shop.test/x", null));
        Assert.True(get.Ok);
        Assert.Equal(BodyMode.None, get.Request!.Body.Mode);
    }

    [Fact]
    public void FromFlow_form_bodies_are_split_exactly_or_kept_raw()
    {
        var f = MakeFlow("POST", "https://api.shop.test/x", "code=007731&name=5%22+Bandage&price=1.50&empty=&u=%C3%A9", ("Content-Type", "application/x-www-form-urlencoded"));
        var r = FlowToRequest.FromFlow(f);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(BodyMode.UrlEncoded, r.Request!.Body.Mode);
        Assert.Equal(new[] { ("code", "007731"), ("name", "5\" Bandage"), ("price", "1.50"), ("empty", ""), ("u", "é") },
            r.Request.Body.Fields.Select(x => (x.Key, x.Value)));

        foreach (var bad in new[] { "a=1&flag", "a=%ZZ", "a=%E9", "a=1&&b=2", "=v" })
        {
            var g = FlowToRequest.FromFlow(MakeFlow("POST", "https://api.shop.test/x", bad, ("Content-Type", "application/x-www-form-urlencoded")));
            Assert.True(g.Ok, g.Error);
            Assert.Equal(BodyMode.Raw, g.Request!.Body.Mode);
            Assert.Equal(bad, g.Request.Body.Raw);
            Assert.Contains(g.Warnings, w => w.Contains("raw text"));
        }
    }

    [Fact]
    public void FromFlow_warns_when_captured_text_already_has_placeholders()
    {
        var r = FlowToRequest.FromFlow(MakeFlow("POST", "https://api.shop.test/x", "{\"t\":\"{{x}}\"}", ("Content-Type", "application/json")));
        Assert.True(r.Ok);
        Assert.Contains(r.Warnings, w => w.Contains("{{"));

        var mapped = MakeFlow("POST", "https://api.shop.test/x", "{}", ("Content-Type", "application/json"));
        mapped.Mapped = "Remote"; mapped.Edited = true;
        var m = FlowToRequest.FromFlow(mapped);
        Assert.True(m.Ok);
        Assert.Contains(m.Warnings, w => w.Contains("map rule"));
        Assert.Contains(m.Warnings, w => w.Contains("breakpoint"));
    }

    // ───────────────────────── CollectionStore ─────────────────────────

    sealed class RefusingSecretStore : ISecretStore
    {
        public int SetCalls;
        public string? Get(string name) => null;
        public bool Set(string name, string value) { SetCalls++; return false; }
        public void Delete(string name) { }
    }

    sealed class ThrowingSecretStore : ISecretStore
    {
        public string? Get(string name) => throw new IOException("keychain locked");
        public bool Set(string name, string value) => throw new IOException("keychain locked");
        public void Delete(string name) { }
    }

    CollectionStore NewStore(ISecretStore? secrets = null) => new(_dir, secrets ?? new InMemorySecretStore());

    static RunCollection SampleCollection(string secret = "tok-SUPER-secret-1") => new()
    {
        Name = "Shop",
        Variables =
        {
            new Variable("baseUrl", "https://api.shop.test"),
            new Variable("token", secret) { Secret = true },
            new Variable("code", "007731"),
        },
        Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "{{token}}" } },
        Items =
        {
            new CollectionFolder
            {
                Name = "F",
                Items = { new RequestItem { Name = "Create", Method = "POST", Url = "{{baseUrl}}/items", Body = new RequestBody { Mode = BodyMode.Raw, Language = "json", Raw = "{\"code\":\"{{code}}\",\"qty\":1.50}" } } },
            },
        },
    };

    [Fact]
    public void Store_saves_atomically_keeps_bak_and_loads_back()
    {
        var store = NewStore();
        var c = SampleCollection();
        var before = DateTime.UtcNow.AddSeconds(-1);
        Assert.True(store.SaveCollection(c).Ok);
        var path = Path.Combine(_dir, "collections", c.Id + ".json");
        Assert.True(File.Exists(path));
        Assert.Equal(Path.Combine(_dir, "collections"), store.CollectionsDir);
        Assert.True(c.Updated >= before);
        var firstText = File.ReadAllText(path);
        Assert.Contains("\"kind\": \"folder\"", firstText); // indented RunJson

        c.Name = "Shop v2";
        Assert.True(store.SaveCollection(c).Ok);
        Assert.True(File.Exists(path + ".bak"));
        Assert.Equal(firstText, File.ReadAllText(path + ".bak"));
        Assert.Empty(Directory.GetFiles(store.CollectionsDir).Where(f => f.Contains(".tmp")));

        var loaded = store.LoadCollection(c.Id);
        Assert.True(loaded.Ok, loaded.Error);
        Assert.Equal(RunJson.Serialize(c), RunJson.Serialize(loaded.Value!));
        Assert.Equal("{\"code\":\"{{code}}\",\"qty\":1.50}", loaded.Value!.AllRequests().Single().Body.Raw);

        var all = store.LoadCollections();
        Assert.True(all.Ok);
        Assert.Single(all.Items);
    }

    [Fact]
    public void Store_never_writes_secret_values_to_json()
    {
        var secrets = new InMemorySecretStore();
        var store = NewStore(secrets);
        var c = SampleCollection("tok-SUPER-secret-1");
        Assert.True(store.SaveCollection(c).Ok);

        var text = File.ReadAllText(Path.Combine(store.CollectionsDir, c.Id + ".json"));
        Assert.DoesNotContain("tok-SUPER-secret-1", text);
        var tokenVar = c.Variables[1];
        Assert.True(tokenVar.IsSecretRef); // the object passed in was updated
        Assert.Equal(SecretRefs.MakeRef(SecretRefs.NameFor(c.Id, "token")), tokenVar.Value);
        Assert.Contains(tokenVar.Value!, text);
        Assert.Equal("tok-SUPER-secret-1", secrets.Get(SecretRefs.NameFor(c.Id, "token")));
        Assert.Equal("tok-SUPER-secret-1", store.ReadSecret(tokenVar));
        Assert.Equal("007731", store.ReadSecret(c.Variables[2]));

        // saving again does not re-store or lose it
        Assert.True(store.SaveCollection(c).Ok);
        Assert.Equal("tok-SUPER-secret-1", store.ReadSecret(store.LoadCollection(c.Id).Value!.Variables[1]));

        // environments too
        var env = new RunEnvironment { Name = "PROD", IsProduction = true, Variables = { new Variable("token", "env-SECRET-value-9") { Secret = true } } };
        Assert.True(store.SaveEnvironment(env).Ok);
        var envText = File.ReadAllText(Path.Combine(store.EnvironmentsDir, env.Id + ".json"));
        Assert.DoesNotContain("env-SECRET-value-9", envText);
        var envBack = store.LoadEnvironment(env.Id);
        Assert.True(envBack.Ok, envBack.Error);
        Assert.True(envBack.Value!.IsProduction);
        Assert.Equal("env-SECRET-value-9", store.ReadSecret(envBack.Value.Variables[0]));
        // the same key in a different owner never shares a store entry
        Assert.NotEqual(SecretRefs.NameOf(envBack.Value.Variables[0].Value), SecretRefs.NameOf(c.Variables[1].Value));
    }

    [Fact]
    public void Store_refusing_a_secret_writes_nothing_and_leaves_object_unchanged()
    {
        var refusing = new RefusingSecretStore();
        var store = NewStore(refusing);
        var c = SampleCollection("tok-SUPER-secret-1");
        var updated = c.Updated;
        var r = store.SaveCollection(c);
        Assert.False(r.Ok);
        Assert.Contains("token", r.Error);
        Assert.False(File.Exists(Path.Combine(store.CollectionsDir, c.Id + ".json")));
        Assert.Equal("tok-SUPER-secret-1", c.Variables[1].Value);
        Assert.Equal(updated, c.Updated);

        // existing file stays untouched
        var ok = NewStore();
        var c2 = SampleCollection();
        Assert.True(ok.SaveCollection(c2).Ok);
        var path = Path.Combine(_dir, "collections", c2.Id + ".json");
        var before = File.ReadAllText(path);
        c2.Variables.Add(new Variable("pw", "another-secret-777") { Secret = true });
        Assert.False(store.SaveCollection(c2).Ok);
        Assert.Equal(before, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".bak"));

        // a throwing store is also a refusal, not a crash
        var t = new CollectionStore(_dir, new ThrowingSecretStore());
        var c3 = SampleCollection();
        var tr = t.SaveCollection(c3);
        Assert.False(tr.Ok);
        Assert.Contains("keychain locked", tr.Error);
        Assert.Null(t.ReadSecret(new Variable("x", SecretRefs.MakeRef("n")) { Secret = true }));
        Assert.False(t.SetSecret(Guid.NewGuid(), new Variable("x", ""), "v").Ok);
        Assert.False(new CollectionStore(_dir, refusing).SaveEnvironment(new RunEnvironment { Variables = { new Variable("s", "zzzzzzzzz") { Secret = true } } }).Ok);
    }

    [Fact]
    public void Store_refuses_secret_pasted_literally_elsewhere()
    {
        var store = NewStore();
        var c = SampleCollection("tok-SUPER-secret-1");
        c.AllRequests().Single().Headers.Add(new KeyValueItem("X-Token", "tok-SUPER-secret-1"));
        var r = store.SaveCollection(c);
        Assert.False(r.Ok);
        Assert.Contains("plain text", r.Error);
        Assert.False(File.Exists(Path.Combine(store.CollectionsDir, c.Id + ".json")));
        Assert.Equal("tok-SUPER-secret-1", c.Variables[1].Value); // restored, so the user can fix and retry
    }

    [Fact]
    public void Store_refuses_ambiguous_ids_and_secret_names()
    {
        var store = NewStore();
        var c = SampleCollection();
        var dupId = Guid.NewGuid();
        c.Items.Add(new RequestItem { Id = dupId, Name = "A", Method = "POST", Url = "https://api.shop.test/a" });
        c.Items.Add(new RequestItem { Id = dupId, Name = "B", Method = "DELETE", Url = "https://api.shop.test/b" });
        var r = store.SaveCollection(c);
        Assert.False(r.Ok);
        Assert.Contains("repeated id", r.Error);

        var c2 = SampleCollection();
        c2.Variables.Add(new Variable("token", "second-value-123") { Secret = true, Enabled = false });
        var r2 = store.SaveCollection(c2);
        Assert.False(r2.Ok);
        Assert.Contains("\"token\"", r2.Error);
        Assert.Equal("tok-SUPER-secret-1", c2.Variables[1].Value);

        var env = new RunEnvironment { Variables = { new Variable("k", "aaaaaaaaaa") { Secret = true }, new Variable("k", "bbbbbbbbbb") { Secret = true } } };
        Assert.False(store.SaveEnvironment(env).Ok);
        Assert.False(store.SaveCollection(new RunCollection { Id = Guid.Empty }).Ok);
        Assert.False(store.SaveCollection(null!).Ok);
    }

    [Fact]
    public void Store_surfaces_corrupt_files_and_never_uses_the_bak()
    {
        var store = NewStore();
        var good = SampleCollection();
        Assert.True(store.SaveCollection(good).Ok);
        var bad = SampleCollection();
        Assert.True(store.SaveCollection(bad).Ok);
        Assert.True(store.SaveCollection(bad).Ok); // now a .bak exists
        var badPath = Path.Combine(store.CollectionsDir, bad.Id + ".json");
        File.WriteAllText(badPath, "{ \"id\": \"" + bad.Id + "\", \"name\": ");

        var one = store.LoadCollection(bad.Id);
        Assert.False(one.Ok);
        Assert.Null(one.Value);
        Assert.Contains(bad.Id + ".json", one.Error);
        Assert.Contains("corrupt", one.Error);
        Assert.Contains("backup", one.Error);
        Assert.Contains("not used", one.Error);
        Assert.StartsWith("{ \"id\"", File.ReadAllText(badPath)); // left as is for the user to inspect

        var all = store.LoadCollections();
        Assert.False(all.Ok);
        Assert.Single(all.Items);
        Assert.Equal(good.Id, all.Items[0].Id);
        Assert.Contains(all.Errors, e => e.Contains(bad.Id + ".json"));

        // missing file
        var missing = store.LoadCollection(Guid.NewGuid());
        Assert.False(missing.Ok);
        Assert.Contains("not found", missing.Error);

        // invalid UTF-8 and the JSON literal null
        File.WriteAllBytes(badPath, [0x7B, 0xFF, 0x7D]);
        Assert.False(store.LoadCollection(bad.Id).Ok);
        File.WriteAllText(badPath, "null");
        Assert.False(store.LoadCollection(bad.Id).Ok);

        // unknown node kind
        File.WriteAllText(badPath, RunJson.Serialize(bad, true).Replace("\"kind\": \"folder\"", "\"kind\": \"spaceship\""));
        Assert.False(store.LoadCollection(bad.Id).Ok);
    }

    [Fact]
    public void Store_refuses_files_with_wrong_id_newer_schema_or_duplicate_ids()
    {
        var store = NewStore();
        var c = SampleCollection();
        Assert.True(store.SaveCollection(c).Ok);
        var path = Path.Combine(store.CollectionsDir, c.Id + ".json");

        // a copy of another collection's file under a different name
        var otherId = Guid.NewGuid();
        File.Copy(path, Path.Combine(store.CollectionsDir, otherId + ".json"));
        var wrong = store.LoadCollection(otherId);
        Assert.False(wrong.Ok);
        Assert.Contains("does not match", wrong.Error);

        var newer = RunJson.Clone(c); newer.SchemaVersion = 2;
        File.WriteAllText(path, RunJson.Serialize(newer, true));
        Assert.Contains("newer version", store.LoadCollection(c.Id).Error);

        var dup = RunJson.Clone(c); dup.SchemaVersion = 1;
        var req = dup.AllRequests().Single();
        dup.Items.Add(new RequestItem { Id = req.Id, Name = "dup" });
        File.WriteAllText(path, RunJson.Serialize(dup, true));
        Assert.Contains("repeated id", store.LoadCollection(c.Id).Error);

        // stray files: .bak/.deleted/.tmp ignored, non-guid names reported
        File.WriteAllText(Path.Combine(store.CollectionsDir, "notes.json"), "{}");
        File.WriteAllText(Path.Combine(store.CollectionsDir, Guid.NewGuid() + ".json.tmp"), "x");
        var all = store.LoadCollections();
        Assert.Contains(all.Errors, e => e.StartsWith("notes.json"));
        Assert.DoesNotContain(all.Errors, e => e.Contains(".tmp") || e.Contains(".bak"));
    }

    [Fact]
    public void Store_delete_renames_to_deleted_and_keeps_older_copies()
    {
        var store = NewStore();
        var c = SampleCollection();
        Assert.True(store.SaveCollection(c).Ok);
        var path = Path.Combine(store.CollectionsDir, c.Id + ".json");
        Assert.True(store.DeleteCollection(c.Id).Ok);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(path + ".deleted"));
        Assert.Empty(store.LoadCollections().Items);
        Assert.False(store.DeleteCollection(c.Id).Ok); // nothing to delete

        c.Name = "again";
        Assert.True(store.SaveCollection(c).Ok);
        Assert.True(store.DeleteCollection(c.Id).Ok);
        Assert.Contains("again", File.ReadAllText(path + ".deleted"));
        Assert.Single(Directory.GetFiles(store.CollectionsDir).Where(f => Path.GetFileName(f).StartsWith(c.Id + ".json.deleted.", StringComparison.Ordinal)));

        var env = new RunEnvironment { Name = "E" };
        Assert.True(store.SaveEnvironment(env).Ok);
        Assert.Single(store.LoadEnvironments().Items);
        Assert.True(store.DeleteEnvironment(env.Id).Ok);
        Assert.Empty(store.LoadEnvironments().Items);
        Assert.True(File.Exists(Path.Combine(store.EnvironmentsDir, env.Id + ".json.deleted")));
    }

    [Fact]
    public void Store_SetSecret_and_ReadSecret()
    {
        var secrets = new InMemorySecretStore();
        var store = NewStore(secrets);
        var owner = Guid.NewGuid();
        var v = new Variable("apiKey", "");
        Assert.True(store.SetSecret(owner, v, "k-777").Ok);
        Assert.True(v.Secret);
        Assert.True(v.IsSecretRef);
        Assert.Equal("k-777", store.ReadSecret(v));
        Assert.Equal("k-777", secrets.Get(SecretRefs.NameFor(owner, "apiKey")));

        // reference whose value is gone: null (never "" which could be sent)
        secrets.Delete(SecretRefs.NameFor(owner, "apiKey"));
        Assert.Null(store.ReadSecret(v));
        // raw in-memory secret
        Assert.Equal("raw", store.ReadSecret(new Variable("x", "raw") { Secret = true }));
        Assert.False(store.SetSecret(Guid.Empty, new Variable("x", ""), "v").Ok);
        Assert.False(new CollectionStore(_dir, new RefusingSecretStore()).SetSecret(owner, new Variable("y", "old"), "v").Ok);
    }

    [Fact]
    public void Store_load_all_with_no_folder_is_empty_and_ok()
    {
        var store = new CollectionStore(Path.Combine(_dir, "nothing-here"), new InMemorySecretStore());
        Assert.True(store.LoadCollections().Ok);
        Assert.Empty(store.LoadEnvironments().Items);
    }

    [Fact]
    public void Postman_import_saved_through_store_keeps_values_and_hides_secrets()
    {
        var secrets = new InMemorySecretStore();
        var store = NewStore(secrets);
        var c = ImportFixture(out _);
        var env = PostmanCollectionFormat.ImportEnvironment(EnvFixture).Environment!;
        Assert.True(store.SaveCollection(c).Ok);
        Assert.True(store.SaveEnvironment(env).Ok);

        var cText = File.ReadAllText(Path.Combine(store.CollectionsDir, c.Id + ".json"));
        var eText = File.ReadAllText(Path.Combine(store.EnvironmentsDir, env.Id + ".json"));
        Assert.DoesNotContain("k-12345678-secret", cText);
        Assert.DoesNotContain("eyJhbGciOi.abc.def", eText);

        var back = store.LoadCollection(c.Id).Value!;
        Assert.Equal("1.50", back.Variables[1].Value);
        Assert.Equal("12345678901234567890", back.Variables[2].Value);
        Assert.Equal("k-12345678-secret", store.ReadSecret(back.Variables[4]));
        Assert.Equal(Canon(c), Canon(back));

        // exporting the stored collection without secrets never leaks the reference or the value
        var exported = PostmanCollectionFormat.Export(back);
        Assert.DoesNotContain("k-12345678-secret", exported);
        Assert.DoesNotContain(SecretRefs.Prefix, exported);
        var withSecrets = PostmanCollectionFormat.Export(back, new PostmanExportOptions { IncludeSecrets = true, Secrets = secrets });
        Assert.Contains("k-12345678-secret", withSecrets);
    }
}
