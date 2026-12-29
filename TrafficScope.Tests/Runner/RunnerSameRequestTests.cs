using System.Text;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

/// <summary>A run of many rows that would all send the same request, and a run of one request without a data file.</summary>
public class RunnerSameRequestTests
{
    static readonly RequestPreparer Preparer = new(new InMemorySecretStore(), new SystemClock());

    static RunPlan Plan(string data, string body, string file = "d.csv", string url = "https://api.shop.test/items")
    {
        var r = new RequestItem { Name = "Add", Method = "POST", Url = url, Headers = [new("Content-Type", "application/json")], Body = new RequestBody { Mode = BodyMode.Raw, Raw = body, Language = "json" } };
        var c = new RunCollection { Name = "C", Items = { r } };
        return new RunPlan { Collection = c, RequestId = r.Id, DataFile = DataFileReader.Read(Encoding.UTF8.GetBytes(data), file) };
    }

    static bool SaysSame(PreflightReport r) => r.PlanErrors.Any(e => e.Contains("every row would send the same request"));

    [Fact]
    public void Many_rows_without_a_used_column_block_the_run()
    {
        var plan = Plan("code,name\nA1,One\nA2,Two\nA3,Three\n", """{"code":"X1"}""");
        var report = new Preflight(Preparer, null).Check(plan);
        Assert.True(SaysSame(report));
        Assert.Contains(RunEngine.CheckGate(plan, report).Errors, e => e.Contains("every row would send the same request"));
        plan.BusinessKeyColumns.Add("code");                                    // a key column alone does not make the requests differ
        Assert.True(SaysSame(new Preflight(Preparer, null).Check(plan)));
    }

    [Fact]
    public void One_row_or_one_used_column_does_not_block()
    {
        var one = new Preflight(Preparer, null).Check(Plan("code,name\nA1,One\n", """{"code":"X1"}"""));
        Assert.Empty(one.PlanErrors);
        Assert.Contains(one.Warnings, w => w.Contains("\"code\" is not used by the request"));
        Assert.Empty(new Preflight(Preparer, null).Check(Plan("code,name\nA1,One\nA2,Two\n", """{"code":"{{code}}"}""")).PlanErrors);
        Assert.Empty(new Preflight(Preparer, null).Check(Plan("code,name\nA1,One\nA2,Two\n", """{"code":"X1"}""", url: "https://api.shop.test/items/{{code}}")).PlanErrors);
        var mapped = Plan("sku\nA1\nA2\n", """{"code":"{{code}}"}""");
        mapped.Mapping.Add(new ColumnMapping { Column = "sku", Variable = "code" });
        Assert.Empty(new Preflight(Preparer, null).Check(mapped).PlanErrors);
        mapped.Mapping[0].Ignore = true;
        Assert.True(SaysSame(new Preflight(Preparer, null).Check(mapped)));
    }

    static PreflightReport CheckOf(RunPlan p, RunLedger? ledger = null) => new Preflight(Preparer, ledger).Check(p, keepRequests: false);
    static string? SomeSame(PreflightReport r) => r.Warnings.FirstOrDefault(w => w.Contains("same request as another row"));

    [Fact]
    public void A_used_column_with_one_value_in_every_row_blocks_the_run()
    {
        var plan = Plan("code,name,org\nA1,One,42\nA2,Two,42\nA3,Three,42\n", """{"code":"X1","name":"Captured","org":"{{org}}","at":"{{$isoTimestamp}}","n":"{{$randomInt}}","id":"{{$guid}}"}""");
        Assert.True(CheckOf(plan).OnlyGeneratedValuesDiffer);
        plan.Request!.Body.Raw = """{"code":"X1","name":"Captured","org":"{{org}}"}""";
        var report = CheckOf(plan);
        Assert.True(report.ReadyCount == 3, string.Join("; ", report.Rows.SelectMany(r => r.Reasons)));
        Assert.True(report.EveryRowSendsTheSame);
        Assert.True(SaysSame(report));
        Assert.Null(SomeSame(report));
        Assert.Contains(RunEngine.CheckGate(plan, report).Errors, e => e.Contains("every row would send the same request"));
        plan.BusinessKeyColumns.Add("code");
        Assert.True(CheckOf(plan).EveryRowSendsTheSame);
        // what is different counts: address, query, header
        foreach (var url in new[] { "https://api.shop.test/items/{{code}}", "https://api.shop.test/items?c={{code}}" })
        {
            plan.Request.Url = url;
            Assert.Empty(CheckOf(plan).PlanErrors);
            Assert.Null(SomeSame(CheckOf(plan)));
        }
        plan.Request.Url = "https://api.shop.test/items";
        plan.Request.Headers.Add(new("X-Code", "{{code}}"));
        Assert.False(CheckOf(plan).EveryRowSendsTheSame);
    }

    [Fact]
    public async Task The_engine_refuses_a_run_of_identical_requests()
    {
        using var dir = new TempDir();
        var sender = new FakeSender();
        var plan = Plan("code,org\nA1,42\nA2,42\n", """{"code":"X1","org":"{{org}}"}""");
        plan.TestFirstRows = 0; plan.DelayMs = 0;                               // nothing to wait for if it did start
        var st = await new RunEngine(plan, RunnerFixtures.Services(dir, sender)).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, e => e.Contains("every row would send the same request"));
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public void Some_rows_with_the_same_request_are_a_warning_with_their_numbers()
    {
        var rows = string.Concat(Enumerable.Range(1, 12).Select(i => $"C{i},{(i <= 2 ? "own" + i : "s3cret")}\n"));
        var report = CheckOf(Plan("code,org\n" + rows, """{"org":"{{org}}"}"""));
        Assert.Empty(report.PlanErrors);
        Assert.False(report.EveryRowSendsTheSame);
        var w = Assert.Single(report.Warnings, x => x.Contains("same request as another row"));
        Assert.StartsWith("10 rows ", w);
        Assert.Contains("rows 3, 4, 5, 6, 7 and 5 more", w);
        Assert.DoesNotContain("s3cret", w);
        Assert.Same(w, report.Warnings[0]);                                     // not hidden behind the list of unused columns
    }

    [Fact]
    public void Rows_that_are_not_sent_do_not_count_as_the_same()
    {
        var dir = Directory.CreateTempSubdirectory("ts-same-").FullName;
        try
        {
            // row 2 is a duplicate, row 3 is blocked (no value), row 4 was sent before: only row 1 is ready
            var plan = Plan("code,org\nA1,42\nA1,42\nA3,\nA4,42\n", """{"org":{{org}}}""");
            plan.Mapping.Add(new ColumnMapping { Column = "org", Variable = "org", Type = VarType.Number });
            var ledger = new RunLedger(Path.Combine(dir, "ledger.jsonl"));
            var two = CheckOf(plan, ledger);
            Assert.Equal(2, two.ReadyCount);
            Assert.True(two.EveryRowSendsTheSame);                              // the ready rows 1 and 4
            Assert.True(ledger.Append(new LedgerEntry { Host = "api.shop.test", RequestTemplateHash = Hashing.TemplateHash(plan.Request!), RowHash = two.Row(4)!.RowHash, RunId = "r1", Row = 4,
                At = DateTime.UtcNow, FileSha256 = "x", Outcome = Outcome.Success, Attempt = 1, HashVersion = LedgerEntry.CurrentHashVersion }).Ok);
            var one = CheckOf(plan, ledger);
            Assert.Equal(1, one.ReadyCount);
            Assert.False(one.EveryRowSendsTheSame);
            Assert.Empty(one.PlanErrors);
            Assert.Null(SomeSame(one));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_rerun_counts_edited_bodies_as_what_is_sent()
    {
        foreach (var body in new[] { """{"code":"X1","org":"{{org}}"}""", """{"code":"X1"}""" })   // one used column, and none
        {
            var plan = Plan("code,org\nA1,42\nA2,42\nA3,42\n", body);
            plan.ParentRunId = "earlier"; plan.RowsIncluded = [1, 2];
            Assert.True(SaysSame(CheckOf(plan)));
            plan.RowOverrides[1] = new RowOverride { Body = """{"code":"A1"}""" };
            var edited = CheckOf(plan);
            Assert.Empty(edited.PlanErrors);
            Assert.False(edited.EveryRowSendsTheSame);
            plan.RowOverrides[2] = new RowOverride { Body = """{"code":"A1"}""" };
            Assert.True(SaysSame(CheckOf(plan)));                               // edited, but to the same body
            plan.RowOverrides.Clear(); plan.RowsIncluded = [2];
            Assert.Empty(CheckOf(plan).PlanErrors);                             // one row is one request
        }
        var first = Plan("code\nA1\nA2\n", """{"code":"X1"}""");
        first.RowsIncluded = [2];
        Assert.True(SaysSame(CheckOf(first)));                                  // not a re-run: stays blocked as before
    }

    /// <summary>Rows 1 and 2 failed, one of them with an edit; the rest of the run is judged by the rows that are left.</summary>
    [Fact]
    public async Task Continuing_a_run_looks_only_at_the_rows_that_are_left()
    {
        using var dir = new TempDir();
        var sender = new FakeSender { Handler = (_, _, _) => Task.FromResult(new SendResult { Transport = TransportOutcome.NotSent, Error = "refused" }) };
        var services = RunnerFixtures.Services(dir, sender);
        var plan = Plan("code,org\nA1,42\nA2,42\n", """{"code":"X1","org":"{{org}}"}""");
        plan.DelayMs = 0; plan.TestFirstRows = 0; plan.StopAfterConsecutiveFailures = 1;
        plan.RowOverrides[1] = new RowOverride { Body = """{"code":"A1"}""" };
        var engine = new RunEngine(plan, services);
        var st = await engine.StartAsync();
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(Outcome.Pending, st.Get(2)!.State);

        plan.RowOverrides.Clear();                                              // edits are not kept with a run
        var again = RunEngine.Reopen(engine.RunId!, plan, services);
        Assert.True(again.Ok, again.Error);
        Assert.Empty(again.Value!.LastPreflight!.PlanErrors);
        var sent = sender.Sent.Count;
        var end = await again.Value.StartAsync();
        Assert.True(end.Errors.Count == 0, string.Join("; ", end.Errors));
        Assert.Equal(sent + 1, sender.Sent.Count);
    }

    [Fact]
    public void Ten_thousand_rows_are_compared_quickly()
    {
        var plan = Plan("code,org\n" + string.Concat(Enumerable.Range(1, 10_000).Select(i => $"C{i},42\n")), """{"code":"X1","org":"{{org}}","id":"{{$guid}}"}""");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var report = CheckOf(plan);
        Assert.True(report.EveryRowSendsTheSame);
        Assert.True(sw.ElapsedMilliseconds < 8000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Fields_can_be_used_next_to_a_variable_without_quotes()
    {
        var names = new HashSet<string> { "code", "org" };
        var (text, vars) = FlowToRequest.FieldsAsVariables("""{ "code":"X1", "org": {{org}}, "id":"{{$guid}}" }""", names);
        Assert.Equal("""{ "code":"{{code}}", "org": {{org}}, "id":"{{$guid}}" }""", text);
        Assert.Equal(["code"], vars.Select(v => v.Key));
    }

    [Fact]
    public void One_row_is_written_as_one_row()
    {
        Assert.Equal("1 row to api.shop.test", RunPlan.ConfirmationFor(1, "api.shop.test"));
        Assert.Equal("0 rows to api.shop.test", RunPlan.ConfirmationFor(0, "api.shop.test"));
        Assert.Equal("10000 rows to api.shop.test", RunPlan.ConfirmationFor(10_000, "api.shop.test"));
        Assert.Contains(CheckOf(Plan("code\n A1\n", """{"code":"{{code}}"}""")).Warnings, w => w.StartsWith("1 cell warning ("));
    }

    [Fact]
    public void A_results_file_without_data_columns_is_no_new_data()
    {
        var plan = Plan(string.Join(",", RunResultExporter.ResultColumns) + "\n1,Success,200,,5,1,N1\n2,Success,200,,5,1,N2\n", """{"code":"X1"}""");
        Assert.True(plan.DataFile.Ok);
        Assert.Equal(0, DataRow.IdentityColumnCount(plan.DataFile.Columns));
        Assert.Equal(0, new Preflight(Preparer, null).Check(plan).ReadyCount);
    }

    [Fact]
    public void Body_fields_become_variables_and_keep_their_json_type()
    {
        const string body = """{ "code":"X\"1", "qty": 1.50, "ok":false, "none":null, "list":[1], "in":{"code":"a"}, "empty":"", "own":"{{code}}", "two":1, "two":2, "other":"o" }""";
        var names = new HashSet<string> { "code", "qty", "ok", "none", "list", "in", "empty", "own", "two" };
        var (text, vars) = FlowToRequest.FieldsAsVariables(body, names);
        Assert.Equal("""{ "code":"{{code}}", "qty": {{qty}}, "ok":{{ok}}, "none":null, "list":[1], "in":{"code":"a"}, "empty":"{{empty}}", "own":"{{code}}", "two":1, "two":2, "other":"o" }""", text);
        Assert.Equal([("code", VarType.Text), ("qty", VarType.Number), ("ok", VarType.Boolean), ("empty", VarType.Text)], vars.Select(v => (v.Key, v.Type)));
        foreach (var no in new[] { "[1]", "not json", "", "{\"qty\":{{qty}}}" })
        {
            var r = FlowToRequest.FieldsAsVariables(no, names);
            Assert.Empty(r.Variables); Assert.Equal(no, r.Body);
        }
    }

    [Theory]
    [InlineData(Outcome.Success)]
    [InlineData(Outcome.Unknown)]
    public void A_request_sent_once_is_known_by_its_address_and_body(Outcome outcome)
    {
        var dir = Directory.CreateTempSubdirectory("ts-once-").FullName;
        try
        {
            var plan = Plan("", """{"id":"{{$guid}}","code":"X1"}""");
            plan.DataFile = SendOnce.File();
            var ledger = new RunLedger(Path.Combine(dir, "ledger.jsonl"));
            PreflightReport Check() => new Preflight(Preparer, ledger).Check(plan);
            var first = Check();
            Assert.Empty(first.PlanErrors); Assert.Empty(first.Warnings);
            Assert.Equal(1, first.ReadyCount);
            Assert.True(ledger.Append(new LedgerEntry { Host = "api.shop.test", RequestTemplateHash = Hashing.TemplateHash(plan.Request!), RowHash = first.Rows[0].RowHash, RunId = "r1", Row = 1,
                At = DateTime.UtcNow, FileSha256 = plan.DataFile.Sha256, Outcome = outcome, Attempt = 1, HashVersion = LedgerEntry.CurrentHashVersion }).Ok);
            Assert.Equal(RowCheckStatus.Skipped, Check().Rows[0].Status);         // a new $guid does not make it another request
            plan.Request!.Headers.Add(new("X-Note", "1"));
            Assert.Equal(RowCheckStatus.Skipped, Check().Rows[0].Status);
            plan.Request.Body.Raw = """{"id":"{{$guid}}","code":"X2"}""";
            Assert.Equal(RowCheckStatus.Ready, Check().Rows[0].Status);
            Assert.DoesNotContain(Check().Warnings, w => w.Contains("file was sent"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task An_unclear_send_is_still_known_after_the_saved_request_was_changed()
    {
        using var dir = new TempDir();
        var sender = new FakeSender { Handler = (_, _, _) => Task.FromResult(new SendResult { Transport = TransportOutcome.Unknown, Error = "cut" }) };
        var services = RunnerFixtures.Services(dir, sender);
        var plan = RunnerFixtures.Plan(SendOnce.File());
        plan.Request!.Url = "{{baseUrl}}/items"; plan.Request.Body.Raw = """{"code":"X1"}""";
        var engine = new RunEngine(plan, services);
        var run = engine.StartAsync();
        await RunnerFixtures.WaitFor(() => run.IsCompleted || engine.Snapshot().Get(1)?.State == Outcome.Unknown, "unknown");
        if (!run.IsCompleted) engine.RequestStop();
        await run;
        Assert.Equal(Outcome.Unknown, engine.Snapshot().Get(1)!.State);
        sender.Handler = (_, _, _) => Task.FromResult(new SendResult { Transport = TransportOutcome.NotSent, Error = "refused" });
        Assert.True((await engine.ResendRowAsync(1, null, null, "looked, it is not there")).Ok);

        plan.Request.Body.Raw = """{"code":"X2"}""";
        var again = RunEngine.Reopen(engine.RunId!, plan, services);
        Assert.True(again.Ok, again.Error);
        var sent = sender.Sent.Count;
        var r = await again.Value!.ResendRowAsync(1, null, null, null);
        Assert.True(r.NeedsReason, r.Error);
        Assert.Equal(sent, sender.Sent.Count);
    }

    // ───────── judged on the whole file, not only on what is left ─────────
    const string OrgBody = """{"v":"X1","org":"{{org}}"}""";
    static void Quick(RunPlan p) { p.DelayMs = 0; p.TestFirstRows = 0; p.StopAfterConsecutiveFailures = 99; }
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    static FakeSender Failing() => new() { Handler = (_, _, _) => Task.FromResult(FakeSender.Resp(400, "{}")) };
    static bool Refused(PreflightReport r) => r.EveryRowSendsTheSame && r.PlanErrors.Count > 0;

    /// <summary>A run that is stopped after its first row, which went well.</summary>
    static async Task<string> StopAfterRow1(RunPlan plan, RunnerServices services)
    {
        Quick(plan); plan.TestFirstRows = 1;
        var engine = new RunEngine(plan, services);
        var run = engine.StartAsync();
        await RunnerFixtures.WaitFor(() => run.IsCompleted || engine.Status == RunStatus.AwaitingContinue, "test row");
        Assert.False(run.IsCompleted, string.Join("; ", engine.Snapshot().Errors));
        engine.RequestStop();
        var st = await run.WaitAsync(Limit);
        Assert.Equal(Outcome.Success, st.Get(1)!.State);
        Assert.Equal(Outcome.Pending, st.Get(2)!.State);
        return engine.RunId!;
    }

    [Fact]
    public async Task A_run_with_some_identical_rows_can_be_continued()
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        var plan = Plan("code,org\nA1,1\nA2,2\nA3,2\n", OrgBody);
        var id = await StopAfterRow1(plan, services);
        plan.TestFirstRows = 0;
        var again = RunEngine.Reopen(id, plan, services).Value!;
        Assert.Empty(again.LastPreflight!.PlanErrors);
        Assert.Contains("rows 2 and 3", SomeSame(again.LastPreflight));
        var st = await again.StartAsync().WaitAsync(Limit);
        Assert.Empty(st.Errors);
        Assert.Equal(3, sender.Sent.Count);
    }

    [Fact]
    public async Task A_new_run_with_the_same_file_can_send_the_identical_rows_that_are_left()
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        await StopAfterRow1(Plan("code,org\nA1,1\nA2,2\nA3,2\n", OrgBody), services);
        var plan = Plan("code,org\nA1,1\nA2,2\nA3,2\n", OrgBody); Quick(plan);
        var engine = new RunEngine(plan, services);
        var st = await engine.StartAsync().WaitAsync(Limit);
        Assert.Empty(st.Errors);
        Assert.Equal(2, engine.LastPreflight!.ReadyCount);
        Assert.Contains("rows 2 and 3", SomeSame(engine.LastPreflight));
        Assert.Equal(3, sender.Sent.Count);
    }

    [Fact]
    public async Task Failed_identical_rows_can_be_run_again()
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        var refused = Failing().Handler!;
        sender.Handler = (r, n, ct) => r.Row == 1 ? Task.FromResult(FakeSender.Ok()) : refused(r, n, ct);
        var plan = Plan("code,org\nA1,1\nA2,2\nA3,2\n", OrgBody); Quick(plan);
        var first = new RunEngine(plan, services);
        Assert.Empty((await first.StartAsync().WaitAsync(Limit)).Errors);
        var rerun = first.CreateRerunOfFailed();
        Assert.Equal([2, 3], rerun.RowsIncluded);
        var report = CheckOf(rerun, services.Ledger);
        Assert.Empty(report.PlanErrors);
        Assert.Contains("rows 2 and 3", SomeSame(report));
        sender.Handler = null; Quick(rerun);
        var n = sender.Sent.Count;
        Assert.Empty((await new RunEngine(rerun, services).StartAsync().WaitAsync(Limit)).Errors);
        Assert.Equal(n + 2, sender.Sent.Count);
    }

    [Fact]
    public async Task Rows_that_were_identical_from_the_start_stay_refused_everywhere()
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        // the run was started when the request still used {{code}}
        const string file = "code,org\nA1,42\nA2,42\nA3,42\n";
        var plan = Plan(file, """{"code":"{{code}}","org":"{{org}}"}""");
        var id = await StopAfterRow1(plan, services);
        foreach (var body in new[] { OrgBody, """{"v":"X1"}""", """{"v":"{{$guid}}","org":"{{org}}"}""", """{"v":"{{$guid}}"}""" })
        {
            plan.Request!.Body.Raw = body;
            var next = Plan(file, body); Quick(next);
            Assert.True(Refused(CheckOf(next)));                                  // new run
            var report = CheckOf(next, services.Ledger);                          // new run, row 1 was sent before
            Assert.Equal(2, report.ReadyCount);
            Assert.True(Refused(report));
            Assert.Equal(RunStatus.Refused, (await new RunEngine(next, services).StartAsync().WaitAsync(Limit)).Status);
            var again = RunEngine.Reopen(id, plan, services).Value!;              // continue
            Assert.True(Refused(again.LastPreflight!));
            Assert.Equal(RunStatus.Refused, (await again.StartAsync().WaitAsync(Limit)).Status);
            next.ParentRunId = id; next.RowsIncluded = [2, 3];                    // re-run
            Assert.True(Refused(CheckOf(next, services.Ledger)));
            Assert.True(Refused(CheckOf(next)));
        }
        Assert.Single(sender.Sent);
    }

    [Fact]
    public void A_blocked_or_left_out_row_does_not_prove_that_rows_differ()
    {
        foreach (var rerun in new[] { false, true })
        {
            var plan = Plan("code,org\nA1,42\nA2,42\nA3,\n", """{"org":{{org}}}""");
            plan.Mapping.Add(new ColumnMapping { Column = "org", Variable = "org", Type = VarType.Number });
            Assert.True(Refused(CheckOf(plan)));
            plan.RowsIncluded = [1, 2]; plan.ExcludedReasons[3] = "Blocked: empty";
            if (rerun) plan.ParentRunId = "earlier";
            Assert.True(Refused(CheckOf(plan)));
        }
        var some = Plan("code,org\nA1,1\nA2,2\nA3,2\n", OrgBody);
        some.RowsIncluded = [2, 3];
        Assert.True(Refused(CheckOf(some)));                                      // a new run that leaves the other row out itself
    }

    [Fact]
    public async Task A_run_accepted_because_of_an_edited_row_can_be_finished()
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var ok = sender.Handler; var services = RunnerFixtures.Services(dir, sender);
        const string file = "code,org\nA1,42\nA2,42\nA3,42\n";
        var plan = Plan(file, OrgBody);
        plan.ParentRunId = "earlier"; plan.RowOverrides[1] = new RowOverride { Body = """{"v":"A1"}""" };
        var id = await StopAfterRow1(plan, services);

        plan.RowOverrides.Clear(); plan.TestFirstRows = 0;                        // edits are not kept with a run
        sender.Handler = Failing().Handler;
        var again = RunEngine.Reopen(id, plan, services).Value!;
        Assert.Empty(again.LastPreflight!.PlanErrors);
        Assert.Contains("rows 2 and 3", SomeSame(again.LastPreflight));
        Assert.Empty((await again.StartAsync().WaitAsync(Limit)).Errors);

        // opened again from the history, then the failed rows are run again, and that run is stopped and continued too
        var rerun = RunEngine.Reopen(id, plan, services).Value!.CreateRerunOfFailed();
        Assert.Equal([2, 3], rerun.RowsIncluded); Quick(rerun); rerun.StopAfterConsecutiveFailures = 1;
        Assert.Contains("rows 2 and 3", SomeSame(CheckOf(rerun, services.Ledger)));
        var second = new RunEngine(rerun, services);
        Assert.Equal(RunStatus.Stopped, (await second.StartAsync().WaitAsync(Limit)).Status);
        var bare = Plan(file, OrgBody); (bare.Collection, bare.RequestId, bare.RowsIncluded, bare.ParentRunId) = (rerun.Collection, rerun.RequestId, [2, 3], id); Quick(bare);
        var third = RunEngine.Reopen(second.RunId!, bare, services).Value!.CreateRerunOfFailed();
        third.RowsIncluded = [2, 3]; Quick(third);
        sender.Handler = ok;
        var n = sender.Sent.Count;
        Assert.Empty((await new RunEngine(third, services).StartAsync().WaitAsync(Limit)).Errors);
        Assert.Equal(n + 2, sender.Sent.Count);
        var fresh = Plan(file, OrgBody);
        Assert.True(Refused(CheckOf(fresh)));                                     // the file itself is still refused
    }

    [Fact]
    public async Task An_edit_that_changed_nothing_does_not_prove_that_rows_differ()
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        var plan = Plan("code,org\nA1,42\nA2,42\nA3,42\n", """{"v":"{{code}}","org":"{{org}}"}""");
        plan.RowOverrides[1] = new RowOverride { Body = """{"v":"X1","org":"42"}""" };
        var id = await StopAfterRow1(plan, services);
        plan.RowOverrides.Clear(); plan.Request!.Body.Raw = OrgBody;
        Assert.True(Refused(RunEngine.Reopen(id, plan, services).Value!.LastPreflight!));
    }

    /// <summary>The edited body of row 1 is what rows 2 and 3 send, so only the address (or a header) of row 1 shows that the rows differ.</summary>
    [Theory]
    [InlineData("path")]
    [InlineData("query")]
    [InlineData("header")]
    public async Task An_edit_equal_to_the_other_bodies_does_not_hide_another_address_or_header(string where)
    {
        const string file = "code,org\nA1,1\nA2,2\nA3,2\n", body = """{"v":"X1"}""";
        RunPlan New()
        {
            var p = Plan(file, body, url: "https://api.shop.test/orgs" + where switch { "path" => "/{{org}}/items", "query" => "?org={{org}}", _ => "" });
            if (where == "header") p.Request!.Headers.Add(new("X-Org", "{{org}}"));
            p.ParentRunId = "earlier"; Quick(p);
            return p;
        }
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        var plan = New();
        plan.RowOverrides[1] = new RowOverride { Body = body };
        var id = await StopAfterRow1(plan, services);

        plan.RowOverrides.Clear(); plan.TestFirstRows = 0;                        // edits are not kept with a run
        sender.Handler = Failing().Handler;
        var again = RunEngine.Reopen(id, plan, services).Value!;                  // continue
        Assert.Empty(again.LastPreflight!.PlanErrors);
        Assert.Contains("rows 2 and 3", SomeSame(again.LastPreflight));
        Assert.Empty((await again.StartAsync().WaitAsync(Limit)).Errors);
        Assert.Equal(3, sender.Sent.Count);

        var rerun = RunEngine.Reopen(id, plan, services).Value!.CreateRerunOfFailed();
        Assert.Equal([2, 3], rerun.RowsIncluded);
        Assert.Equal([1], rerun.EarlierRowEdits.Keys);
        Assert.Contains("rows 2 and 3", SomeSame(CheckOf(rerun, services.Ledger)));
        rerun.RowOverrides[2] = new RowOverride { Body = body }; rerun.RowOverrides[3] = rerun.RowOverrides[2];
        Assert.Empty(CheckOf(rerun, services.Ledger).PlanErrors);                 // the same with hand fixes in the rows to send
        rerun.RowOverrides.Clear(); Quick(rerun);
        Assert.Empty((await new RunEngine(rerun, services).StartAsync().WaitAsync(Limit)).Errors);
        Assert.Equal(5, sender.Sent.Count);
    }

    [Theory]
    [InlineData("https://api.shop.test/orgs/{{org}}/items")]
    [InlineData("https://api.shop.test/orgs/{{org}}/items?at={{$guid}}#{{code}}")]     // generated and never sent: no proof
    public async Task An_edit_that_changed_nothing_and_the_same_address_stay_refused(string url)
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        var plan = Plan("code,org\nA1,42\nA2,42\nA3,42\n", """{"v":"{{code}}"}""", url: url);
        plan.Request!.Headers.Add(new("X-Org", "{{org}}"));
        plan.RowOverrides[1] = new RowOverride { Body = """{"v":"X1"}""" };
        var id = await StopAfterRow1(plan, services);
        plan.RowOverrides.Clear(); plan.Request.Body.Raw = """{"v":"X1"}""";
        var again = RunEngine.Reopen(id, plan, services).Value!;
        Assert.True(Refused(again.LastPreflight!));
        Assert.Equal(RunStatus.Refused, (await again.StartAsync().WaitAsync(Limit)).Status);
        var rerun = again.CreateRerunOfFailed(); rerun.RowsIncluded = [2, 3];
        Assert.Equal([1], rerun.EarlierRowEdits.Keys);
        Assert.True(Refused(CheckOf(rerun)));
        Assert.Single(sender.Sent);
    }

    [Fact]
    public void Edits_that_make_the_failed_rows_equal_are_a_warning_when_the_file_differs()
    {
        var plan = Plan("code,org\nA1,1\nA2,2\nA3,3\n", OrgBody);
        plan.ParentRunId = "earlier"; plan.RowsIncluded = [2, 3];
        plan.RowOverrides[2] = new RowOverride { Body = """{"v":"B"}""" }; plan.RowOverrides[3] = new RowOverride { Body = """{"v":"B"}""" };
        Assert.Empty(CheckOf(plan).PlanErrors);
        Assert.Contains("rows 2 and 3", SomeSame(CheckOf(plan)));
        plan.RowOverrides[2] = new RowOverride { Body = """{"v":"X1","org":"1"}""" }; plan.RowOverrides[3] = plan.RowOverrides[2];
        Assert.True(Refused(CheckOf(plan)));                                      // now all three send what row 1 sends
    }

    // ───────── generated values ─────────
    [Theory]
    [InlineData("""{"org":"{{org}}","id":"{{$guid}}"}""")]
    [InlineData("""{"id":"{{$isoTimestamp}}"}""")]
    [InlineData("""{"n":"{{$randomInt}}"}""")]
    public void Generated_values_are_named_when_only_they_differ(string body)
    {
        var report = CheckOf(Plan("code,org\nA1,42\nA2,42\n", body));
        Assert.True(report.EveryRowSendsTheSame);
        var e = Assert.Single(report.PlanErrors);
        Assert.Contains("only generated values (an ID, the time or a random number) would differ", e);
        Assert.DoesNotContain("the same request", e);
        report = CheckOf(Plan("code,org\nA1,1\nA2,2\nA3,2\n", """{"org":"{{org}}","id":"{{$guid}}"}"""));
        Assert.Empty(report.PlanErrors);
        Assert.Contains("only generated values (an ID, the time or a random number) would differ", report.Warnings[0]);
        Assert.Contains("rows 2 and 3", report.Warnings[0]);
        Assert.DoesNotContain("same request", report.Warnings[0]);
    }

    // ───────── no column used ─────────
    [Fact]
    public void Exact_duplicates_do_not_count_as_rows_with_different_data()
    {
        const string body = """{"v":"X1"}""";
        var two = CheckOf(Plan("code,org\nA1,1\nA1,1\n", body));
        Assert.Empty(two.PlanErrors);
        Assert.Equal(1, two.ReadyCount);
        Assert.Contains("(2 times)", Assert.Single(CheckOf(Plan("code,org\nA1,1\nA1,1\nA2,1\n", body)).PlanErrors));
        var key = Plan("code,org\nA1,1\nA1,2\n", body); key.BusinessKeyColumns.Add("code");
        var e = Assert.Single(CheckOf(key).PlanErrors);                           // different data with one key: stays refused
        Assert.DoesNotContain("times", e);
    }

    [Fact]
    public void A_rerun_without_a_used_column_counts_only_its_own_rows()
    {
        var plan = Plan("code\n" + string.Concat(Enumerable.Range(1, 10).Select(i => $"A{i}\n")), """{"v":"X1"}""");
        Assert.Contains("(10 times)", Assert.Single(CheckOf(plan).PlanErrors));
        plan.ParentRunId = "earlier"; plan.RowsIncluded = [2, 3];
        Assert.Contains("(2 times)", Assert.Single(CheckOf(plan).PlanErrors));
        plan.RowsIncluded = [1, 2, 3]; plan.RowOverrides[1] = new RowOverride { Body = """{"v":"A1"}""" };
        Assert.Contains("(2 times)", Assert.Single(CheckOf(plan).PlanErrors));
    }

    [Fact]
    public async Task Without_a_used_column_rows_sent_before_still_count()
    {
        using var dir = new TempDir();
        var sender = new FakeSender(); var services = RunnerFixtures.Services(dir, sender);
        var sent = Plan("code\nA1\nA2\n", """{"code":"{{code}}"}"""); Quick(sent);
        Assert.Empty((await new RunEngine(sent, services).StartAsync().WaitAsync(Limit)).Errors);
        var report = CheckOf(Plan("code\nA1\nA2\nA3\n", """{"v":"X1"}"""), services.Ledger);
        Assert.Equal(1, report.ReadyCount);
        Assert.True(Refused(report));
        Assert.Contains("(3 times)", Assert.Single(report.PlanErrors));
    }

    // ───────── what does not reach the server, and headers ─────────
    [Fact]
    public void The_part_after_the_hash_sign_is_never_sent()
    {
        var all = CheckOf(Plan("code\nA1\nA2\n", """{"v":"X1"}""", url: "https://api.shop.test/items#{{code}}"));
        Assert.True(Refused(all));
        Assert.Contains("after \"#\"", all.PlanErrors[0]);
        Assert.NotEqual(all.Rows[0].RequestHash, all.Rows[1].RequestHash);        // the journaled hash is as before
        var some = CheckOf(Plan("code,org\nA1,1\nA2,2\nA3,2\n", OrgBody, url: "https://api.shop.test/items#{{code}}"));
        Assert.Contains("rows 2 and 3", SomeSame(some));
    }

    [Fact]
    public void Rows_that_differ_only_in_a_header_are_a_warning()
    {
        var plan = Plan("code,org\n" + string.Concat(Enumerable.Range(1, 7).Select(i => $"s3cret{i},{(i == 7 ? 2 : 1)}\n")), OrgBody);
        plan.Request!.Headers.Add(new("X-Code", "{{code}}"));
        var report = CheckOf(plan);
        Assert.Empty(report.PlanErrors);
        Assert.Null(SomeSame(report));
        var w = Assert.Single(report.Warnings, x => x.Contains("only the headers differ"));
        Assert.StartsWith("6 rows ", w);
        Assert.Contains("rows 1, 2, 3, 4, 5 and 1 more", w);
        Assert.DoesNotContain("s3cret", w);
        Assert.Same(w, report.Warnings[0]);
        plan.Request.Url += "/{{code}}";
        Assert.DoesNotContain(CheckOf(plan).Warnings, x => x.Contains("only the headers differ"));
    }
}
