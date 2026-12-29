using System.Text;
using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: run. Spec sections 0.6 and 5.

/// <summary>runs/&lt;runId&gt;/journal.jsonl: one RunJson.Options record per line, each fsynced on Append.</summary>
public sealed class RunJournal : IRunJournal
{
    /// <summary>Reason given to a row whose sending record has no done record (spec 0.6).</summary>
    public const string NoResultReason = "sending recorded, no result: check the server";

    FileStream? _fs;
    readonly object _gate = new();
    string _path = "";
    // Once a write or flush failed the file may hold a partial line: refuse every later append.
    Exception? _broken;

    RunJournal() { }

    /// <summary>Creates a new journal; throws IOException when the file exists.</summary>
    public static RunJournal Create(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var dir = System.IO.Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        return new RunJournal { _fs = fs, _path = full };
    }

    /// <summary>
    /// Opens an existing journal for appending. A torn last line (crash mid-write) is handled first so new records parse:
    /// when the unterminated tail is still a complete record it is terminated with a newline; otherwise the partial
    /// bytes are moved to "journal.jsonl.torn-&lt;utc&gt;" next to the journal (kept, never deleted) and cut from the
    /// journal. A torn record was never acknowledged as durable, so the engine never acted on it: a torn "sending" was
    /// never sent, and a torn "done" leaves its row as "sending without done" = Unknown (the safe reading).
    /// </summary>
    public static RunJournal OpenForAppend(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("Journal not found.", full);
        var fs = new FileStream(full, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            long len = fs.Length;
            if (len > 0)
            {
                // Find the start of the last line.
                long lastNl = -1;
                var buf = new byte[4096];
                long pos = len;
                while (pos > 0 && lastNl < 0)
                {
                    int n = (int)Math.Min(buf.Length, pos);
                    pos -= n;
                    fs.Position = pos;
                    fs.ReadExactly(buf, 0, n);
                    for (int i = n - 1; i >= 0; i--) if (buf[i] == (byte)'\n') { lastNl = pos + i; break; }
                }
                long tailStart = lastNl + 1;
                if (tailStart < len)
                {
                    var tail = new byte[len - tailStart];
                    fs.Position = tailStart;
                    fs.ReadExactly(tail, 0, tail.Length);
                    var text = Encoding.UTF8.GetString(tail).TrimEnd('\r');
                    if (Deserialize(text) is not null)
                    {
                        fs.Position = len;
                        fs.WriteByte((byte)'\n');
                    }
                    else
                    {
                        var side = full + ".torn-" + SideFile.Stamp();
                        File.WriteAllBytes(side, tail);
                        fs.SetLength(tailStart);
                    }
                    AtomicFile.FullFlush(fs);
                }
            }
            fs.Position = fs.Length;
            return new RunJournal { _fs = fs, _path = full };
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public string Path => _path;

    /// <summary>Serializes one line, writes, AtomicFile.FullFlush. Throws when not durable.</summary>
    public void Append(JournalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var bytes = Encoding.UTF8.GetBytes(Serialize(record) + "\n");
        lock (_gate)
        {
            if (_fs is null) throw new ObjectDisposedException(nameof(RunJournal), "The journal is closed.");
            if (_broken is not null) throw new IOException("An earlier journal write failed; no more records are accepted.", _broken);
            try
            {
                _fs.Write(bytes, 0, bytes.Length);
                AtomicFile.FullFlush(_fs);
            }
            catch (Exception ex)
            {
                _broken = ex;
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _fs?.Dispose();
            _fs = null;
        }
    }

    /// <summary>Reads all records; a torn/unparseable last line sets TornTail; other bad lines go to Errors. Never throws for content.</summary>
    public static JournalReadResult Read(string path)
    {
        var res = new JournalReadResult();
        byte[] bytes;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            bytes = ms.ToArray();
        }
        catch (Exception ex)
        {
            res.Errors.Add($"Could not read journal {path}: {ex.Message}");
            return res;
        }

        var text = Encoding.UTF8.GetString(bytes);
        var lines = text.Split('\n');
        // Index of the last non-blank line: only that one may be torn.
        int last = -1;
        for (int i = lines.Length - 1; i >= 0; i--) if (lines[i].Trim().Length > 0) { last = i; break; }
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Trim().Length == 0) continue;
            var rec = Deserialize(line);
            if (rec is not null) { res.Records.Add(rec); continue; }
            if (i == last) res.TornTail = true;
            else res.Errors.Add($"Journal line {i + 1} is not a valid record (file damaged?).");
        }
        return res;
    }

    /// <summary>
    /// Rebuilds the state: rows from header (PlannedRows Pending, Skipped with reasons, every other data row Skipped
    /// "excluded"); sending -> Sending; done -> outcome; a sending without a later done for the same row+attempt = Unknown
    /// ("sending recorded, no result: check the server"); resend/pause/resume/stop/finish applied; records after finish
    /// (resends) are allowed. Status: Finished when finish present (later records still applied), else Interrupted.
    /// </summary>
    public static RunState Replay(IReadOnlyList<JournalRecord> records)
    {
        var st = new RunState { Status = RunStatus.Interrupted };
        if (records.Count == 0 || records[0] is not HeaderRecord header)
        {
            st.Errors.Add("The journal does not start with a header record.");
            return st;
        }
        st.Header = header;
        st.RunId = header.Plan.RunId;
        st.StartedAt = header.At;

        var rows = new SortedDictionary<int, RowState>();
        foreach (var r in header.Plan.PlannedRows) rows[r] = new RowState { Row = r, State = Outcome.Pending };
        foreach (var s in header.Plan.Skipped)
            if (!rows.ContainsKey(s.Row)) rows[s.Row] = new RowState { Row = s.Row, State = Outcome.Skipped, SkipReason = s.Reason };

        var open = new HashSet<(int Row, int Attempt)>();
        var openAt = new Dictionary<(int, int), (DateTime At, string Hash)>();
        var resendPending = new Dictionary<int, ResendRecord>();
        var resendAttempts = new HashSet<(int, int)>();
        var sentRows = new HashSet<int>();

        RowState RowFor(int n)
        {
            if (!rows.TryGetValue(n, out var rs))
            {
                rs = new RowState { Row = n, State = Outcome.Skipped, SkipReason = "excluded" };
                rows[n] = rs;
            }
            return rs;
        }

        for (int i = 1; i < records.Count; i++)
        {
            switch (records[i])
            {
                case HeaderRecord:
                    st.Errors.Add($"Unexpected second header record (record {i + 1}); ignored.");
                    break;
                case SendingRecord s:
                {
                    var rs = RowFor(s.Row);
                    bool resend = resendPending.Remove(s.Row, out var edited);
                    if (resend) resendAttempts.Add((s.Row, s.Attempt));
                    else if (sentRows.Add(s.Row)) st.SentCount++;
                    if (s.Attempt >= rs.Attempts)
                    {
                        rs.Attempts = s.Attempt;
                        rs.State = Outcome.Sending;
                        rs.RequestHash = s.RequestHash;
                        rs.At = s.At;
                        rs.SentEdit = resend ? SentEdit.OfResend(edited!.EditedBodyHash, edited.HeadersEdited)
                            : header.Plan.RowOverrideHashes.TryGetValue(s.Row, out var h) ? new SentEdit { OverrideHash = h } : null;
                    }
                    if (rs.Dynamic.Count == 0 && s.Dynamic.Count > 0) rs.Dynamic = new Dictionary<string, string>(s.Dynamic);
                    open.Add((s.Row, s.Attempt));
                    openAt[(s.Row, s.Attempt)] = (s.At, s.RequestHash);
                    break;
                }
                case DoneRecord d:
                {
                    var rs = RowFor(d.Row);
                    open.Remove((d.Row, d.Attempt));
                    openAt.TryGetValue((d.Row, d.Attempt), out var sent);
                    rs.History.Add(new AttemptInfo
                    {
                        Attempt = d.Attempt, Outcome = d.Outcome, Status = d.Status, Reason = d.Reason, Ms = d.Ms,
                        RequestHash = sent.Hash, At = d.At, Resend = resendAttempts.Contains((d.Row, d.Attempt)),
                    });
                    if (d.Attempt >= rs.Attempts)
                    {
                        rs.Attempts = d.Attempt;
                        rs.State = d.Outcome;
                        rs.Status = d.Status;
                        rs.Reason = d.Reason;
                        rs.Ms = d.Ms;
                        rs.CreatedId = d.CreatedId;
                        rs.At = d.At;
                        rs.ResponseSnippet = d.ResponseSnippet;
                        if (!resendAttempts.Contains((d.Row, d.Attempt)))
                        {
                            if (d.Outcome is Outcome.Failed or Outcome.Unknown or Outcome.NotSent) st.ConsecutiveFailures++;
                            else if (d.Outcome is Outcome.Success or Outcome.AlreadyExists) st.ConsecutiveFailures = 0;
                        }
                    }
                    break;
                }
                case ResendRecord r:
                    RowFor(r.Row);
                    resendPending[r.Row] = r;
                    break;
                case PauseRecord p:
                    st.Status = p.Reason == PauseReason.TestRows ? RunStatus.AwaitingContinue : RunStatus.Paused;
                    st.PauseReason = p.Reason;
                    st.Message = p.Message;
                    break;
                case ResumeRecord:
                    st.Status = RunStatus.Running;
                    st.PauseReason = null;
                    st.Message = null;
                    break;
                case StopRecord s:
                    st.Status = RunStatus.Stopped;
                    st.StopReason = s.Reason;
                    st.Message = s.Message;
                    st.EndedAt = s.At;
                    break;
                case FinishRecord f:
                    st.Finished = true;
                    st.EndedAt = f.At;
                    break;
            }
        }

        // Sending without done: the request may have reached the server. Never assume it did not.
        foreach (var (row, attempt) in open)
        {
            var rs = RowFor(row);
            var at = openAt[(row, attempt)];
            rs.History.Add(new AttemptInfo
            {
                Attempt = attempt, Outcome = Outcome.Unknown, Reason = NoResultReason, RequestHash = at.Hash, At = at.At,
                Resend = resendAttempts.Contains((row, attempt)),
            });
            if (attempt >= rs.Attempts)
            {
                rs.State = Outcome.Unknown;
                rs.Reason = NoResultReason;
                rs.Status = null;
            }
        }
        foreach (var rs in rows.Values) rs.History.Sort((a, b) => a.Attempt.CompareTo(b.Attempt));

        st.Rows = rows.Values.ToList();
        st.Status = st.Finished ? RunStatus.Finished : RunStatus.Interrupted;
        return st;
    }

    public static string Serialize(JournalRecord record) => RunJson.Serialize(record);

    /// <summary>Null when the line is not a valid record.</summary>
    public static JournalRecord? Deserialize(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try { return RunJson.Deserialize<JournalRecord>(line); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
