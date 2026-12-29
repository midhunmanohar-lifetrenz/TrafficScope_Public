using System.Diagnostics;
using System.Text;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

/// <summary>
/// Large runs: row lookups, preflight against a big ledger and state events must not grow quadratically.
/// The time limits are generous (several times the measured value on an Apple Silicon Mac, Debug build); before the
/// fixes these cases took 4.8 s (20,000 rows to the first send) and about 12 s (10,000 rows against 40,000 ledger lines, from the measured 6.7 s at 20,000 and 23 s at 80,000).
/// </summary>
[Collection("Perf")]
[Trait("Category", "Perf")]
public class RunnerScaleTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly FakeSender _sender = new();
    readonly FakeClock _clock = new();
    readonly FakePipeline _pipe = new();
    readonly RunnerServices _svc;

    public RunnerScaleTests() => _svc = RunnerFixtures.Services(_dir, _sender, _clock);
    public void Dispose() => _dir.Dispose();

    sealed class FixedClock : IClock
    {
        public DateTime UtcNow => new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        public Task Delay(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;
    }

    static DataFile ManyCodes(int n) => RunnerFixtures.Codes(Enumerable.Range(1, n).Select(i => "C" + i).ToArray());

    [Fact]
    public async Task Twenty_thousand_rows_reach_the_first_send_quickly()
    {
        var plan = RunnerFixtures.Plan(ManyCodes(20_000));
        var e = new RunEngine(plan, _svc, _pipe);
        var sw = Stopwatch.StartNew();
        long firstSendMs = -1;
        _sender.Handler = (_, index, _) =>
        {
            if (index == 1) { firstSendMs = sw.ElapsedMilliseconds; e.Stop(); }
            return Task.FromResult(FakeSender.Ok());
        };
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Stopped, st.Status);
        Assert.Equal(Outcome.Success, st.Get(1)!.State);
        Assert.Equal(Outcome.Pending, st.Get(20_000)!.State);
        Assert.True(firstSendMs >= 0 && firstSendMs < 3000, $"start to first send took {firstSendMs} ms");
    }

    [Fact]
    public async Task Full_snapshots_are_coalesced_for_a_large_run_and_the_final_state_always_goes_out()
    {
        // every sent row is fsynced to the journal and the ledger, so a real 2,000-row run is slow on purpose here:
        // lower the size limit instead
        var plan = RunnerFixtures.Plan(ManyCodes(150));
        var e = new RunEngine(plan, _svc, _pipe) { SnapshotEveryChangeUpToRows = 20, StateSnapshotInterval = TimeSpan.FromSeconds(30) };
        int snapshots = 0, updates = 0;
        RunState? last = null;
        e.StateChanged += s => { Interlocked.Increment(ref snapshots); last = s; };
        e.Updated += u => Interlocked.Increment(ref updates);
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Equal(150, st.Counts().Success);
        Assert.True(updates >= 300, $"{updates} light updates");                    // every change, at least two per row
        Assert.True(snapshots <= 5, $"{snapshots} full snapshots");                 // the status changes only (Running, Finished)
        Assert.Equal(RunStatus.Finished, last!.Status);
        Assert.Equal(150, last.Counts().Success);

        // a skipped change is followed by a trailing snapshot
        using var dir2 = new TempDir();
        var e2 = new RunEngine(RunnerFixtures.Plan(ManyCodes(30)), RunnerFixtures.Services(dir2, new FakeSender(), new FakeClock()), new FakePipeline())
            { SnapshotEveryChangeUpToRows = 5, StateSnapshotInterval = TimeSpan.FromMilliseconds(100) };
        var seen = new List<RunState>();
        e2.StateChanged += s => { lock (seen) seen.Add(s); };
        await e2.StartAsync();
        await Task.Delay(400);
        lock (seen) Assert.Contains(seen, s => s.Status == RunStatus.Finished);
    }

    [Fact]
    public async Task A_late_trailing_snapshot_is_never_delivered_after_the_finished_one()
    {
        // The first subscriber holds the trailing (Running) copy until the second one has seen Finished or the
        // run has returned. Out-of-order delivery then shows as Running after Finished.
        var trailing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var allSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sender.Handler = async (r, _, _) =>
        {
            if (r.Row == 2) await trailing.Task.WaitAsync(TimeSpan.FromSeconds(20));
            return FakeSender.Ok();
        };
        var e = new RunEngine(RunnerFixtures.Plan(ManyCodes(3)), _svc, _pipe)
            { SnapshotEveryChangeUpToRows = 1, StateSnapshotInterval = TimeSpan.FromSeconds(1) };
        var seen = new List<RunStatus>();
        e.StateChanged += s =>
        {
            if (s.Status != RunStatus.Running || s.Counts().Success == 0) return;
            trailing.TrySetResult();
            release.Wait(10_000);
        };
        e.StateChanged += s =>
        {
            lock (seen) seen.Add(s.Status);
            if (s.Status == RunStatus.Finished) { release.Set(); allSeen.TrySetResult(); }
        };
        var st = await e.StartAsync();
        release.Set();
        Assert.Equal(RunStatus.Finished, st.Status);
        await allSeen.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(300);     // room for a stale copy to arrive
        lock (seen)
        {
            Assert.True(seen.Count(x => x == RunStatus.Running) >= 2, string.Join(",", seen));   // the trailing copy did go out
            Assert.Equal(RunStatus.Finished, seen[^1]);
        }
    }

    [Fact]
    public async Task Updated_carries_the_changed_row_and_counts()
    {
        var e = new RunEngine(RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "A2")), _svc, _pipe);
        var seen = new List<RunUpdate>();
        e.Updated += u => { lock (seen) seen.Add(u); };
        var st = await e.StartAsync();
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.Contains(seen, u => u.Row is { Row: 2, State: Outcome.Success });
        Assert.Equal(2, seen[^1].Counts.Success);
        Assert.Equal(RunStatus.Finished, seen[^1].Status);
    }

    [Fact]
    public void Row_lookups_follow_changes_to_the_lists()
    {
        var st = new RunState();
        for (int i = 1; i <= 100; i++) st.Rows.Add(new RowState { Row = i });
        Assert.Equal(50, st.Get(50)!.Row);
        Assert.Null(st.Get(101));
        var replacement = new RowState { Row = 50, State = Outcome.Success };     // replaced in place (same count)
        st.Rows.RemoveAll(r => r.Row == 50);
        st.Rows.Add(replacement);
        st.Rows.Sort((a, b) => a.Row.CompareTo(b.Row));
        Assert.Same(replacement, st.Get(50));
        st.Rows[10] = new RowState { Row = 500 };                                    // a new number at the same count
        Assert.Equal(500, st.Get(500)!.Row);
        Assert.Null(st.Get(11));
        st.Rows.Insert(0, new RowState { Row = 7, State = Outcome.Failed });         // a duplicate number: the first one wins
        Assert.Equal(Outcome.Failed, st.Get(7)!.State);
        st.Rows = new List<RowState> { new() { Row = 3 } };                          // a new list
        Assert.Null(st.Get(7));
        Assert.Equal(3, st.Get(3)!.Row);

        var df = ManyCodes(200);
        Assert.Equal(150, df.Row(150)!.Number);
        df.Rows.RemoveAt(149);
        Assert.Null(df.Row(150));
        Assert.Equal(151, df.Row(151)!.Number);

        var rep = new PreflightReport();
        for (int i = 1; i <= 50; i++) rep.Rows.Add(new RowCheck { Row = i });
        Assert.Equal(25, rep.Row(25)!.Row);
        rep.Rows.Reverse();
        Assert.Equal(25, rep.Row(25)!.Row);
        Assert.Null(rep.Row(0));
    }

    [Fact]
    public void The_ledger_index_gives_the_same_verdict_as_the_full_scan()
    {
        var rnd = new Random(1234);
        string[] hosts = ["api.shop.test", "API.Shop.Test", "other.test"];
        string[] templates = ["t1", "T1", "t2"];
        Outcome[] outcomes = [Outcome.Sending, Outcome.Success, Outcome.Failed, Outcome.Unknown, Outcome.NotSent, Outcome.AlreadyExists, Outcome.Skipped];
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var entries = new List<LedgerEntry>();
        for (int i = 0; i < 3000; i++)
        {
            int k = rnd.Next(40);
            entries.Add(new LedgerEntry
            {
                RunId = "run" + rnd.Next(6), Row = rnd.Next(1, 30), Attempt = rnd.Next(1, 3),
                Host = hosts[rnd.Next(hosts.Length)], RequestTemplateHash = templates[rnd.Next(templates.Length)],
                KeyHash = rnd.Next(4) == 0 ? null : (rnd.Next(2) == 0 ? "k" : "K") + k,
                RowHash = (rnd.Next(2) == 0 ? "r" : "R") + rnd.Next(40),
                HashVersion = rnd.Next(3) == 0 ? 0 : LedgerEntry.CurrentHashVersion,
                Outcome = outcomes[rnd.Next(outcomes.Length)],
                At = start.AddMinutes(rnd.Next(100_000)),
            });
        }
        entries.Insert(5, null!);                                                    // tolerated by both
        var index = new LedgerIndex(entries);
        int nonNull = 0;
        for (int q = 0; q < 4000; q++)
        {
            var host = q % 97 == 0 ? " " : (q % 2 == 0 ? " api.shop.test " : hosts[rnd.Next(hosts.Length)]);
            var template = templates[rnd.Next(templates.Length)];
            string? key = rnd.Next(3) == 0 ? null : "k" + rnd.Next(45);
            var row = "r" + rnd.Next(45);
            string? legacyKey = rnd.Next(2) == 0 ? null : "k" + rnd.Next(45);
            string? legacyRow = rnd.Next(2) == 0 ? null : "r" + rnd.Next(45);
            string? exclude = rnd.Next(4) == 0 ? "run" + rnd.Next(6) : null;
            string[]? earlier = rnd.Next(2) == 0 ? null : ["r" + rnd.Next(45), "R" + rnd.Next(45)];
            var expected = RunLedger.Classify(entries, host, template, key, row, exclude, legacyKey, legacyRow, earlier);
            var actual = index.Classify(host, template, key, row, exclude, legacyKey, legacyRow, earlier);
            Assert.Equal(expected?.Kind, actual?.Kind);
            Assert.Same(expected?.Entry, actual?.Entry);
            if (expected is not null) nonNull++;
        }
        Assert.True(nonNull > 500, $"only {nonNull} queries matched anything");
    }

    [Fact]
    public void Preflight_against_a_large_ledger_is_not_rows_times_ledger()
    {
        const int rows = 10_000, ledgerLines = 40_000;
        var r = new RequestItem
        {
            Name = "Create", Method = "POST", Url = "{{baseUrl}}/items",
            Body = new RequestBody { Mode = BodyMode.Raw, Language = "json", Raw = "{\"code\":\"{{code}}\",\"qty\":{{qty}}}" },
        };
        var coll = new RunCollection { Name = "C", Items = { r } };
        var csv = new StringBuilder("code,qty\n");
        for (int i = 0; i < rows; i++) csv.Append("ITEM-").Append(i).Append(',').Append(i % 50 + 1).Append('\n');
        var data = DataFileReader.Read(Encoding.UTF8.GetBytes(csv.ToString()), "rows.csv");
        Assert.Empty(data.Errors);
        var plan = new RunPlan
        {
            Collection = coll, RequestId = r.Id, DataFile = data,
            Environment = new RunEnvironment { Name = "Test", Variables = { new Variable("baseUrl", "https://api.shop.test", VarType.Text) } },
        };
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });

        // a ledger left by earlier runs of other files on the same host and template: nothing matches these rows
        var ledger = RunLedger.ForDataDir(_dir.Path);
        var template = Hashing.TemplateHash(r);
        var sb = new StringBuilder();
        for (int i = 0; i < ledgerLines; i++)
            sb.Append(RunJson.Serialize(new LedgerEntry
            {
                RunId = "old", Row = i / 2 + 1, Attempt = 1, Host = "api.shop.test", RequestTemplateHash = template,
                RowHash = "old-row-" + i, KeyHash = null, HashVersion = LedgerEntry.CurrentHashVersion,
                Outcome = i % 2 == 0 ? Outcome.Sending : Outcome.Success, At = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i),
            })).Append('\n');
        // and one row of this file that was sent OK before: still found
        var sentRow = data.Rows[123];
        sb.Append(RunJson.Serialize(new LedgerEntry
        {
            RunId = "earlier", Row = sentRow.Number, Attempt = 1, Host = "api.shop.test", RequestTemplateHash = template,
            RowHash = sentRow.RowHash(), HashVersion = LedgerEntry.CurrentHashVersion, Outcome = Outcome.Success,
            At = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
        })).Append('\n');
        File.WriteAllText(ledger.Path, sb.ToString());

        var preflight = new Preflight(new RequestPreparer(new InMemorySecretStore(), new FixedClock()), ledger);
        var sw = Stopwatch.StartNew();
        var rep = preflight.Check(plan);
        sw.Stop();
        Assert.Empty(rep.PlanErrors);
        Assert.Equal(rows - 1, rep.ReadyCount);
        var hit = rep.Row(sentRow.Number)!;
        Assert.Equal(RowCheckStatus.Skipped, hit.Status);
        Assert.Equal("earlier", hit.LedgerMatch!.RunId);
        Assert.True(sw.ElapsedMilliseconds < 8000, $"preflight with {ledgerLines} ledger lines took {sw.ElapsedMilliseconds} ms");
    }
}
