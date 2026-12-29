using System.Text;
using System.Text.Json;
using TrafficScope.Core.Runner;
using static TrafficScope.Tests.Runner.RunnerFixtures;

namespace TrafficScope.Tests.Runner;

/// <summary>
/// Regression tests for verified review findings (data fidelity, duplicate posts, durability, Postman import/export).
/// Each test reproduces one finding; the finding id is in the test name.
/// </summary>
public class RunnerReviewFixTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeSender _sender = new();
    readonly FakeClock _clock = new();

    public void Dispose() => _dir.Dispose();

    RunnerServices Svc() => Services(_dir, _sender, _clock);
    RequestPreparer Preparer() => new(new InMemorySecretStore(), _clock);
    Preflight RealPreflight(RunLedger? ledger) => new(Preparer(), ledger);

    static DataFile Csv(string text, string name = "items.csv") => DataFileReader.Read(Encoding.UTF8.GetBytes(text), name);

    static string BodyText(PreparedRequest p) => p.Body is null ? "" : Encoding.UTF8.GetString(p.Body);

    static LedgerEntry Line(RunPlan plan, DataRow row, string runId, int rowNo, Outcome outcome, int attempt, DateTime at) => new()
    {
        Host = "api.shop.test", RequestTemplateHash = Hashing.TemplateHash(plan.Request!), KeyHash = row.KeyHash(plan.BusinessKeyColumns),
        RowHash = row.RowHash(), RunId = runId, Row = rowNo, At = at, FileSha256 = plan.DataFile.Sha256, Outcome = outcome, Attempt = attempt,
    };

    /// <summary>A new plan for the same collection/request (as the app would build to reopen a run).</summary>
    static RunPlan SamePlan(RunPlan original, DataFile data)
    {
        var p = Plan(data);
        p.Collection = RunJson.Clone(original.Collection);
        p.RequestId = original.RequestId;
        p.TestFirstRows = original.TestFirstRows;
        return p;
    }

    static string Summary(PreflightReport r) => string.Join(" | ", r.Rows.Select(x => $"{x.Row}:{x.Status}:{string.Join(";", x.Reasons)}"));

    // ───────────── data-fidelity-1 / duplicates-outcomes-2 / postman-api-1 ─────────────

    [Theory]
    [InlineData(ExportFilter.All)]
    [InlineData(ExportFilter.FailedAndUnknown)]
    public void DataFidelity1_exported_results_reloaded_still_skip_sent_and_unknown_rows(ExportFilter filter)
    {
        var ledger = RunLedger.ForDataDir(_dir.Path);
        var data = Csv("code,qty\r\nA1,5\r\nA2,6\r\n");
        var plan = Plan(data);
        var t = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        Assert.True(ledger.Append(Line(plan, data.Row(1)!, "run-1", 1, Outcome.Sending, 1, t)).Ok);
        Assert.True(ledger.Append(Line(plan, data.Row(1)!, "run-1", 1, Outcome.Success, 1, t.AddSeconds(1))).Ok);
        Assert.True(ledger.Append(Line(plan, data.Row(2)!, "run-1", 2, Outcome.Sending, 1, t.AddSeconds(2))).Ok);
        Assert.True(ledger.Append(Line(plan, data.Row(2)!, "run-1", 2, Outcome.Unknown, 1, t.AddSeconds(3))).Ok);

        var original = RealPreflight(ledger).Check(plan);
        Assert.All(original.Rows, r => Assert.Equal(RowCheckStatus.Skipped, r.Status));

        var state = new RunState { Rows = { new RowState { Row = 1, State = Outcome.Success, Attempts = 1, Status = 201 },
                                            new RowState { Row = 2, State = Outcome.Unknown, Attempts = 1, Reason = "timeout" } } };
        using var ms = new MemoryStream();
        RunResultExporter.Write(data, state, filter, ms);
        var reloaded = DataFileReader.Read(ms.ToArray(), "items_results.csv");
        Assert.Empty(reloaded.Errors);

        var plan2 = Plan(reloaded);
        var again = RealPreflight(ledger).Check(plan2);
        Assert.True(again.Rows.All(r => r.Status != RowCheckStatus.Ready), Summary(again));
        var codeA2 = again.Rows.Single(r => plan2.DataFile.Row(r.Row)!.Get("code") == "A2");
        Assert.Equal(RowCheckStatus.Skipped, codeA2.Status);
        Assert.Contains("outcome unknown", codeA2.Reasons[0]);
        if (filter == ExportFilter.All)
        {
            var codeA1 = again.Rows.Single(r => plan2.DataFile.Row(r.Row)!.Get("code") == "A1");
            Assert.Contains("sent OK", codeA1.Reasons[0]);
        }
    }

    [Fact]
    public void DataFidelity1_reloaded_results_can_be_exported_and_read_again_and_result_columns_are_not_variables()
    {
        var data = Csv("code,qty\r\nA1,5\r\n");
        var state = new RunState { Rows = { new RowState { Row = 1, State = Outcome.Failed, Attempts = 1, Status = 400, Reason = "bad" } } };
        using var ms = new MemoryStream();
        RunResultExporter.Write(data, state, ExportFilter.All, ms);
        var reloaded = DataFileReader.Read(ms.ToArray(), "r1.csv");
        var state2 = new RunState { Rows = { new RowState { Row = 1, State = Outcome.Success, Attempts = 1, Status = 201 } } };
        using var ms2 = new MemoryStream();
        RunResultExporter.Write(reloaded, state2, ExportFilter.All, ms2);
        var twice = DataFileReader.Read(ms2.ToArray(), "r2.csv");
        Assert.Empty(twice.Errors);
        Assert.Equal(new[] { "code", "qty" }.Concat(RunResultExporter.ResultColumns), twice.Columns);
        Assert.Equal("Success", twice.Rows[0].Get("_status"));
        Assert.Equal(data.Rows[0].RowHash(), twice.Rows[0].RowHash());

        // a result column never feeds the request
        var plan = Plan(reloaded);
        plan.Request!.Body.Raw = "{\"code\":\"{{code}}\",\"s\":\"{{_status}}\"}";
        var pr = Preparer().PrepareRow(plan, reloaded.Rows[0]);
        Assert.Contains(pr.Problems, p => p.Code == ProblemCode.UnresolvedVariable && p.Message.Contains("{{_status}}", StringComparison.Ordinal));
    }

    [Fact]
    public void DataFidelity1_reloaded_row_whose_earlier_result_was_unknown_is_not_ready_after_its_data_was_edited()
    {
        var data = Csv("code,qty\r\nA1,5\r\n");
        var state = new RunState { Rows = { new RowState { Row = 1, State = Outcome.Unknown, Attempts = 1 } } };
        using var ms = new MemoryStream();
        RunResultExporter.Write(data, state, ExportFilter.Unknown, ms);
        var text = Encoding.UTF8.GetString(ms.ToArray()).Replace("A1,5,", "A1,7,");
        var reloaded = Csv(text, "edited.csv");
        var rep = RealPreflight(RunLedger.ForDataDir(_dir.Path)).Check(Plan(reloaded));
        Assert.NotEqual(RowCheckStatus.Ready, rep.Row(1)!.Status);
        Assert.Contains(rep.Row(1)!.Reasons, r => r.Contains("Unknown", StringComparison.Ordinal));
    }

    // ───────────── data-fidelity-2 / postman-api-2 ─────────────

    static (RunCollection, RequestItem) RawReq(string body, string? lang, params (string, string)[] headers)
    {
        var r = new RequestItem
        {
            Name = "r", Method = "POST", Url = "https://api.shop.test/items",
            Headers = headers.Select(h => new KeyValueItem(h.Item1, h.Item2)).ToList(),
            Body = new RequestBody { Mode = BodyMode.Raw, Raw = body, Language = lang },
        };
        return (new RunCollection { Name = "c", Items = { r } }, r);
    }

    PreparedRequest RenderData(RunCollection c, RequestItem r, params (string, string)[] data) =>
        Preparer().Prepare(c, r, new VariableScopes { Data = data.Select(d => new Variable(d.Item1, d.Item2)).ToList() });

    [Theory]
    [InlineData("text")]
    [InlineData("xml")]
    [InlineData(null)]
    public void DataFidelity2_json_body_with_text_language_is_json_escaped(string? lang)
    {
        var (c, r) = RawReq("{\"path\":\"{{path}}\",\"name\":\"{{name}}\"}", lang);
        var pr = RenderData(c, r, ("path", "C:\\new\\table"), ("name", "x\",\"admin\":true,\"y\":\"z"));
        Assert.True(pr.CanSend, string.Join("; ", pr.Problems.Select(p => p.Message)));
        using var doc = JsonDocument.Parse(BodyText(pr));
        Assert.Equal("C:\\new\\table", doc.RootElement.GetProperty("path").GetString());
        Assert.Equal("x\",\"admin\":true,\"y\":\"z", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
    }

    [Theory]
    [InlineData("{\n  // item name\n  \"name\": \"{{name}}\"\n}")]
    [InlineData("{\n  /* item */ \"name\": \"{{name}}\"\n}")]
    public void DataFidelity2_json_body_with_comments_and_placeholders_is_blocked(string body)
    {
        foreach (var lang in new[] { null, "text", "json" })
        {
            var (c, r) = RawReq(body, lang);
            var pr = RenderData(c, r, ("name", "Bolt \"M8\""));
            Assert.False(pr.CanSend, $"lang={lang}: {BodyText(pr)}");
        }
    }

    // ───────────── data-fidelity-3 ─────────────

    [Fact]
    public void DataFidelity3_raw_body_with_urlencoded_content_type_form_encodes_values()
    {
        var (c, r) = RawReq("name={{name}}&qty=1", "text", ("Content-Type", "application/x-www-form-urlencoded"));
        var pr = RenderData(c, r, ("name", "A&B+C=1 x%"));
        Assert.True(pr.CanSend, string.Join("; ", pr.Problems.Select(p => p.Message)));
        Assert.Equal("name=A%26B%2BC%3D1+x%25&qty=1", BodyText(pr));
    }

    // ───────────── data-fidelity-4 ─────────────

    [Fact]
    public void DataFidelity4_rows_differing_only_in_unicode_normalization_are_not_duplicates()
    {
        var data = Csv("code,qty\r\nCaf\u00e9,1\r\nCafe\u0301,1\r\n");
        Assert.NotEqual(data.Rows[0].RowHash(), data.Rows[1].RowHash());
        var rep = RealPreflight(null).Check(Plan(data));
        Assert.Equal(RowCheckStatus.Ready, rep.Row(1)!.Status);
        Assert.Equal(RowCheckStatus.Ready, rep.Row(2)!.Status);
        Assert.Contains(rep.Warnings, w => w.Contains("normalization", StringComparison.OrdinalIgnoreCase));
    }

    // ───────────── duplicates-outcomes-1 ─────────────

    sealed class GatedPipeline(IRunPipeline inner) : IRunPipeline
    {
        public readonly SemaphoreSlim Entered = new(0), Release = new(0);
        public PreflightReport Check(RunPlan plan)
        {
            var report = inner.Check(plan); // reads the ledger now
            Entered.Release();
            Release.Wait(TimeSpan.FromSeconds(10));
            return report;
        }
        public PreparedRequest PrepareRow(RunPlan plan, DataRow row, IReadOnlyDictionary<string, string>? d, RowOverride? e) => inner.PrepareRow(plan, row, d, e);
        public RuleEvaluation Evaluate(SendResult r, SuccessRule rule, string m, DateTime now) => inner.Evaluate(r, rule, m, now);
    }

    [Fact]
    public async Task DuplicatesOutcomes1_overlapping_runs_never_send_the_same_row_twice()
    {
        var svc = Svc();
        var gated = new GatedPipeline(new FakePipeline { Ledger = svc.Ledger });
        var b = new RunEngine(Plan(Codes("A1")), svc, gated);
        var runB = Task.Run(() => b.StartAsync());
        Assert.True(await gated.Entered.WaitAsync(TimeSpan.FromSeconds(10)));

        var a = new RunEngine(Plan(Codes("A1")), svc, new FakePipeline { Ledger = svc.Ledger });
        var stA = await a.StartAsync();

        gated.Release.Release();
        var stB = await runB;
        Assert.Equal(1, _sender.CountFor(1));
        Assert.True(stA.Status == RunStatus.Refused || stB.Status == RunStatus.Refused, $"A {stA.Status}, B {stB.Status}");
    }

    // ───────────── duplicates-outcomes-3 ─────────────

    [Theory]
    [InlineData(Outcome.NotSent)]
    [InlineData(Outcome.Failed)]
    public void DuplicatesOutcomes3_later_attempt_does_not_clear_an_earlier_unknown(Outcome later)
    {
        var data = Codes("A1");
        var plan = Plan(data);
        var row = data.Rows[0];
        var t = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var entries = new List<LedgerEntry>
        {
            Line(plan, row, "r1", 1, Outcome.Sending, 1, t), Line(plan, row, "r1", 1, Outcome.Unknown, 1, t.AddSeconds(1)),
            Line(plan, row, "r1", 1, Outcome.Sending, 2, t.AddSeconds(2)), Line(plan, row, "r1", 1, later, 2, t.AddSeconds(3)),
        };
        var v = RunLedger.Classify(entries, "api.shop.test", Hashing.TemplateHash(plan.Request!), null, row.RowHash());
        Assert.NotNull(v);
        Assert.Equal(LedgerVerdictKind.Uncertain, v!.Kind);

        // a plain failure (no unknown) still clears
        var clean = new List<LedgerEntry> { Line(plan, row, "r1", 1, Outcome.Sending, 1, t), Line(plan, row, "r1", 1, Outcome.Failed, 1, t.AddSeconds(1)) };
        Assert.Null(RunLedger.Classify(clean, "api.shop.test", Hashing.TemplateHash(plan.Request!), null, row.RowHash()));
        // an open marker of a later attempt is uncertain
        var open = new List<LedgerEntry> { Line(plan, row, "r1", 1, Outcome.Sending, 1, t), Line(plan, row, "r1", 1, Outcome.Failed, 1, t.AddSeconds(1)),
                                           Line(plan, row, "r1", 1, Outcome.Sending, 2, t.AddSeconds(2)) };
        Assert.Equal(LedgerVerdictKind.Uncertain, RunLedger.Classify(open, "api.shop.test", Hashing.TemplateHash(plan.Request!), null, row.RowHash())!.Kind);
    }

    [Fact]
    public async Task DuplicatesOutcomes3_rerun_of_failed_leaves_out_rows_that_were_unknown_before()
    {
        var svc = Svc();
        _sender.Handler = (pr, i, ct) => Task.FromResult(i == 1 ? FakeSender.Unknown() : FakeSender.Resp(400, "{\"error\":\"bad\"}"));
        var engine = new RunEngine(Plan(Codes("A1", "A2")), svc, new FakePipeline { Ledger = svc.Ledger });
        var run = engine.StartAsync();
        await WaitFor(() => engine.Status == RunStatus.Paused || run.IsCompleted, "unknown pause");
        Assert.True(engine.Stop());
        await run;
        var resend = await engine.ResendRowAsync(1, null, null, "checked the server: not created");
        Assert.True(resend.Ok, resend.Error);
        Assert.Equal(Outcome.Failed, engine.Snapshot().Get(1)!.State);

        var rerun = engine.CreateRerunOfFailed();
        Assert.DoesNotContain(1, rerun.RowsIncluded!);
        Assert.Contains(1, engine.CreateRerunOfFailed([1]).RowsIncluded!);

        // and a new run of the same file still treats the row as outcome unknown
        var rep = new FakePipeline { Ledger = svc.Ledger }.Check(Plan(Codes("A1", "A2")));
        Assert.Equal(RowCheckStatus.Skipped, rep.Row(1)!.Status);
    }

    // ───────────── duplicates-outcomes-4 ─────────────

    [Fact]
    public void DuplicatesOutcomes4_truncated_2xx_body_is_unknown_not_failed()
    {
        var full = "{\"ok\":true,\"pad\":\"" + new string('x', 5000) + "\"}";
        var b = Encoding.UTF8.GetBytes(full);
        var result = new SendResult
        {
            Transport = TransportOutcome.Responded, Status = 201, Body = b[..1024], BodyLength = b.Length, BodyTruncated = true,
            BodySha256 = Hashing.Sha256Hex(b), ContentType = "application/json",
        };
        var rule = new SuccessRule { All = { Condition.JsonEquals("$.ok", "true") } };
        var ev = SuccessRuleEvaluator.Evaluate(result, rule, "POST", DateTime.UtcNow);
        Assert.Equal(Outcome.Unknown, ev.Outcome);
        Assert.Contains("too large", ev.Reason);
    }

    // ───────────── durability-gate-1 ─────────────

    [Fact]
    public async Task DurabilityGate1_changing_the_plan_after_start_does_not_change_what_is_sent()
    {
        var svc = Svc();
        var plan = Plan(Codes("A1", "A2", "A3"), production: true);
        plan.TestFirstRows = 1;
        plan.ConfirmationText = "3 rows to api.shop.test";
        var engine = new RunEngine(plan, svc, new FakePipeline { Ledger = svc.Ledger });
        var run = engine.StartAsync();
        // Generous wait: in the full suite the thread pool can be busy with the UI and proxy tests for several seconds.
        await WaitFor(() => engine.Status == RunStatus.AwaitingContinue || run.IsCompleted, "test-row pause", 30000);
        plan.Request!.Method = "DELETE";
        plan.Request.Url = "{{baseUrl}}/admin/purge/{{code}}";
        plan.DataFile.Rows[1].Cells = ["ZZ", "9"];
        Assert.True(engine.Continue());
        var st = await run;
        Assert.Equal(RunStatus.Finished, st.Status);
        lock (_sender.Sent)
        {
            Assert.All(_sender.Sent, s => Assert.Equal("POST", s.Method));
            Assert.DoesNotContain(_sender.Sent, s => s.Url.Contains("ZZ"));
        }
        Assert.Equal("POST", engine.Plan.Request!.Method);
    }

    // ───────────── durability-gate-2 ─────────────

    [Fact]
    public async Task DurabilityGate2_stale_engine_cannot_resend_without_reason_after_another_engine_left_the_row_unknown()
    {
        var svc = Svc();
        _sender.Handler = (pr, i, ct) => Task.FromResult(i == 1 ? FakeSender.Resp(400, "{\"error\":\"bad\"}") : FakeSender.Unknown());
        var plan = Plan(Codes("A1"));
        var a = new RunEngine(plan, svc, new FakePipeline { Ledger = svc.Ledger });
        var st = await a.StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(Outcome.Failed, st.Get(1)!.State);

        var reopened = RunEngine.Reopen(a.RunId!, SamePlan(plan, Codes("A1")), svc, new FakePipeline { Ledger = svc.Ledger });
        Assert.True(reopened.Ok, reopened.Error);
        var b = reopened.Value!;
        var rb = await b.ResendRowAsync(1, null, null, null);
        Assert.True(rb.Ok, rb.Error);
        Assert.Equal(Outcome.Unknown, rb.Result!.Outcome);

        var ra = await a.ResendRowAsync(1, null, null, null);
        Assert.False(ra.Ok);
        Assert.Equal(2, _sender.CountFor(1));
    }

    // ───────────── durability-gate-3 ─────────────

    [Fact]
    public async Task DurabilityGate3_resend_of_an_excluded_row_runs_the_row_checks()
    {
        var svc = Svc();
        var data = Data(["code", "qty"], ["A1", "1"], ["1.23E+15", "2"], ["A3", "3"]);
        var plan = Plan(data);
        plan.BusinessKeyColumns = ["code"];
        plan.RowsIncluded = [1];
        var engine = new RunEngine(plan, svc, new FakePipeline { Ledger = svc.Ledger });
        var st = await engine.StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        var r2 = await engine.ResendRowAsync(2, null, null, null);
        Assert.False(r2.Ok);
        Assert.Contains("1.23E+15", r2.Error);
        var r2b = await engine.ResendRowAsync(2, null, null, "I know");
        Assert.False(r2b.Ok);
        Assert.Equal(0, _sender.CountFor(2));
        Assert.Equal(RowCheckStatus.Blocked, RealPreflight(null).Check(Plan(data)).Row(2)!.Status);
    }

    [Fact]
    public async Task DurabilityGate3_resend_of_an_excluded_row_with_an_empty_business_key_is_refused()
    {
        var svc = Svc();
        var data = Data(["code", "qty"], ["A1", "1"], ["", "2"]);
        var plan = Plan(data);
        plan.BusinessKeyColumns = ["code"];
        plan.RowsIncluded = [1];
        var engine = new RunEngine(plan, svc, new FakePipeline { Ledger = svc.Ledger });
        Assert.Equal(RunStatus.Finished, (await engine.StartAsync()).Status);
        var r2 = await engine.ResendRowAsync(2, null, null, null);
        Assert.False(r2.Ok);
        Assert.Equal(0, _sender.CountFor(2));
    }

    // ───────────── durability-gate-4 ─────────────

    [Fact]
    public async Task DurabilityGate4_reopen_refuses_rows_that_differ_from_the_run_snapshot()
    {
        var svc = Svc();
        var plan = Plan(Codes("A1", "A2"));
        plan.TestFirstRows = 1;
        var engine = new RunEngine(plan, svc, new FakePipeline { Ledger = svc.Ledger });
        var run = engine.StartAsync();
        await WaitFor(() => engine.Status == RunStatus.AwaitingContinue || run.IsCompleted, "test pause");
        Assert.True(engine.Stop());
        await run;

        var tampered = SamePlan(plan, Codes("A1", "A2"));
        tampered.DataFile.Rows[1].Cells = ["ZZ-TAMPERED", "2"];
        var r = RunEngine.Reopen(engine.RunId!, tampered, svc, new FakePipeline { Ledger = svc.Ledger });
        Assert.False(r.Ok);
        Assert.Single(_sender.Sent);

        var good = RunEngine.Reopen(engine.RunId!, SamePlan(plan, Codes("A1", "A2")), svc, new FakePipeline { Ledger = svc.Ledger });
        Assert.True(good.Ok, good.Error);
    }

    // ───────────── durability-gate-5 ─────────────

    [Fact]
    public async Task DurabilityGate5_finished_run_with_an_open_resend_is_reported_for_recovery()
    {
        var svc = Svc();
        var engine = new RunEngine(Plan(Codes("A1")), svc, new FakePipeline { Ledger = svc.Ledger });
        Assert.Equal(RunStatus.Finished, (await engine.StartAsync()).Status);
        using (var j = RunJournal.OpenForAppend(svc.Store.JournalPath(engine.RunId!)))
        {
            j.Append(new ResendRecord { At = DateTime.UtcNow, Row = 1, Reason = "again", PreviousOutcome = Outcome.Success });
            j.Append(new SendingRecord { At = DateTime.UtcNow, Row = 1, Attempt = 2, RequestHash = "h", Method = "POST", Url = "https://api.shop.test/items/A1" });
        }
        var un = svc.Store.LoadUnfinished();
        var u = Assert.Single(un.Items, x => x.RunId == engine.RunId);
        Assert.Equal(Outcome.Unknown, u.State.Get(1)!.State);
        Assert.Contains("row 1", u.Summary);
    }

    // ───────────── durability-gate-6 ─────────────

    [Fact]
    public void DurabilityGate6_torn_ledger_tail_is_moved_aside_on_the_next_append()
    {
        var ledger = RunLedger.ForDataDir(_dir.Path);
        var plan = Plan(Codes("A1"));
        var row = plan.DataFile.Rows[0];
        var t = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        Assert.True(ledger.Append(Line(plan, row, "r1", 1, Outcome.Sending, 1, t)).Ok);
        File.AppendAllText(ledger.Path, "{\"host\":\"api.shop.te");
        Assert.Empty(ledger.ReadAll().Errors);
        Assert.True(ledger.Append(Line(plan, row, "r1", 1, Outcome.Success, 1, t.AddSeconds(1))).Ok);
        var all = ledger.ReadAll();
        Assert.Empty(all.Errors);
        Assert.Equal(2, all.Items.Count);
        Assert.Single(Directory.GetFiles(_dir.Path, "ledger.jsonl.torn-*"));
    }

    // ───────────── postman-api-3 ─────────────

    const string ScriptCollection = """
    {
      "info": { "name": "Shop", "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
      "event": [ { "listen": "prerequest", "script": { "type": "text/javascript", "exec": ["pm.variables.set('t', Date.now());"] } } ],
      "item": [
        { "name": "F", "event": [ { "listen": "test", "script": { "exec": ["console.log(1);", "console.log(2);"] } } ],
          "item": [
            { "name": "Create", "event": [ { "listen": "prerequest", "script": { "exec": ["pm.request.headers.add({key:'X-Sig', value:'s'});"] } } ],
              "request": { "method": "POST", "url": "https://api.shop.test/items",
                           "auth": { "type": "oauth2", "oauth2": [ { "key": "accessToken", "value": "{{tok}}" } ] } } }
          ] }
      ]
    }
    """;

    [Fact]
    public void PostmanApi3_scripts_survive_export_and_reimport()
    {
        var first = PostmanCollectionFormat.Import(ScriptCollection);
        Assert.True(first.Ok, first.Error);
        var req = first.Collection!.AllRequests().Single();
        var before = first.Collection.ScriptsAffecting(req.Id);
        Assert.Equal(3, before.Count);

        var again = PostmanCollectionFormat.Import(PostmanCollectionFormat.Export(first.Collection));
        Assert.True(again.Ok, again.Error);
        var req2 = again.Collection!.AllRequests().Single();
        Assert.Equal(before, again.Collection.ScriptsAffecting(req2.Id));
    }

    // ───────────── postman-api-4 ─────────────

    [Fact]
    public void PostmanApi4_suggestions_never_use_wrong_paths()
    {
        // (a) .length is a JS property, not a JSON field
        var a = PostmanCollectionFormat.SuggestRule("var jsonData = pm.response.json();\npm.expect(jsonData.items.length).to.eql(1);");
        Assert.DoesNotContain(a?.Rule.All ?? [], c => c.Path == "$.items.length");
        // (b) reassignment
        var b = PostmanCollectionFormat.SuggestRule("var jsonData = pm.response.json();\njsonData = jsonData.data;\npm.expect(jsonData.status).to.eql('ok');");
        Assert.DoesNotContain(b?.Rule.All ?? [], c => c.Path == "$.status");
        // (c) redeclared in another test block
        var c = PostmanCollectionFormat.SuggestRule(
            "pm.test('a', function () {\nvar jsonData = pm.response.json();\npm.expect(jsonData.id).to.eql(1);\n});\n" +
            "pm.test('b', function () {\nvar jsonData = pm.response.json().data;\npm.expect(jsonData.ok).to.eql(true);\n});");
        Assert.DoesNotContain(c?.Rule.All ?? [], x => x.Path == "$.ok");
        // (d) a variable declared in one test block is not in scope in another
        var d = PostmanCollectionFormat.SuggestRule(
            "pm.test('a', function () {\nvar body = pm.response.json();\n});\npm.test('b', function () {\npm.expect(body.ok).to.eql(true);\n});");
        Assert.DoesNotContain(d?.Rule.All ?? [], x => x.Path == "$.ok");
        // control: the simple form still converts
        var ok = PostmanCollectionFormat.SuggestRule("var jsonData = pm.response.json();\npm.expect(jsonData.status).to.eql('ok');");
        Assert.Contains(ok!.Rule.All, x => x.Path == "$.status");
    }

    // ───────────── postman-api-5 ─────────────

    static RunPlan QtyPlan(DataFile data)
    {
        var plan = Plan(data);
        plan.Request!.Body.Raw = "{\"code\":\"{{code}}\",\"qty\":{{qty}}}";
        plan.Collection.Variables.Add(new Variable("code", "A1"));
        plan.Collection.Variables.Add(new Variable("qty", "5", VarType.Number));
        return plan;
    }

    [Theory]
    [InlineData("Qty")]
    [InlineData(" qty")]
    public void PostmanApi5_column_that_nearly_matches_a_placeholder_blocks_the_plan(string header)
    {
        var data = Csv($"code,\"{header}\"\r\nB7,9\r\n");
        var rep = RealPreflight(null).Check(QtyPlan(data));
        Assert.Contains(rep.PlanErrors, e => e.Contains(header.Trim(), StringComparison.Ordinal) && e.Contains("{{qty}}", StringComparison.Ordinal));
    }

    [Fact]
    public void PostmanApi5_unused_column_and_collection_fallback_are_warned()
    {
        var data = Csv("code,colour\r\nB7,red\r\n");
        var rep = RealPreflight(null).Check(QtyPlan(data));
        Assert.Empty(rep.PlanErrors);
        Assert.Contains(rep.Warnings, w => w.Contains("colour", StringComparison.Ordinal));
        Assert.Contains(rep.Warnings, w => w.Contains("{{qty}}", StringComparison.Ordinal));
    }

    // ───────────── postman-api-6 / postman-api-7 ─────────────

    [Fact]
    public void PostmanApi6_empty_path_variable_becomes_a_placeholder()
    {
        const string json = """
        { "info": { "name": "c", "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
          "item": [ { "name": "r", "request": { "method": "POST",
             "url": { "raw": "https://api.shop.test/items/:id/lines", "variable": [ { "key": "id", "value": "" } ] } } } ] }
        """;
        var imp = PostmanCollectionFormat.Import(json);
        var req = imp.Collection!.AllRequests().Single();
        Assert.DoesNotContain(":id", req.Url);
        var none = Preparer().Prepare(imp.Collection, req, new VariableScopes());
        Assert.False(none.CanSend);
        var withId = Preparer().Prepare(imp.Collection, req, new VariableScopes { Data = [new Variable("id", "77")] });
        Assert.True(withId.CanSend, string.Join("; ", withId.Problems.Select(p => p.Message)));
        Assert.Equal("https://api.shop.test/items/77/lines", withId.Uri!.AbsoluteUri);
    }

    [Fact]
    public void PostmanApi7_unsupported_auth_blocks_the_request_and_round_trips()
    {
        var imp = PostmanCollectionFormat.Import(ScriptCollection.Replace("\"event\": [ { \"listen\": \"prerequest\", \"script\": { \"type\": \"text/javascript\", \"exec\": [\"pm.variables.set('t', Date.now());\"] } } ],",
            "\"auth\": { \"type\": \"bearer\", \"bearer\": [ { \"key\": \"token\", \"value\": \"{{tok}}\" } ] },"));
        Assert.True(imp.Ok, imp.Error);
        var req = imp.Collection!.AllRequests().Single();
        var pr = Preparer().Prepare(imp.Collection, req, new VariableScopes { Collection = [new Variable("tok", "abc")] });
        Assert.False(pr.CanSend);
        Assert.Contains(pr.Problems, p => p.Part == ProblemPart.Auth && p.Message.Contains("oauth2", StringComparison.Ordinal));
        var exported = PostmanCollectionFormat.Export(imp.Collection);
        Assert.Contains("\"oauth2\"", exported);
        var back = PostmanCollectionFormat.Import(exported);
        var pr2 = Preparer().Prepare(back.Collection!, back.Collection!.AllRequests().Single(), new VariableScopes { Collection = [new Variable("tok", "abc")] });
        Assert.False(pr2.CanSend);
    }
}
