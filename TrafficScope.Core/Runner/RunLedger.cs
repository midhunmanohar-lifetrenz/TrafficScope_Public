using System.Text;
using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: run. Spec section 5 (ledger.jsonl).

public enum LedgerVerdictKind { SentOk, Uncertain }

/// <summary>Result of <see cref="RunLedger.Classify"/>.</summary>
public sealed record LedgerVerdict(LedgerVerdictKind Kind, LedgerEntry Entry);

/// <summary>
/// Append-only record of every send attempt across runs, used to skip re-sends: a <see cref="Outcome.Sending"/> marker
/// (fsynced before the request goes out) and then the attempt's final outcome. Rows that reached Success/AlreadyExists
/// are skipped as "sent OK"; rows whose last line is a marker or Unknown are skipped as "outcome unknown".
/// </summary>
public sealed class RunLedger
{
    static readonly object FileGate = new();

    public RunLedger(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Ledger path is required.", nameof(path));
        Path = System.IO.Path.GetFullPath(path);
    }

    public static RunLedger ForDataDir(string dataDir) => new(System.IO.Path.Combine(dataDir, "ledger.jsonl"));

    public string Path { get; }

    /// <summary>
    /// Appends one line and fsyncs. Host stored as <see cref="HostName.Normalize"/>; HashVersion 0 is stamped as the current version (callers
    /// hash rows with <see cref="DataRow.RowHash"/>/<see cref="DataRow.KeyHash(IReadOnlyList{string})"/>).
    /// A torn last line (crash in the middle of an earlier append) is moved to "ledger.jsonl.torn-&lt;utc&gt;" (kept,
    /// never deleted) and cut from the ledger first, like the journal does: otherwise this append would turn it into a
    /// damaged middle line that blocks every later run. A torn line was never acknowledged as written, so the engine
    /// never sent the request it was about.
    /// </summary>
    public OpResult Append(LedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.Host)) return OpResult.Fail("Ledger entry has no host.");
        if (string.IsNullOrEmpty(entry.RequestTemplateHash)) return OpResult.Fail("Ledger entry has no request template hash.");
        if (string.IsNullOrEmpty(entry.RowHash)) return OpResult.Fail("Ledger entry has no row hash.");
        var copy = RunJson.Clone(entry);
        copy.Host = HostName.Normalize(copy.Host);
        if (copy.HashVersion == 0) copy.HashVersion = LedgerEntry.CurrentHashVersion;
        return Write(RunJson.Serialize(copy) + "\n");
    }

    /// <summary>Appends whole lines (each with its newline) and fsyncs once.</summary>
    OpResult Write(string lines)
    {
        try
        {
            lock (FileGate)
            {
                var dir = System.IO.Path.GetDirectoryName(Path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using var fs = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                var prefix = "";
                if (fs.Length > 0)
                {
                    fs.Position = fs.Length - 1;
                    if (fs.ReadByte() != '\n')
                    {
                        var repair = RepairTornTail(fs);
                        if (!repair.Ok) return repair;
                        if (fs.Length > 0)
                        {
                            fs.Position = fs.Length - 1;
                            // a complete entry that only lacks its newline is kept
                            if (fs.ReadByte() != '\n') prefix = "\n";
                        }
                    }
                }
                fs.Position = fs.Length;
                var bytes = Encoding.UTF8.GetBytes(prefix + lines);
                fs.Write(bytes, 0, bytes.Length);
                AtomicFile.FullFlush(fs);
            }
            return OpResult.Success;
        }
        catch (Exception ex)
        {
            return OpResult.Fail($"Could not write the ledger {Path}: {ex.Message}");
        }
    }

    /// <summary>
    /// The file does not end in a newline: when its last line is not a valid entry, copy those bytes to a side file
    /// (fsynced) and truncate them. A valid entry without its newline is left in place.
    /// </summary>
    OpResult RepairTornTail(FileStream fs)
    {
        long len = fs.Length;
        long start = 0;
        var buf = new byte[8192];
        for (long pos = len; pos > 0 && start == 0;)
        {
            int n = (int)Math.Min(buf.Length, pos);
            pos -= n;
            fs.Position = pos;
            fs.ReadExactly(buf, 0, n);
            for (int i = n - 1; i >= 0; i--)
                if (buf[i] == '\n') { start = pos + i + 1; break; }
        }
        var tail = new byte[len - start];
        fs.Position = start;
        fs.ReadExactly(tail, 0, tail.Length);
        var text = Encoding.UTF8.GetString(tail).TrimEnd('\r');
        if (text.Trim().Length > 0 && IsValidLine(text)) return OpResult.Success;
        if (text.Trim().Length > 0)
        {
            var side = Path + ".torn-" + SideFile.Stamp();
            try
            {
                using var sf = new FileStream(side, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                sf.Write(tail, 0, tail.Length);
                AtomicFile.FullFlush(sf);
            }
            catch (Exception ex)
            {
                return OpResult.Fail($"The ledger {Path} ends with an incomplete line that could not be moved aside ({ex.Message}); nothing was written.");
            }
        }
        fs.SetLength(start);
        AtomicFile.FullFlush(fs);
        return OpResult.Success;
    }

    static bool IsValidLine(string l)
    {
        try
        {
            var e = RunJson.Deserialize<LedgerEntry>(l);
            return e is not null && !string.IsNullOrEmpty(e.Host) && !string.IsNullOrEmpty(e.RowHash);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { return false; }
    }

    /// <summary>
    /// All entries; bad lines reported in Errors (torn last line tolerated). Includes, read-only, the rows an old copy
    /// of the app sent after the data folder was renamed (<see cref="DataFolder.LeftBeside"/>).
    /// </summary>
    public LoadAllResult<LedgerEntry> ReadAll()
    {
        var all = ReadOwn();
        if (Old() is { } old)
        {
            var more = old.ReadOwn();
            all.Items.AddRange(Missing(all.Items, more.Items));
            all.Errors.AddRange(more.Errors.Select(e => "Old TrafficScope folder: " + e));
        }
        return all;
    }

    RunLedger? Old() => System.IO.Path.GetDirectoryName(Path) is { } dir && DataFolder.LeftBeside(dir) is { } old
        ? new RunLedger(System.IO.Path.Combine(old, System.IO.Path.GetFileName(Path))) : null;

    static List<LedgerEntry> Missing(List<LedgerEntry> own, List<LedgerEntry> others)
    {
        if (others.Count == 0) return others;
        var have = own.Select(e => RunJson.Serialize(e)).ToHashSet(StringComparer.Ordinal);
        return others.Where(e => have.Add(RunJson.Serialize(e))).ToList();
    }

    /// <summary>
    /// Copies the rows an old copy of the app recorded after the rename into this ledger, unchanged, so they still count
    /// as sent when the old folder is deleted. Called at start, and only while it can hold the run lock: a run in another window
    /// writes this file too. Not doing it loses nothing, <see cref="ReadAll"/> reads both and the next start tries again.
    /// </summary>
    public OpResult TakeOverOld()
    {
        if (Old() is not { } old) return OpResult.Success;
        var others = old.ReadOwn().Items;
        if (Missing(ReadOwn().Items, others).Count == 0) return OpResult.Success;
        var store = new RunStore(System.IO.Path.GetDirectoryName(Path)!);
        var held = store.AcquireActiveLock(store.NewRunId(DateTime.UtcNow));
        if (!held.Ok) return OpResult.Fail(held.Error!);
        using var _ = held.Value!;
        var missing = Missing(ReadOwn().Items, others);   // again, now that nobody else writes
        return missing.Count == 0 ? OpResult.Success : Write(string.Concat(missing.Select(e => RunJson.Serialize(e) + "\n")));
    }

    LoadAllResult<LedgerEntry> ReadOwn()
    {
        var res = new LoadAllResult<LedgerEntry>();
        if (Directory.Exists(Path))
        {
            // File.Exists is false for a directory: without this an unusable ledger would look empty.
            res.Errors.Add($"The ledger path {Path} is a folder, not a file.");
            return res;
        }
        if (!File.Exists(Path)) return res;
        string text;
        try
        {
            lock (FileGate)
            {
                using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                text = Encoding.UTF8.GetString(ms.ToArray());
            }
        }
        catch (Exception ex)
        {
            res.Errors.Add($"Could not read the ledger {Path}: {ex.Message}");
            return res;
        }
        var lines = text.Split('\n');
        int last = -1;
        for (int i = lines.Length - 1; i >= 0; i--) if (lines[i].Trim().Length > 0) { last = i; break; }
        bool terminated = text.EndsWith('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i].TrimEnd('\r');
            if (l.Trim().Length == 0) continue;
            LedgerEntry? e = null;
            try { e = RunJson.Deserialize<LedgerEntry>(l); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }
            if (e is not null && !string.IsNullOrEmpty(e.Host) && !string.IsNullOrEmpty(e.RowHash)) { res.Items.Add(e); continue; }
            if (i == last && !terminated) continue; // torn last line (crash mid-append)
            res.Errors.Add($"Ledger line {i + 1} is not a valid entry (file damaged?).");
        }
        return res;
    }

    /// <summary>
    /// Earliest entry that reached Success/AlreadyExists for host (case-insensitive) + template hash whose keyHash
    /// matches (when non-null) OR whose rowHash matches. Preflight applies the same rule (<see cref="Classify"/>).
    /// Deliberately conservative (skips more rows, never fewer): an identical row hash also matches when a key hash is
    /// given (the very same row was sent before, whatever key columns were chosen then).
    /// </summary>
    public LedgerEntry? FindSent(string host, string requestTemplateHash, string? keyHash, string rowHash) =>
        Classify(ReadAll().Items, host, requestTemplateHash, keyHash, rowHash) is { Kind: LedgerVerdictKind.SentOk } v ? v.Entry : null;

    /// <summary>
    /// What the ledger says about a row (same matching rule as <see cref="FindSent"/>):
    /// <see cref="LedgerVerdictKind.SentOk"/> when any matching attempt reached Success/AlreadyExists (earliest wins);
    /// else <see cref="LedgerVerdictKind.Uncertain"/> when, for some run's attempts at that row, any attempt ended
    /// <see cref="Outcome.Unknown"/> or has a <see cref="Outcome.Sending"/> marker with no final line (a crash or a
    /// lost result). A later Failed/NotSent attempt never clears that: it says nothing about whether the earlier
    /// request was applied. Else null (never sent, or every attempt ended Failed/NotSent with nothing open).
    /// Entries of <paramref name="excludeRunId"/> are ignored. Entries with HashVersion 0 were hashed with NFC
    /// normalization: they are matched against <paramref name="legacyKeyHash"/>/<paramref name="legacyRowHash"/> when given.
    /// <paramref name="earlierRowHashes"/> are other hashes of the same row (<see cref="SendOnce.RowHashes"/>): they match every entry.
    /// </summary>
    public static LedgerVerdict? Classify(IEnumerable<LedgerEntry> entries, string? host, string? requestTemplateHash,
        string? keyHash, string rowHash, string? excludeRunId = null, string? legacyKeyHash = null, string? legacyRowHash = null, IReadOnlyList<string>? earlierRowHashes = null)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrEmpty(requestTemplateHash)) return null;
        var h = HostName.Normalize(host);
        bool Matches(LedgerEntry e)
        {
            bool legacy = e.HashVersion == 0;
            var kh = legacy ? legacyKeyHash ?? keyHash : keyHash;
            var rh = legacy ? legacyRowHash ?? rowHash : rowHash;
            return (kh is not null && string.Equals(e.KeyHash, kh, StringComparison.OrdinalIgnoreCase))
                   || string.Equals(e.RowHash, rh, StringComparison.OrdinalIgnoreCase)
                   || earlierRowHashes?.Contains(e.RowHash, StringComparer.OrdinalIgnoreCase) == true;
        }
        var matches = entries
            .Where(e => e is not null
                        && (excludeRunId is null || !string.Equals(e.RunId, excludeRunId, StringComparison.Ordinal))
                        && HostName.Normalize(e.Host) == h
                        && string.Equals(e.RequestTemplateHash, requestTemplateHash, StringComparison.OrdinalIgnoreCase)
                        && Matches(e))
            .ToList(); // file order
        return Verdict(matches);
    }

    /// <summary>
    /// The verdict for the matching entries of one row, in file order (shared by <see cref="Classify"/> and
    /// <see cref="LedgerIndex.Classify"/>, so both apply exactly the same rule).
    /// </summary>
    internal static LedgerVerdict? Verdict(List<LedgerEntry> matches)
    {
        if (matches.Count == 0) return null;
        var ok = matches.Where(e => e.Outcome is Outcome.Success or Outcome.AlreadyExists).OrderBy(e => e.At).FirstOrDefault();
        if (ok is not null) return new LedgerVerdict(LedgerVerdictKind.SentOk, ok);

        LedgerEntry? earliest = null;
        foreach (var g in matches.GroupBy(e => (e.RunId, e.Row)))
        {
            LedgerEntry? unsure = null;
            var open = new Dictionary<int, LedgerEntry>();
            foreach (var e in g)
            {
                switch (e.Outcome)
                {
                    case Outcome.Sending:
                        open[e.Attempt] = e;
                        break;
                    case Outcome.Unknown:
                        open.Remove(e.Attempt);
                        unsure ??= e;
                        break;
                    case Outcome.Failed or Outcome.NotSent or Outcome.Skipped:
                        open.Remove(e.Attempt); // closes only its own attempt
                        break;
                    default:
                        unsure ??= e; // unexpected outcome: not proof of anything
                        break;
                }
            }
            var first = new[] { unsure }.Concat(open.Values).Where(x => x is not null).OrderBy(x => x!.At).FirstOrDefault();
            if (first is not null && (earliest is null || first.At < earliest.At)) earliest = first;
        }
        return earliest is null ? null : new LedgerVerdict(LedgerVerdictKind.Uncertain, earliest);
    }

    /// <summary>Entries for the same data file hash and host (earlier runs of the same file).</summary>
    public List<LedgerEntry> FindByFile(string host, string fileSha256)
    {
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(fileSha256)) return new();
        return ReadAll().Items
            .Where(e => HostName.Same(e.Host, host)
                        && string.Equals(e.FileSha256, fileSha256, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.At)
            .ToList();
    }
}

/// <summary>
/// The ledger grouped once by host and request template hash and indexed by key hash and row hash, so preflight can
/// classify every data row without scanning the whole ledger once per row. <see cref="Classify"/> gives exactly the
/// result of <see cref="RunLedger.Classify"/> on the same entries: it only narrows the entries down to the ones that
/// can match (same host, template and a matching key or row hash, current or legacy) and keeps them in file order.
/// </summary>
public sealed class LedgerIndex
{
    sealed class Group
    {
        public readonly Dictionary<string, List<int>> CurrentKey = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<int>> CurrentRow = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<int>> LegacyKey = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<int>> LegacyRow = new(StringComparer.OrdinalIgnoreCase);
    }

    readonly List<LedgerEntry> _entries;
    readonly Dictionary<string, Dictionary<string, Group>> _groups = new(StringComparer.OrdinalIgnoreCase);

    public LedgerIndex(IEnumerable<LedgerEntry> entries)
    {
        _entries = entries.ToList();
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            // RunLedger.Classify compares host and template with string.Equals: a null never matches a real value.
            if (e is null || e.Host is null || e.RequestTemplateHash is null) continue;
            var host = HostName.Normalize(e.Host);   // older versions wrote other spellings
            if (!_groups.TryGetValue(host, out var byTemplate)) _groups[host] = byTemplate = new(StringComparer.OrdinalIgnoreCase);
            if (!byTemplate.TryGetValue(e.RequestTemplateHash, out var g)) byTemplate[e.RequestTemplateHash] = g = new Group();
            bool legacy = e.HashVersion == 0;
            if (e.KeyHash is not null) Add(legacy ? g.LegacyKey : g.CurrentKey, e.KeyHash, i);
            if (e.RowHash is not null) Add(legacy ? g.LegacyRow : g.CurrentRow, e.RowHash, i);
        }
    }

    static void Add(Dictionary<string, List<int>> d, string key, int i)
    {
        if (!d.TryGetValue(key, out var l)) d[key] = l = new List<int>();
        l.Add(i);
    }

    public int Count => _entries.Count;

    /// <summary>Same arguments and result as <see cref="RunLedger.Classify"/>.</summary>
    public LedgerVerdict? Classify(string? host, string? requestTemplateHash, string? keyHash, string rowHash,
        string? excludeRunId = null, string? legacyKeyHash = null, string? legacyRowHash = null, IReadOnlyList<string>? earlierRowHashes = null)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrEmpty(requestTemplateHash)) return null;
        if (!_groups.TryGetValue(HostName.Normalize(host), out var byTemplate) || !byTemplate.TryGetValue(requestTemplateHash, out var g)) return null;
        var hits = new SortedSet<int>();
        void Take(Dictionary<string, List<int>> d, string? key)
        {
            if (key is not null && d.TryGetValue(key, out var l)) hits.UnionWith(l);
        }
        // the matching rule of RunLedger.Classify: legacy entries (HashVersion 0) use the legacy hashes when given
        Take(g.CurrentKey, keyHash);
        Take(g.CurrentRow, rowHash);
        Take(g.LegacyKey, legacyKeyHash ?? keyHash);
        Take(g.LegacyRow, legacyRowHash ?? rowHash);
        foreach (var h in earlierRowHashes ?? []) { Take(g.CurrentRow, h); Take(g.LegacyRow, h); }
        var matches = new List<LedgerEntry>(hits.Count);
        foreach (var i in hits)   // ascending index = file order
        {
            var e = _entries[i];
            if (excludeRunId is null || !string.Equals(e.RunId, excludeRunId, StringComparison.Ordinal)) matches.Add(e);
        }
        return RunLedger.Verdict(matches);
    }
}

