using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

// ───────────────────────── Test doubles (shared with RunnerJournalTests) ─────────────────────────

sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ts-runner-" + Guid.NewGuid().ToString("N")[..10]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

sealed class FakeClock : IClock
{
    DateTime _now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    public readonly ConcurrentQueue<TimeSpan> Delays = new();
    public DateTime UtcNow { get { lock (this) { _now = _now.AddMilliseconds(1); return _now; } } }
    public Task Delay(TimeSpan delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Delays.Enqueue(delay);
        return Task.CompletedTask;
    }
}

sealed class SentRequest
{
    public int? Row;
    public string Method = "";
    public string Url = "";
    public string Body = "";
    public Dictionary<string, string> Dynamic = new();
    public List<KeyValuePair<string, string>> Headers = new();
}

/// <summary>Records every send; the handler decides the response. Counts concurrent sends.</summary>
sealed class FakeSender : IRequestSender
{
    public readonly List<SentRequest> Sent = new();
    public Func<PreparedRequest, int, CancellationToken, Task<SendResult>>? Handler;
    int _inFlight;
    public int MaxConcurrent;

    public async Task<SendResult> SendAsync(PreparedRequest request, SendOptions options, CancellationToken ct)
    {
        int now = Interlocked.Increment(ref _inFlight);
        lock (Sent)
        {
            MaxConcurrent = Math.Max(MaxConcurrent, now);
            Sent.Add(new SentRequest
            {
                Row = request.Row, Method = request.Method, Url = request.Uri!.AbsoluteUri,
                Body = request.Body is null ? "" : Encoding.UTF8.GetString(request.Body),
                Dynamic = new(request.Dynamic), Headers = request.Headers.ToList(),
            });
        }
        try
        {
            await Task.Yield();
            int index;
            lock (Sent) index = Sent.Count;
            return Handler is null ? Ok() : await Handler(request, index, ct);
        }
        finally { Interlocked.Decrement(ref _inFlight); }
    }

    public int CountFor(int row) { lock (Sent) return Sent.Count(s => s.Row == row); }
    public List<int?> Rows() { lock (Sent) return Sent.Select(s => s.Row).ToList(); }

    public static SendResult Ok(string body = "{\"status\":\"OK\",\"id\":\"srv-1\"}", int status = 200) => Resp(status, body);
    public static SendResult Resp(int status, string body, params (string, string)[] headers)
    {
        var b = Encoding.UTF8.GetBytes(body);
        return new SendResult
        {
            Transport = TransportOutcome.Responded, Status = status, Body = b, BodyLength = b.Length,
            BodySha256 = Hashing.Sha256Hex(b), Duration = TimeSpan.FromMilliseconds(12),
            Headers = headers.Select(h => new KeyValuePair<string, string>(h.Item1, h.Item2)).ToList(),
        };
    }
    public static SendResult Unknown(string error = "timeout after request was written") =>
        new() { Transport = TransportOutcome.Unknown, Error = error, FailedAt = SendPhase.AwaitingResponse };
    public static SendResult NotSent(string error = "connection refused") =>
        new() { Transport = TransportOutcome.NotSent, Error = error, FailedAt = SendPhase.Connect };
}

/// <summary>
/// Stand-in for RequestPreparer + Preflight + SuccessRuleEvaluator (other groups' code), so the engine is tested on its
/// own. Uses the same ledger keys Preflight is specified to use (TemplateHash, KeyHash, RowHash).
/// </summary>
sealed class FakePipeline : IRunPipeline
{
    public string Host = "api.shop.test";
    /// <summary>Host the real render (PrepareRow) uses; defaults to Host. Lets a test make preflight and send disagree.</summary>
    public string? SendHost;
    public RunLedger? Ledger;
    public bool? ForceIsProduction;
    public string? Secret;
    public bool IgnoreGivenDynamic;
    public int PrepareCalls;

    public PreparedRequest PrepareRow(RunPlan plan, DataRow row, IReadOnlyDictionary<string, string>? dynamicValues, RowOverride? edit)
    {
        Interlocked.Increment(ref PrepareCalls);
        edit ??= plan.RowOverrides.GetValueOrDefault(row.Number);
        var dyn = new Dictionary<string, string>();
        dyn["$guid"] = dynamicValues is not null && !IgnoreGivenDynamic && dynamicValues.TryGetValue("$guid", out var g) ? g : Guid.NewGuid().ToString();
        var code = row.Get("code") ?? "";
        var host = SendHost ?? Host;
        var url = $"https://{host}/items/{Uri.EscapeDataString(code)}" + (Secret is null ? "" : $"?key={Secret}");
        var body = edit?.Body ?? $"{{\"code\":{JsonSerializer.Serialize(code)},\"ref\":\"{dyn["$guid"]}\"}}";
        var pr = new PreparedRequest
        {
            Row = row.Number, Method = plan.Request!.Method, Url = url, Uri = new Uri(url),
            Body = Encoding.UTF8.GetBytes(body), ContentType = "application/json; charset=utf-8", Dynamic = dyn,
        };
        pr.Headers.Add(new("Content-Type", "application/json; charset=utf-8"));
        if (Secret is not null)
        {
            pr.Headers.Add(new("Authorization", "Bearer " + Secret));
            pr.Headers.Add(new("X-Api-Key", Secret));
            pr.SecretValues.Add(Secret);
        }
        if (edit?.Headers is { } hs) { pr.Headers = hs.Where(h => h.Enabled).Select(h => new KeyValuePair<string, string>(h.Key, h.Value)).ToList(); }
        if (code == "bad" || body.Contains("{{")) pr.Problems.Add(new Problem(ProblemCode.UnresolvedVariable, ProblemPart.Body, "unresolved {{x}}"));
        foreach (var e in row.Errors) pr.Problems.Add(new Problem(ProblemCode.DataRowError, ProblemPart.Row, e));
        return pr;
    }

    public PreflightReport Check(RunPlan plan)
    {
        var rep = new PreflightReport();
        var keyCount = new Dictionary<string, int>();
        foreach (var row in plan.DataFile.Rows)
        {
            var rc = new RowCheck { Row = row.Number, RowHash = row.RowHash(), KeyHash = row.KeyHash(plan.BusinessKeyColumns) };
            rep.Rows.Add(rc);
            if (plan.RowsIncluded is not null && !plan.RowsIncluded.Contains(row.Number))
            { rc.Status = RowCheckStatus.Skipped; rc.Reasons.Add("excluded"); continue; }
            var dupKey = rc.KeyHash ?? rc.RowHash;
            if (keyCount.TryGetValue(dupKey, out var first))
            { rc.Status = RowCheckStatus.Skipped; rc.Reasons.Add($"duplicate key of row {first}"); continue; }
            keyCount[dupKey] = row.Number;
            if (Ledger is not null && RunLedger.Classify(Ledger.ReadAll().Items, Host, Hashing.TemplateHash(plan.Request!), rc.KeyHash, rc.RowHash) is { } v
                && !plan.IncludeAlreadySent.Contains(row.Number))
            {
                var hit = v.Entry;
                rc.Status = RowCheckStatus.Skipped; rc.LedgerMatch = hit;
                rc.Reasons.Add(v.Kind == LedgerVerdictKind.SentOk ? $"sent OK on {hit.At:yyyy-MM-dd} in run {hit.RunId}" : $"outcome unknown in run {hit.RunId}");
                continue;
            }
            var pr = PrepareRow(plan, row, null, null);
            pr.Uri = new Uri(pr.Url.Replace(SendHost ?? Host, Host));
            rc.Request = pr;
            rc.Host = Host;
            if (!pr.CanSend) { rc.Status = RowCheckStatus.Blocked; rc.Problems = pr.Problems; rc.Reasons.AddRange(pr.Problems.Select(p => p.Message)); }
            else rc.Status = RowCheckStatus.Ready;
        }
        rep.Host = rep.Rows.Any(r => r.Status == RowCheckStatus.Ready) ? Host : null;
        rep.IsProduction = ForceIsProduction ?? (plan.Environment?.IsProductionHost(Host) ?? false);
        return rep;
    }

    /// <summary>Simplified spec-4 evaluation.</summary>
    public RuleEvaluation Evaluate(SendResult result, SuccessRule rule, string method, DateTime nowUtc)
    {
        if (result.Transport == TransportOutcome.NotSent) return new() { Outcome = Outcome.NotSent, Reason = result.Error };
        if (result.Transport == TransportOutcome.Unknown) return new() { Outcome = Outcome.Unknown, Reason = result.Error };
        var body = Encoding.UTF8.GetString(result.Body);
        int s = result.Status!.Value;
        if (s is 401 or 403) return new() { Outcome = Outcome.Failed, AuthFailure = true, Reason = $"HTTP {s}" };
        if (s is 408 or 502 or 504 && HttpMethods.IsWrite(method)) return new() { Outcome = Outcome.Unknown, Reason = $"HTTP {s}" };
        if (s is 429 or 503 && result.Headers.Any(h => h.Key == "Retry-After"))
            return new() { Outcome = Outcome.Failed, PauseFor = TimeSpan.FromSeconds(int.Parse(result.Headers.First(h => h.Key == "Retry-After").Value)), Reason = $"HTTP {s}" };
        if (s == 409) return new() { Outcome = Outcome.AlreadyExists, Reason = "exists" };
        if (s is >= 200 and <= 299 && body.Contains("\"OK\"")) return new() { Outcome = Outcome.Success, CreatedId = "srv-1" };
        return new() { Outcome = Outcome.Failed, Reason = $"HTTP {s}: {body[..Math.Min(200, body.Length)]}" };
    }
}

/// <summary>Journal decorator that can fail on chosen records.</summary>
sealed class FaultyJournal(IRunJournal inner, Func<JournalRecord, bool> failWhen) : IRunJournal
{
    public string Path => inner.Path;
    public void Append(JournalRecord record)
    {
        if (failWhen(record)) throw new IOException("disk full (simulated)");
        inner.Append(record);
    }
    public void Dispose() => inner.Dispose();
}

static class RunnerFixtures
{
    /// <summary>Ledger lines that record a confirmed send (Success/AlreadyExists); markers and other outcomes left out.</summary>
    public static List<LedgerEntry> SentOk(RunLedger l) =>
        l.ReadAll().Items.Where(e => e.Outcome is Outcome.Success or Outcome.AlreadyExists).ToList();

    public static DataFile Data(string[] columns, params string?[][] rows)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", columns)).Append("\r\n");
        foreach (var r in rows) sb.Append(string.Join(",", r.Select(c => c ?? ""))).Append("\r\n");
        var raw = Encoding.UTF8.GetBytes(sb.ToString());
        var df = new DataFile { FileName = "items.csv", Format = DataFormat.Csv, Delimiter = ',', Columns = columns.ToList(), RawBytes = raw, Sha256 = Hashing.Sha256Hex(raw) };
        for (int i = 0; i < rows.Length; i++)
            df.Rows.Add(new DataRow { Number = i + 1, Line = i + 2, Cells = rows[i], Columns = df.Columns });
        return df;
    }

    public static DataFile Codes(params string[] codes) => Data(["code", "qty"], codes.Select((c, i) => new string?[] { c, (i + 1).ToString() }).ToArray());

    public static RunPlan Plan(DataFile data, bool production = false)
    {
        var req = new RequestItem
        {
            Name = "Create item", Method = "POST", Url = "{{baseUrl}}/items/{{code}}",
            Body = new RequestBody { Mode = BodyMode.Raw, Language = "json", Raw = "{\"code\":\"{{code}}\",\"ref\":\"{{$guid}}\"}" },
        };
        var col = new RunCollection { Name = "Shop", Items = { req }, Variables = { new Variable("baseUrl", "https://api.shop.test") } };
        return new RunPlan
        {
            Collection = col, RequestId = req.Id, DataFile = data, DelayMs = 0, TestFirstRows = 0,
            Environment = new RunEnvironment { Name = production ? "Prod" : "Test", IsProduction = production },
            SuccessRule = new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } },
        };
    }

    public static RunnerServices Services(TempDir dir, FakeSender sender, FakeClock? clock = null) => new()
    {
        Sender = sender, Secrets = new InMemorySecretStore(), Clock = clock ?? new FakeClock(),
        Store = new RunStore(dir.Path), Ledger = RunLedger.ForDataDir(dir.Path), AppVersion = "9.9.9", Machine = "test-machine",
    };

    public static async Task WaitFor(Func<bool> cond, string what, int ms = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("Timed out waiting for: " + what);
            await Task.Delay(5);
        }
    }

    public static List<JournalRecord> Journal(RunnerServices s, string runId) => RunJournal.Read(s.Store.JournalPath(runId)).Records;
}

// ───────────────────────── Engine tests ─────────────────────────

public class RunnerEngineTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeSender _sender = new();
    readonly FakeClock _clock = new();
    readonly FakePipeline _pipe = new();
    readonly RunnerServices _svc;

    public RunnerEngineTests()
    {
        _svc = RunnerFixtures.Services(_dir, _sender, _clock);
        _pipe.Ledger = _svc.Ledger;
    }

    public void Dispose() => _dir.Dispose();

    RunEngine Engine(RunPlan plan) => new(plan, _svc, _pipe);

    // ── basic run ──

    [Fact]
    public async Task Sends_rows_sequentially_in_order_with_delay_and_finishes()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3", "A4"));
        plan.DelayMs = 250;
        var progress = new List<RowResult>();
        var e = Engine(plan);
        var st = await e.StartAsync(new SyncProgress<RowResult>(progress.Add));

        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.True(st.Finished);
        Assert.Equal([1, 2, 3, 4], _sender.Rows().Select(r => r!.Value));
        Assert.Equal(1, _sender.MaxConcurrent);
        Assert.Equal(3, _clock.Delays.Count); // between rows only
        Assert.All(_clock.Delays, d => Assert.Equal(TimeSpan.FromMilliseconds(250), d));
        Assert.All(st.Rows, r => Assert.Equal(Outcome.Success, r.State));
        Assert.Equal(4, progress.Count);
        Assert.Equal("srv-1", st.Get(2)!.CreatedId);

        var recs = RunnerFixtures.Journal(_svc, e.RunId!);
        Assert.IsType<HeaderRecord>(recs[0]);
        Assert.IsType<FinishRecord>(recs[^1]);
        Assert.Equal(4, recs.OfType<SendingRecord>().Count());
        Assert.Equal(4, recs.OfType<DoneRecord>().Count());
        // sending always precedes its done
        for (int row = 1; row <= 4; row++)
            Assert.True(recs.FindIndex(r => r is SendingRecord s && s.Row == row) < recs.FindIndex(r => r is DoneRecord d && d.Row == row));
        Assert.Null(_svc.Store.ReadActiveLock()); // lock released
        var info = _svc.Store.LoadRunInfo(e.RunId!);
        Assert.True(info.Ok, info.Error);
        Assert.Equal(RunStatus.Finished, info.Value!.Status);
        Assert.Equal(4, info.Value.Counts.Success);
        Assert.True(File.Exists(_svc.Store.DataSnapshotPath(e.RunId!)));
        Assert.Equal(plan.DataFile.RawBytes, File.ReadAllBytes(_svc.Store.DataSnapshotPath(e.RunId!)));
    }

    [Fact]
    public async Task Sending_record_is_on_disk_before_the_request_is_sent()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")));
        var seen = new List<bool>();
        _sender.Handler = (req, i, ct) =>
        {
            // Read the journal from disk with a separate handle at the moment of sending.
            var recs = RunJournal.Read(_svc.Store.JournalPath(e.RunId!)).Records;
            seen.Add(recs.OfType<SendingRecord>().Any(s => s.Row == req.Row && s.RequestHash == req.RequestHash));
            seen.Add(!recs.OfType<DoneRecord>().Any(d => d.Row == req.Row));
            return Task.FromResult(FakeSender.Ok());
        };
        await e.StartAsync();
        Assert.Equal([true, true, true, true], seen);
    }

    [Fact]
    public async Task Excluded_and_skipped_rows_are_never_sent_and_appear_as_Skipped()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Data(["code", "qty"], ["A1", "1"], ["A2", "2"], ["A1", "1"], ["A4", "4"]));
        plan.RowsIncluded = [1, 2, 3];
        var st = await Engine(plan).StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal([1, 2], _sender.Rows().Select(r => r!.Value));
        Assert.Equal(Outcome.Skipped, st.Get(3)!.State);
        Assert.Contains("duplicate", st.Get(3)!.SkipReason);
        Assert.Equal(Outcome.Skipped, st.Get(4)!.State);
        Assert.Equal("excluded", st.Get(4)!.SkipReason);
    }

    // ── pause / resume / stop / abort ──

    [Fact]
    public async Task Pause_takes_effect_between_rows_and_resume_continues()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3")));
        _sender.Handler = (req, i, ct) => { if (i == 1) Assert.True(e.Pause()); return Task.FromResult(FakeSender.Ok()); };
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused, "paused");
        Assert.Single(_sender.Sent);
        Assert.Equal(Outcome.Success, e.Snapshot().Get(1)!.State); // the in-flight row completed
        Assert.Equal(PauseReason.User, e.Snapshot().PauseReason);
        Assert.False(e.Continue()); // Continue is only for test rows
        Assert.False(e.Pause());
        await Task.Delay(50);
        Assert.Single(_sender.Sent);
        Assert.True(e.Resume());
        var st = await task;
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(3, _sender.Sent.Count);
        var recs = RunnerFixtures.Journal(_svc, e.RunId!);
        Assert.Contains(recs, r => r is PauseRecord { Reason: PauseReason.User });
        Assert.Contains(recs, r => r is ResumeRecord { Continue: false });
    }

    [Fact]
    public async Task Stop_during_a_send_waits_for_it_then_stops_without_sending_more()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3", "A4")));
        _sender.Handler = async (req, i, ct) =>
        {
            if (i == 2) { Assert.True(e.Stop()); await Task.Delay(30); Assert.False(ct.IsCancellationRequested); }
            return FakeSender.Ok();
        };
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(StopReason.User, st.StopReason);
        Assert.Equal(Outcome.Success, st.Get(2)!.State);
        Assert.Equal(Outcome.Pending, st.Get(3)!.State);
        Assert.Equal(2, _sender.Sent.Count);
        var recs = RunnerFixtures.Journal(_svc, e.RunId!);
        Assert.Contains(recs, r => r is DoneRecord { Row: 2, Outcome: Outcome.Success });
        Assert.IsType<StopRecord>(recs[^1]);
        Assert.DoesNotContain(recs, r => r is FinishRecord);
        Assert.False(e.Stop()); // not running any more
    }

    [Fact]
    public async Task Stop_while_paused_stops()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        plan.TestFirstRows = 1;
        var e = Engine(plan);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.AwaitingContinue, "awaiting continue");
        Assert.True(e.Stop());
        var st = await task;
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Abort_cancels_the_in_flight_send_and_the_row_becomes_Unknown()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3")));
        _sender.Handler = async (req, i, ct) =>
        {
            if (i < 2) return FakeSender.Ok();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return FakeSender.Unknown("aborted after writing the request");
        };
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => _sender.Sent.Count == 2, "second send started");
        Assert.True(e.Abort());
        var st = await task;
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(StopReason.Aborted, st.StopReason);
        Assert.Equal(Outcome.Unknown, st.Get(2)!.State);
        Assert.Equal(Outcome.Pending, st.Get(3)!.State);
        Assert.Equal(2, _sender.Sent.Count);
    }

    [Fact]
    public async Task Cancelling_the_token_aborts_the_run()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")));
        using var cts = new CancellationTokenSource();
        _sender.Handler = async (req, i, ct) =>
        {
            cts.Cancel();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return FakeSender.Unknown();
        };
        var st = await e.StartAsync(null, cts.Token);
        Assert.Equal(StopReason.Aborted, st.StopReason);
        Assert.Equal(Outcome.Unknown, st.Get(1)!.State);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Cancelled_token_before_start_refuses_and_writes_nothing()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1")));
        var st = await e.StartAsync(null, new CancellationToken(true));
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Empty(_sender.Sent);
        Assert.False(Directory.Exists(_svc.Store.RunsDir) && Directory.GetDirectories(_svc.Store.RunsDir).Length > 0);
    }

    // ── automatic stops and pauses ──

    [Fact]
    public async Task Stops_after_N_consecutive_failures()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3", "A4", "A5", "A6"));
        plan.StopAfterConsecutiveFailures = 3;
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Ok() : FakeSender.Resp(500, "<html>oops</html>"));
        var st = await Engine(plan).StartAsync();
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(StopReason.ConsecutiveFailures, st.StopReason);
        Assert.Equal(4, _sender.Sent.Count); // 1 OK + 3 failed
        Assert.Equal(Outcome.Pending, st.Get(5)!.State);
    }

    [Fact]
    public async Task A_success_resets_the_consecutive_failure_count()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3", "A4", "A5"));
        plan.StopAfterConsecutiveFailures = 2;
        _sender.Handler = (req, i, ct) => Task.FromResult(i % 2 == 1 ? FakeSender.Resp(500, "x") : FakeSender.Ok());
        var st = await Engine(plan).StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(5, _sender.Sent.Count);
    }

    [Fact]
    public async Task Unknowns_count_as_consecutive_failures()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        plan.StopAfterConsecutiveFailures = 2;
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Resp(502, "bad gateway"));
        var e = Engine(plan);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused, "paused on unknown");
        Assert.True(e.Resume());
        var st = await task;
        Assert.Equal(StopReason.ConsecutiveFailures, st.StopReason);
        Assert.Equal(2, _sender.Sent.Count);
        Assert.Equal(Outcome.Unknown, st.Get(1)!.State);
        Assert.Equal(Outcome.Unknown, st.Get(2)!.State);
    }

    [Fact]
    public async Task Auth_failure_stops_immediately()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 2 ? FakeSender.Resp(401, "{\"error\":\"token expired\"}") : FakeSender.Ok());
        var st = await Engine(plan).StartAsync();
        Assert.Equal(StopReason.AuthFailure, st.StopReason);
        Assert.Equal(2, _sender.Sent.Count);
        Assert.Equal(Outcome.Failed, st.Get(2)!.State);
    }

    [Fact]
    public async Task Auth_failure_does_not_stop_when_disabled()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        plan.StopOnAuthFailure = false;
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 2 ? FakeSender.Resp(403, "{}") : FakeSender.Ok());
        var st = await Engine(plan).StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(3, _sender.Sent.Count);
    }

    [Fact]
    public async Task Unknown_outcome_pauses_and_is_never_resent_automatically()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Unknown() : FakeSender.Ok());
        var e = Engine(plan);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused, "paused");
        Assert.Equal(PauseReason.UnknownOutcome, e.Snapshot().PauseReason);
        await Task.Delay(30);
        Assert.Single(_sender.Sent);
        Assert.True(e.Resume());
        var st = await task;
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(1, _sender.CountFor(1)); // never resent
        Assert.Equal(Outcome.Unknown, st.Get(1)!.State);
        Assert.Equal(3, _sender.Sent.Count);
    }

    [Fact]
    public async Task Retry_after_pauses_without_resending()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Resp(429, "slow down", ("Retry-After", "30")) : FakeSender.Ok());
        var e = Engine(plan);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused, "paused");
        Assert.Equal(PauseReason.RetryAfter, e.Snapshot().PauseReason);
        Assert.True(e.Resume());
        var st = await task;
        Assert.Equal(1, _sender.CountFor(1));
        Assert.Equal(Outcome.Failed, st.Get(1)!.State);
        var p = RunnerFixtures.Journal(_svc, e.RunId!).OfType<PauseRecord>().Single();
        Assert.Equal(TimeSpan.FromSeconds(30), p.PauseFor);
    }

    [Fact]
    public async Task Test_rows_pause_awaiting_Continue_and_Resume_does_not_release_it()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3", "A4"));
        plan.TestFirstRows = 2;
        var e = Engine(plan);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.AwaitingContinue, "awaiting continue");
        Assert.Equal(2, _sender.Sent.Count);
        Assert.False(e.Resume());
        await Task.Delay(30);
        Assert.Equal(2, _sender.Sent.Count);
        Assert.True(e.Continue());
        var st = await task;
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(4, _sender.Sent.Count);
        var recs = RunnerFixtures.Journal(_svc, e.RunId!);
        Assert.Contains(recs, r => r is PauseRecord { Reason: PauseReason.TestRows });
        Assert.Contains(recs, r => r is ResumeRecord { Continue: true });
    }

    [Fact]
    public async Task No_test_pause_when_the_test_rows_cover_the_whole_run()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1"));
        plan.TestFirstRows = 1;
        var st = await Engine(plan).StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
    }

    // ── NotSent retry policy (spec 0.4) ──

    [Fact]
    public async Task NotSent_is_not_retried_by_default()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.NotSent() : FakeSender.Ok());
        var st = await Engine(plan).StartAsync();
        Assert.Equal(1, _sender.CountFor(1));
        Assert.Equal(Outcome.NotSent, st.Get(1)!.State);
    }

    [Fact]
    public async Task NotSent_is_retried_only_when_opted_in_and_each_attempt_is_journaled()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        plan.RetryNotSent = true;
        plan.MaxNotSentRetries = 2;
        _sender.Handler = (req, i, ct) => Task.FromResult(req.Row == 1 ? FakeSender.NotSent() : FakeSender.Ok());
        var e = Engine(plan);
        var st = await e.StartAsync();
        Assert.Equal(3, _sender.CountFor(1));
        Assert.Equal(3, st.Get(1)!.Attempts);
        // the same rendered request (same dynamic values) every time
        Assert.Single(_sender.Sent.Where(s => s.Row == 1).Select(s => s.Body).Distinct());
        var sending = RunnerFixtures.Journal(_svc, e.RunId!).OfType<SendingRecord>().Where(s => s.Row == 1).Select(s => s.Attempt);
        Assert.Equal([1, 2, 3], sending);
    }

    [Fact]
    public async Task NotSent_claimed_after_bytes_may_have_left_is_treated_as_Unknown_and_not_retried()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        plan.RetryNotSent = true;
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1
            ? new SendResult { Transport = TransportOutcome.NotSent, Error = "reset", FailedAt = SendPhase.AwaitingResponse }
            : FakeSender.Ok());
        var e = Engine(plan);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused, "paused");
        Assert.Equal(Outcome.Unknown, e.Snapshot().Get(1)!.State);
        e.Stop();
        await task;
        Assert.Equal(1, _sender.CountFor(1));
    }

    [Fact]
    public async Task A_sender_that_throws_gives_Unknown_never_NotSent()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        plan.RetryNotSent = true;
        _sender.Handler = (req, i, ct) => throw new InvalidOperationException("boom");
        var e = Engine(plan);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused, "paused");
        Assert.Equal(Outcome.Unknown, e.Snapshot().Get(1)!.State);
        e.Stop();
        await task;
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Gate_refuses_out_of_range_NotSent_retries()
    {
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1"));
        plan.RetryNotSent = true;
        plan.MaxNotSentRetries = 5;
        var st = await Engine(plan).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Empty(_sender.Sent);
    }

    // ── production gate (spec 0.7) ──

    RunPlan ProdPlan(params string[] codes)
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes(codes), production: true);
        p.TestFirstRows = 1;
        p.ConfirmationText = RunPlan.ConfirmationFor(codes.Length, "api.shop.test");
        return p;
    }

    void AssertNothingWritten()
    {
        Assert.Empty(_sender.Sent);
        Assert.True(!Directory.Exists(_svc.Store.RunsDir) || Directory.GetDirectories(_svc.Store.RunsDir).Length == 0);
        Assert.False(File.Exists(_svc.Ledger.Path));
        Assert.Null(_svc.Store.ReadActiveLock());
    }

    [Fact]
    public async Task Production_without_a_body_condition_is_refused()
    {
        var p = ProdPlan("A1", "A2");
        p.SuccessRule = new SuccessRule { All = { Condition.HeaderEquals("X-Result", "ok") } };
        var e = Engine(p);
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("body condition"));
        Assert.Null(e.RunId);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Production_with_status_only_default_rule_is_refused()
    {
        var p = ProdPlan("A1");
        p.SuccessRule = null; // request has no rule either -> default 2xx only
        var st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        AssertNothingWritten();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2 rows to API.shop.test")]
    [InlineData("2 rows to api.shop.test ")]
    [InlineData("3 rows to api.shop.test")]
    [InlineData("2 rows to other.shop.test")]
    public async Task Production_with_wrong_confirmation_text_is_refused(string? text)
    {
        var p = ProdPlan("A1", "A2");
        p.ConfirmationText = text;
        var st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("\"2 rows to api.shop.test\""));
        AssertNothingWritten();
    }

    [Fact]
    public async Task Production_confirmation_counts_only_rows_that_will_be_sent()
    {
        var p = ProdPlan("A1", "A2", "A3");
        p.RowsIncluded = [1, 3];
        p.ConfirmationText = "3 rows to api.shop.test";
        Assert.Equal(RunStatus.Refused, (await Engine(p).StartAsync()).Status);
        p.ConfirmationText = "2 rows to api.shop.test";
        var e = Engine(p);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.AwaitingContinue, "test row pause");
        Assert.True(e.Continue());
        Assert.Equal(RunStatus.Finished, (await task).Status);
        Assert.Equal([1, 3], _sender.Rows().Select(r => r!.Value));
    }

    [Fact]
    public async Task Production_host_comes_from_the_rendered_requests()
    {
        _pipe.Host = "orders.shop.test";
        var p = ProdPlan("A1");
        p.ConfirmationText = "1 row to api.shop.test"; // what the user may think; the request goes elsewhere
        var st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("1 row to orders.shop.test"));
        AssertNothingWritten();
    }

    [Fact]
    public async Task Production_stops_after_the_first_row_until_Continue()
    {
        var p = ProdPlan("A1", "A2", "A3");
        var e = Engine(p);
        var task = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.AwaitingContinue, "test row pause");
        Assert.Single(_sender.Sent);
        Assert.True(e.Continue());
        Assert.Equal(RunStatus.Finished, (await task).Status);
        var header = (HeaderRecord)RunnerFixtures.Journal(_svc, e.RunId!)[0];
        Assert.True(header.Plan.IsProduction);
        Assert.Equal("api.shop.test", header.Plan.Host);
    }

    [Fact]
    public async Task Production_with_zero_test_rows_needs_acknowledgement()
    {
        var p = ProdPlan("A1", "A2");
        p.TestFirstRows = 0;
        Assert.Equal(RunStatus.Refused, (await Engine(p).StartAsync()).Status);
        AssertNothingWritten();
        p.TestFirstRowsAcknowledged = true;
        var st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(2, _sender.Sent.Count);
    }

    [Fact]
    public async Task Production_is_enforced_from_the_environment_even_if_preflight_misses_it()
    {
        _pipe.ForceIsProduction = false;
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1"));
        p.Environment = new RunEnvironment { Name = "Mixed", IsProduction = false, ProductionHosts = { "API.shop.test" } };
        p.SuccessRule = new SuccessRule(); // no body condition
        var st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("body condition"));
        AssertNothingWritten();
    }

    [Fact]
    public void CheckGate_lists_every_reason()
    {
        var p = ProdPlan("A1", "bad");
        p.SuccessRule = new SuccessRule();
        p.ConfirmationText = "nope";
        p.TestFirstRows = 0;
        var report = _pipe.Check(p);
        report.PlanErrors.Add("Unsupported scripts not acknowledged.");
        var g = RunEngine.CheckGate(p, report);
        Assert.False(g.Ok);
        Assert.Contains(g.Errors, x => x.Contains("scripts"));
        Assert.Contains(g.Errors, x => x.Contains("Row 2 is blocked"));
        Assert.Contains(g.Errors, x => x.Contains("body condition"));
        Assert.Contains(g.Errors, x => x.Contains("confirm"));
        Assert.Contains(g.Errors, x => x.Contains("TestFirstRows"));
    }

    [Fact]
    public async Task Blocked_rows_refuse_the_run_until_excluded()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "bad", "A3"));
        var st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("Row 2 is blocked") && x.Contains("exclude"));
        AssertNothingWritten();
        p.RowsIncluded = [1, 3];
        var st2 = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Finished, st2.Status);
        Assert.Equal([1, 3], _sender.Rows().Select(r => r!.Value));
    }

    [Fact]
    public async Task Preflight_plan_errors_refuse_the_run()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1"));
        var pipe = new PlanErrorPipeline(_pipe);
        var st = await new RunEngine(p, _svc, pipe).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains("Mixed hosts.", st.Errors);
        AssertNothingWritten();
    }

    sealed class PlanErrorPipeline(FakePipeline inner) : IRunPipeline
    {
        public PreflightReport Check(RunPlan plan) { var r = inner.Check(plan); r.PlanErrors.Add("Mixed hosts."); return r; }
        public PreparedRequest PrepareRow(RunPlan plan, DataRow row, IReadOnlyDictionary<string, string>? d, RowOverride? e) => inner.PrepareRow(plan, row, d, e);
        public RuleEvaluation Evaluate(SendResult r, SuccessRule rule, string m, DateTime n) => inner.Evaluate(r, rule, m, n);
    }

    [Fact]
    public async Task Render_at_send_time_disagreeing_with_preflight_host_stops_without_sending()
    {
        _pipe.SendHost = "evil.shop.test";
        var st = await Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"))).StartAsync();
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(StopReason.Error, st.StopReason);
        Assert.Empty(_sender.Sent);
        Assert.Equal(Outcome.Pending, st.Get(1)!.State);
    }

    // ── journal failures ──

    [Fact]
    public async Task Journal_failure_before_a_send_stops_and_that_row_is_not_sent()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3")));
        e.WrapJournal = j => new FaultyJournal(j, r => r is SendingRecord { Row: 2 });
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(StopReason.JournalError, st.StopReason);
        Assert.Equal([1], _sender.Rows().Select(r => r!.Value));
        Assert.Equal(Outcome.Pending, st.Get(2)!.State);
        Assert.Contains(st.Errors, x => x.Contains("not sent"));
    }

    [Fact]
    public async Task Journal_failure_after_a_send_still_records_the_ledger_and_stops()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")));
        e.WrapJournal = j => new FaultyJournal(j, r => r is DoneRecord { Row: 1 });
        var st = await e.StartAsync();
        Assert.Equal(StopReason.JournalError, st.StopReason);
        Assert.Equal(Outcome.Success, st.Get(1)!.State);
        Assert.Single(_sender.Sent);
        Assert.Single(RunnerFixtures.SentOk(_svc.Ledger));
        Assert.Equal([Outcome.Sending, Outcome.Success], _svc.Ledger.ReadAll().Items.Select(x => x.Outcome));
        // On disk the row has a sending without a done: Unknown, never "not sent".
        var disk = _svc.Store.LoadRunState(e.RunId!);
        Assert.Equal(Outcome.Unknown, disk.Value!.Get(1)!.State);
    }

    [Fact]
    public async Task Header_write_failure_refuses_and_sends_nothing()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1")));
        e.WrapJournal = j => new FaultyJournal(j, r => r is HeaderRecord);
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Empty(_sender.Sent);
        Assert.Null(_svc.Store.ReadActiveLock());
    }

    // ── header, secrets ──

    [Fact]
    public async Task Header_freezes_the_plan_and_later_plan_edits_do_not_change_it()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        p.DelayMs = 123;
        p.BusinessKeyColumns = ["code"];
        p.Mapping = [new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number }];
        var e = Engine(p);
        await e.StartAsync();
        p.DelayMs = 999;
        p.Mapping[0].Type = VarType.Text;
        var h = (HeaderRecord)RunnerFixtures.Journal(_svc, e.RunId!)[0];
        Assert.Equal(123, h.Plan.DelayMs);
        Assert.Equal(VarType.Number, h.Plan.Mapping[0].Type);
        Assert.Equal("api.shop.test", h.Plan.Host);
        Assert.False(h.Plan.IsProduction);
        Assert.Equal(p.DataFile.Sha256, h.Plan.DataFileSha256);
        Assert.Equal("items.csv", h.Plan.DataFileName);
        Assert.Equal(Hashing.TemplateHash(p.Request!), h.Plan.RequestTemplateHash);
        Assert.Equal([1, 2], h.Plan.PlannedRows);
        Assert.Equal("{{baseUrl}}/items/{{code}}", h.Plan.RequestTemplate.Url);
        Assert.True(h.Plan.Rule.HasBodyCondition);
        Assert.Equal("9.9.9", h.AppVersion);
        Assert.Equal("test-machine", h.Machine);
        Assert.Equal(["code"], h.Plan.BusinessKeyColumns);
    }

    [Fact]
    public async Task Secrets_never_reach_the_journal_run_json_or_state()
    {
        const string secret = "tok-SECRET-9f8e7d";
        _pipe.Secret = secret;
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        p.Collection.Variables.Add(new Variable("token", secret) { Secret = true });
        p.Collection.FindRequest(p.RequestId)!.Headers.Add(new KeyValueItem("Authorization", "Bearer " + secret));
        p.Globals.Add(new Variable("apiKey", secret) { Secret = true });
        // server echoes the secret, also JSON-escaped and at the 4 KB cut
        var echo = "{\"status\":\"OK\",\"seen\":\"" + secret + "\",\"pad\":\"" + new string('x', 4096 - 60) + secret + "\"}";
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Ok(echo) : FakeSender.Resp(500, "bad key " + secret));
        var e = Engine(p);
        var st = await e.StartAsync();

        var journal = File.ReadAllText(_svc.Store.JournalPath(e.RunId!));
        var runJson = File.ReadAllText(_svc.Store.RunInfoPath(e.RunId!));
        Assert.Contains("sending", journal);
        Assert.DoesNotContain("tok-SECRET", journal);
        Assert.DoesNotContain("tok-SECRET", runJson);
        Assert.DoesNotContain("tok-SECRET", RunJson.Serialize(st));
        Assert.Contains(Redaction.Mask, st.Get(1)!.ResponseSnippet);
        Assert.True(Encoding.UTF8.GetByteCount(st.Get(1)!.ResponseSnippet!) <= RunEngine.SnippetBytes);
        // but the real request did carry it
        Assert.Contains(_sender.Sent[0].Headers, h => h.Value == "Bearer " + secret);
    }

    [Theory]
    [InlineData(4096 - 3)]
    [InlineData(4096 - 10)]
    [InlineData(4096)]
    public void Snippet_never_leaks_a_prefix_of_a_secret_cut_at_the_limit(int offset)
    {
        const string secret = "ABCDEFGHIJ-secret";
        var body = Encoding.UTF8.GetBytes(new string('x', offset) + secret + "tail");
        var s = RunEngine.SafeSnippet(body, [secret])!;
        Assert.DoesNotContain("ABC", s);
        Assert.True(Encoding.UTF8.GetByteCount(s) <= RunEngine.SnippetBytes);
    }

    [Fact]
    public void Snippet_never_leaks_when_masking_shrinks_the_text()
    {
        var longSecret = new string('S', 200) + "-tail";
        var cut = "CUTSECRET-0123456789";
        // 30 long secrets shrink a lot when masked; the short one sits just past the first masking window
        var body = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(longSecret + ",", 30)) + new string('y', 1500) + cut + new string('z', 9000));
        var s = RunEngine.SafeSnippet(body, [longSecret, cut])!;
        Assert.DoesNotContain("CUT", s);
        Assert.DoesNotContain("SSSS", s);
        Assert.True(Encoding.UTF8.GetByteCount(s) <= RunEngine.SnippetBytes);
        // a capped body that ends mid-character still gives text
        var capped = Encoding.UTF8.GetBytes(new string('a', 5000) + "é")[..5001];
        Assert.StartsWith("aaaa", RunEngine.SafeSnippet(capped, []));
    }

    // ── single active run ──

    [Fact]
    public async Task Only_one_run_may_be_active_per_data_dir()
    {
        var p1 = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        p1.TestFirstRows = 1;
        var e1 = Engine(p1);
        var t1 = e1.StartAsync();
        await RunnerFixtures.WaitFor(() => e1.Status == RunStatus.AwaitingContinue, "first run paused");

        var e2 = new RunEngine(RunnerFixtures.Plan(RunnerFixtures.Codes("B1")), _svc, new FakePipeline());
        var st2 = await e2.StartAsync();
        Assert.Equal(RunStatus.Refused, st2.Status);
        Assert.Contains(st2.Errors, x => x.Contains("Another run is active") && x.Contains(e1.RunId!));
        Assert.Single(_sender.Sent);

        e1.Continue();
        await t1;
        Assert.Null(_svc.Store.ReadActiveLock());
        var e3 = new RunEngine(RunnerFixtures.Plan(RunnerFixtures.Codes("C1")), _svc, new FakePipeline());
        Assert.Equal(RunStatus.Finished, (await e3.StartAsync()).Status);
    }

    [Fact]
    public void Stale_lock_of_a_dead_process_is_replaced_but_a_live_one_is_not()
    {
        var store = _svc.Store;
        Directory.CreateDirectory(store.RunsDir);
        int deadPid;
        var exits = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", "/c exit 0") : new ProcessStartInfo("/bin/sh", "-c true");
        exits.UseShellExecute = false;
        using (var p = Process.Start(exits)!) { p.WaitForExit(); deadPid = p.Id; }
        File.WriteAllText(store.ActiveLockPath,
            $"{{\"runId\":\"20261201-000000-dead\",\"pid\":{deadPid},\"machine\":\"{Environment.MachineName}\",\"at\":\"2026-12-01T00:00:00Z\"}}");
        var info = store.ReadActiveLock();
        Assert.NotNull(info);
        Assert.True(info!.Stale);
        var got = store.AcquireActiveLock("20261201-000001-live");
        Assert.True(got.Ok, got.Error);
        Assert.Equal("20261201-000001-live", store.ReadActiveLock()!.RunId);
        Assert.False(store.ReadActiveLock()!.Stale);

        // same live process, other run: refused
        var again = store.AcquireActiveLock("20261201-000002-other");
        Assert.False(again.Ok);
        Assert.Contains("20261201-000001-live", again.Error);

        // a lock from another machine is never judged stale
        got.Value!.Dispose();
        Assert.False(File.Exists(store.ActiveLockPath));
        File.WriteAllText(store.ActiveLockPath,
            $"{{\"runId\":\"r-remote\",\"pid\":{deadPid},\"machine\":\"some-other-host\",\"at\":\"2026-12-01T00:00:00Z\"}}");
        Assert.False(store.ReadActiveLock()!.Stale);
        Assert.False(store.AcquireActiveLock("20261201-000003-x").Ok);

        // an unreadable lock is not stolen
        File.WriteAllText(store.ActiveLockPath, "{garbage");
        var bad = store.AcquireActiveLock("20261201-000004-x");
        Assert.False(bad.Ok);
        Assert.Contains("cannot be read", bad.Error);
    }

    [Fact]
    public void RunLock_dispose_does_not_delete_someone_elses_lock()
    {
        var store = _svc.Store;
        var mine = store.AcquireActiveLock("20261201-000000-aaaa").Value!;
        File.WriteAllText(store.ActiveLockPath, $"{{\"runId\":\"other\",\"pid\":{Environment.ProcessId},\"machine\":\"{Environment.MachineName}\",\"at\":\"{DateTime.UtcNow:O}\"}}");
        mine.Dispose();
        Assert.True(File.Exists(store.ActiveLockPath));
    }

    // ── resend ──

    async Task<RunEngine> FinishedRun(Func<int, SendResult> respond, params string[] codes)
    {
        _sender.Handler = (req, i, ct) => Task.FromResult(respond(req.Row!.Value));
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes(codes));
        p.StopAfterConsecutiveFailures = 10;
        var e = Engine(p);
        var t = e.StartAsync();
        while (!t.IsCompleted)
        {
            await Task.WhenAny(t, Task.Delay(10));
            if (e.Status == RunStatus.Paused) e.Resume();
        }
        await t;
        return e;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Resend_of_Success_AlreadyExists_or_Unknown_requires_a_reason(string? reason)
    {
        var e = await FinishedRun(r => r switch { 1 => FakeSender.Ok(), 2 => FakeSender.Resp(409, "{}"), _ => FakeSender.Unknown() }, "A1", "A2", "A3");
        int before = _sender.Sent.Count;
        foreach (var row in new[] { 1, 2, 3 })
        {
            var r = await e.ResendRowAsync(row, null, null, reason);
            Assert.False(r.Ok);
            Assert.Contains("reason", r.Error);
        }
        Assert.Equal(before, _sender.Sent.Count);
        Assert.DoesNotContain(RunnerFixtures.Journal(_svc, e.RunId!), x => x is ResendRecord);
    }

    [Fact]
    public async Task Resend_with_reason_reuses_dynamic_values_and_increments_attempt()
    {
        var e = await FinishedRun(r => FakeSender.Unknown(), "A1");
        var firstGuid = _sender.Sent[0].Dynamic["$guid"];
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Ok());
        var r = await e.ResendRowAsync(1, null, null, "  checked server: not created  ");
        Assert.True(r.Ok, r.Error);
        Assert.Equal(2, r.Result!.Attempt);
        Assert.Equal(Outcome.Success, r.Result.Outcome);
        Assert.Equal(firstGuid, _sender.Sent[1].Dynamic["$guid"]);
        Assert.Equal(_sender.Sent[0].Body, _sender.Sent[1].Body);
        var st = e.Snapshot();
        Assert.Equal(Outcome.Success, st.Get(1)!.State);
        Assert.Equal(2, st.Get(1)!.Attempts);
        Assert.Equal([false, true], st.Get(1)!.History.Select(h => h.Resend));

        var recs = RunnerFixtures.Journal(_svc, e.RunId!);
        var finishIdx = recs.FindIndex(x => x is FinishRecord);
        var resendIdx = recs.FindIndex(x => x is ResendRecord);
        Assert.True(resendIdx > finishIdx); // records after finish are allowed
        var rr = (ResendRecord)recs[resendIdx];
        Assert.Equal("checked server: not created", rr.Reason);
        Assert.Equal(Outcome.Unknown, rr.PreviousOutcome);
        Assert.Contains(recs.Skip(resendIdx), x => x is SendingRecord { Row: 1, Attempt: 2 });
        Assert.Contains(recs.Skip(resendIdx), x => x is DoneRecord { Row: 1, Attempt: 2, Outcome: Outcome.Success });

        // replay of the journal agrees with the live state
        var disk = _svc.Store.LoadRunState(e.RunId!).Value!;
        Assert.Equal(Outcome.Success, disk.Get(1)!.State);
        Assert.Equal(2, disk.Get(1)!.Attempts);
        Assert.True(disk.Finished);
        Assert.Single(RunnerFixtures.SentOk(_svc.Ledger));
        // a marker before each attempt, then its outcome
        Assert.Equal([(Outcome.Sending, 1), (Outcome.Unknown, 1), (Outcome.Sending, 2), (Outcome.Success, 2)],
            _svc.Ledger.ReadAll().Items.Select(x => (x.Outcome, x.Attempt)));
        Assert.Null(_svc.Store.ReadActiveLock());
    }

    [Fact]
    public async Task Resend_of_Failed_or_NotSent_needs_no_reason_and_applies_edits()
    {
        var e = await FinishedRun(r => r == 1 ? FakeSender.Resp(400, "{\"error\":\"qty\"}") : FakeSender.NotSent(), "A1", "A2");
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Ok());
        var r1 = await e.ResendRowAsync(1, "{\"code\":\"A1\",\"qty\":5}", null, null);
        Assert.True(r1.Ok, r1.Error);
        Assert.Equal("{\"code\":\"A1\",\"qty\":5}", _sender.Sent[^1].Body);
        var r2 = await e.ResendRowAsync(2, null, [new KeyValueItem("X-Extra", "1")], "");
        Assert.True(r2.Ok, r2.Error);
        Assert.Contains(_sender.Sent[^1].Headers, h => h.Key == "X-Extra");
        var resends = RunnerFixtures.Journal(_svc, e.RunId!).OfType<ResendRecord>().ToList();
        Assert.Equal(Hashing.Sha256Hex("{\"code\":\"A1\",\"qty\":5}"), resends[0].EditedBodyHash);
        Assert.False(resends[0].HeadersEdited);
        Assert.True(resends[1].HeadersEdited);
        Assert.Null(resends[1].EditedBodyHash);
        Assert.Equal("{\"code\":\"A1\",\"qty\":5}", e.Snapshot().Get(1)!.Edit!.Body);
    }

    [Fact]
    public async Task Resend_with_problems_is_refused_and_nothing_is_journaled()
    {
        var e = await FinishedRun(r => FakeSender.Resp(400, "{}"), "A1");
        int journalLines = File.ReadAllLines(_svc.Store.JournalPath(e.RunId!)).Length;
        var r = await e.ResendRowAsync(1, "{\"code\":\"{{code}}\"}", null, null);
        Assert.False(r.Ok);
        Assert.NotEmpty(r.Problems);
        Assert.Single(_sender.Sent);
        Assert.Equal(journalLines, File.ReadAllLines(_svc.Store.JournalPath(e.RunId!)).Length);
    }

    [Fact]
    public async Task Resend_refused_while_running_or_for_pending_rows()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        p.TestFirstRows = 1;
        var e = Engine(p);
        ResendResult? during = null;
        _sender.Handler = async (req, i, ct) =>
        {
            if (i == 1) during = await e.ResendRowAsync(1, null, null, "x");
            return FakeSender.Ok();
        };
        var t = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.AwaitingContinue, "paused");
        Assert.False(during!.Ok);
        var pending = await e.ResendRowAsync(2, null, null, "because");
        Assert.False(pending.Ok);
        Assert.Contains("not been sent", pending.Error);
        e.Stop();
        await t;
        Assert.Equal(1, _sender.CountFor(1));
        Assert.Equal(0, _sender.CountFor(2));
    }

    [Fact]
    public async Task Resend_while_paused_is_not_sent_again_by_the_run()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Unknown() : FakeSender.Ok());
        var e = Engine(p);
        var t = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused, "paused");
        var r = await e.ResendRowAsync(1, null, null, "verified not created");
        Assert.True(r.Ok, r.Error);
        Assert.Equal(RunStatus.Paused, e.Status);
        Assert.True(e.Resume());
        var st = await t;
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal([1, 1, 2, 3], _sender.Rows().Select(x => x!.Value));
    }

    [Fact]
    public async Task Resend_of_a_row_already_in_the_ledger_requires_a_reason_even_if_it_failed_here()
    {
        var e = await FinishedRun(r => FakeSender.Resp(500, "{}"), "A1");
        // another run sent the same row OK meanwhile
        var row = e.Plan.DataFile.Row(1)!;
        _svc.Ledger.Append(new LedgerEntry
        {
            Host = "api.shop.test", RequestTemplateHash = Hashing.TemplateHash(e.Plan.Request!), RowHash = row.RowHash(),
            RunId = "other", Row = 1, At = DateTime.UtcNow, Outcome = Outcome.Success,
        });
        var r = await e.ResendRowAsync(1, null, null, null);
        Assert.False(r.Ok);
        Assert.Contains("already sent OK", r.Error);
        Assert.True((await e.ResendRowAsync(1, null, null, "intended")).Ok);
    }

    [Fact]
    public async Task Resend_is_refused_when_dynamic_values_cannot_be_reused()
    {
        var e = await FinishedRun(r => FakeSender.Unknown(), "A1");
        _pipe.IgnoreGivenDynamic = true;
        var r = await e.ResendRowAsync(1, null, null, "retry");
        Assert.False(r.Ok);
        Assert.Contains("$guid", r.Error);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Resend_needs_the_lock_when_another_run_is_active()
    {
        var e = await FinishedRun(r => FakeSender.Resp(500, "{}"), "A1");
        using var other = _svc.Store.AcquireActiveLock("20261201-000000-zzzz").Value!;
        var r = await e.ResendRowAsync(1, null, null, null);
        Assert.False(r.Ok);
        Assert.Contains("Another run is active", r.Error);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Rerun_of_failed_includes_failed_rows_and_only_listed_unknown_rows()
    {
        var e = await FinishedRun(r => r switch
        {
            1 => FakeSender.Ok(), 2 => FakeSender.Resp(400, "{}"), 3 => FakeSender.Unknown(), 4 => FakeSender.Unknown(),
            5 => FakeSender.Resp(422, "{}"), _ => FakeSender.NotSent(),
        }, "A1", "A2", "A3", "A4", "A5", "A6");
        // row 5 is edited and resent; it fails again (422), so the re-run carries the edit
        Assert.True((await e.ResendRowAsync(5, "{\"code\":\"A5\",\"fixed\":true}", null, null)).Ok);
        var p = e.CreateRerunOfFailed();
        Assert.Equal(e.RunId, p.ParentRunId);
        Assert.Null(p.ConfirmationText);
        Assert.Equal([2, 5], p.RowsIncluded); // not the Unknown rows 3/4, not NotSent row 6, not Success row 1
        Assert.Equal("{\"code\":\"A5\",\"fixed\":true}", p.RowOverrides[5].Body);
        Assert.Equal(e.Plan.DataFile.Sha256, p.DataFile.Sha256); // a copy: the run's frozen plan is never handed out
        Assert.Equal(e.Plan.DataFile.Rows.Select(r => r.Cells), p.DataFile.Rows.Select(r => r.Cells));

        var p2 = e.CreateRerunOfFailed([4, 1]);
        Assert.Equal([2, 4, 5], p2.RowsIncluded); // row 1 is Success: listing it does not include it
        p2.SuccessRule!.All.Clear();
        Assert.NotEmpty(e.Plan.SuccessRule!.All); // copy, not shared
    }

    [Fact]
    public async Task Rerun_carries_current_edits()
    {
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Resp(400, "{}"));
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        p.StopAfterConsecutiveFailures = 5;
        var e = Engine(p);
        await e.StartAsync();
        await e.ResendRowAsync(2, "{\"code\":\"A2\",\"v\":2}", null, null);
        var rerun = e.CreateRerunOfFailed();
        Assert.Equal([1, 2], rerun.RowsIncluded);
        Assert.Equal("{\"code\":\"A2\",\"v\":2}", rerun.RowOverrides[2].Body);
        Assert.False(rerun.RowOverrides.ContainsKey(1));
        Assert.False(rerun.TestFirstRowsAcknowledged);
    }

    [Fact]
    public void Rerun_before_start_throws()
    {
        Assert.Throws<InvalidOperationException>(() => Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1"))).CreateRerunOfFailed());
    }

    [Fact]
    public async Task StartAsync_twice_throws()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1")));
        await e.StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => e.StartAsync());
        Assert.Single(_sender.Sent);
    }

    // ── ledger ──

    [Fact]
    public async Task Second_run_of_the_same_file_skips_rows_already_sent()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        _sender.Handler = (req, i, ct) => Task.FromResult(req.Row == 2 ? FakeSender.Resp(400, "{}") : req.Row == 3 ? FakeSender.Resp(409, "{}") : FakeSender.Ok());
        var e1 = Engine(p);
        await e1.StartAsync();
        var entries = RunnerFixtures.SentOk(_svc.Ledger);
        Assert.Equal([1, 3], entries.Select(x => x.Row));
        // row 2 failed: its marker is followed by Failed, so it is not "outcome unknown"
        Assert.Equal([Outcome.Sending, Outcome.Failed], _svc.Ledger.ReadAll().Items.Where(x => x.Row == 2).Select(x => x.Outcome));
        Assert.All(entries, x =>
        {
            Assert.Equal("api.shop.test", x.Host);
            Assert.Equal(e1.RunId, x.RunId);
            Assert.Equal(p.DataFile.Sha256, x.FileSha256);
            Assert.Equal(Hashing.TemplateHash(p.Request!), x.RequestTemplateHash);
        });
        Assert.Equal(Outcome.AlreadyExists, entries[1].Outcome);

        _sender.Sent.Clear();
        _sender.Handler = null;
        var e2 = Engine(p);
        var st2 = await e2.StartAsync();
        Assert.Equal(RunStatus.Finished, st2.Status);
        Assert.Equal([2], _sender.Rows().Select(r => r!.Value));
        Assert.Contains("sent OK", st2.Get(1)!.SkipReason);
        Assert.Contains(e1.RunId!, st2.Get(1)!.SkipReason);

        // third run: nothing left
        _sender.Sent.Clear();
        var st3 = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st3.Status);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Ledger_uses_business_key_when_configured()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Data(["code", "qty"], ["A1", "1"]));
        p.BusinessKeyColumns = ["code"];
        await Engine(p).StartAsync();
        // same key, different other cells -> still a duplicate
        var p2 = RunnerFixtures.Plan(RunnerFixtures.Data(["code", "qty"], ["A1", "7"]));
        p2.BusinessKeyColumns = ["code"];
        _sender.Sent.Clear();
        var st = await Engine(p2).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Empty(_sender.Sent);
        var e = RunnerFixtures.SentOk(_svc.Ledger).Single();
        Assert.Equal(p.DataFile.Rows[0].KeyHash(["code"]), e.KeyHash);
    }

    // ── unfinished runs / reopen ──

    async Task<RunEngine> StoppedAfterRow(int stopAtSend, RunPlan p)
    {
        var e = Engine(p);
        _sender.Handler = (req, i, ct) => { if (i == stopAtSend) e.Stop(); return Task.FromResult(FakeSender.Ok()); };
        await e.StartAsync();
        _sender.Handler = null;
        return e;
    }

    [Fact]
    public async Task LoadUnfinished_lists_stopped_runs_and_never_resumes_them()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        var e = await StoppedAfterRow(1, p);
        int sent = _sender.Sent.Count;
        var un = _svc.Store.LoadUnfinished();
        Assert.True(un.Ok, string.Join(";", un.Errors));
        var u = Assert.Single(un.Items);
        Assert.Equal(e.RunId, u.RunId);
        Assert.Equal(1, u.StoppedAtRow);
        Assert.Equal(Outcome.Success, u.StoppedRowOutcome);
        Assert.Contains($"Run {e.RunId} stopped at row 1; row 1 outcome Success", u.Summary);
        Assert.Equal(Outcome.Pending, u.State.Get(2)!.State);
        Assert.Equal(sent, _sender.Sent.Count);
    }

    [Fact]
    public async Task Reopen_refuses_a_changed_data_file()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        var e = await StoppedAfterRow(1, p);
        var changed = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3X"));
        changed.Collection = p.Collection; changed.RequestId = p.RequestId;
        var r = RunEngine.Reopen(e.RunId!, changed, _svc, _pipe);
        Assert.False(r.Ok);
        Assert.Contains("data file changed", r.Error);
    }

    [Fact]
    public async Task Reopen_refuses_a_changed_request_template_or_host()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        var e = await StoppedAfterRow(1, p);
        p.Request!.Url = "{{baseUrl}}/v2/items/{{code}}";
        Assert.False(RunEngine.Reopen(e.RunId!, p, _svc, _pipe).Ok);
        p.Request.Url = "{{baseUrl}}/items/{{code}}";
        _pipe.Host = "other.shop.test";
        var r = RunEngine.Reopen(e.RunId!, p, _svc, _pipe);
        Assert.False(r.Ok);
        Assert.Contains("server address was changed", r.Error);
        _pipe.Host = "api.shop.test";
        Assert.True(RunEngine.Reopen(e.RunId!, p, _svc, _pipe).Ok);
    }

    [Fact]
    public async Task Reopen_does_not_send_a_row_without_its_edited_body()
    {
        // a re-run of failed rows carries edited bodies; the run record keeps only their hash
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        p.RowOverrides[3] = new RowOverride { Body = "{\"code\":\"A3-fixed\"}" };
        var e = await StoppedAfterRow(1, p);
        _sender.Sent.Clear();
        var lost = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        lost.Collection = p.Collection; lost.RequestId = p.RequestId; lost.Environment = p.Environment;
        var r = RunEngine.Reopen(e.RunId!, lost, _svc, _pipe);
        Assert.True(r.Ok, r.Error);
        var st = await r.Value!.StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("Row 3") && x.Contains("edited"));
        Assert.Empty(_sender.Sent);
        var again = RunEngine.Reopen(e.RunId!, p, _svc, _pipe);
        Assert.Equal(RunStatus.Finished, (await again.Value!.StartAsync()).Status);
        Assert.Equal(2, _sender.Sent.Count);
    }

    [Fact]
    public async Task Rows_whose_edit_is_not_known_are_left_out_of_a_rerun()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        p.StopAfterConsecutiveFailures = 9;
        p.RowOverrides[3] = new RowOverride { Body = "{\"code\":\"A3-fixed\"}" };
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Resp(400, "{}"));
        var e = Engine(p);
        await e.StartAsync();
        Assert.True((await e.ResendRowAsync(1, "{\"code\":\"A1-fixed\"}", null, null)).Ok);
        Assert.Empty(e.RowsWithLostEdit());
        Assert.Equal([1, 2, 3], e.CreateRerunOfFailed().RowsIncluded!);
        Assert.Equal([1, 3], e.CreateRerunOfFailed().RowOverrides.Keys.Order());

        var plain = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        plain.Collection = p.Collection; plain.RequestId = p.RequestId; plain.Environment = p.Environment;
        var r = RunEngine.Reopen(e.RunId!, plain, _svc, _pipe).Value!;
        Assert.Equal([1, 3], r.RowsWithLostEdit());
        Assert.Equal([2], r.CreateRerunOfFailed([1, 3]).RowsIncluded!);
        // sent again from here with a new edit: that one is known, and the first engine's is out of date
        Assert.True((await r.ResendRowAsync(1, "{\"code\":\"A1-other\"}", null, null)).Ok);
        Assert.Equal([3], r.RowsWithLostEdit());
        Assert.True(e.ReloadRows().Ok);
        Assert.Equal(3, e.Row(1)!.Attempts);
        Assert.Equal([1], e.RowsWithLostEdit());
        Assert.Equal([2, 3], e.CreateRerunOfFailed().RowsIncluded!);
    }

    [Fact]
    public async Task ReloadRows_takes_over_newer_results_but_keeps_an_answer_that_could_not_be_written()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        p.StopAfterConsecutiveFailures = 9;
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Resp(400, "{}"));
        var e = Engine(p);
        e.WrapJournal = j => new FaultyJournal(j, r => r is DoneRecord { Row: 2 } or StopRecord);
        await e.StartAsync();
        Assert.Equal(Outcome.Failed, e.Row(2)!.State);
        var other = RunEngine.Reopen(e.RunId!, p, _svc, _pipe).Value!;
        Assert.Equal(Outcome.Unknown, other.Row(2)!.State);
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Ok());
        Assert.True((await other.ResendRowAsync(1, null, null, null)).Ok);
        Assert.True(e.ReloadRows().Ok);
        Assert.Equal(Outcome.Success, e.Row(1)!.State);
        Assert.Equal(Outcome.Failed, e.Row(2)!.State);
        File.WriteAllText(_svc.Store.JournalPath(e.RunId!), "damaged\n" + File.ReadAllText(_svc.Store.JournalPath(e.RunId!)));
        Assert.False(e.ReloadRows().Ok);
        Assert.Equal(Outcome.Success, e.Row(1)!.State);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_stop_asked_for_before_the_start_sends_nothing(bool reopened)
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        var e = reopened ? RunEngine.Reopen((await StoppedAfterRow(1, p)).RunId!, p, _svc, _pipe).Value! : Engine(p);
        _sender.Sent.Clear();
        e.RequestStop();
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Empty(_sender.Sent);
        Assert.Null(_svc.Store.ReadActiveLock());
        if (reopened) Assert.Equal(RunStatus.Finished, (await RunEngine.Reopen(e.RunId!, p, _svc, _pipe).Value!.StartAsync()).Status);
    }

    [Fact]
    public async Task Reopen_continues_only_pending_rows()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        var e = await StoppedAfterRow(1, p);
        _sender.Sent.Clear();
        var r = RunEngine.Reopen(e.RunId!, p, _svc, _pipe);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(RunStatus.Interrupted, r.Value!.Status);
        var st = await r.Value.StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal([2, 3], _sender.Rows().Select(x => x!.Value));
        Assert.Empty(_svc.Store.LoadUnfinished().Items);
        var recs = RunnerFixtures.Journal(_svc, e.RunId!);
        Assert.Contains(recs, x => x is ResumeRecord { Reopened: true });
        Assert.Single(recs.OfType<HeaderRecord>());
    }

    [Fact]
    public async Task Crash_after_sending_record_replays_as_Unknown_and_is_not_resent_on_resume()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2", "A3"));
        var e = Engine(p);
        // simulate a crash: the done record of row 2 never reaches the disk and the process dies
        e.WrapJournal = j => new FaultyJournal(j, r => r is DoneRecord { Row: 2 } or StopRecord);
        await e.StartAsync();
        Assert.Equal(2, _sender.Sent.Count);
        // plus a torn line as if the process died mid-write
        File.AppendAllText(_svc.Store.JournalPath(e.RunId!), "{\"type\":\"done\",\"row\":2,\"att");

        var un = _svc.Store.LoadUnfinished().Items.Single();
        Assert.True(un.TornTail);
        Assert.Equal(2, un.StoppedAtRow);
        Assert.Equal(Outcome.Unknown, un.StoppedRowOutcome);
        Assert.Equal(RunJournal.NoResultReason, un.State.Get(2)!.Reason);
        Assert.Contains("Unknown", un.Summary);

        _sender.Sent.Clear();
        var r = RunEngine.Reopen(e.RunId!, p, _svc, _pipe);
        Assert.True(r.Ok, r.Error);
        var st = await r.Value!.StartAsync();
        Assert.Equal([3], _sender.Rows().Select(x => x!.Value));
        Assert.Equal(Outcome.Unknown, st.Get(2)!.State);
        Assert.Equal(RunStatus.Finished, st.Status);
        // the journal is consistent again and the torn bytes were kept aside
        var read = RunJournal.Read(_svc.Store.JournalPath(e.RunId!));
        Assert.Empty(read.Errors);
        Assert.False(read.TornTail);
        Assert.Single(Directory.GetFiles(_svc.Store.RunDir(e.RunId!), "journal.jsonl.torn-*"));
    }

    [Fact]
    public async Task Reopen_refuses_a_journal_with_damaged_lines()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        var e = await StoppedAfterRow(1, p);
        var path = _svc.Store.JournalPath(e.RunId!);
        var lines = File.ReadAllLines(path).ToList();
        lines.Insert(1, "{\"type\":\"sending\",\"row\":2,"); // damage in the middle
        File.WriteAllLines(path, lines);
        var r = RunEngine.Reopen(e.RunId!, p, _svc, _pipe);
        Assert.False(r.Ok);
        Assert.Contains("damaged", r.Error);
    }

    [Fact]
    public async Task Reopened_production_run_needs_confirmation_for_the_remaining_rows()
    {
        var p = ProdPlan("A1", "A2", "A3");
        var e = Engine(p);
        var t = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.AwaitingContinue, "test pause");
        e.Stop();
        await t;
        _sender.Sent.Clear();

        var r = RunEngine.Reopen(e.RunId!, p, _svc, _pipe).Value!;
        var st = await r.StartAsync(); // still says "3 rows to ..."
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, x => x.Contains("2 rows to api.shop.test"));
        Assert.Empty(_sender.Sent);

        p.ConfirmationText = "2 rows to api.shop.test";
        var r2 = RunEngine.Reopen(e.RunId!, p, _svc, _pipe).Value!;
        var t2 = r2.StartAsync();
        await RunnerFixtures.WaitFor(() => r2.Status == RunStatus.AwaitingContinue, "test pause after reopen");
        Assert.Single(_sender.Sent);
        r2.Continue();
        Assert.Equal(RunStatus.Finished, (await t2).Status);
        Assert.Equal([2, 3], _sender.Rows().Select(x => x!.Value));
    }

    [Fact]
    public async Task Resend_on_a_reopened_run_works_without_starting_it()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Resp(400, "{}"));
        var e = Engine(p);
        e.WrapJournal = j => new FaultyJournal(j, r => r is FinishRecord);
        await e.StartAsync();
        _sender.Handler = null;
        var r = RunEngine.Reopen(e.RunId!, p, _svc, _pipe).Value!;
        var guid = _sender.Sent[0].Dynamic["$guid"];
        var res = await r.ResendRowAsync(1, null, null, null);
        Assert.True(res.Ok, res.Error);
        Assert.Equal(guid, _sender.Sent[^1].Dynamic["$guid"]);
        Assert.Equal(Outcome.Success, _svc.Store.LoadRunState(e.RunId!).Value!.Get(1)!.State);
    }

    // ── state events ──

    [Fact]
    public async Task StateChanged_handlers_that_throw_do_not_break_the_run()
    {
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")));
        int calls = 0;
        e.StateChanged += s => { calls++; throw new Exception("ui bug"); };
        var st = await e.StartAsync(new SyncProgress<RowResult>(_ => throw new Exception("ui bug")));
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.True(calls > 3);
    }

    // ── integration with the real render group (RequestPreparer + Preflight), fake sender ──

    [Fact]
    public async Task Default_pipeline_end_to_end_with_the_real_renderer()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1"));
        var e = new RunEngine(p, _svc);
        var st = await e.StartAsync();
        Assert.True(st.Status == RunStatus.Finished, string.Join("; ", st.Errors));
        Assert.Single(_sender.Sent);
        Assert.Equal("https://api.shop.test/items/A1", _sender.Sent[0].Url);
    }
}

/// <summary>IProgress that reports synchronously (Progress&lt;T&gt; posts to the thread pool).</summary>
sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

// ───────────────────────── Engine with the real render/evaluate groups (fake sender only) ─────────────────────────

/// <summary>
/// The same engine paths as above, but through the real RequestPreparer, Preflight and SuccessRuleEvaluator, so the
/// keys the engine writes to the ledger are proven to match the keys preflight reads, and secrets are proven not to
/// leak through the real renderer.
/// </summary>
public class RunnerRealPipelineTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeSender _sender = new();
    readonly FakeClock _clock = new();
    readonly RunnerServices _svc;

    public RunnerRealPipelineTests() => _svc = RunnerFixtures.Services(_dir, _sender, _clock);
    public void Dispose() => _dir.Dispose();

    RunEngine Engine(RunPlan plan) => new(plan, _svc);

    [Fact]
    public async Task Second_run_of_the_same_rows_is_skipped_by_the_real_preflight_and_ledger()
    {
        var first = await Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"))).StartAsync();
        Assert.True(first.Status == RunStatus.Finished, string.Join("; ", first.Errors));
        Assert.Equal(2, _sender.Sent.Count);
        Assert.Equal(2, RunnerFixtures.SentOk(_svc.Ledger).Count);

        // Exactly the same file again: everything already sent -> refused, nothing sent, no run folder written.
        var runsBefore = Directory.GetDirectories(_svc.Store.RunsDir).Length;
        var again = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")));
        var st = await again.StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, e => e.Contains("No rows are ready"));
        Assert.All(again.LastPreflight!.Rows, r => Assert.Equal(RowCheckStatus.Skipped, r.Status));
        Assert.Contains("sent OK on", again.LastPreflight.Rows[0].Reasons[0]);
        Assert.Equal(2, _sender.Sent.Count);
        Assert.Equal(runsBefore, Directory.GetDirectories(_svc.Store.RunsDir).Length);

        // A file with one old row (identical cells) and one new row: only the new one goes out.
        var mixed = await Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A3"))).StartAsync();
        Assert.Equal(RunStatus.Finished, mixed.Status);
        Assert.Equal(Outcome.Skipped, mixed.Get(1)!.State);
        Assert.Equal(Outcome.Success, mixed.Get(2)!.State);
        Assert.Equal(3, _sender.Sent.Count);
        Assert.EndsWith("/items/A3", _sender.Sent[^1].Url);
    }

    [Fact]
    public async Task Production_gate_and_test_row_pause_through_the_real_preflight()
    {
        // status-only rule on production: refused before anything is written
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"), production: true);
        p.SuccessRule = new SuccessRule();
        p.TestFirstRows = 1;
        p.ConfirmationText = "2 rows to api.shop.test";
        var st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, e => e.Contains("body condition"));
        Assert.False(Directory.Exists(_svc.Store.RunsDir) && Directory.GetDirectories(_svc.Store.RunsDir).Length > 0);

        // wrong host in the confirmation text: refused
        p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"), production: true);
        p.TestFirstRows = 1;
        p.ConfirmationText = "2 rows to api.other.test";
        st = await Engine(p).StartAsync();
        Assert.Equal(RunStatus.Refused, st.Status);
        Assert.Contains(st.Errors, e => e.Contains("\"2 rows to api.shop.test\""));
        Assert.Empty(_sender.Sent);

        // correct: first row only, then waits for Continue
        p.ConfirmationText = "2 rows to api.shop.test";
        var e = Engine(p);
        var run = e.StartAsync();
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.AwaitingContinue || run.IsCompleted, "test-row pause");
        Assert.Equal(RunStatus.AwaitingContinue, e.Status);
        Assert.Single(_sender.Sent);
        Assert.False(e.Resume()); // Resume must not release the test-row pause
        Assert.True(e.Continue());
        st = await run;
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(2, _sender.Sent.Count);
        Assert.True(st.Header!.Plan.IsProduction);
    }

    [Fact]
    public async Task Bad_gateway_on_a_POST_is_Unknown_pauses_and_is_left_out_of_the_rerun()
    {
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Resp(502, "<html>Bad gateway</html>") : FakeSender.Ok());
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")));
        var run = e.StartAsync();
        // 30 s: at the start of the full suite many tests flush files to disk at once, and this run flushes its journal and ledger.
        await RunnerFixtures.WaitFor(() => e.Status == RunStatus.Paused || run.IsCompleted, "unknown pause", 30_000);
        var snap = e.Snapshot();
        Assert.Equal(PauseReason.UnknownOutcome, snap.PauseReason);
        Assert.Equal(Outcome.Unknown, snap.Get(1)!.State);
        Assert.Single(_sender.Sent);
        Assert.True(e.Stop());
        var st = await run;
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(Outcome.Pending, st.Get(2)!.State);
        Assert.Single(_sender.Sent);
        Assert.Empty(RunnerFixtures.SentOk(_svc.Ledger)); // Unknown is never recorded as sent OK
        Assert.Equal([Outcome.Sending, Outcome.Unknown], _svc.Ledger.ReadAll().Items.Select(x => x.Outcome));

        Assert.Empty(e.CreateRerunOfFailed().RowsIncluded!);
        Assert.Equal([1], e.CreateRerunOfFailed([1]).RowsIncluded!);
    }

    [Fact]
    public async Task Resend_through_the_real_renderer_reuses_the_guid_and_increments_the_attempt()
    {
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Resp(400, "{\"status\":\"ERR\"}") : FakeSender.Ok());
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1")));
        var st = await e.StartAsync();
        Assert.Equal(Outcome.Failed, st.Get(1)!.State);
        var guid = _sender.Sent[0].Dynamic["$guid"];
        Assert.Contains(guid, _sender.Sent[0].Body);

        var res = await e.ResendRowAsync(1, null, null, null);
        Assert.True(res.Ok, res.Error);
        Assert.Equal(2, res.Result!.Attempt);
        Assert.Equal(Outcome.Success, res.Result.Outcome);
        Assert.Equal(_sender.Sent[0].Body, _sender.Sent[1].Body);
        Assert.Equal(guid, _sender.Sent[1].Dynamic["$guid"]);

        // Now Success: another resend needs a reason, and nothing is sent without one.
        var refused = await e.ResendRowAsync(1, null, null, "  ");
        Assert.False(refused.Ok);
        Assert.Equal(2, _sender.Sent.Count);
    }

    [Fact]
    public async Task Resend_without_reason_is_refused_when_the_ledger_is_damaged()
    {
        _sender.Handler = (req, i, ct) => Task.FromResult(FakeSender.Resp(400, "{\"status\":\"ERR\"}"));
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1")));
        await e.StartAsync();
        File.WriteAllText(_svc.Ledger.Path, "{not json}\n{\"also\":\"bad\"}\n");
        var res = await e.ResendRowAsync(1, null, null, null);
        Assert.False(res.Ok);
        Assert.Contains("ledger", res.Error);
        Assert.Single(_sender.Sent);
        Assert.True((await e.ResendRowAsync(1, null, null, "checked the server: not created")).Ok);
    }

    [Fact]
    public async Task Secrets_from_the_real_renderer_never_reach_journal_run_json_ledger_or_dry_run()
    {
        const string secret = "s3cr3t-T0KEN-9f8e7d";
        var p = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2"));
        var refName = SecretRefs.NameFor(p.Environment!.Id, "token");
        _svc.Secrets.Set(refName, secret);
        p.Environment.Variables.Add(new Variable("token", SecretRefs.MakeRef(refName)) { Secret = true });
        p.Collection.Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "{{token}}" } };
        p.Request!.Headers.Add(new KeyValueItem("X-Api-Key", "{{token}}"));
        // the server echoes the secret back in its body and error message
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1
            ? FakeSender.Ok("{\"status\":\"OK\",\"id\":\"" + secret + "\",\"echo\":\"Bearer " + secret + "\"}")
            : FakeSender.Resp(400, "{\"status\":\"ERR\",\"message\":\"bad key " + secret + "\"}"));
        p.SuccessRule!.ErrorMessagePath = "$.message";
        p.SuccessRule.CreatedIdPath = "$.id";

        var e = Engine(p);
        var st = await e.StartAsync();
        Assert.True(st.Status == RunStatus.Finished, string.Join("; ", st.Errors));
        // the request really carried the secret
        Assert.Contains(_sender.Sent[0].Headers, h => h.Key == "Authorization" && h.Value == "Bearer " + secret);

        var dry = DryRun.Write(p, _dir.File("dry.jsonl"), _svc.Secrets, _clock, _svc.Ledger);
        Assert.True(dry.Ok, dry.Error);

        foreach (var file in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(secret, File.ReadAllText(file));
        Assert.DoesNotContain(secret, RunJson.Serialize(st));
        Assert.DoesNotContain(secret, RunJson.Serialize(e.Snapshot()));
    }

    [Fact]
    public void DryRun_through_the_real_renderer_writes_one_line_per_row_and_sends_nothing()
    {
        var p = RunnerFixtures.Plan(RunnerFixtures.Data(["code", "qty"], ["A1", "1"], ["{{x}}", "2"], ["A3", "3"]));
        p.RowsIncluded = [1, 2];
        var path = _dir.File("dry.jsonl");
        var r = DryRun.Write(p, path, _svc.Secrets, _clock, _svc.Ledger);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(3, r.Rows);
        Assert.Equal(1, r.Ready);
        Assert.Equal(1, r.Skipped);
        var lines = File.ReadAllLines(path);
        Assert.Equal(3, lines.Length);
        var first = RunJson.Deserialize<DryRunLine>(lines[0])!;
        Assert.Equal(RowCheckStatus.Ready, first.Status);
        Assert.Equal("https://api.shop.test/items/A1", first.Request!.Url);
        Assert.Empty(_sender.Sent);
        Assert.False(Directory.Exists(_svc.Store.RunsDir) && Directory.GetDirectories(_svc.Store.RunsDir).Length > 0);
        Assert.False(File.Exists(_svc.Ledger.Path));
    }

    [Fact]
    public async Task Row_gives_a_copy_and_a_refused_resend_says_when_only_a_reason_is_missing()
    {
        _sender.Handler = (req, i, ct) => Task.FromResult(i == 1 ? FakeSender.Ok() : FakeSender.Resp(400, "{\"status\":\"ERR\"}"));
        var e = Engine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")));
        await e.StartAsync();
        Assert.Null(e.Row(9));
        var copy = e.Row(1)!;
        copy.State = Outcome.Failed;
        Assert.Equal(Outcome.Success, e.Row(1)!.State);
        var noReason = await e.ResendRowAsync(1, null, null, null);
        Assert.False(noReason.Ok); Assert.True(noReason.NeedsReason);
        var badBody = await e.ResendRowAsync(2, "{ not json", null, null);
        Assert.False(badBody.Ok); Assert.False(badBody.NeedsReason);
        Assert.Equal(2, _sender.Sent.Count);
    }

    [Fact]
    public async Task Export_of_chosen_rows_writes_exactly_those_rows()
    {
        var data = RunnerFixtures.Codes("A1", "A2", "A3");
        var e = Engine(RunnerFixtures.Plan(data));
        await e.StartAsync();
        var path = _dir.File("shown.csv");
        var w = RunResultExporter.WriteFile(data, e.Snapshot(), new HashSet<int> { 3, 1 }, path);
        Assert.Equal(2, w.Value);
        Assert.Equal(["1", "3"], DataFileReader.Read(path).Rows.Select(x => x.Get("_row")));
        Assert.Equal(3, RunResultExporter.ToClipboardText(data, e.Snapshot(), new HashSet<int> { 3, 1 }).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.StartsWith("Add_item_shown_2026", RunResultExporter.FileName("Add item", "shown", new DateTime(2026, 1, 2), _ => false));
    }
}
