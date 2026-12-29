using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrafficScope.Core.Runner;
using static TrafficScope.Tests.Runner.RunnerFixtures;

#pragma warning disable CA1416   // the tests with file permissions end at once on Windows

namespace TrafficScope.Tests.Runner;

/// <summary>A run, its rest and its resent rows go to one server with one set of secrets (review findings LYNX-1, 3, 4, 5, 6 and W4, W5).</summary>
public class RunnerServerAddressTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeSender _sender = new();
    readonly RunnerServices _svc;

    public RunnerServerAddressTests() => _svc = Services(_dir, _sender);
    public void Dispose() => _dir.Dispose();

    const string Refused = "Start a new run with the same file";

    static RunPlan PlanTo(string baseUrl, string url = "{{baseUrl}}/items/{{code}}")
    {
        var p = Plan(Codes("A1", "B2", "C3"));
        p.Request!.Url = url;
        p.Collection.Variables.Clear();
        p.Environment!.Variables.Add(new Variable("baseUrl", baseUrl));
        p.TestFirstRows = 1;
        return p;
    }

    static RunPlan Again(RunPlan p, Action<RunPlan>? change = null)
    {
        var c = RunEngine.Freeze(p);
        change?.Invoke(c);
        return c;
    }

    static Variable Var(RunPlan p, string name) => p.Environment!.Variables.Single(v => v.Key == name);

    /// <summary>Sends the test row and stops.</summary>
    async Task<RunEngine> TestRowOnly(RunPlan p)
    {
        var e = new RunEngine(p, _svc);
        var run = e.StartAsync();
        await WaitFor(() => e.Status is RunStatus.AwaitingContinue or RunStatus.Refused || run.IsCompleted, "test row");
        Assert.True(e.Status == RunStatus.AwaitingContinue, string.Join(" ", e.Snapshot().Errors));
        e.Stop();
        await run;
        return e;
    }

    /// <summary>Starts it; when it waits after the test row (so it was not refused) it is stopped.</summary>
    static async Task<RunState> Start(RunEngine e)
    {
        var run = e.StartAsync();
        await WaitFor(() => run.IsCompleted || e.Status == RunStatus.AwaitingContinue, "started");
        e.Stop();
        return await run;
    }

    List<string> Urls() { lock (_sender.Sent) return _sender.Sent.Select(s => s.Url).ToList(); }

    // ───────── LYNX-1 ─────────

    [Theory]
    [InlineData("https://his.test:8443", "https://his.test:9443")]
    [InlineData("https://his.test:8443", "http://his.test:8443")]
    [InlineData("https://his.test", "http://his.test")]
    [InlineData("https://his.test/test", "https://his.test/prod")]
    [InlineData("https://his.test", "https://other.test")]
    public async Task ARunIsNotContinuedAtAnotherServer(string was, string now)
    {
        var p = PlanTo(was);
        var e = await TestRowOnly(p);
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => Var(x, "baseUrl").Value = now), _svc);
        if (r.Ok) await Start(r.Value!);
        Assert.Single(Urls());
        Assert.False(r.Ok);
        Assert.Contains(Refused, r.Error);
        Assert.Contains(was, r.Error);
        Assert.Contains(now, r.Error);
    }

    [Fact]
    public async Task AFixedPartInTheMiddleOfTheAddressCountsToo()
    {
        var p = PlanTo("https://his.test", "{{baseUrl}}/{{site}}/items/{{code}}");
        p.Environment!.Variables.Add(new Variable("site", "test"));
        var e = await TestRowOnly(p);
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => Var(x, "site").Value = "live"), _svc);
        Assert.False(r.Ok);
        Assert.Contains("https://his.test/live/items/{{code}}", r.Error);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task AnUnknownOrFailedRowIsNotSentAgainToAnotherServer(bool failed)
    {
        _sender.Handler = (_, _, _) => Task.FromResult(failed ? FakeSender.Resp(500, "busy") : FakeSender.Unknown());
        var p = PlanTo("https://his.test:8443");
        var e = await TestRowOnly(p);
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => Var(x, "baseUrl").Value = "https://his.test:9443"), _svc);
        var sent = r.Ok ? await r.Value!.ResendRowAsync(1, null, null, "checked") : new ResendResult();
        Assert.False(sent.Ok);
        Assert.Single(Urls());
        // the same server: allowed
        _sender.Handler = null;
        var same = RunEngine.Reopen(e.RunId!, Again(p), _svc);
        Assert.True(same.Ok, same.Error);
        Assert.True((await same.Value!.ResendRowAsync(1, null, null, "checked")).Ok);
        Assert.Equal(2, Urls().Count);
    }

    [Fact]
    public async Task AnotherValueThatIsNotTheAddressMayChangeAndTheRunFinishes()
    {
        var p = PlanTo("https://his.test:8443/v1");
        p.Environment!.Variables.Add(new Variable("org", "1"));
        p.Request!.Body.Raw = "{\"code\":\"{{code}}\",\"org\":\"{{org}}\"}";
        var e = await TestRowOnly(p);
        // the default port and the case of the host are the same server
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => { Var(x, "org").Value = "2"; Var(x, "baseUrl").Value = "https://HIS.test:8443/v1"; }), _svc);
        Assert.True(r.Ok, r.Error);
        var run = r.Value!.StartAsync();
        await WaitFor(() => r.Value.Status == RunStatus.AwaitingContinue, "test row"); r.Value.Continue();
        Assert.Equal(RunStatus.Finished, (await run).Status);
        Assert.Equal(3, Urls().Count);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task AnAddressThatChangesAfterTheRunWasOpenedIsNoticedBeforeSending(bool resend)
    {
        var p = PlanTo("");
        Var(p, "baseUrl").Secret = true; Var(p, "baseUrl").Value = SecretRefs.MakeRef("base");
        _svc.Secrets.Set("base", "https://his.test/test");
        var e = await TestRowOnly(p);
        var r = RunEngine.Reopen(e.RunId!, Again(p), _svc);
        Assert.True(r.Ok, r.Error);
        _svc.Secrets.Set("base", "https://his.test/prod");
        var error = resend ? (await r.Value!.ResendRowAsync(1, null, null, "checked")).Error : string.Join(" ", (await Start(r.Value!)).Errors);
        Assert.Single(Urls());
        Assert.Contains(Refused, error);
        Assert.DoesNotContain("his.test/", error);   // a secret address is not shown
        Assert.False(RunEngine.Reopen(e.RunId!, Again(p), _svc).Ok);
        // and nothing about it was written down
        foreach (var f in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories)) Assert.DoesNotContain("his.test/test", File.ReadAllText(f));
    }

    string WithoutTarget(string runId)
    {
        var path = _svc.Store.JournalPath(runId);
        var lines = File.ReadAllText(path).Split('\n');
        var header = JsonNode.Parse(lines[0])!.AsObject();
        header["plan"]!.AsObject().Remove("target");
        lines[0] = header.ToJsonString(RunJson.Options);
        File.WriteAllText(path, string.Join('\n', lines));
        return runId;
    }

    [Fact]
    public async Task ARunOfAnOlderVersionStillOpensAndIsCheckedTheSame()
    {
        var p = PlanTo("https://his.test:8443/test");
        var id = WithoutTarget((await TestRowOnly(p)).RunId!);
        Assert.False(RunEngine.Reopen(id, Again(p, x => Var(x, "baseUrl").Value = "https://his.test:9443/test"), _svc).Ok);
        Assert.False(RunEngine.Reopen(id, Again(p, x => Var(x, "baseUrl").Value = "https://his.test:8443/prod"), _svc).Ok);
        var same = RunEngine.Reopen(id, Again(p), _svc);
        Assert.True(same.Ok, same.Error);
        Assert.True(_svc.Store.LoadRunState(id).Ok);
    }

    // ───────── values after the "?" ─────────

    const string WithDb = "{{baseUrl}}/items/{{code}}?db={{db}}&id={{code}}";

    static RunPlan PlanWithDb(string db = "test", string url = WithDb, string baseUrl = "https://his.test")
    {
        var p = PlanTo(baseUrl, url);
        p.Environment!.Variables.Add(new Variable("db", db));
        return p;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task ARunIsNotContinuedWithAnotherValueInTheQuery(bool olderVersion)
    {
        var p = PlanWithDb();
        var id = (await TestRowOnly(p)).RunId!;
        if (olderVersion) WithoutTarget(id);
        var r = RunEngine.Reopen(id, Again(p, x => Var(x, "db").Value = "prod"), _svc);
        if (r.Ok) await Start(r.Value!);
        Assert.Single(Urls());
        Assert.False(r.Ok);
        Assert.Contains(Refused, r.Error);
        Assert.Contains("\"db\" was \"test\", and now it is \"prod\"", r.Error);
        var same = RunEngine.Reopen(id, Again(p), _svc);
        Assert.True(same.Ok, same.Error);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task ARowIsNotSentAgainWithAnotherValueInTheQuery(bool failed)
    {
        _sender.Handler = (_, _, _) => Task.FromResult(failed ? FakeSender.Resp(500, "busy") : FakeSender.Unknown());
        var p = PlanWithDb();
        var e = await TestRowOnly(p);
        _sender.Handler = null;
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => Var(x, "db").Value = "prod"), _svc);
        var sent = r.Ok ? await r.Value!.ResendRowAsync(1, null, null, "checked") : new ResendResult();
        Assert.False(sent.Ok);
        Assert.Single(Urls());
        var same = RunEngine.Reopen(e.RunId!, Again(p), _svc);
        Assert.True((await same.Value!.ResendRowAsync(1, null, null, "checked")).Ok);
        Assert.Equal(2, Urls().Count);
    }

    [Fact]
    public async Task AQueryInsideTheBaseAddressCountsToo()
    {
        var p = PlanTo("https://his.test/api?db=test", "{{baseUrl}}&id={{code}}");
        var e = await TestRowOnly(p);
        foreach (var other in new[] { "https://his.test/api?db=prod", "https://his.test/api?x=1", "https://his.test/api?db=test&live=1" })
        {
            var r = RunEngine.Reopen(e.RunId!, Again(p, x => Var(x, "baseUrl").Value = other), _svc);
            Assert.False(r.Ok, other);
            Assert.Contains(Refused, r.Error);
        }
        Assert.True(RunEngine.Reopen(e.RunId!, Again(p), _svc).Ok);
    }

    [Fact]
    public async Task AValueOfTheCollectionOrAnOverridingEnvironmentCountsToo()
    {
        var p = PlanTo("https://his.test", WithDb);
        p.Collection.Variables.Add(new Variable("db", "test"));
        var e = await TestRowOnly(p);
        Assert.False(RunEngine.Reopen(e.RunId!, Again(p, x => x.Collection.Variables.Single(v => v.Key == "db").Value = "prod"), _svc).Ok);
        Assert.False(RunEngine.Reopen(e.RunId!, Again(p, x => x.Environment!.Variables.Add(new Variable("db", "prod"))), _svc).Ok);
        var same = RunEngine.Reopen(e.RunId!, Again(p, x => x.Environment!.Variables.Add(new Variable("db", "test"))), _svc);
        Assert.True(same.Ok, same.Error);   // from another place, but the same value
    }

    [Fact]
    public async Task ValuesOfTheRowsGeneratedValuesAndOtherVariablesDoNotStopTheRun()
    {
        var p = PlanWithDb(url: "{{baseUrl}}/items/{{code}}?db={{db}}&id={{code}}&n={{$guid}}#{{note}}");
        p.Environment!.Variables.Add(new Variable("note", "a"));
        p.Environment.Variables.Add(new Variable("org", "1"));
        p.Environment.Variables.Add(new Variable("code", "not used: the column wins"));
        p.Request!.Body.Raw = "{\"code\":\"{{code}}\",\"org\":\"{{org}}\"}";
        var e = await TestRowOnly(p);
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => { Var(x, "org").Value = "2"; Var(x, "note").Value = "b"; Var(x, "code").Value = "other"; }), _svc);
        Assert.True(r.Ok, r.Error);
        var run = r.Value!.StartAsync();
        await WaitFor(() => r.Value.Status == RunStatus.AwaitingContinue, "test row"); r.Value.Continue();
        Assert.Equal(RunStatus.Finished, (await run).Status);
        Assert.Equal(3, Urls().Count);
        Assert.All(Urls(), u => Assert.Contains("?db=test&id=", u));
    }

    [Fact]
    public async Task ASecretInTheQueryHasToBeTheSameAndIsNeverShown()
    {
        var p = PlanWithDb();
        Var(p, "db").Secret = true; Var(p, "db").Value = SecretRefs.MakeRef("db");
        _svc.Secrets.Set("db", "OLD-SECRET");
        var e = await TestRowOnly(p);
        var opened = RunEngine.Reopen(e.RunId!, Again(p), _svc);
        Assert.True(opened.Ok, opened.Error);
        _svc.Secrets.Set("db", "NEW-SECRET");
        var errors = new[]
        {
            RunEngine.Reopen(e.RunId!, Again(p), _svc).Error,
            (await opened.Value!.ResendRowAsync(1, null, null, "checked")).Error,
            string.Join(" ", (await Start(opened.Value!)).Errors),
            RunEngine.Reopen(e.RunId!, Again(p, x => { Var(x, "db").Secret = false; Var(x, "db").Value = "NEW-SECRET"; }), _svc).Error,   // no longer marked as secret
        };
        Assert.Single(Urls());
        Assert.All(errors, x => { Assert.Contains(Refused, x); Assert.DoesNotContain("-SECRET", x); });
        foreach (var f in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories)) Assert.DoesNotContain("-SECRET", File.ReadAllText(f));
    }

    [Fact]
    public async Task ASecretThatIsAWholePartOfTheQueryIsNotShownAsAName()
    {
        var p = PlanTo("https://his.test", "{{baseUrl}}/items/{{code}}?{{k}}");
        p.Environment!.Variables.Add(new Variable("k", SecretRefs.MakeRef("k")) { Secret = true });
        _svc.Secrets.Set("k", "OLD-SECRET");
        var e = await TestRowOnly(p);
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => { Var(x, "k").Secret = false; Var(x, "k").Value = "OLD-SECRET"; }), _svc);
        Assert.False(r.Ok);
        Assert.Contains(Refused, r.Error);
        Assert.DoesNotContain("-SECRET", r.Error);
    }

    [Fact]
    public async Task AKeyThatWasNotMarkedAsSecretIsNotShownEither()
    {
        var p = PlanTo("https://his.test", "{{baseUrl}}/items/{{code}}?api_key={{k}}");
        p.Environment!.Variables.Add(new Variable("k", "PLAIN-1"));
        var e = await TestRowOnly(p);
        var r = RunEngine.Reopen(e.RunId!, Again(p, x => Var(x, "k").Value = "PLAIN-2"), _svc);
        Assert.False(r.Ok);
        Assert.Contains("api_key", r.Error);
        Assert.DoesNotContain("PLAIN-", r.Error);
    }

    // ───────── an API key that the sign-in puts after the "?" ─────────

    static RunPlan PlanWithKey(string value, string where = "query")
    {
        var p = PlanWithDb(url: "{{baseUrl}}/items/{{code}}?id={{code}}");
        p.Collection.Auth = new AuthSpec { Type = AuthType.ApiKey, Values = { [AuthSpec.Key] = "db", [AuthSpec.Value] = value, [AuthSpec.In] = where } };
        return p;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task ASignInValueInTheQueryCountsLikeAnyOther(bool olderVersion)
    {
        var p = PlanWithKey("{{db}}");
        var id = (await TestRowOnly(p)).RunId!;
        Assert.EndsWith("&db=test", Urls().Single());
        if (olderVersion) WithoutTarget(id);
        var r = RunEngine.Reopen(id, Again(p, x => Var(x, "db").Value = "prod"), _svc);
        if (r.Ok) await Start(r.Value!);
        Assert.Single(Urls());
        Assert.False(r.Ok);
        Assert.Contains(Refused, r.Error);
        Assert.Contains("\"db\" was \"test\", and now it is \"prod\"", r.Error);
        foreach (var change in new Action<RunPlan>[] { x => x.Collection.Auth!.Values[AuthSpec.Key] = "site", x => x.Collection.Auth!.Values[AuthSpec.In] = "header", x => x.Collection.Auth = new AuthSpec() })
            Assert.False(RunEngine.Reopen(id, Again(p, change), _svc).Ok);
        var same = RunEngine.Reopen(id, Again(p), _svc);
        Assert.True(same.Ok, same.Error);
        var run = same.Value!.StartAsync();
        await WaitFor(() => same.Value.Status == RunStatus.AwaitingContinue, "test row"); same.Value.Continue();
        Assert.Equal(RunStatus.Finished, (await run).Status);
        Assert.Equal(3, Urls().Count);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task ASecretSignInValueInTheQueryHasToBeTheSameAndIsNeverShown(bool typedIn)
    {
        var p = PlanWithKey(typedIn ? "OLD-SECRET" : "{{db}}");
        if (!typedIn) { Var(p, "db").Secret = true; Var(p, "db").Value = SecretRefs.MakeRef("db"); }
        _svc.Secrets.Set("db", "OLD-SECRET");
        var id = (await TestRowOnly(p)).RunId!;
        var same = RunEngine.Reopen(id, Again(p), _svc);
        Assert.True(same.Ok, same.Error);
        _svc.Secrets.Set("db", "NEW-SECRET");
        var r = RunEngine.Reopen(id, Again(p, x => { if (typedIn) x.Collection.Auth!.Values[AuthSpec.Value] = "NEW-SECRET"; }), _svc);
        if (r.Ok) await Start(r.Value!);
        Assert.Single(Urls());
        Assert.False(r.Ok);
        Assert.Contains(Refused, r.Error);
        Assert.DoesNotContain("-SECRET", r.Error);
        foreach (var f in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories)) Assert.DoesNotContain("-SECRET", File.ReadAllText(f));
    }

    [Fact]
    public async Task ASignInThatIsNotInTheAddressMayStillBeRenewed()
    {
        var p = PlanWithKey("{{db}}", "header");
        var id = (await TestRowOnly(p)).RunId!;
        var r = RunEngine.Reopen(id, Again(p, x => Var(x, "db").Value = "renewed"), _svc);
        Assert.True(r.Ok, r.Error);
    }

    [Fact]
    public async Task AFileThatWasSentCompletelySaysOnlyThatNothingIsLeft()
    {
        var p = PlanWithDb();
        p.TestFirstRows = 0; p.TestFirstRowsAcknowledged = true;
        Assert.Equal(RunStatus.Finished, (await new RunEngine(p, _svc).StartAsync()).Status);
        var again = await new RunEngine(Again(p), _svc).StartAsync();
        Assert.Equal(3, Urls().Count);
        Assert.Contains("No rows are ready to send.", again.Errors);
        Assert.DoesNotContain(again.Errors, x => x.Contains("target host", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheRunRecordHoldsTheServerWithoutUserQueryOrSecrets()
    {
        var p = PlanTo("https://bob:pw1234@his.test:8443/a", "{{baseUrl}}/{{hook}}/items/{{code}}?key={{hook}}&x=1#y");
        p.Environment!.Variables.Add(new Variable("hook", SecretRefs.MakeRef("hook")) { Secret = true });
        _svc.Secrets.Set("hook", "TOP-SECRET");
        var e = await TestRowOnly(p);
        using var doc = JsonDocument.Parse(File.ReadLines(_svc.Store.JournalPath(e.RunId!)).First());
        Assert.True(doc.RootElement.GetProperty("plan").TryGetProperty("target", out var target));
        Assert.Equal("https://his.test:8443", target.GetProperty("origin").GetString());
        Assert.Equal("/a/{{hook}}/items/{{code}}", target.GetProperty("path").GetString());
    }

    [Theory]
    [InlineData("https://api.shop.test", "3 rows to api.shop.test")]
    [InlineData("https://api.shop.test:443/x", "3 rows to api.shop.test")]
    [InlineData("https://api.shop.test:8443", "3 rows to api.shop.test:8443")]
    [InlineData("http://api.shop.test", "3 rows to http://api.shop.test")]
    [InlineData("http://bob:pw@api.shop.test:81/x", "3 rows to http://api.shop.test:81")]
    public async Task TheTypedTextNamesAPortOrPlainHttp(string baseUrl, string expected)
    {
        var p = PlanTo(baseUrl);
        p.Environment!.IsProduction = true;
        Assert.Equal(expected, new Preflight(new RequestPreparer(_svc.Secrets, _svc.Clock), _svc.Ledger).Check(p).ExpectedConfirmation);
        var st = await Start(new RunEngine(p, _svc));
        Assert.Contains($"Production run: type exactly \"{expected}\" to confirm.", st.Errors);
        p.ConfirmationText = expected;
        await TestRowOnly(p);
        Assert.Single(Urls());
    }

    // ───────── LYNX-3 ─────────

    [Theory, InlineData(false), InlineData(true)]
    public async Task RowsThatAnotherWindowSentMeanwhileAreNotSentTwice(bool finished)
    {
        var p = PlanTo("https://his.test");
        p.StopAfterConsecutiveFailures = finished ? 9 : 1;
        var e = await TestRowOnly(p);
        var again = Again(p, x => { x.TestFirstRows = 0; });
        var first = RunEngine.Reopen(e.RunId!, again, _svc).Value!;
        var second = RunEngine.Reopen(e.RunId!, again, _svc).Value!;
        _sender.Handler = (_, _, _) => Task.FromResult(FakeSender.Resp(500, "busy"));
        await second.StartAsync();
        var sent = Urls().Count;
        Assert.Equal(finished ? 3 : 2, sent);
        var st = await first.StartAsync();
        Assert.Equal(sent, Urls().Count);
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("another Tapline window", StringComparison.Ordinal));
        Assert.Equal(Outcome.Failed, first.Row(2)!.State);
    }

    // ───────── LYNX-4 ─────────

    static RunPlan WithSecret()
    {
        var p = PlanTo("https://his.test");
        p.Environment!.Variables.Add(new Variable("org", SecretRefs.MakeRef("org")) { Secret = true });
        p.Request!.Headers.Add(new KeyValueItem("X-Org", "{{org}}"));
        return p;
    }
    List<string> Orgs() { lock (_sender.Sent) return _sender.Sent.Select(s => s.Headers.Single(h => h.Key == "X-Org").Value).ToList(); }

    [Fact]
    public async Task ARunKeepsTheSecretsItStartedWithAndAContinuedOneTakesTheNewOnes()
    {
        var p = WithSecret();
        _svc.Secrets.Set("org", "OLD-SECRET-1");
        var e = new RunEngine(p, _svc);
        var run = e.StartAsync();
        await WaitFor(() => e.Status == RunStatus.AwaitingContinue, "test row");
        _svc.Secrets.Set("org", "NEW-SECRET-2");
        // a row sent by hand would be with the old value: refused, with the reason
        var by = await e.ResendRowAsync(1, null, null, "checked");
        Assert.False(by.Ok);
        Assert.Contains("secret", by.Error);
        _sender.Handler = (_, i, _) => { if (i == 2) e.RequestStop(); return Task.FromResult(FakeSender.Ok()); };
        e.Continue();
        await run;
        Assert.Equal(["OLD-SECRET-1", "OLD-SECRET-1"], Orgs());

        _sender.Handler = null;
        var r = RunEngine.Reopen(e.RunId!, Again(p), _svc);
        Assert.True(r.Ok, r.Error);
        await Start(r.Value!);
        Assert.Equal(["OLD-SECRET-1", "OLD-SECRET-1", "NEW-SECRET-2"], Orgs());
        foreach (var f in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain("OLD-SECRET-1", text); Assert.DoesNotContain("NEW-SECRET-2", text);
            Assert.DoesNotContain(Hashing.Sha256Hex("NEW-SECRET-2"), text);
        }
    }

    // ───────── LYNX-5 ─────────

    [Theory]
    [InlineData("his.example.com", "https://his.example.com.")]
    [InlineData("his.example.com.", "https://HIS.example.com")]
    [InlineData("münchen.example.com", "https://xn--mnchen-3ya.example.com")]
    [InlineData("xn--mnchen-3ya.example.com", "https://München.example.com")]
    [InlineData("[::1]", "https://[0:0::1]:8443")]
    public async Task AProductionHostIsKnownInEverySpelling(string marked, string baseUrl)
    {
        var p = PlanTo(baseUrl);
        p.Environment!.ProductionHosts.Add(marked);
        var st = await Start(new RunEngine(p, _svc));
        Assert.Empty(Urls());
        Assert.Contains(st.Errors, e => e.StartsWith("Production run: type exactly", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("his.example.com", "https://his.example.com.")]
    [InlineData("his.example.com.", "https://his.example.com")]
    [InlineData("münchen.example.com", "https://xn--mnchen-3ya.example.com")]
    [InlineData("[::1]", "https://[::1]")]
    public void RowsRecordedBeforeAreKnownInEverySpelling(string recorded, string baseUrl)
    {
        var p = PlanTo(baseUrl);
        var row = p.DataFile.Row(2)!;
        // written as an older version did
        File.AppendAllText(_svc.Ledger.Path, RunJson.Serialize(new LedgerEntry
        {
            Host = recorded, RequestTemplateHash = Hashing.TemplateHash(p.Request!), RowHash = row.RowHash(), RunId = "old", Row = 2, At = DateTime.UtcNow,
            FileSha256 = p.DataFile.Sha256, Outcome = Outcome.Success, Attempt = 1, HashVersion = LedgerEntry.CurrentHashVersion,
        }) + "\n");
        var rep = new Preflight(new RequestPreparer(_svc.Secrets, _svc.Clock), _svc.Ledger).Check(p);
        Assert.Equal([RowCheckStatus.Ready, RowCheckStatus.Skipped, RowCheckStatus.Ready], rep.Rows.Select(r => r.Status));
        Assert.Contains(rep.Warnings, w => w.Contains("before in run old", StringComparison.Ordinal));
        Assert.NotNull(_svc.Ledger.FindSent(rep.Host!, Hashing.TemplateHash(p.Request!), null, row.RowHash()));
        Assert.Single(_svc.Ledger.FindByFile(rep.Host!, p.DataFile.Sha256));
    }

    // ───────── LYNX-6 ─────────

    [Theory, InlineData(false), InlineData(true)]
    public void NoOldValueStaysInTheBackupAfterItBecameSecret(bool storedFirst)
    {
        var store = new CollectionStore(_dir.Path, new InMemorySecretStore());
        var env = new RunEnvironment { Name = "Test", Variables = { new Variable("password", "PlainSecret123") } };
        Assert.True(store.SaveEnvironment(env).Ok);
        env.Name = "Test 2";
        Assert.True(store.SaveEnvironment(env).Ok);                       // the backup has the plain value too
        if (storedFirst) Assert.True(store.SetSecret(env.Id, env.Variables[0], "PlainSecret123").Ok);
        else env.Variables[0].Secret = true;
        Assert.True(store.SaveEnvironment(env).Ok);
        foreach (var f in Directory.GetFiles(store.EnvironmentsDir)) Assert.DoesNotContain("PlainSecret123", File.ReadAllText(f));
        var bak = Directory.GetFiles(store.EnvironmentsDir, "*.bak").Single();
        Assert.Contains("Test 2", File.ReadAllText(bak));                 // there still is a usable backup
        env.Name = "Test 3";
        Assert.True(store.SaveEnvironment(env).Ok);
        Assert.Contains("Test 2", File.ReadAllText(bak));                 // and later saves keep the version before again
    }

    // ───────── W4, W5 and the stale lock ─────────

    [Fact]
    public async Task ARunLockThatCannotBeRemovedAtOnceIsTriedAgain()
    {
        if (OperatingSystem.IsWindows()) return;
        var lk = _svc.Store.AcquireActiveLock("run-1").Value!;
        File.SetUnixFileMode(_svc.Store.RunsDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var later = Task.Run(async () => { await Task.Delay(90); File.SetUnixFileMode(_svc.Store.RunsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); });
        lk.Dispose();
        await later;
        Assert.False(File.Exists(_svc.Store.ActiveLockPath));
    }

    [Fact]
    public void ALockThisAppGaveBackButCouldNotRemoveDoesNotBlockTheNextRun()
    {
        if (OperatingSystem.IsWindows()) return;
        var lk = _svc.Store.AcquireActiveLock("run-1").Value!;
        File.SetUnixFileMode(_svc.Store.RunsDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { lk.Dispose(); }
        finally { File.SetUnixFileMode(_svc.Store.RunsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.True(File.Exists(_svc.Store.ActiveLockPath));
        var next = _svc.Store.AcquireActiveLock("run-2");
        Assert.True(next.Ok, next.Error);
        Assert.False(_svc.Store.AcquireActiveLock("run-3").Ok);           // a lock that is held still counts
        next.Value!.Dispose();
    }

    [Fact]
    public async Task AFileThatCannotBeReplacedAtOnceIsTriedAgainAndThenReported()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode locked = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        var to = Directory.CreateDirectory(Path.Combine(_dir.Path, "to")).FullName;
        var (from, target) = (Path.Combine(_dir.Path, "new.tmp"), Path.Combine(to, "a.json"));
        File.WriteAllText(target, "old"); File.WriteAllText(from, "new");
        File.SetUnixFileMode(to, locked);
        var later = Task.Run(async () => { await Task.Delay(90); File.SetUnixFileMode(to, locked | UnixFileMode.UserWrite); });
        AtomicFile.Replace(from, target);
        await later;
        Assert.Equal("new", File.ReadAllText(target));

        var tries = 0;
        Assert.Throws<IOException>(() => AtomicFile.Retry(() => { tries++; throw new IOException("in use"); }));
        Assert.Equal(6, tries);                                            // bounded
        tries = 0;
        Assert.Throws<FileNotFoundException>(() => AtomicFile.Retry(() => { tries++; throw new FileNotFoundException(); }));
        Assert.Equal(1, tries);                                            // waiting does not help
    }

    [Fact]
    public void AProcessThatDoesNotShowEverythingIsJudgedByWhatItShows()
    {
        var at = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        static bool Denied() => throw new System.ComponentModel.Win32Exception(5);
        static DateTime NoTime() => throw new System.ComponentModel.Win32Exception(5);
        Assert.Equal((true, false), RunStore.Judge(() => true, NoTime, at));
        Assert.Equal((true, false), RunStore.Judge(Denied, () => at.AddMinutes(5), at));    // the number was given to a newer process
        Assert.Equal((false, false), RunStore.Judge(Denied, () => at.AddMinutes(-5), at));
        Assert.Equal((false, true), RunStore.Judge(Denied, NoTime, at));                    // never taken over, but the message says what to do
    }

    [Fact]
    public void AStaleLockIsLeftAloneWhileAnotherProcessTakesItOver()
    {
        Directory.CreateDirectory(_svc.Store.RunsDir);
        File.WriteAllText(_svc.Store.ActiveLockPath, RunJson.Serialize(new RunStore.LockFile { RunId = "gone", Pid = 999_999_9, Machine = Environment.MachineName, At = DateTime.UtcNow }));
        using (new FileStream(Path.Combine(_svc.Store.RunsDir, ".active.guard"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var r = _svc.Store.AcquireActiveLock("run-1");
            Assert.False(r.Ok);
            Assert.Contains("gone", File.ReadAllText(_svc.Store.ActiveLockPath));
        }
        using var mine = _svc.Store.AcquireActiveLock("run-1").Value;
        Assert.NotNull(mine);
    }

    // ───────── review round 4 ─────────

    [Theory]
    [InlineData("site", false)]
    [InlineData("$site", false)]
    [InlineData("$site", true)]
    public async Task AFixedPartFromAVariableWithADollarNameCountsToo(string name, bool olderVersion)
    {
        var p = PlanTo("https://his.test:8443", "{{baseUrl}}/{{" + name + "}}/{{code}}");
        p.Environment!.Variables.Add(new Variable(name, "test"));
        var id = (await TestRowOnly(p)).RunId!;
        if (olderVersion) WithoutTarget(id);
        var r = RunEngine.Reopen(id, Again(p, x => Var(x, name).Value = "prod"), _svc);
        if (r.Ok) { await Start(r.Value!); await r.Value!.ResendRowAsync(1, null, null, "checked"); }
        Assert.Equal(["https://his.test:8443/test/A1"], Urls());
        Assert.False(r.Ok);
        Assert.Contains("https://his.test:8443/prod/{{code}}", r.Error);
        var same = RunEngine.Reopen(id, Again(p), _svc);
        Assert.True(same.Ok, same.Error);
    }

    [Theory, InlineData("$guid"), InlineData("$timestamp"), InlineData("$isoTimestamp"), InlineData("$randomInt")]
    public async Task AGeneratedPartOfTheAddressDoesNotStopTheRest(string name)
    {
        var p = PlanTo("https://his.test", "{{baseUrl}}/{{" + name + "}}/{{code}}");
        p.Environment!.Variables.Add(new Variable(name, "never used"));
        var id = (await TestRowOnly(p)).RunId!;
        var r = RunEngine.Reopen(id, Again(p, x => Var(x, name).Value = "changed"), _svc);
        Assert.True(r.Ok, r.Error);
        await Start(r.Value!);
        Assert.Equal(2, Urls().Count);
        Assert.DoesNotContain(Urls(), u => u.Contains("used") || u.Contains("changed"));
    }

    const string OnceBody = """{"code":"X1"}""";
    static RunPlan OncePlan(string baseUrl)
    {
        var p = PlanTo(baseUrl, "{{baseUrl}}/items?a=1");
        p.DataFile = SendOnce.File();
        p.Request!.Body.Raw = OnceBody;
        p.DelayMs = 0; p.TestFirstRows = 0;
        return p;
    }
    /// <summary>As an older version wrote it: the hash of the address as it was typed.</summary>
    static string OldHash(string address) => Hashing.RequestHash("POST", address, [], Encoding.UTF8.GetBytes(OnceBody));
    RowCheck OnceCheck(string baseUrl) => new Preflight(new RequestPreparer(_svc.Secrets, _svc.Clock), _svc.Ledger).Check(OncePlan(baseUrl)).Rows.Single();

    [Theory]
    [InlineData("https://his.test", "https://his.test.")]
    [InlineData("https://his.test.:8443", "https://HIS.test:8443")]
    [InlineData("https://münchen.test", "https://xn--mnchen-3ya.test")]
    [InlineData("https://xn--mnchen-3ya.test.", "https://München.test:443")]
    [InlineData("https://bob:pw@his.test", "https://his.test")]
    public async Task ARequestSentOnceIsKnownInEverySpellingOfItsServer(string first, string second)
    {
        Assert.Equal(RunStatus.Finished, (await new RunEngine(OncePlan(first), _svc).StartAsync()).Status);
        await new RunEngine(OncePlan(second), _svc).StartAsync();
        Assert.Single(Urls());
        Assert.Equal(RowCheckStatus.Skipped, OnceCheck(second).Status);
    }

    [Theory]
    [InlineData("https://his.test", "https://his.test:8443")]
    [InlineData("https://his.test", "http://his.test")]
    [InlineData("https://his.test", "https://his.test/v2")]
    [InlineData("https://his.test", "https://other.test")]
    public async Task ARequestSentOnceIsNotTakenForOneToAnotherServer(string first, string second)
    {
        await new RunEngine(OncePlan(first), _svc).StartAsync();
        Assert.Equal(RowCheckStatus.Ready, OnceCheck(second).Status);
        Assert.Equal(RowCheckStatus.Skipped, OnceCheck(first).Status);
    }

    [Theory]
    [InlineData("his.test", "https://his.test./items?a=1", "https://his.test.")]
    [InlineData("his.test.", "https://his.test./items?a=1", "https://his.test")]
    [InlineData("his.test", "https://his.test/items?a=1", "https://his.test.")]
    [InlineData("his.test", "https://his.test/items?a=1", "https://his.test")]
    [InlineData("xn--mnchen-3ya.test", "https://münchen.test/items?a=1", "https://münchen.test")]
    [InlineData("münchen.test", "https://münchen.test/items?a=1", "https://xn--mnchen-3ya.test")]
    [InlineData("xn--mnchen-3ya.test", "https://xn--mnchen-3ya.test/items?a=1", "https://münchen.test")]
    [InlineData("münchen.test.", "https://münchen.test.:8443/items?a=1", "https://xn--mnchen-3ya.test:8443")]
    [InlineData("his.test", "https://bob:pw@his.test/items?a=1", "https://bob:pw@his.test")]
    [InlineData("[::1]", "https://[::1]:8443/items?a=1", "https://[0:0::1]:8443")]
    public void ARequestSentOnceByAnOlderVersionStaysKnown(string host, string address, string now)
    {
        foreach (var outcome in new[] { Outcome.Unknown, Outcome.Success })
        {
            Assert.True(_svc.Ledger.Append(new LedgerEntry
            {
                Host = host, RequestTemplateHash = Hashing.TemplateHash(OncePlan(now).Request!), RowHash = OldHash(address), RunId = "old", Row = 1, At = DateTime.UtcNow,
                FileSha256 = SendOnce.File().Sha256, Outcome = outcome, Attempt = 1, HashVersion = LedgerEntry.CurrentHashVersion,
            }).Ok);
            Assert.Equal(RowCheckStatus.Skipped, OnceCheck(now).Status);
        }
    }

    [Fact]
    public async Task SendingAFailedRequestAgainNoticesThatAnotherRunSentItInAnotherSpelling()
    {
        _sender.Handler = (_, _, _) => Task.FromResult(FakeSender.Resp(500, "busy"));
        var p = OncePlan("https://his.test.");
        var failed = new RunEngine(p, _svc);
        await failed.StartAsync();
        // as an older version wrote it
        var hash = _svc.Ledger.ReadAll().Items[0].RowHash;
        File.WriteAllText(_svc.Ledger.Path, File.ReadAllText(_svc.Ledger.Path).Replace(hash, OldHash("https://his.test./items?a=1")));
        _sender.Handler = null;
        Assert.Equal(RunStatus.Finished, (await new RunEngine(OncePlan("https://his.test"), _svc).StartAsync()).Status);
        Assert.Equal(2, Urls().Count);
        var again = RunEngine.Reopen(failed.RunId!, Again(p), _svc);
        Assert.True(again.Ok, again.Error);
        var r = await again.Value!.ResendRowAsync(1, null, null, null);
        Assert.Equal(2, Urls().Count);
        Assert.True(r.NeedsReason, r.Error);
        Assert.Contains("already sent OK", r.Error);
    }
}
