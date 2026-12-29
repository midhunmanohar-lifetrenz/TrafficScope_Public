using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

/// <summary>
/// Raw TCP HTTP/1.1 server for the end-to-end test. Records the exact bytes of every request it reads, answers by the
/// item code in the JSON body, and never answers (holds the connection) for the "hang" code.
/// </summary>
sealed class ItemApiServer : IDisposable
{
    public sealed record Received(string Head, byte[] Body)
    {
        public string BodyText => Encoding.UTF8.GetString(Body);
        public string RequestLine => Head.Split("\r\n")[0];
        public string? Header(string name) => Head.Split("\r\n").Skip(1)
            .Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[1].Trim()).FirstOrDefault();
    }

    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _cts = new();
    readonly ConcurrentQueue<TcpClient> _held = new();
    public ConcurrentQueue<Received> Requests { get; } = new();
    public int Connections;
    public Func<string, (bool hang, string body)> Answer { get; set; } = _ => (false, "{}");
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public ItemApiServer()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            Interlocked.Increment(ref Connections);
            _ = Task.Run(() => Handle(c));
        }
    }

    async Task Handle(TcpClient c)
    {
        bool hold = false;
        try
        {
            var s = c.GetStream();
            var buf = new List<byte>();
            var one = new byte[4096];
            int headEnd = -1;
            while (headEnd < 0)
            {
                int n = await s.ReadAsync(one, _cts.Token);
                if (n == 0) return;
                buf.AddRange(one.AsSpan(0, n).ToArray());
                headEnd = IndexOf(buf, "\r\n\r\n"u8.ToArray());
            }
            var head = Encoding.ASCII.GetString(buf.GetRange(0, headEnd).ToArray());
            var lenLine = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            int len = lenLine is null ? 0 : int.Parse(lenLine.Split(':', 2)[1].Trim());
            while (buf.Count < headEnd + 4 + len)
            {
                int n = await s.ReadAsync(one, _cts.Token);
                if (n == 0) break;
                buf.AddRange(one.AsSpan(0, n).ToArray());
            }
            var body = buf.Skip(headEnd + 4).Take(len).ToArray();
            var rec = new Received(head, body);
            Requests.Enqueue(rec);

            var (hang, answer) = Answer(rec.BodyText);
            if (hang)
            {
                hold = true;
                _held.Enqueue(c); // never answer; closed at Dispose
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(answer);
            var resp = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await s.WriteAsync(resp, _cts.Token);
            await s.WriteAsync(bytes, _cts.Token);
            await s.FlushAsync(_cts.Token);
        }
        catch { }
        finally
        {
            if (!hold) c.Dispose();
        }
    }

    static int IndexOf(List<byte> hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Count; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length && ok; j++) ok = hay[i + j] == needle[j];
            if (ok) return i;
        }
        return -1;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        while (_held.TryDequeue(out var c)) c.Dispose();
    }
}

/// <summary>
/// The whole pipeline against a real local server: CSV file → Postman-imported collection + environment → Preflight →
/// production plan with confirmation → RunEngine with the real HttpSender → resend → export → second run → crash recovery.
/// </summary>
public class RunnerEndToEndTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ts-e2e-" + Guid.NewGuid().ToString("N"));
    readonly ItemApiServer _server = new();

    public RunnerEndToEndTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _server.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    // Row numbers:     1                      2                    3 (qty empty)  4 (dup of 1)        5 (exists)   6 (hangs)   7
    const string Csv =
        "\uFEFFcode,name,qty,uom\r\n" +
        "007,\"Widget, large\",1.50,EA\r\n" +
        "008,\"Bolt \"\"M8\"\"\",2,EA\r\n" +
        "009,Nut,,EA\r\n" +
        "007,\"Widget, large\",3,EA\r\n" +
        "010,Washer,4,EA\r\n" +
        "011,Screw,5,EA\r\n" +
        "012,Rivet,0.10,EA\r\n";

    const string PostmanCollection = """
    {
      "info": { "_postman_id": "1b6f0a52-0000-4000-8000-000000000001", "name": "Shop items",
                "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
      "item": [
        { "name": "Items", "item": [
          { "name": "Create item",
            "request": {
              "method": "POST",
              "header": [
                { "key": "Content-Type", "value": "application/json" },
                { "key": "Accept", "value": "application/json" },
                { "key": "X-Debug", "value": "1", "disabled": true }
              ],
              "body": { "mode": "raw",
                        "raw": "{\"itemCode\":\"{{code}}\",\"itemName\":\"{{name}}\",\"qty\":{{qty}},\"uom\":\"{{uom}}\"}",
                        "options": { "raw": { "language": "json" } } },
              "url": { "raw": "{{baseUrl}}/api/items", "host": ["{{baseUrl}}"], "path": ["api", "items"] }
            } } ] } ]
    }
    """;

    string PostmanEnvironment => $$"""
    { "id": "5c1d9f00-0000-4000-8000-000000000002", "name": "Production",
      "values": [ { "key": "baseUrl", "value": "http://127.0.0.1:{{_server.Port}}", "enabled": true } ],
      "_postman_variable_scope": "environment" }
    """;

    static string Body(string code, string name, string qty, string uom) =>
        "{\"itemCode\":\"" + code + "\",\"itemName\":\"" + name + "\",\"qty\":" + qty + ",\"uom\":\"" + uom + "\"}";

    static readonly string Body1 = Body("007", "Widget, large", "1.50", "EA");
    static readonly string Body2 = Body("008", "Bolt \\\"M8\\\"", "2", "EA");
    static readonly string Body2Edited = Body("008", "Bolt \\\"M8\\\"", "2", "PCS");
    static readonly string Body5 = Body("010", "Washer", "4", "EA");
    static readonly string Body6 = Body("011", "Screw", "5", "EA");
    static readonly string Body7 = Body("012", "Rivet", "0.10", "EA");

    RunnerServices Services() => new()
    {
        Sender = new HttpSender(), Secrets = new InMemorySecretStore(), Clock = SystemClock.Instance,
        Store = new RunStore(_dir), Ledger = RunLedger.ForDataDir(_dir), AppVersion = "e2e", Machine = "e2e-machine",
    };

    RunPlan BuildPlan(string csvPath)
    {
        var imp = PostmanCollectionFormat.Import(PostmanCollection);
        Assert.True(imp.Ok, imp.Error);
        var env = PostmanCollectionFormat.ImportEnvironment(PostmanEnvironment);
        Assert.True(env.Ok, env.Error);
        env.Environment!.IsProduction = true;
        var req = imp.Collection!.AllRequests().Single();
        var data = DataFileReader.Read(csvPath);
        Assert.Empty(data.Errors);
        return new RunPlan
        {
            Collection = imp.Collection, RequestId = req.Id, Environment = env.Environment, DataFile = data,
            Mapping = { new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number, Required = true } },
            BusinessKeyColumns = ["code"],
            SuccessRule = new SuccessRule
            {
                All = { Condition.JsonEquals("$.head.StatusValue", "200") },
                AlreadyExists = Condition.JsonContains("$.head.StatusMessage", "already exists"),
                ErrorMessagePath = "$.head.StatusMessage",
            },
            DelayMs = 10,
            TestFirstRows = 1,
            // generous for local answers, short enough that the hanging row ends quickly
            SendOptions = new SendOptions { Timeout = TimeSpan.FromSeconds(4), ConnectTimeout = TimeSpan.FromSeconds(10) },
        };
    }

    static async Task WaitFor(Func<bool> cond, string what, int ms = 30000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("Timed out waiting for: " + what);
            await Task.Delay(10);
        }
    }

    static string? ItemCode(string body)
    {
        try { return JsonDocument.Parse(body).RootElement.GetProperty("itemCode").GetString(); }
        catch { return null; }
    }

    [Fact]
    public async Task Csv_to_production_run_against_a_real_server_with_resend_export_rerun_and_crash_recovery()
    {
        _server.Answer = body =>
        {
            var doc = JsonDocument.Parse(body).RootElement;
            var code = doc.GetProperty("itemCode").GetString();
            var uom = doc.GetProperty("uom").GetString();
            return code switch
            {
                "008" when uom == "EA" => (false, """{"head":{"StatusValue":400,"StatusMessage":"UOM not valid"}}"""),
                "010" => (false, """{"head":{"StatusValue":409,"StatusMessage":"Item already exists"}}"""),
                "011" => (true, ""),
                _ => (false, """{"head":{"StatusValue":200,"StatusMessage":"OK"},"data":{"id":"srv-""" + code + "\"}}"),
            };
        };

        var csvPath = Path.Combine(_dir, "items.csv");
        File.WriteAllBytes(csvPath, Encoding.UTF8.GetBytes(Csv));
        var svc = Services();
        var plan = BuildPlan(csvPath);

        // ── data file fidelity ──
        Assert.Equal(["code", "name", "qty", "uom"], plan.DataFile.Columns);
        Assert.Equal("007", plan.DataFile.Row(1)!.Get("code"));
        Assert.Equal("Widget, large", plan.DataFile.Row(1)!.Get("name"));
        Assert.Equal("1.50", plan.DataFile.Row(1)!.Get("qty"));
        Assert.Equal("Bolt \"M8\"", plan.DataFile.Row(2)!.Get("name"));
        Assert.Equal("", plan.DataFile.Row(3)!.Get("qty"));

        // ── preflight (nothing sent) ──
        var pre = new Preflight(new RequestPreparer(svc.Secrets, svc.Clock), svc.Ledger).Check(plan);
        Assert.Empty(pre.PlanErrors);
        Assert.Equal(RowCheckStatus.Ready, pre.Row(1)!.Status);
        Assert.Equal(RowCheckStatus.Ready, pre.Row(2)!.Status);
        Assert.Equal(RowCheckStatus.Blocked, pre.Row(3)!.Status);
        Assert.Equal(RowCheckStatus.Skipped, pre.Row(4)!.Status);
        Assert.Contains("duplicate key of row 1", pre.Row(4)!.Reasons[0]);
        Assert.Equal("127.0.0.1", pre.Host);
        Assert.True(pre.IsProduction);
        Assert.Equal(5, pre.ReadyCount);
        Assert.Equal("5 rows to " + pre.Origin, pre.ExpectedConfirmation);
        Assert.StartsWith("http://127.0.0.1:", pre.Origin);   // plain http and a port are part of the text
        Assert.Equal(Body1, Encoding.UTF8.GetString(pre.Row(1)!.Request!.Body!));
        Assert.Empty(_server.Requests);

        // ── production gate: wrong confirmation refused, nothing sent ──
        plan.ConfirmationText = "5 rows to localhost";
        var refused = await new RunEngine(plan, svc).StartAsync();
        Assert.Equal(RunStatus.Refused, refused.Status);
        Assert.Empty(_server.Requests);

        // ── the engine refuses a plan with blocked rows until the user excludes them ──
        plan.ConfirmationText = pre.ExpectedConfirmation;
        var withBlocked = await new RunEngine(plan, svc).StartAsync();
        Assert.Equal(RunStatus.Refused, withBlocked.Status);
        Assert.Contains(withBlocked.Errors, e => e.Contains("Row 3 is blocked"));
        Assert.Empty(_server.Requests);

        // ── the run ──
        plan.RowsIncluded = [1, 2, 4, 5, 6, 7];
        var engine = new RunEngine(plan, svc);
        var run = engine.StartAsync();
        await WaitFor(() => engine.Status == RunStatus.AwaitingContinue || run.IsCompleted, "test-row pause");
        Assert.True(engine.Status == RunStatus.AwaitingContinue, $"{engine.Status}: {string.Join("; ", engine.Snapshot().Errors)}");
        Assert.Single(_server.Requests);
        Assert.True(engine.Continue());

        await WaitFor(() => engine.Status == RunStatus.Paused || run.IsCompleted, "Unknown pause after the hanging row");
        var paused = engine.Snapshot();
        Assert.Equal(PauseReason.UnknownOutcome, paused.PauseReason);
        Assert.Equal(Outcome.Unknown, paused.Get(6)!.State);
        Assert.Equal(Outcome.Pending, paused.Get(7)!.State); // nothing after the Unknown row until the user decides
        Assert.Equal(4, _server.Requests.Count);
        Assert.True(engine.Resume());
        var st = await run;
        Assert.True(st.Status == RunStatus.Finished, $"{st.Status}: {string.Join("; ", st.Errors)}");

        Assert.Equal(Outcome.Success, st.Get(1)!.State);
        Assert.Equal(Outcome.Failed, st.Get(2)!.State);
        Assert.StartsWith("UOM not valid", st.Get(2)!.Reason);
        Assert.Equal(Outcome.Skipped, st.Get(3)!.State); // blocked rows are never sent
        Assert.Equal(Outcome.Skipped, st.Get(4)!.State);
        Assert.Equal(Outcome.AlreadyExists, st.Get(5)!.State);
        Assert.Equal(Outcome.Unknown, st.Get(6)!.State);
        Assert.Equal(Outcome.Success, st.Get(7)!.State);

        // exact bytes, each exactly once, in order; blocked/duplicate rows never reach the server
        var got = _server.Requests.ToList();
        Assert.Equal([Body1, Body2, Body5, Body6, Body7], got.Select(r => r.BodyText));
        foreach (var r in got)
        {
            Assert.Equal("POST /api/items HTTP/1.1", r.RequestLine);
            Assert.Equal($"127.0.0.1:{_server.Port}", r.Header("Host"));
            Assert.Equal("application/json", r.Header("Content-Type"));
            Assert.Equal("application/json", r.Header("Accept"));
            Assert.Null(r.Header("X-Debug")); // disabled in Postman
            Assert.Equal(r.Body.Length.ToString(), r.Header("Content-Length"));
        }
        Assert.Equal(got.Count, _server.Connections); // one connection per send: no hidden retry of the hanging row
        Assert.DoesNotContain(got, r => ItemCode(r.BodyText) == "009");

        // ── export the failed rows (before the resend) and read them back ──
        var failedCsv = Path.Combine(_dir, "failed.csv");
        var wf = RunResultExporter.WriteFile(plan.DataFile, engine.Snapshot(), ExportFilter.Failed, failedCsv);
        Assert.True(wf.Ok, wf.Error);
        var failed = DataFileReader.Read(failedCsv);
        Assert.Empty(failed.Errors);
        Assert.Equal(["code", "name", "qty", "uom", "_row", "_status", "_http", "_reason", "_ms", "_attempts", "_created_id"], failed.Columns);
        var fr = Assert.Single(failed.Rows);
        Assert.Equal("008", fr.Get("code"));
        Assert.Equal("Bolt \"M8\"", fr.Get("name"));
        Assert.Equal("2", fr.Get("qty"));
        Assert.Equal("2", fr.Get("_row"));
        Assert.Equal("Failed", fr.Get("_status"));
        Assert.Equal(st.Get(2)!.Reason, fr.Get("_reason"));
        Assert.StartsWith("UOM not valid", fr.Get("_reason"));

        // ── resend the failed row with an edited body (Failed: no reason needed) ──
        var resend = await engine.ResendRowAsync(2, Body2Edited, null, null);
        Assert.True(resend.Ok, resend.Error);
        Assert.Equal(Outcome.Success, resend.Result!.Outcome);
        Assert.Equal(2, resend.Result.Attempt);
        Assert.Equal(Body2Edited, _server.Requests.Last().BodyText);
        Assert.Equal(6, _server.Requests.Count);
        // the Unknown row is never resent without a reason
        var unknownResend = await engine.ResendRowAsync(6, null, null, null);
        Assert.False(unknownResend.Ok);
        Assert.Equal(6, _server.Requests.Count);

        // ── export success + failed/unknown and read them back verbatim ──
        var after = engine.Snapshot();
        var successCsv = Path.Combine(_dir, "success.csv");
        Assert.True(RunResultExporter.WriteFile(plan.DataFile, after, ExportFilter.Success, successCsv).Ok);
        var success = DataFileReader.Read(successCsv);
        Assert.Empty(success.Errors);
        Assert.Equal(["1", "2", "7"], success.Rows.Select(r => r.Get("_row")));
        Assert.Equal(["007", "008", "012"], success.Rows.Select(r => r.Get("code")));
        Assert.Equal(["Widget, large", "Bolt \"M8\"", "Rivet"], success.Rows.Select(r => r.Get("name")));
        Assert.Equal(["1.50", "2", "0.10"], success.Rows.Select(r => r.Get("qty")));
        Assert.Equal("2", success.Rows[1].Get("_attempts"));
        var bytes = File.ReadAllBytes(successCsv);
        Assert.True(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.Contains("\r\n", Encoding.UTF8.GetString(bytes));

        var unknownCsv = Path.Combine(_dir, "unknown.csv");
        Assert.True(RunResultExporter.WriteFile(plan.DataFile, after, ExportFilter.FailedAndUnknown, unknownCsv).Ok);
        var unk = Assert.Single(DataFileReader.Read(unknownCsv).Rows);
        Assert.Equal("011", unk.Get("code"));
        Assert.Equal("Unknown", unk.Get("_status"));

        // ── second run of the same file: everything sent or uncertain is skipped, nothing goes out ──
        var plan2 = BuildPlan(csvPath);
        var pre2 = new Preflight(new RequestPreparer(svc.Secrets, svc.Clock), svc.Ledger).Check(plan2);
        Assert.Contains("sent OK", pre2.Row(1)!.Reasons[0]);
        Assert.Contains("sent OK", pre2.Row(2)!.Reasons[0]);
        Assert.Contains("sent OK", pre2.Row(5)!.Reasons[0]);
        Assert.Contains("sent OK", pre2.Row(7)!.Reasons[0]);
        Assert.Equal(RowCheckStatus.Skipped, pre2.Row(6)!.Status);
        Assert.Contains("outcome unknown", pre2.Row(6)!.Reasons[0]);
        Assert.Equal(RowCheckStatus.Blocked, pre2.Row(3)!.Status);
        Assert.Equal(0, pre2.ReadyCount);
        plan2.ConfirmationText = pre2.ExpectedConfirmation;
        var second = await new RunEngine(plan2, svc).StartAsync();
        Assert.Equal(RunStatus.Refused, second.Status);
        Assert.Equal(6, _server.Requests.Count);

        // ── crash: cut the journal right after the sending record of row 7 ──
        var runId = engine.RunId!;
        var journalPath = svc.Store.JournalPath(runId);
        var lines = File.ReadAllLines(journalPath);
        int cut = Array.FindIndex(lines, l =>
        {
            using var d = JsonDocument.Parse(l);
            return d.RootElement.GetProperty("type").GetString() == "sending" && d.RootElement.GetProperty("row").GetInt32() == 7;
        });
        Assert.True(cut > 0);
        File.WriteAllText(journalPath, string.Join("\n", lines.Take(cut + 1)) + "\n");

        var unfinished = svc.Store.LoadUnfinished();
        var u = Assert.Single(unfinished.Items, x => x.RunId == runId);
        Assert.Equal(7, u.StoppedAtRow);
        Assert.Equal(Outcome.Unknown, u.StoppedRowOutcome);
        Assert.Equal(Outcome.Unknown, u.State.Get(7)!.State);
        Assert.Equal(Outcome.Unknown, u.State.Get(6)!.State);
        Assert.Contains("row 7 outcome Unknown", u.Summary);
        Assert.Equal(6, _server.Requests.Count); // loading never sends
    }

    [Fact]
    public async Task A_crash_between_the_ledger_marker_and_the_result_makes_the_next_run_skip_the_row()
    {
        _server.Answer = _ => (false, """{"head":{"StatusValue":200}}""");
        var csvPath = Path.Combine(_dir, "one.csv");
        File.WriteAllText(csvPath, "code,name,qty,uom\r\n100,A,1,EA\r\n101,B,2,EA\r\n");
        var svc = Services();
        var plan = BuildPlan(csvPath);
        var req = plan.Request!;
        var pre = new Preflight(new RequestPreparer(svc.Secrets, svc.Clock), svc.Ledger).Check(plan);
        Assert.Equal(2, pre.ReadyCount);

        // what a killed process leaves behind: the marker for row 1, no outcome
        var row1 = plan.DataFile.Row(1)!;
        Assert.True(svc.Ledger.Append(new LedgerEntry
        {
            Host = "127.0.0.1", RequestTemplateHash = Hashing.TemplateHash(req), KeyHash = row1.KeyHash(["code"]),
            RowHash = row1.RowHash(), RunId = "20261224-000000-dead", Row = 1, At = DateTime.UtcNow,
            FileSha256 = plan.DataFile.Sha256, Outcome = Outcome.Sending, Attempt = 1,
        }).Ok);

        var pre2 = new Preflight(new RequestPreparer(svc.Secrets, svc.Clock), svc.Ledger).Check(plan);
        Assert.Equal(RowCheckStatus.Skipped, pre2.Row(1)!.Status);
        Assert.Contains("outcome unknown", pre2.Row(1)!.Reasons[0]);
        Assert.Equal(RowCheckStatus.Ready, pre2.Row(2)!.Status);

        plan.ConfirmationText = pre2.ExpectedConfirmation;
        plan.TestFirstRows = 0;
        plan.TestFirstRowsAcknowledged = true;
        var st = await new RunEngine(plan, svc).StartAsync();
        Assert.True(st.Status == RunStatus.Finished, $"{st.Status}: {string.Join("; ", st.Errors)}");
        Assert.Equal(Outcome.Skipped, st.Get(1)!.State);
        Assert.Equal(["101"], _server.Requests.Select(r => ItemCode(r.BodyText)));
    }

    [Fact]
    public void Framing_and_connection_headers_are_handled_in_preflight_not_at_send_time()
    {
        var csvPath = Path.Combine(_dir, "h.csv");
        File.WriteAllText(csvPath, "code,name,qty,uom\r\n100,A,1,EA\r\n");
        var svc = Services();
        var plan = BuildPlan(csvPath);
        var req = plan.Request!;
        var preparer = new RequestPreparer(svc.Secrets, svc.Clock);

        req.Headers.Add(new KeyValueItem("Connection", "keep-alive"));
        var ok = preparer.PrepareRow(plan, plan.DataFile.Row(1)!);
        Assert.True(ok.CanSend);
        Assert.DoesNotContain(ok.Headers, h => h.Key == "Connection");
        Assert.Contains(ok.Warnings, w => w.Contains("Connection"));

        foreach (var name in new[] { "Transfer-Encoding", "TE", "Expect", "Upgrade" })
        {
            req.Headers.Add(new KeyValueItem(name, "x"));
            var pre = new Preflight(preparer, null).Check(plan);
            Assert.Equal(RowCheckStatus.Blocked, pre.Row(1)!.Status);
            Assert.Contains(pre.Row(1)!.Problems, p => p.Detail == name);
            req.Headers.RemoveAt(req.Headers.Count - 1);
        }
    }

    [Fact]
    public void A_data_file_loaded_from_json_keeps_row_columns_and_distinct_row_hashes()
    {
        var df = DataFileReader.Read(Encoding.UTF8.GetBytes("code,qty\n007,1\n008,1\n"), "x.csv");
        var json = JsonSerializer.Serialize(df, RunJson.Options);
        var back = JsonSerializer.Deserialize<DataFile>(json, RunJson.Options)!;
        Assert.Equal(["code", "qty"], back.Rows[0].Columns);
        Assert.Equal("007", back.Rows[0].Get("code"));
        Assert.Equal(df.Rows[0].RowHash(), back.Rows[0].RowHash());
        Assert.NotEqual(back.Rows[0].RowHash(), back.Rows[1].RowHash());
    }
}
