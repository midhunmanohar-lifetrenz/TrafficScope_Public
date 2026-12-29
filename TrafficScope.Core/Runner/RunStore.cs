using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: run. Spec sections 5 and 6.

/// <param name="Unsure">Not stale as far as can be seen, but Windows does not show whether that process is still this app.</param>
public sealed record ActiveLockInfo(string RunId, int Pid, string Machine, DateTime At, bool Stale, bool Unsure = false);

/// <summary>Holds runs/.active; Dispose deletes it (only if it is still ours).</summary>
public sealed class RunLock : IDisposable
{
    int _disposed;
    public RunLock(string path, string runId, int pid) { Path = path; RunId = runId; Pid = pid; }
    public string Path { get; }
    public string RunId { get; }
    public int Pid { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        string? mine = null;
        try
        {
            AtomicFile.Retry(() =>
            {
                if (!File.Exists(Path)) return;
                var raw = File.ReadAllText(Path);
                if (RunStore.ParseLock(raw) is not { } info || info.RunId != RunId || info.Pid != Pid) return;
                mine = raw;
                File.Delete(Path);
            });
        }
        catch
        {
            // The file stays, but this process gave the lock back: it must not block the next run here.
            if (mine is not null) RunStore.GivenBack(mine);
        }
    }
}

/// <summary>runs/&lt;runId&gt;/{run.json, journal.jsonl, data.csv}. Errors returned, never swallowed.</summary>
public sealed class RunStore
{
    static readonly object LockGate = new();

    public RunStore() : this(FavoritesStore.DataDir) { }

    public RunStore(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) throw new ArgumentException("Data folder is required.", nameof(dataDir));
        DataDir = System.IO.Path.GetFullPath(dataDir);
    }

    public string DataDir { get; }
    public string RunsDir => System.IO.Path.Combine(DataDir, "runs");
    public string RunDir(string runId) => System.IO.Path.Combine(RunsDir, CheckId(runId));
    public string JournalPath(string runId) => System.IO.Path.Combine(RunDir(runId), "journal.jsonl");
    public string RunInfoPath(string runId) => System.IO.Path.Combine(RunDir(runId), "run.json");
    /// <summary>data.csv: exact copy of the input bytes (whatever the input format).</summary>
    public string DataSnapshotPath(string runId) => System.IO.Path.Combine(RunDir(runId), "data.csv");
    public string ActiveLockPath => System.IO.Path.Combine(RunsDir, ".active");

    static string CheckId(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId.StartsWith('.') ||
            runId.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || runId.Contains('/') || runId.Contains('\\'))
            throw new ArgumentException($"Invalid run id '{runId}'.", nameof(runId));
        return runId;
    }

    /// <summary>Unique, sortable, file-name safe: "yyyyMMdd-HHmmss-xxxx".</summary>
    public string NewRunId(DateTime utcNow)
    {
        var utc = utcNow.Kind == DateTimeKind.Local ? utcNow.ToUniversalTime() : utcNow;
        for (int i = 0; i < 1000; i++)
        {
            var id = utc.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" +
                     Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));
            if (!Directory.Exists(System.IO.Path.Combine(RunsDir, id))) return id;
        }
        throw new IOException("Could not find a free run id.");
    }

    /// <summary>Creates the run folder (fails if it exists) and writes the data snapshot from DataFile.RawBytes (required).</summary>
    public OpResult CreateRunDirectory(string runId, DataFile data)
    {
        try
        {
            if (data.RawBytes is null) return OpResult.Fail("The data file's raw bytes are not available; cannot snapshot it.");
            var hash = Hashing.Sha256Hex(data.RawBytes);
            if (!string.Equals(hash, data.Sha256, StringComparison.OrdinalIgnoreCase))
                return OpResult.Fail("The data file's bytes do not match its SHA-256; reload the file.");
            var dir = RunDir(runId);
            if (Directory.Exists(dir)) return OpResult.Fail($"Run folder already exists: {dir}");
            Directory.CreateDirectory(RunsDir);
            Directory.CreateDirectory(dir);
            var w = AtomicFile.WriteAllBytes(DataSnapshotPath(runId), data.RawBytes);
            return w.Ok ? OpResult.Success : OpResult.Fail("Could not write the data snapshot: " + w.Error);
        }
        catch (Exception ex)
        {
            return OpResult.Fail($"Could not create the run folder: {ex.Message}");
        }
    }

    public OpResult<IRunJournal> CreateJournal(string runId)
    {
        try { return OpResult<IRunJournal>.Success(RunJournal.Create(JournalPath(runId))); }
        catch (Exception ex) { return OpResult<IRunJournal>.Fail($"Could not create the journal: {ex.Message}"); }
    }

    public OpResult<IRunJournal> OpenJournal(string runId)
    {
        try { return OpResult<IRunJournal>.Success(RunJournal.OpenForAppend(JournalPath(runId))); }
        catch (Exception ex) { return OpResult<IRunJournal>.Fail($"Could not open the journal: {ex.Message}"); }
    }

    internal sealed class LockFile
    {
        public string RunId { get; set; } = "";
        public int Pid { get; set; }
        public string Machine { get; set; } = "";
        public DateTime At { get; set; }
    }

    internal static ActiveLockInfo? ParseLock(string json)
    {
        try
        {
            var f = RunJson.Deserialize<LockFile>(json);
            if (f is null || string.IsNullOrEmpty(f.RunId) || f.Pid <= 0) return null;
            if (ReturnedLocks.ContainsKey(json)) return new ActiveLockInfo(f.RunId, f.Pid, f.Machine, f.At, true);
            var (stale, unsure) = Judge(f);
            return new ActiveLockInfo(f.RunId, f.Pid, f.Machine, f.At, stale, unsure);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The exact text of lock files this process gave back but could not delete.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ReturnedLocks = new(StringComparer.Ordinal);
    internal static void GivenBack(string lockText) => ReturnedLocks[lockText] = true;

    static (bool Stale, bool Unsure) Judge(LockFile f)
    {
        // Only a lock written on this machine can be judged; another machine's lock (shared folder) is never stale.
        if (!string.Equals(f.Machine, System.Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return (false, false);
        try
        {
            using var p = Process.GetProcessById(f.Pid);
            return Judge(() => p.HasExited, () => p.StartTime, f.At);
        }
        catch (ArgumentException) { return (true, false); }   // no such process
        catch (InvalidOperationException) { return (true, false); }
        catch { return (false, true); }
    }

    /// <summary>Windows may refuse either answer about a process of another user or of the system; the other one still counts.</summary>
    internal static (bool Stale, bool Unsure) Judge(Func<bool> hasExited, Func<DateTime> startTime, DateTime lockedAt)
    {
        try { if (hasExited()) return (true, false); }
        catch (InvalidOperationException) { return (true, false); }
        catch { /* not readable: the start time may still tell */ }
        // PID reuse: a process that started after the lock was written cannot be its owner.
        try { return (startTime().ToUniversalTime() > lockedAt.ToUniversalTime().AddSeconds(2), false); }
        catch { return (false, true); }   // assume alive
    }

    /// <summary>
    /// Held by the system while a lock is judged and taken, and let go when the process ends. Without it, two processes that
    /// both see the same stale lock could each remove it, the second one removing the new lock of the first.
    /// </summary>
    FileStream? TakeGuard()
    {
        FileStream? guard = null;
        try { AtomicFile.Retry(() => guard = new FileStream(System.IO.Path.Combine(RunsDir, ".active.guard"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
        catch (IOException) { /* another process has it */ }
        return guard;
    }

    /// <summary>Only one active run per DataDir; a lock written on this machine whose PID is no longer alive is stale and replaced (reported as Stale). Fails with the holder's run id otherwise.</summary>
    public OpResult<RunLock> AcquireActiveLock(string runId)
    {
        CheckId(runId);
        lock (LockGate)
        {
            try
            {
                Directory.CreateDirectory(RunsDir);
                using var guard = TakeGuard();
                if (guard is null) return OpResult<RunLock>.Fail("Another Tapline window is starting a run just now. Wait a moment, then try again.");
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var pid = System.Environment.ProcessId;
                    var content = RunJson.Serialize(new LockFile
                    {
                        RunId = runId, Pid = pid, Machine = System.Environment.MachineName, At = DateTime.UtcNow,
                    });
                    try
                    {
                        using (var fs = new FileStream(ActiveLockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                        {
                            var b = Encoding.UTF8.GetBytes(content);
                            fs.Write(b, 0, b.Length);
                            AtomicFile.FullFlush(fs);
                        }
                        return OpResult<RunLock>.Success(new RunLock(ActiveLockPath, runId, pid));
                    }
                    catch (IOException) when (File.Exists(ActiveLockPath))
                    {
                        string raw;
                        try { raw = File.ReadAllText(ActiveLockPath); } catch (FileNotFoundException) { continue; }
                        var held = ParseLock(raw);
                        if (held is null)
                            return OpResult<RunLock>.Fail($"The run lock {ActiveLockPath} exists but cannot be read. If no run is active, delete that file.");
                        if (!held.Stale)
                            return OpResult<RunLock>.Fail($"Another run is active: {held.RunId} (process {held.Pid} on {held.Machine}, since {held.At:u})." +
                                (held.Unsure ? $" It cannot be seen whether that process is Tapline. If no other Tapline window is open, delete the file {ActiveLockPath} and try again." : ""));
                        // Stale: the owner process is gone. Remove it only if it is still the very same lock (an older version
                        // does not know the guard), then try once more.
                        string again;
                        try { again = File.ReadAllText(ActiveLockPath); } catch (FileNotFoundException) { continue; }
                        if (!string.Equals(again, raw, StringComparison.Ordinal))
                            return OpResult<RunLock>.Fail("Another run took the run lock just now.");
                        AtomicFile.Retry(() => File.Delete(ActiveLockPath));
                    }
                }
                return OpResult<RunLock>.Fail("Could not acquire the run lock.");
            }
            catch (Exception ex)
            {
                return OpResult<RunLock>.Fail($"Could not acquire the run lock: {ex.Message}");
            }
        }
    }

    public ActiveLockInfo? ReadActiveLock()
    {
        try
        {
            if (!File.Exists(ActiveLockPath)) return null;
            return ParseLock(File.ReadAllText(ActiveLockPath));
        }
        catch { return null; }
    }

    public OpResult SaveRunInfo(RunInfo info)
    {
        try { return AtomicFile.WriteAllText(RunInfoPath(info.RunId), RunJson.Serialize(info, indented: true)); }
        catch (Exception ex) { return OpResult.Fail($"Could not save run.json: {ex.Message}"); }
    }

    public OpResult<RunInfo> LoadRunInfo(string runId)
    {
        try
        {
            var r = AtomicFile.ReadAllText(RunInfoPath(runId));
            if (!r.Ok) return OpResult<RunInfo>.Fail(r.Error!);
            var info = RunJson.Deserialize<RunInfo>(r.Value!);
            return info is null ? OpResult<RunInfo>.Fail($"run.json of {runId} is empty.") : OpResult<RunInfo>.Success(info);
        }
        catch (Exception ex) { return OpResult<RunInfo>.Fail($"run.json of {runId} is damaged: {ex.Message}"); }
    }

    IEnumerable<string> RunIds()
    {
        if (!Directory.Exists(RunsDir)) return [];
        return Directory.GetDirectories(RunsDir)
            .Select(d => System.IO.Path.GetFileName(d))
            .Where(n => !n.StartsWith('.'))
            .OrderBy(n => n, StringComparer.Ordinal);
    }

    public LoadAllResult<RunInfo> ListRuns()
    {
        var res = new LoadAllResult<RunInfo>();
        try
        {
            foreach (var id in RunIds())
            {
                var r = LoadRunInfo(id);
                if (r.Ok) res.Items.Add(r.Value!);
                else res.Errors.Add(r.Error!);
            }
        }
        catch (Exception ex) { res.Errors.Add($"Could not list runs: {ex.Message}"); }
        return res;
    }

    /// <summary>RunJournal.Read + Replay; journal Errors copied to RunState.Errors.</summary>
    public OpResult<RunState> LoadRunState(string runId)
    {
        try
        {
            var path = JournalPath(runId);
            if (!File.Exists(path)) return OpResult<RunState>.Fail($"Run {runId} has no journal.");
            var read = RunJournal.Read(path);
            if (read.Records.Count == 0)
                return OpResult<RunState>.Fail(read.Errors.Count > 0 ? string.Join(" ", read.Errors) : $"The journal of run {runId} is empty.");
            var st = RunJournal.Replay(read.Records);
            st.Errors.InsertRange(0, read.Errors);
            if (st.Header is null) return OpResult<RunState>.Fail(string.Join(" ", st.Errors));
            return OpResult<RunState>.Success(st);
        }
        catch (Exception ex) { return OpResult<RunState>.Fail($"Could not load run {runId}: {ex.Message}"); }
    }

    /// <summary>
    /// Runs whose journal has no finish record, plus finished runs with a row whose last attempt was recorded as sending
    /// without a result (a crash during a resend after finish), with per-row states and a summary line. Never resumes anything.
    /// </summary>
    public LoadAllResult<UnfinishedRun> LoadUnfinished()
    {
        var res = new LoadAllResult<UnfinishedRun>();
        IEnumerable<string> ids;
        try { ids = RunIds().ToList(); }
        catch (Exception ex) { res.Errors.Add($"Could not list runs: {ex.Message}"); return res; }
        var active = ReadActiveLock();
        foreach (var id in ids)
        {
            try
            {
                var path = JournalPath(id);
                if (!File.Exists(path)) { res.Errors.Add($"Run {id} has no journal."); continue; }
                var read = RunJournal.Read(path);
                if (read.Records.Count == 0 || read.Records[0] is not HeaderRecord header)
                {
                    res.Errors.Add($"Run {id}: journal has no header." + (read.Errors.Count > 0 ? " " + string.Join(" ", read.Errors) : ""));
                    continue;
                }
                var st = RunJournal.Replay(read.Records);
                st.Errors.InsertRange(0, read.Errors);
                // Resends are allowed after finish: a finished run whose last attempt of some row has a sending record
                // and no result (crash during a resend) still needs the user to check the server.
                var openRows = st.Rows.Where(x => x.State == Outcome.Unknown && x.Reason == RunJournal.NoResultReason).Select(x => x.Row).ToList();
                if (st.Finished && openRows.Count == 0) continue;
                // A run held by a live process is running, not unfinished.
                if (active is { Stale: false } && active.RunId == id) continue;

                int? stoppedAt = null;
                for (int i = read.Records.Count - 1; i >= 0 && stoppedAt is null; i--)
                    stoppedAt = read.Records[i] switch { SendingRecord s => s.Row, DoneRecord d => d.Row, _ => null };
                Outcome? stoppedOutcome = stoppedAt is int r ? st.Get(r)?.State : null;
                var summary = st.Finished
                    ? $"Run {id} finished, but a resend of row {string.Join(", row ", openRows)} has no result (the process stopped while sending); " +
                      $"row {string.Join(", row ", openRows)} outcome Unknown"
                    : stoppedAt is int row
                    ? $"Run {id} stopped at row {row}; row {row} outcome {stoppedOutcome}"
                    : $"Run {id} stopped before sending any row";
                var unknown = st.Rows.Where(x => x.State == Outcome.Unknown).Select(x => x.Row).ToList();
                if (unknown.Count > 0) summary += $". Unknown rows (check the server before resending): {string.Join(", ", unknown)}";
                if (read.TornTail) summary += ". The last journal line was incomplete and was ignored";
                if (read.Errors.Count > 0) summary += $". The journal has {read.Errors.Count} damaged line(s)";
                res.Items.Add(new UnfinishedRun
                {
                    RunId = id, Header = header, State = st, StoppedAtRow = stoppedAt, StoppedRowOutcome = stoppedOutcome,
                    Summary = summary + ".", TornTail = read.TornTail,
                });
            }
            catch (Exception ex) { res.Errors.Add($"Run {id}: {ex.Message}"); }
        }
        return res;
    }

    /// <summary>Reads data.csv with DataFileReader (original file name from the header) and verifies its SHA-256 against the header.</summary>
    public OpResult<DataFile> LoadDataSnapshot(string runId)
    {
        try
        {
            var read = RunJournal.Read(JournalPath(runId));
            if (read.Records.Count == 0 || read.Records[0] is not HeaderRecord header)
                return OpResult<DataFile>.Fail($"Run {runId}: journal has no header.");
            var bytes = AtomicFile.ReadAllBytes(DataSnapshotPath(runId));
            if (!bytes.Ok) return OpResult<DataFile>.Fail(bytes.Error!);
            var hash = Hashing.Sha256Hex(bytes.Value!);
            if (!string.Equals(hash, header.Plan.DataFileSha256, StringComparison.OrdinalIgnoreCase))
                return OpResult<DataFile>.Fail($"Run {runId}: the data snapshot was changed (SHA-256 {hash} differs from the run's {header.Plan.DataFileSha256}).");
            var data = DataFileReader.Read(bytes.Value!, header.Plan.DataFileName);
            if (!string.Equals(data.Sha256, header.Plan.DataFileSha256, StringComparison.OrdinalIgnoreCase))
                return OpResult<DataFile>.Fail($"Run {runId}: the data snapshot hash does not match.");
            return OpResult<DataFile>.Success(data);
        }
        catch (Exception ex) { return OpResult<DataFile>.Fail($"Could not load the data snapshot of {runId}: {ex.Message}"); }
    }
}
