using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.Tests.Runner;

namespace TrafficScope.Tests;

/// <summary>
/// The app's JSON moved from the reflection serializer to source-generated metadata (CoreJsonContext, RunJsonContext)
/// so that the published app can be trimmed. These tests pin that every file is written byte for byte as the
/// reflection serializer wrote it, and that files written by older versions read back the same.
/// </summary>
public class JsonSourceGenTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ts-json-" + Guid.NewGuid().ToString("N"));
    public JsonSourceGenTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>RunJson's options as they were before source generation: same settings, reflection metadata.</summary>
    static JsonSerializerOptions ReflectionRunOptions(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
            WriteIndented = indented,
            AllowOutOfOrderMetadataProperties = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        o.Converters.Add(new JsonStringEnumConverter());
        o.MakeReadOnly();
        return o;
    }

    static readonly JsonSerializerOptions ReflCompact = ReflectionRunOptions(false);
    static readonly JsonSerializerOptions ReflIndented = ReflectionRunOptions(true);

    /// <summary>Same text both ways, compact and indented, and each side reads what the other wrote.</summary>
    static void SameRunJson<T>(T value)
    {
        foreach (var indented in new[] { false, true })
        {
            var refl = JsonSerializer.Serialize(value, indented ? ReflIndented : ReflCompact);
            var gen = RunJson.Serialize(value, indented);
            Assert.Equal(refl, gen);
            var readByGen = RunJson.Deserialize<T>(refl);
            Assert.Equal(refl, JsonSerializer.Serialize(readByGen, indented ? ReflIndented : ReflCompact));
            var readByRefl = JsonSerializer.Deserialize<T>(gen, ReflCompact);
            Assert.Equal(gen, RunJson.Serialize(readByRefl, indented));
        }
        Assert.Equal(JsonSerializer.Serialize(value, ReflCompact), RunJson.Serialize(RunJson.Clone(value)));
    }

    static void SameRunJsonUntyped(Type t, object value) =>
        typeof(JsonSourceGenTests).GetMethod(nameof(SameRunJson), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(t).Invoke(null, [value]);

    [Fact]
    public void Every_runner_json_type_with_default_values_matches_the_reflection_serializer()
    {
        // JsonSerializableAttribute does not expose its type; read the constructor argument.
        var types = typeof(RunJsonContext).GetCustomAttributesData()
            .Where(a => a.AttributeType == typeof(JsonSerializableAttribute))
            .Select(a => (Type)a.ConstructorArguments[0].Value!).ToList();
        Assert.Contains(typeof(JournalRecord), types);
        int checkedTypes = 0;
        foreach (var t in types)
        {
            if (t == typeof(string)) { SameRunJson("a \"quoted\" <tag> & é \u2028 line"); checkedTypes++; continue; }
            if (t.IsAbstract || t.GetConstructor(Type.EmptyTypes) is null) continue;
            SameRunJsonUntyped(t, Activator.CreateInstance(t)!);
            checkedTypes++;
        }
        // each journal record type, also through the base type (with its "type" discriminator)
        foreach (var d in typeof(JournalRecord).GetCustomAttributes<JsonDerivedTypeAttribute>())
        {
            SameRunJson((JournalRecord)Activator.CreateInstance(d.DerivedType)!);
            checkedTypes++;
        }
        Assert.True(checkedTypes > 30, $"only {checkedTypes} types checked");
    }

    [Fact]
    public void Runner_types_use_the_generated_metadata_and_other_types_fall_back_to_reflection()
    {
        var types = typeof(RunJsonContext).GetCustomAttributesData()
            .Where(a => a.AttributeType == typeof(JsonSerializableAttribute))
            .Select(a => (Type)a.ConstructorArguments[0].Value!).ToList();
        foreach (var t in types)
            Assert.Same(RunJsonContext.Default, RunJson.Options.GetTypeInfo(t).OriginatingResolver);
        // a type the Runner does not write itself still serializes as before (reflection fallback)
        var df = DataFileReader.Read(Encoding.UTF8.GetBytes("code,qty\n007,1\n"), "x.csv");
        Assert.IsType<DefaultJsonTypeInfoResolver>(RunJson.Options.GetTypeInfo(typeof(DataFile)).OriginatingResolver);
        Assert.Equal(JsonSerializer.Serialize(df, ReflCompact), JsonSerializer.Serialize(df, RunJson.Options));
        Assert.Equal(JsonSerializer.Serialize(df, ReflCompact), RunJson.Serialize(df));
    }

    [Fact]
    public void A_realistic_collection_and_environment_match_and_the_store_writes_the_same_files()
    {
        var imp = PostmanCollectionFormat.Import(RunnerCollectionTests.V21Fixture);
        Assert.True(imp.Ok, imp.Error);
        SameRunJson(imp.Collection!);
        foreach (var n in imp.Collection!.AllRequests()) { SameRunJson(n); SameRunJson<CollectionNode>(n); }
        var env = PostmanCollectionFormat.ImportEnvironment("""
            { "id": "5c1d9f00-0000-4000-8000-000000000002", "name": "Prod", "_postman_variable_scope": "environment",
              "values": [ { "key": "baseUrl", "value": "https://api.example.com", "enabled": true },
                          { "key": "off", "value": "x", "enabled": false } ] }
            """);
        Assert.True(env.Ok, env.Error);
        SameRunJson(env.Environment!);

        var store = new CollectionStore(_dir, new InMemorySecretStore());
        Assert.True(store.SaveCollection(imp.Collection).Ok);
        Assert.True(store.SaveEnvironment(env.Environment!).Ok);
        foreach (var f in Directory.GetFiles(Path.Combine(_dir, "collections")))
            Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<RunCollection>(File.ReadAllText(f), ReflCompact), ReflIndented), File.ReadAllText(f));
        foreach (var f in Directory.GetFiles(Path.Combine(_dir, "environments")))
            Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<RunEnvironment>(File.ReadAllText(f), ReflCompact), ReflIndented), File.ReadAllText(f));
        Assert.Equal(RunJson.Serialize(imp.Collection), RunJson.Serialize(store.LoadCollection(imp.Collection.Id).Value!));
    }

    [Fact]
    public async Task A_real_run_writes_journal_ledger_run_info_and_dry_run_exactly_as_the_reflection_serializer()
    {
        using var server = new ItemApiServer();
        server.Answer = body => body.Contains("\"B\"")
            ? (false, """{"head":{"StatusValue":400,"StatusMessage":"bad"}}""")
            : (false, """{"head":{"StatusValue":200,"StatusMessage":"OK"},"data":{"id":"srv-1"}}""");
        var collection = PostmanCollectionFormat.Import("""
            { "info": { "_postman_id": "1b6f0a52-0000-4000-8000-0000000000cc", "name": "Items",
                        "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
              "item": [ { "name": "Create", "request": { "method": "POST",
                  "header": [ { "key": "Content-Type", "value": "application/json" }, { "key": "Authorization", "value": "Bearer {{token}}" } ],
                  "body": { "mode": "raw", "raw": "{\"code\":\"{{code}}\",\"qty\":{{qty}}}" },
                  "url": { "raw": "{{baseUrl}}/api/items" } } } ] }
            """);
        Assert.True(collection.Ok, collection.Error);
        var env = new RunEnvironment { Name = "Local" };
        env.Variables.Add(new Variable { Key = "baseUrl", Value = $"http://127.0.0.1:{server.Port}" });
        env.Variables.Add(new Variable { Key = "token", Value = "tok-123456" });
        var csv = Path.Combine(_dir, "rows.csv");
        File.WriteAllText(csv, "code,qty\r\nA,1\r\nB,2\r\nC,3.50\r\n");
        var svc = new RunnerServices
        {
            Sender = new HttpSender(), Secrets = new InMemorySecretStore(), Clock = SystemClock.Instance,
            Store = new RunStore(_dir), Ledger = RunLedger.ForDataDir(_dir), AppVersion = "json", Machine = "json-machine",
        };
        var plan = new RunPlan
        {
            Collection = collection.Collection!, RequestId = collection.Collection!.AllRequests().Single().Id, Environment = env,
            DataFile = DataFileReader.Read(csv),
            Mapping = { new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number, Required = true } },
            BusinessKeyColumns = ["code"],
            SuccessRule = new SuccessRule { All = { Condition.JsonEquals("$.head.StatusValue", "200") }, ErrorMessagePath = "$.head.StatusMessage", CreatedIdPath = "$.data.id" },
            TestFirstRows = 1, DelayMs = 1,
        };
        var pre = new Preflight(new RequestPreparer(svc.Secrets, svc.Clock), svc.Ledger).Check(plan);
        Assert.Empty(pre.PlanErrors);
        foreach (var rc in pre.Rows.Where(r => r.Request is not null)) SameRunJson(rc.Request!.Redacted());
        var dry = DryRun.Write(plan, Path.Combine(_dir, "dry.jsonl"), svc.Secrets, svc.Clock, svc.Ledger);
        Assert.True(dry.Ok, dry.Error);
        foreach (var line in File.ReadAllLines(Path.Combine(_dir, "dry.jsonl")))
            Assert.Equal(line, JsonSerializer.Serialize(JsonSerializer.Deserialize<DryRunLine>(line, ReflCompact), ReflCompact));

        plan.ConfirmationText = pre.ExpectedConfirmation;
        var engine = new RunEngine(plan, svc);
        var run = engine.StartAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (engine.Status != RunStatus.AwaitingContinue && !run.IsCompleted && sw.ElapsedMilliseconds < 30000) await Task.Delay(10);
        Assert.True(engine.Continue());
        var st = await run;
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(Outcome.Failed, st.Get(2)!.State);
        var resend = await engine.ResendRowAsync(2, "{\"code\":\"B\",\"qty\":2,\"fixed\":true}", null, null);
        Assert.True(resend.Ok, resend.Error);
        SameRunJson(engine.Snapshot());
        SameRunJson(plan.EffectiveRule());
        SameRunJson(plan.SendOptions);

        var lines = File.ReadAllLines(svc.Store.JournalPath(engine.RunId!));
        var kinds = new HashSet<string>();
        foreach (var line in lines)
        {
            var refl = JsonSerializer.Deserialize<JournalRecord>(line, ReflCompact)!;
            kinds.Add(refl.GetType().Name);
            Assert.Equal(line, JsonSerializer.Serialize(refl, ReflCompact));           // the file is what reflection writes
            Assert.Equal(line, RunJson.Serialize(RunJson.Deserialize<JournalRecord>(line)));
            Assert.Equal(line, RunJournal.Serialize(RunJournal.Deserialize(line)!));
        }
        Assert.Superset(new HashSet<string> { "HeaderRecord", "SendingRecord", "DoneRecord", "PauseRecord", "ResumeRecord", "FinishRecord", "ResendRecord" }, kinds);

        foreach (var line in File.ReadAllLines(svc.Ledger.Path))
        {
            Assert.Equal(line, JsonSerializer.Serialize(JsonSerializer.Deserialize<LedgerEntry>(line, ReflCompact), ReflCompact));
            Assert.Equal(line, RunJson.Serialize(RunJson.Deserialize<LedgerEntry>(line)));
        }
        var info = File.ReadAllText(svc.Store.RunInfoPath(engine.RunId!));
        Assert.Equal(info, JsonSerializer.Serialize(JsonSerializer.Deserialize<RunInfo>(info, ReflCompact), ReflIndented));
        SameRunJson(svc.Store.LoadRunInfo(engine.RunId!).Value!);
        SameRunJson(new RunStore.LockFile { RunId = engine.RunId!, Pid = 42, Machine = "m", At = new DateTime(2026, 12, 24, 1, 2, 3, DateTimeKind.Utc) });
    }

    // ---------- app files: default options, PascalCase ----------

    static readonly JsonSerializerOptions DefaultReflection = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    static readonly JsonSerializerOptions DefaultReflectionIndented = new() { WriteIndented = true, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    [Fact]
    public void Settings_favourites_and_proxy_backups_are_written_as_before()
    {
        var s = new AppSettings { Theme = "Dark", MaskSecrets = true, DelayMs = 5, CollectionRenameDone = true,   // Load sets it once
            DecryptOnlyHosts = { "*.corp", "api.example.com" }, AutoStopWhenIdle = true };
        s.Mocks.Add(new MockRule { Name = "m", Method = "GET", UrlContains = "/x", Body = "{\"a\":\"<é>\"}", ExtraHeaders = "X-A: 1" });
        s.Breakpoints.Add(new BreakpointRule());
        s.Maps.Add(new MapRule());
        var store = new SettingsStore(_dir);
        store.Save(s);
        var file = File.ReadAllText(Path.Combine(_dir, "settings.json"));
        Assert.Equal(JsonSerializer.Serialize(s, DefaultReflectionIndented), file);
        Assert.Equal(file, JsonSerializer.Serialize(store.Load(), DefaultReflectionIndented));
        // a file written by an older version (reflection) loads the same
        File.WriteAllText(Path.Combine(_dir, "settings.json"), JsonSerializer.Serialize(s, DefaultReflectionIndented));
        Assert.Equal(file, JsonSerializer.Serialize(store.Load(), DefaultReflectionIndented));

        var favs = new List<AppEntry> { new("Curl", "/usr/bin/curl"), new("Chrome", "C:\\Program Files\\Google\\Chrome") { IsRunning = true } };
        var favJson = JsonSerializer.Serialize(favs, CoreJson.Indented.ListAppEntry);
        Assert.Equal(JsonSerializer.Serialize(favs, DefaultReflectionIndented), favJson);
        Assert.Equal(favJson, JsonSerializer.Serialize(JsonSerializer.Deserialize(favJson, CoreJson.Compact.ListAppEntry), DefaultReflectionIndented));

        var mac = new List<SystemProxy.MacProxy> { new("Wi-Fi", false, "proxy.corp", "8080"), new("USB 10/100 LAN", true, "10.0.0.1", "3128") };
        Assert.Equal(JsonSerializer.Serialize(mac, DefaultReflection), SystemProxy.MacBackupJson(mac));
        Assert.Equal(mac, SystemProxy.ParseMacBackupJson(JsonSerializer.Serialize(mac, DefaultReflection)));
        var win = new Dictionary<string, string?> { ["enable"] = "1", ["server"] = "corp:3128" };
        Assert.Equal(JsonSerializer.Serialize(win, DefaultReflection), SystemProxy.WindowsBackupJson(1, "corp:3128"));
        Assert.Equal(JsonSerializer.Serialize(new Dictionary<string, string?> { ["enable"] = null, ["server"] = null }, DefaultReflection), SystemProxy.WindowsBackupJson(null, null));
        var (e, srv) = SystemProxy.ParseWindowsBackupJson(JsonSerializer.Serialize(win, DefaultReflection));
        Assert.Equal(1, e); Assert.Equal("corp:3128", srv);
        Assert.ThrowsAny<Exception>(() => SystemProxy.ParseWindowsBackupJson("null"));   // LoadBackup catches it: no backup
    }

    [Fact]
    public void Indented_json_in_the_inspector_is_unchanged()
    {
        foreach (var json in new[] { "{\"a\":[1,2,{\"b\":null}],\"c\":\"<é> & \\u2028\"}", "[]", "\"x\"", "12.50", "{\"deep\":" + string.Concat(Enumerable.Repeat("[", 60)) + string.Concat(Enumerable.Repeat("]", 60)) + "}" })
        {
            using var d = JsonDocument.Parse(json);
            Assert.Equal(JsonSerializer.Serialize(d.RootElement, DefaultReflectionIndented), CoreJson.Indent(d.RootElement));
            if (json[0] is '{' or '[')
                Assert.Equal(JsonSerializer.Serialize(d.RootElement, DefaultReflectionIndented), Formatting.BodyText("application/json", Encoding.UTF8.GetBytes(json)));
        }
    }
}
