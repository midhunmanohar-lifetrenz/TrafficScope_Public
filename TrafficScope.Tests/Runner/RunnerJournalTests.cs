using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

public class RunnerJournalTests : IDisposable
{
    readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    static HeaderRecord Header(int[] planned, params (int Row, string Reason)[] skipped) => new()
    {
        At = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc),
        AppVersion = "1.0.0", Machine = "m",
        Plan = new RunPlanSnapshot
        {
            RunId = "20261201-090000-abcd", Host = "api.shop.test", PlannedRows = planned.ToList(),
            Skipped = skipped.Select(s => new RowSkip(s.Row, s.Reason)).ToList(), DataRowCount = planned.Length + skipped.Length,
        },
    };

    static DateTime T(int s) => new DateTime(2026, 12, 1, 9, 0, s, DateTimeKind.Utc);

    // ── AtomicFile ──

    [Fact]
    public void AtomicFile_replaces_keeps_bak_and_leaves_no_temp_files()
    {
        var p = _dir.File("sub/a.json");
        Assert.True(AtomicFile.WriteAllText(p, "one").Ok);
        Assert.False(File.Exists(AtomicFile.BackupPath(p)));
        Assert.True(AtomicFile.WriteAllText(p, "two ✓").Ok);
        Assert.Equal("two ✓", AtomicFile.ReadAllText(p).Value);
        Assert.Equal("one", File.ReadAllText(AtomicFile.BackupPath(p)));
        Assert.Equal(["a.json", "a.json.bak"], Directory.GetFiles(_dir.File("sub")).Select(Path.GetFileName).Order());
        Assert.False(File.ReadAllBytes(p).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF })); // no BOM
    }

    [Fact]
    public void AtomicFile_read_errors_are_returned_and_never_fall_back_to_bak()
    {
        var p = _dir.File("b.json");
        var missing = AtomicFile.ReadAllText(p);
        Assert.False(missing.Ok);
        Assert.DoesNotContain("backup", missing.Error);
        File.WriteAllText(AtomicFile.BackupPath(p), "old");
        missing = AtomicFile.ReadAllText(p);
        Assert.False(missing.Ok);
        Assert.Contains("backup exists", missing.Error);
        Assert.Null(missing.Value);

        File.WriteAllBytes(p, [0x7B, 0xFF, 0xFE, 0x7D]);
        var bad = AtomicFile.ReadAllText(p);
        Assert.False(bad.Ok);
        Assert.Contains("UTF-8", bad.Error);

        File.WriteAllBytes(p, [0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i']);
        Assert.Equal("hi", AtomicFile.ReadAllText(p).Value);
    }

    [Fact]
    public void AtomicFile_write_error_is_returned()
    {
        var blocker = _dir.File("file");
        File.WriteAllText(blocker, "x");
        var r = AtomicFile.WriteAllText(Path.Combine(blocker, "child.json"), "y"); // parent is a file
        Assert.False(r.Ok);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void FullFlush_works_including_the_macOS_F_FULLFSYNC_call()
    {
        using var fs = new FileStream(_dir.File("f.bin"), FileMode.Create);
        fs.Write([1, 2, 3]);
        AtomicFile.FullFlush(fs); // must not throw (P/Invoke failures are ignored, fsync errors are not)
        Assert.Equal(3, new FileInfo(_dir.File("f.bin")).Length);
    }

    // ── journal serialization ──

    public static IEnumerable<object[]> AllRecords() =>
    [
        [Header([1, 2])],
        [new SendingRecord { At = T(1), Row = 1, Attempt = 1, RequestHash = "h", Dynamic = { ["$guid"] = "g-1" }, Method = "POST", Url = "https://api.shop.test/x" }],
        [new DoneRecord { At = T(2), Row = 1, Attempt = 1, Outcome = Outcome.AlreadyExists, Status = 409, Reason = "dup\nline", Ms = 7, CreatedId = null, ResponseSnippet = "{\"a\":\"\u2028\"}", FailedAt = SendPhase.None }],
        [new ResendRecord { At = T(3), Row = 1, Reason = "why", PreviousOutcome = Outcome.Unknown, EditedBodyHash = "e", HeadersEdited = true }],
        [new PauseRecord { At = T(4), Reason = PauseReason.RetryAfter, Message = "m", Row = 2, PauseFor = TimeSpan.FromSeconds(30) }],
        [new ResumeRecord { At = T(5), Continue = true, Reopened = true }],
        [new StopRecord { At = T(6), Reason = StopReason.ConsecutiveFailures, Message = "m", Row = 3 }],
        [new FinishRecord { At = T(7), Counts = new RunCounts { Total = 2, Success = 2 } }],
    ];

    [Theory]
    [MemberData(nameof(AllRecords))]
    public void Every_record_type_round_trips_on_one_line(JournalRecord rec)
    {
        var line = RunJournal.Serialize(rec);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        var back = RunJournal.Deserialize(line);
        Assert.NotNull(back);
        Assert.Equal(rec.GetType(), back!.GetType());
        Assert.Equal(line, RunJournal.Serialize(back));
        Assert.Equal(DateTimeKind.Utc, back.At.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{")]
    [InlineData("{\"row\":1}")]
    [InlineData("{\"type\":\"nope\",\"row\":1}")]
    [InlineData("[1,2]")]
    [InlineData("{\"type\":\"done\",\"row\":\"x\"}")]
    public void Deserialize_returns_null_for_bad_lines(string line) => Assert.Null(RunJournal.Deserialize(line));

    [Fact]
    public void Deserialize_accepts_the_type_property_anywhere()
    {
        var d = RunJournal.Deserialize("{\"row\":4,\"attempt\":2,\"outcome\":\"Unknown\",\"type\":\"done\",\"at\":\"2026-12-01T00:00:00Z\"}");
        var done = Assert.IsType<DoneRecord>(d);
        Assert.Equal(4, done.Row);
        Assert.Equal(Outcome.Unknown, done.Outcome);
    }

    // ── journal file ──

    [Fact]
    public void Create_refuses_an_existing_file_and_Append_is_durable_line_by_line()
    {
        var p = _dir.File("run/journal.jsonl");
        using (var j = RunJournal.Create(p))
        {
            Assert.Equal(Path.GetFullPath(p), j.Path);
            j.Append(Header([1]));
            // visible to an independent reader immediately (flushed, not buffered)
            Assert.Single(RunJournal.Read(p).Records);
            j.Append(new SendingRecord { At = T(1), Row = 1, Attempt = 1 });
            Assert.Equal(2, RunJournal.Read(p).Records.Count);
        }
        Assert.Throws<IOException>(() => RunJournal.Create(p));
        Assert.Equal(2, File.ReadAllLines(p).Length);
        Assert.EndsWith("\n", File.ReadAllText(p));
    }

    [Fact]
    public void Append_after_dispose_throws()
    {
        var j = RunJournal.Create(_dir.File("j.jsonl"));
        j.Dispose();
        Assert.ThrowsAny<Exception>(() => j.Append(Header([1])));
    }

    [Fact]
    public void Read_tolerates_a_torn_last_line_but_reports_damage_in_the_middle()
    {
        var p = _dir.File("j.jsonl");
        var good1 = RunJournal.Serialize(Header([1, 2]));
        var good2 = RunJournal.Serialize(new SendingRecord { At = T(1), Row = 1, Attempt = 1 });
        File.WriteAllText(p, good1 + "\n" + good2 + "\n" + "{\"type\":\"done\",\"row\":1,\"atte");
        var r = RunJournal.Read(p);
        Assert.True(r.TornTail);
        Assert.Empty(r.Errors);
        Assert.Equal(2, r.Records.Count);

        File.WriteAllText(p, good1 + "\n" + "garbage\n" + good2 + "\n\n");
        r = RunJournal.Read(p);
        Assert.False(r.TornTail);
        Assert.Single(r.Errors);
        Assert.Contains("line 2", r.Errors[0]);
        Assert.Equal(2, r.Records.Count);

        // CRLF line ends (file copied through Windows) still read
        File.WriteAllText(p, good1 + "\r\n" + good2 + "\r\n");
        Assert.Equal(2, RunJournal.Read(p).Records.Count);

        var missing = RunJournal.Read(_dir.File("none.jsonl"));
        Assert.NotEmpty(missing.Errors);
    }

    [Fact]
    public void OpenForAppend_moves_a_torn_tail_aside_so_new_records_parse()
    {
        var p = _dir.File("j.jsonl");
        var torn = "{\"type\":\"done\",\"row\":1,\"att";
        File.WriteAllText(p, RunJournal.Serialize(Header([1, 2])) + "\n" + RunJournal.Serialize(new SendingRecord { At = T(1), Row = 1, Attempt = 1 }) + "\n" + torn);
        using (var j = RunJournal.OpenForAppend(p)) j.Append(new StopRecord { At = T(2), Reason = StopReason.User });
        var r = RunJournal.Read(p);
        Assert.Empty(r.Errors);
        Assert.False(r.TornTail);
        Assert.Equal(3, r.Records.Count);
        var side = Assert.Single(Directory.GetFiles(_dir.Path, "j.jsonl.torn-*"));
        Assert.Equal(torn, File.ReadAllText(side));
        // the torn done never counted: row 1 is Unknown
        Assert.Equal(Outcome.Unknown, RunJournal.Replay(r.Records).Get(1)!.State);
    }

    [Fact]
    public void OpenForAppend_terminates_a_complete_but_unterminated_last_record()
    {
        var p = _dir.File("j.jsonl");
        File.WriteAllText(p, RunJournal.Serialize(Header([1])) + "\n" + RunJournal.Serialize(new SendingRecord { At = T(1), Row = 1, Attempt = 1 }));
        using (var j = RunJournal.OpenForAppend(p)) j.Append(new DoneRecord { At = T(2), Row = 1, Attempt = 1, Outcome = Outcome.Success });
        var r = RunJournal.Read(p);
        Assert.Empty(r.Errors);
        Assert.Equal(3, r.Records.Count);
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.torn-*"));
        Assert.Equal(Outcome.Success, RunJournal.Replay(r.Records).Get(1)!.State);
    }

    [Fact]
    public void OpenForAppend_requires_an_existing_journal()
    {
        Assert.ThrowsAny<IOException>(() => RunJournal.OpenForAppend(_dir.File("missing.jsonl")));
    }

    // ── replay ──

    [Fact]
    public void Replay_builds_rows_from_the_header_and_sending_without_done_is_Unknown()
    {
        var recs = new List<JournalRecord>
        {
            Header([1, 2, 4], (3, "duplicate key of row 1"), (5, "excluded")),
            new SendingRecord { At = T(1), Row = 1, Attempt = 1, RequestHash = "h1", Dynamic = { ["$guid"] = "g1" } },
            new DoneRecord { At = T(2), Row = 1, Attempt = 1, Outcome = Outcome.Success, Status = 201, CreatedId = "id-1", Ms = 5 },
            new SendingRecord { At = T(3), Row = 2, Attempt = 1, RequestHash = "h2", Dynamic = { ["$guid"] = "g2" } },
        };
        var st = RunJournal.Replay(recs);
        Assert.Equal(RunStatus.Interrupted, st.Status);
        Assert.False(st.Finished);
        Assert.Equal("20261201-090000-abcd", st.RunId);
        Assert.Equal([1, 2, 3, 4, 5], st.Rows.Select(r => r.Row));
        Assert.Equal(Outcome.Success, st.Get(1)!.State);
        Assert.Equal("id-1", st.Get(1)!.CreatedId);
        Assert.Equal(Outcome.Unknown, st.Get(2)!.State);
        Assert.Equal(RunJournal.NoResultReason, st.Get(2)!.Reason);
        Assert.Equal("g2", st.Get(2)!.Dynamic["$guid"]);
        Assert.Equal(Outcome.Skipped, st.Get(3)!.State);
        Assert.Equal("duplicate key of row 1", st.Get(3)!.SkipReason);
        Assert.Equal(Outcome.Pending, st.Get(4)!.State);
        Assert.Equal("excluded", st.Get(5)!.SkipReason);
        Assert.Equal(2, st.SentCount);
    }

    [Fact]
    public void Replay_applies_records_after_finish_and_keeps_first_dynamic_values()
    {
        var recs = new List<JournalRecord>
        {
            Header([1]),
            new SendingRecord { At = T(1), Row = 1, Attempt = 1, Dynamic = { ["$guid"] = "g1" } },
            new DoneRecord { At = T(2), Row = 1, Attempt = 1, Outcome = Outcome.Unknown, Reason = "timeout" },
            new FinishRecord { At = T(3) },
            new ResendRecord { At = T(4), Row = 1, Reason = "checked", PreviousOutcome = Outcome.Unknown },
            new SendingRecord { At = T(5), Row = 1, Attempt = 2, Dynamic = { ["$guid"] = "g1" } },
            new DoneRecord { At = T(6), Row = 1, Attempt = 2, Outcome = Outcome.Success, Status = 200 },
        };
        var st = RunJournal.Replay(recs);
        Assert.Equal(RunStatus.Finished, st.Status);
        Assert.True(st.Finished);
        var r = st.Get(1)!;
        Assert.Equal(Outcome.Success, r.State);
        Assert.Equal(2, r.Attempts);
        Assert.Equal([false, true], r.History.Select(h => h.Resend));
        Assert.Equal([Outcome.Unknown, Outcome.Success], r.History.Select(h => h.Outcome));
        Assert.Equal(1, st.SentCount);
    }

    [Fact]
    public void Replay_crash_during_a_resend_makes_the_row_Unknown_again()
    {
        var recs = new List<JournalRecord>
        {
            Header([1]),
            new SendingRecord { At = T(1), Row = 1, Attempt = 1 },
            new DoneRecord { At = T(2), Row = 1, Attempt = 1, Outcome = Outcome.Failed, Status = 400 },
            new ResendRecord { At = T(3), Row = 1 },
            new SendingRecord { At = T(4), Row = 1, Attempt = 2 },
        };
        var st = RunJournal.Replay(recs);
        Assert.Equal(Outcome.Unknown, st.Get(1)!.State);
        Assert.Equal(2, st.Get(1)!.Attempts);
    }

    [Fact]
    public void Replay_pause_stop_and_missing_header()
    {
        var st = RunJournal.Replay([Header([1, 2]), new PauseRecord { At = T(1), Reason = PauseReason.TestRows }, new StopRecord { At = T(2), Reason = StopReason.User, Message = "bye" }]);
        Assert.Equal(RunStatus.Interrupted, st.Status); // on disk, anything without finish is interrupted
        Assert.Equal(StopReason.User, st.StopReason);
        Assert.Equal(T(2), st.EndedAt);

        var bad = RunJournal.Replay([new SendingRecord { At = T(1), Row = 1, Attempt = 1 }]);
        Assert.NotEmpty(bad.Errors);
        Assert.Null(bad.Header);
        Assert.NotEmpty(RunJournal.Replay([]).Errors);
    }

    // ── ledger ──

    static LedgerEntry Entry(string host, string row, string? key = null, string file = "f1", string runId = "r1", int day = 1) => new()
    {
        Host = host, RequestTemplateHash = "t1", RowHash = row, KeyHash = key, RunId = runId, Row = 1,
        At = new DateTime(2026, 11, day, 0, 0, 0, DateTimeKind.Utc), FileSha256 = file, Outcome = Outcome.Success,
    };

    [Fact]
    public void Ledger_append_read_and_find()
    {
        var l = RunLedger.ForDataDir(_dir.Path);
        Assert.Empty(l.ReadAll().Items); // missing file = empty, no error
        Assert.True(l.ReadAll().Ok);
        Assert.True(l.Append(Entry("API.Shop.Test", "rowA", runId: "late", day: 9)).Ok);
        Assert.True(l.Append(Entry("api.shop.test", "rowA", runId: "early", day: 2)).Ok);
        Assert.True(l.Append(Entry("api.shop.test", "rowB", key: "k1", file: "f2")).Ok);
        var all = l.ReadAll();
        Assert.True(all.Ok);
        Assert.Equal("api.shop.test", all.Items[0].Host); // stored lower case

        Assert.Equal("early", l.FindSent("API.SHOP.TEST", "t1", null, "rowA")!.RunId); // earliest
        Assert.Null(l.FindSent("api.shop.test", "t2", null, "rowA")); // other template
        Assert.Null(l.FindSent("other.shop.test", "t1", null, "rowA"));
        Assert.NotNull(l.FindSent("api.shop.test", "t1", "k1", "different-row")); // key match
        Assert.Null(l.FindSent("api.shop.test", "t1", "k2", "different-row"));
        Assert.NotNull(l.FindSent("api.shop.test", "t1", "k-other", "rowA")); // identical row always matches
        Assert.Equal(2, l.FindByFile("api.shop.test", "f1").Count);
        Assert.Single(l.FindByFile("API.shop.test", "f2"));
        Assert.Empty(l.FindByFile("other.test", "f1"));
    }

    [Fact]
    public void Ledger_torn_tail_is_tolerated_and_the_next_append_is_not_lost()
    {
        var l = new RunLedger(_dir.File("ledger.jsonl"));
        l.Append(Entry("api.shop.test", "rowA"));
        File.AppendAllText(l.Path, "{\"host\":\"api.shop.test\",\"requestTem");
        var r = l.ReadAll();
        Assert.True(r.Ok);
        Assert.Single(r.Items);

        Assert.True(l.Append(Entry("api.shop.test", "rowB")).Ok);
        r = l.ReadAll();
        Assert.Equal(["rowA", "rowB"], r.Items.Select(e => e.RowHash));
        Assert.Empty(r.Errors); // the torn line was moved aside (durability-gate-6), not left as a damaged middle line
        var side = Assert.Single(Directory.GetFiles(_dir.Path, "ledger.jsonl.torn-*"));
        Assert.Equal("{\"host\":\"api.shop.test\",\"requestTem", File.ReadAllText(side));
        Assert.NotNull(l.FindSent("api.shop.test", "t1", null, "rowB"));
    }

    [Fact]
    public void Ledger_rejects_incomplete_entries()
    {
        var l = new RunLedger(_dir.File("ledger.jsonl"));
        Assert.False(l.Append(Entry("", "r")).Ok);
        Assert.False(l.Append(Entry("h", "")).Ok);
        Assert.False(File.Exists(l.Path));
    }

    // ── run store ──

    [Fact]
    public void RunStore_paths_ids_and_run_directory()
    {
        var s = new RunStore(_dir.Path);
        var id = s.NewRunId(new DateTime(2026, 12, 24, 13, 5, 9, DateTimeKind.Utc));
        Assert.Matches(@"^20261224-130509-[0-9a-f]{4}$", id);
        Assert.Equal(Path.Combine(_dir.Path, "runs", id, "journal.jsonl"), s.JournalPath(id));
        Assert.Equal(Path.Combine(_dir.Path, "runs", ".active"), s.ActiveLockPath);
        Assert.Throws<ArgumentException>(() => s.RunDir("../x"));

        var data = RunnerFixtures.Codes("A1");
        Assert.True(s.CreateRunDirectory(id, data).Ok);
        Assert.Equal(data.RawBytes, File.ReadAllBytes(s.DataSnapshotPath(id)));
        Assert.False(s.CreateRunDirectory(id, data).Ok); // exists

        var noBytes = RunnerFixtures.Codes("A1"); noBytes.RawBytes = null;
        Assert.False(s.CreateRunDirectory(s.NewRunId(DateTime.UtcNow), noBytes).Ok);
        var tampered = RunnerFixtures.Codes("A1"); tampered.Sha256 = new string('0', 64);
        var tr = s.CreateRunDirectory(s.NewRunId(DateTime.UtcNow), tampered);
        Assert.False(tr.Ok);
        Assert.Contains("SHA-256", tr.Error);
    }

    [Fact]
    public void RunStore_run_info_round_trip_and_damaged_files_reported()
    {
        var s = new RunStore(_dir.Path);
        var info = new RunInfo { RunId = "20261201-000000-aaaa", Status = RunStatus.Stopped, Counts = new RunCounts { Total = 3, Failed = 1 }, Plan = Header([1]).Plan };
        Directory.CreateDirectory(s.RunDir(info.RunId));
        Assert.True(s.SaveRunInfo(info).Ok);
        var back = s.LoadRunInfo(info.RunId);
        Assert.True(back.Ok, back.Error);
        Assert.Equal(RunStatus.Stopped, back.Value!.Status);
        Assert.Equal(1, back.Value.Counts.Failed);

        Directory.CreateDirectory(s.RunDir("20261201-000000-bbbb"));
        File.WriteAllText(s.RunInfoPath("20261201-000000-bbbb"), "{ not json");
        var list = s.ListRuns();
        Assert.Single(list.Items);
        Assert.Single(list.Errors);
        Assert.Contains("bbbb", list.Errors[0]);

        Assert.False(s.LoadRunState("20261201-000000-aaaa").Ok); // no journal
    }

    [Fact]
    public void LoadDataSnapshot_refuses_a_modified_snapshot()
    {
        var s = new RunStore(_dir.Path);
        var data = RunnerFixtures.Codes("A1", "A2");
        var id = "20261201-000000-cccc";
        Assert.True(s.CreateRunDirectory(id, data).Ok);
        var h = Header([1, 2]);
        h.Plan.RunId = id; h.Plan.DataFileSha256 = data.Sha256; h.Plan.DataFileName = "items.csv";
        using (var j = (RunJournal)s.CreateJournal(id).Value!) j.Append(h);

        File.AppendAllText(s.DataSnapshotPath(id), "A3,3\r\n");
        var r = s.LoadDataSnapshot(id);
        Assert.False(r.Ok);
        Assert.Contains("changed", r.Error);

        File.Delete(s.DataSnapshotPath(id));
        Assert.False(s.LoadDataSnapshot(id).Ok);
    }

    [Fact]
    public void LoadUnfinished_reports_a_journal_without_header_as_an_error()
    {
        var s = new RunStore(_dir.Path);
        Directory.CreateDirectory(s.RunDir("20261201-000000-dddd"));
        File.WriteAllText(s.JournalPath("20261201-000000-dddd"), "garbage\n");
        var u = s.LoadUnfinished();
        Assert.Empty(u.Items);
        Assert.Single(u.Errors);
    }

    // ── exporter ──

    static (DataFile, RunState) ExportFixture()
    {
        var data = RunnerFixtures.Data(["code", "name", "amount", "note"],
            ["007731", "  padded  ", "1.50", "=SUM(A1)"],
            ["1e5", "quote \"x\", comma", "1234567890123456789", "line1\r\nline2"],
            ["+49", "‍👨‍👩‍👧 zwj", "-3", "@cmd;semi\ttab"],
            ["0001", null, "", "plain"]);
        var st = new RunState { Rows =
        [
            new RowState { Row = 1, State = Outcome.Success, Status = 201, Ms = 12, Attempts = 1, CreatedId = "id-1" },
            new RowState { Row = 2, State = Outcome.Failed, Status = 400, Reason = "bad \"qty\", see\nlog", Ms = 9, Attempts = 2 },
            new RowState { Row = 3, State = Outcome.Unknown, Reason = "timeout", Attempts = 1 },
            new RowState { Row = 4, State = Outcome.Skipped, SkipReason = "excluded" },
        ] };
        return (data, st);
    }

    /// <summary>Minimal RFC 4180 reader for the round-trip test (independent of DataFileReader).</summary>
    static List<List<string>> ParseCsv(string text, char delim = ',')
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var f = new StringBuilder();
        bool q = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (q)
            {
                if (c == '"') { if (i + 1 < text.Length && text[i + 1] == '"') { f.Append('"'); i++; } else q = false; }
                else f.Append(c);
            }
            else if (c == '"') q = true;
            else if (c == delim) { row.Add(f.ToString()); f.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { row.Add(f.ToString()); f.Clear(); rows.Add(row); row = new(); i++; }
            else if (c == '\n') { row.Add(f.ToString()); f.Clear(); rows.Add(row); row = new(); }
            else f.Append(c);
        }
        if (f.Length > 0 || row.Count > 0) { row.Add(f.ToString()); rows.Add(row); }
        return rows;
    }

    [Fact]
    public void Export_keeps_values_verbatim_with_BOM_CRLF_and_result_columns()
    {
        var (data, st) = ExportFixture();
        using var ms = new MemoryStream();
        int n = RunResultExporter.Write(data, st, ExportFilter.All, ms);
        Assert.Equal(4, n);
        var bytes = ms.ToArray();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("code,name,amount,note,_row,_status,_http,_reason,_ms,_attempts,_created_id\r\n007731,  padded  ,1.50,=SUM(A1),1,Success,201,,12,1,id-1\r\n", text);
        Assert.EndsWith("\r\n", text);
        // every record ends with CRLF; the only bare LF is the one inside the quoted reason "see\nlog"
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "(?<!\r)\n"));
        Assert.Contains("\"line1\r\nline2\"", text);
        Assert.Contains(",\"quote \"\"x\"\", comma\",", text);

        var parsed = ParseCsv(text);
        Assert.Equal(5, parsed.Count);
        for (int r = 0; r < data.Rows.Count; r++)
            for (int c = 0; c < data.Columns.Count; c++)
                Assert.Equal(data.Rows[r].Cells[c] ?? "", parsed[r + 1][c]);
        Assert.Equal(["2", "Failed", "400", "bad \"qty\", see\nlog", "9", "2", ""], parsed[2][4..]);
        Assert.Equal(["4", "Skipped", "", "excluded", "", "0", ""], parsed[4][4..]);
    }

    [Fact]
    public void Export_round_trips_through_DataFileReader()
    {
        var (data, st) = ExportFixture();
        using var ms = new MemoryStream();
        RunResultExporter.Write(data, st, ExportFilter.All, ms);
        var back = DataFileReader.Read(ms.ToArray(), "export.csv");
        Assert.True(back.Ok, string.Join("; ", back.Errors.Select(x => x.Message)));
        Assert.Equal(data.Columns.Concat(RunResultExporter.ResultColumns), back.Columns);
        for (int r = 0; r < data.Rows.Count; r++)
            for (int c = 0; c < data.Columns.Count; c++)
                Assert.Equal(data.Rows[r].Cells[c] ?? "", back.Rows[r].Cells[c]);
    }

    [Theory]
    [InlineData(ExportFilter.Success, new[] { 1 })]
    [InlineData(ExportFilter.Failed, new[] { 2 })]
    [InlineData(ExportFilter.Unknown, new[] { 3 })]
    [InlineData(ExportFilter.FailedAndUnknown, new[] { 2, 3 })]
    [InlineData(ExportFilter.Skipped, new[] { 4 })]
    [InlineData(ExportFilter.NotSent, new int[0])]
    public void Export_filters_rows(ExportFilter filter, int[] rows)
    {
        var (data, st) = ExportFixture();
        using var ms = new MemoryStream();
        Assert.Equal(rows.Length, RunResultExporter.Write(data, st, filter, ms));
        var parsed = ParseCsv(Encoding.UTF8.GetString(ms.ToArray()[3..]));
        Assert.Equal(rows.Select(r => r.ToString()), parsed.Skip(1).Select(p => p[4]));
    }

    [Fact]
    public void Export_rows_missing_from_the_state_are_Pending()
    {
        var (data, _) = ExportFixture();
        var text = RunResultExporter.ToClipboardText(data, new RunState(), ExportFilter.All);
        Assert.Contains("\t1\tPending\t", text);
    }

    [Fact]
    public void WriteFile_is_atomic_and_reports_errors()
    {
        var (data, st) = ExportFixture();
        var p = _dir.File("out/x.csv");
        var r = RunResultExporter.WriteFile(data, st, ExportFilter.Failed, p);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(1, r.Value);
        Assert.Equal(0xEF, File.ReadAllBytes(p)[0]);
        File.WriteAllText(_dir.File("blocker"), "");
        Assert.False(RunResultExporter.WriteFile(data, st, ExportFilter.All, Path.Combine(_dir.File("blocker"), "x.csv")).Ok);
    }

    [Fact]
    public void Clipboard_text_is_tab_separated_with_quoting_only_where_needed()
    {
        var (data, st) = ExportFixture();
        var tsv = RunResultExporter.ToClipboardText(data, st, ExportFilter.All);
        var lines = ParseCsv(tsv, '\t');
        Assert.Equal(5, lines.Count);
        Assert.Equal(["code", "name", "amount", "note", "_row", "_status", "_http", "_reason", "_ms", "_attempts", "_created_id"], lines[0]);
        Assert.StartsWith("007731\t  padded  \t1.50\t=SUM(A1)\t1\tSuccess", tsv.Split("\r\n")[1]);
        Assert.Equal("quote \"x\", comma", lines[2][1]);
        Assert.Equal("@cmd;semi\ttab", lines[3][3]);
        Assert.False(tsv.Contains('\uFEFF'), "no BOM on the clipboard");
    }

    [Fact]
    public void FileName_is_safe_and_avoids_collisions()
    {
        var at = new DateTime(2026, 12, 24, 8, 30, 5);
        var taken = new HashSet<string> { "Create_item_failed_20261224_083005.csv", "Create_item_failed_20261224_083005_2.csv" };
        Assert.Equal("Create_item_failed_20261224_083005_3.csv", RunResultExporter.FileName("Create item", ExportFilter.Failed, at, taken.Contains));
        Assert.Equal("Create_item_failed-unknown_20261224_083005.csv", RunResultExporter.FileName("Create item", ExportFilter.FailedAndUnknown, at, _ => false));
        var weird = RunResultExporter.FileName("a/b\\c:d*?\"<>|  e", ExportFilter.All, at, _ => false);
        Assert.Equal("a_b_c_d_e_all_20261224_083005.csv", weird);
        Assert.Equal("run_success_20261224_083005.csv", RunResultExporter.FileName("  ", ExportFilter.Success, at, _ => false));
        Assert.True(RunResultExporter.FileName(new string('x', 300), ExportFilter.All, at, _ => false).Length < 100);
    }

    // ── dry run ──

    [Fact]
    public void DryRun_writes_one_redacted_line_per_row()
    {
        var pipe = new FakePipeline { Secret = "dry-SECRET-1" };
        var plan = RunnerFixtures.Plan(RunnerFixtures.Codes("A1", "bad", "A3"));
        plan.RowsIncluded = [1, 2];
        var path = _dir.File("dry/run.jsonl");
        var r = DryRun.Write(plan, path, pipe.Check);
        Assert.True(r.Ok, r.Error);
        Assert.Equal((3, 1, 1, 1), (r.Rows, r.Ready, r.Blocked, r.Skipped));
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("dry-SECRET-1", text);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => RunJson.Deserialize<DryRunLine>(l)!).ToList();
        Assert.Equal([1, 2, 3], lines.Select(l => l.Row));
        Assert.Equal(RowCheckStatus.Ready, lines[0].Status);
        Assert.Contains(lines[0].Request!.Headers, h => h.Key == "Authorization" && h.Value == Redaction.Mask);
        Assert.Contains(Redaction.Mask, lines[0].Request!.Url);
        Assert.Equal(RowCheckStatus.Blocked, lines[1].Status);
        Assert.Equal(RowCheckStatus.Skipped, lines[2].Status);
        Assert.Equal(["excluded"], lines[2].Reasons);
    }

    [Fact]
    public void DryRun_reports_preflight_failure_without_throwing()
    {
        var r = DryRun.Write(RunnerFixtures.Plan(RunnerFixtures.Codes("A1")), _dir.File("d.jsonl"), _ => throw new InvalidOperationException("x"));
        Assert.False(r.Ok);
        Assert.Contains("x", r.Error);
    }

    [Fact]
    public void DryRun_public_entry_point_never_throws()
    {
        var r = DryRun.Write(RunnerFixtures.Plan(RunnerFixtures.Codes("A1")), _dir.File("d2.jsonl"), new InMemorySecretStore(), new FakeClock());
        Assert.NotNull(r);
    }

    /// <summary>
    /// Spec 0.10: no sender is reachable from DryRun. Walks the IL of every method reachable from DryRun inside
    /// TrafficScope.Core (calls, constructors, field and type references) and fails on any HTTP/sender type.
    /// </summary>
    [Fact]
    public void DryRun_cannot_reach_a_sender_or_HttpClient()
    {
        var forbidden = new[] { typeof(HttpSender), typeof(IRequestSender), typeof(RunEngine), typeof(HttpClient), typeof(HttpMessageHandler), typeof(System.Net.Sockets.Socket) };
        var core = typeof(DryRun).Assembly;
        var seen = new HashSet<MethodBase>();
        var queue = new Queue<MethodBase>(typeof(DryRun).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Concat<MethodBase>(typeof(DryRun).GetNestedTypes(BindingFlags.NonPublic).SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))));
        var touched = new HashSet<Type>();
        var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)!)
            .ToDictionary(o => o.Value);
        while (queue.Count > 0)
        {
            var m = queue.Dequeue();
            if (!seen.Add(m)) continue;
            byte[]? il;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { il = null; }
            if (il is null) continue;
            Type[]? targs = m.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : null;
            Type[]? margs = m.IsGenericMethod ? m.GetGenericArguments() : null;
            int i = 0;
            while (i < il.Length)
            {
                short code = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
                if (!opcodes.TryGetValue(code, out var op)) break;
                i += op.Size;
                int operandSize = op.OperandType switch
                {
                    OperandType.InlineNone => 0, OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2, OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i), _ => 4,
                };
                if (op.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
                {
                    int token = BitConverter.ToInt32(il, i);
                    try
                    {
                        var member = m.Module.ResolveMember(token, targs, margs);
                        switch (member)
                        {
                            case MethodBase mb:
                                if (mb.DeclaringType is { } t) touched.Add(t);
                                if (mb.Module.Assembly == core) queue.Enqueue(mb);
                                break;
                            case FieldInfo fi: touched.Add(fi.FieldType); if (fi.DeclaringType is { } ft) touched.Add(ft); break;
                            case Type ty: touched.Add(ty); break;
                        }
                    }
                    catch { /* unresolvable token in a generic context: ignore */ }
                }
                i += operandSize;
            }
        }
        Assert.True(seen.Count > 2, "the IL walk found nothing; the test is broken");
        foreach (var f in forbidden)
            Assert.DoesNotContain(touched, t => f.IsAssignableFrom(t) || t == f);
    }
}
