using System.Runtime.CompilerServices;
using System.Text;

[assembly: InternalsVisibleTo("TrafficScope.Tests")]

namespace TrafficScope.Core.Runner;

// Owner group: run. Spec sections 0.4-0.7 and 6.

/// <summary>
/// The render/check/evaluate steps the engine needs. Production uses <see cref="DefaultRunPipeline"/> (RequestPreparer,
/// Preflight, SuccessRuleEvaluator); tests substitute fakes. It never sends anything.
/// </summary>
internal interface IRunPipeline
{
    PreflightReport Check(RunPlan plan);
    PreparedRequest PrepareRow(RunPlan plan, DataRow row, IReadOnlyDictionary<string, string>? dynamicValues, RowOverride? edit);
    RuleEvaluation Evaluate(SendResult result, SuccessRule rule, string method, DateTime nowUtc);
}

internal sealed class DefaultRunPipeline : IRunPipeline
{
    readonly RunnerServices _services;
    RequestPreparer? _preparer;
    readonly ISecretStore _secrets;
    /// <param name="secrets">The secrets of the run; null = as they are saved now.</param>
    public DefaultRunPipeline(RunnerServices services, ISecretStore? secrets = null) { _services = services; _secrets = secrets ?? services.Secrets; }
    RequestPreparer Preparer => _preparer ??= new RequestPreparer(_secrets, _services.Clock);
    public PreflightReport Check(RunPlan plan) => new Preflight(Preparer, _services.Ledger).Check(plan, keepRequests: true);
    public PreparedRequest PrepareRow(RunPlan plan, DataRow row, IReadOnlyDictionary<string, string>? dynamicValues, RowOverride? edit)
        => Preparer.PrepareRow(plan, row, dynamicValues, edit);
    public RuleEvaluation Evaluate(SendResult result, SuccessRule rule, string method, DateTime nowUtc)
        => SuccessRuleEvaluator.Evaluate(result, rule, method, nowUtc);
}

/// <summary>Sequential, one-row-at-a-time runner. Thread-safe control methods; all state changes journaled.</summary>
public sealed class RunEngine
{
    /// <summary>Largest stored response snippet in bytes (spec 5).</summary>
    public const int SnippetBytes = 4096;

    readonly RunPlan _plan;
    readonly RunnerServices _svc;
    readonly IRunPipeline _pipe;
    readonly object _gate = new();
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly Dictionary<int, RowOverride> _edits;

    RunState _state = new();
    string? _runId;
    PreflightReport? _lastPreflight;
    bool _started, _reopened;
    HeaderRecord? _header;
    string _host = "";
    /// <summary>Scheme, host and port this run sends to; null when the record does not tell (then <see cref="AddressProblem"/> decides).</summary>
    string? _origin;
    readonly RunSecrets _secrets;
    bool _isProduction;
    SuccessRule _rule;
    string _templateHash = "";
    IRunJournal? _journal;
    RunLock? _lock;

    bool _stopRequested, _aborted, _pauseRequested, _resumeRequested;
    TaskCompletionSource? _wake;
    CancellationTokenSource? _sendCts, _delayCts;

    public RunEngine(RunPlan plan, RunnerServices services) : this(plan, services, null) { }

    /// <summary>Test hook: wraps every journal the engine opens (fault injection).</summary>
    internal Func<IRunJournal, IRunJournal>? WrapJournal { get; set; }
    IRunJournal Wrap(IRunJournal j) => WrapJournal is { } w ? w(j) : j;

    internal RunEngine(RunPlan plan, RunnerServices services, IRunPipeline? pipeline)
    {
        ArgumentNullException.ThrowIfNull(plan);
        // Frozen copy: the caller (an editor) may keep changing its plan objects; every row of this run is rendered
        // from what was checked and confirmed at start, never from the live objects.
        _plan = Freeze(plan);
        _svc = services ?? throw new ArgumentNullException(nameof(services));
        _secrets = new RunSecrets(services.Secrets);
        _pipe = pipeline ?? new DefaultRunPipeline(services, _secrets);
        _rule = RunJson.Clone(_plan.EffectiveRule());
        _edits = _plan.RowOverrides.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>Deep copy of a plan (collection, environment, variables, data rows, overrides, options).</summary>
    internal static RunPlan Freeze(RunPlan p) => new()
    {
        Collection = RunJson.Clone(p.Collection ?? new RunCollection()), RequestId = p.RequestId,
        Environment = p.Environment is null ? null : RunJson.Clone(p.Environment),
        Globals = (p.Globals ?? new()).Select(v => RunJson.Clone(v)).ToList(),
        DataFile = CloneData(p.DataFile ?? new DataFile()),
        Mapping = (p.Mapping ?? new()).Select(m => RunJson.Clone(m)).ToList(),
        RowsIncluded = p.RowsIncluded?.ToList(), ExcludedReasons = new(p.ExcludedReasons ?? new()), IncludeAlreadySent = (p.IncludeAlreadySent ?? new()).ToList(),
        SuccessRule = p.SuccessRule is null ? null : RunJson.Clone(p.SuccessRule),
        DelayMs = p.DelayMs, StopAfterConsecutiveFailures = p.StopAfterConsecutiveFailures, StopOnAuthFailure = p.StopOnAuthFailure,
        TestFirstRows = p.TestFirstRows, TestFirstRowsAcknowledged = p.TestFirstRowsAcknowledged, ConfirmationText = p.ConfirmationText,
        SendOptions = RunJson.Clone(p.SendOptions ?? new SendOptions()), BusinessKeyColumns = (p.BusinessKeyColumns ?? new()).ToList(),
        ParentRunId = p.ParentRunId, RetryNotSent = p.RetryNotSent, MaxNotSentRetries = p.MaxNotSentRetries,
        AcknowledgeUnsupportedScripts = p.AcknowledgeUnsupportedScripts,
        RowOverrides = (p.RowOverrides ?? new()).ToDictionary(kv => kv.Key, kv => RunJson.Clone(kv.Value)), EarlierRowEdits = new(p.EarlierRowEdits ?? new()),
    };

    static DataFile CloneData(DataFile d)
    {
        var c = new DataFile
        {
            FileName = d.FileName, Sha256 = d.Sha256, Format = d.Format, Delimiter = d.Delimiter, Columns = d.Columns.ToList(),
            Warnings = d.Warnings.ToList(), Errors = d.Errors.ToList(), RawBytes = d.RawBytes?.ToArray(),
        };
        foreach (var r in d.Rows)
        {
            if (r is null) continue;
            c.Rows.Add(new DataRow
            {
                Number = r.Number, Line = r.Line, Cells = r.Cells.ToArray(), Kinds = r.Kinds?.ToArray(), Errors = r.Errors.ToList(),
                Columns = r.Columns.Count == 0 || ReferenceEquals(r.Columns, d.Columns) || r.Columns.SequenceEqual(d.Columns, StringComparer.Ordinal)
                    ? c.Columns : r.Columns.ToArray(),
            });
        }
        return c;
    }

    /// <summary>True when both files have the same columns and the same rows (numbers, cells, kinds, errors).</summary>
    internal static bool SameRows(DataFile a, DataFile b, out string? difference)
    {
        difference = null;
        if (!a.Columns.SequenceEqual(b.Columns, StringComparer.Ordinal)) { difference = "the columns differ"; return false; }
        var rb = b.Rows.ToDictionary(r => r.Number);
        if (a.Rows.Count != b.Rows.Count) { difference = "the number of rows differs"; return false; }
        foreach (var r in a.Rows)
        {
            if (!rb.TryGetValue(r.Number, out var o)) { difference = $"row {r.Number} is missing"; return false; }
            var ca = r.Columns.Count > 0 ? r.Columns : a.Columns;
            var cb = o.Columns.Count > 0 ? o.Columns : b.Columns;
            if (!r.Cells.SequenceEqual(o.Cells, StringComparer.Ordinal) || !ca.SequenceEqual(cb, StringComparer.Ordinal)
                || !(r.Kinds ?? []).SequenceEqual(o.Kinds ?? []) || !r.Errors.SequenceEqual(o.Errors, StringComparer.Ordinal))
            { difference = $"row {r.Number} differs"; return false; }
        }
        return true;
    }

    /// <summary>
    /// Reopens an unfinished run (append to its journal). Refuses when plan.DataFile.Sha256 differs from the header, or
    /// the request template hash or the server address (scheme, host, port, base path) differ. Rows keep their journaled states; Unknown rows are never resent
    /// automatically. Status Interrupted until StartAsync.
    /// </summary>
    public static OpResult<RunEngine> Reopen(string runId, RunPlan plan, RunnerServices services) => Reopen(runId, plan, services, null);

    internal static OpResult<RunEngine> Reopen(string runId, RunPlan plan, RunnerServices services, IRunPipeline? pipeline)
    {
        try
        {
            var path = services.Store.JournalPath(runId);
            if (!File.Exists(path)) return OpResult<RunEngine>.Fail($"Run {runId} has no journal.");
            var read = RunJournal.Read(path);
            if (read.Errors.Count > 0)
                return OpResult<RunEngine>.Fail($"The journal of run {runId} is damaged ({string.Join(" ", read.Errors)}). " +
                                                "A damaged line could hide a row that was sent, so the run cannot be continued.");
            if (read.Records.Count == 0 || read.Records[0] is not HeaderRecord header)
                return OpResult<RunEngine>.Fail($"The journal of run {runId} has no header.");
            var h = header.Plan;
            if (!string.Equals(plan.DataFile.Sha256, h.DataFileSha256, StringComparison.OrdinalIgnoreCase))
                return OpResult<RunEngine>.Fail($"The data file changed since run {runId} started (SHA-256 differs). Refusing to resume; start a new run.");
            // The hash string alone is not proof: the rows actually sent must be the rows of the run's snapshot.
            var snap = services.Store.LoadDataSnapshot(runId);
            if (!snap.Ok) return OpResult<RunEngine>.Fail($"The data snapshot of run {runId} cannot be verified ({snap.Error}). Refusing to resume.");
            if (!SameRows(snap.Value!, plan.DataFile, out var diff))
                return OpResult<RunEngine>.Fail($"The data rows given do not match the data file of run {runId} ({diff}). Refusing to resume; start a new run.");
            if (plan.Request is not { } req)
                return OpResult<RunEngine>.Fail("The plan's request is not in the collection.");
            if (plan.RequestId != h.RequestId || !string.Equals(Hashing.TemplateHash(req), h.RequestTemplateHash, StringComparison.Ordinal))
                return OpResult<RunEngine>.Fail($"The request (method or URL template) changed since run {runId} started. Refusing to resume.");
            if (services.Store.ReadActiveLock() is { Stale: false } active && active.RunId == runId)
                return OpResult<RunEngine>.Fail($"Run {runId} is active in process {active.Pid}.");

            var engine = new RunEngine(plan, services, pipeline)
            {
                _reopened = true, _runId = runId, _header = header, _host = HostName.Normalize(h.Host), _origin = (h.Target ?? RunAddress.Of(h)).Origin, _isProduction = h.IsProduction,
                _rule = RunJson.Clone(h.Rule), _templateHash = h.RequestTemplateHash,
            };
            var st = RunJournal.Replay(read.Records);
            if (st.Header is null) return OpResult<RunEngine>.Fail(string.Join(" ", st.Errors));
            st.Status = st.Finished ? RunStatus.Finished : RunStatus.Interrupted;
            engine._state = st;

            PreflightReport report;
            try { report = engine._pipe.Check(plan); }
            catch (Exception ex) { return OpResult<RunEngine>.Fail($"Preflight failed: {ex.Message}"); }
            Preflight.JudgeSameRequests(report, st.Header.Plan.PlannedRows.Where(r => st.Get(r)?.State == Outcome.Pending).ToHashSet(), LostEdits(h, plan));
            engine._lastPreflight = report;
            if (engine.AddressProblem(AnyUri(report)) is { } elsewhere) return OpResult<RunEngine>.Fail(elsewhere);
            return OpResult<RunEngine>.Success(engine);
        }
        catch (Exception ex)
        {
            return OpResult<RunEngine>.Fail($"Could not reopen run {runId}: {ex.Message}");
        }
    }

    // ───────────────────────── Server address and secrets ─────────────────────────

    /// <summary>The server this run sends to, for <see cref="RunPlan.ConfirmationFor"/> and <see cref="RunAddress.Display"/>.</summary>
    public string Server { get { lock (_gate) return _origin ?? _host; } }

    /// <summary>The address of a row to send, else of any row that could be rendered. All rows have the same scheme, host and port: no data column can set them.</summary>
    static Uri? AnyUri(PreflightReport report) =>
        (report.Rows.FirstOrDefault(r => r is { Status: RowCheckStatus.Ready, Request.Uri: not null }) ?? report.Rows.FirstOrDefault(r => r.Request?.Uri is not null))?.Request!.Uri;
    static string? OriginOf(PreflightReport report) => report.Origin ?? (report.Host is not null && AnyUri(report) is { } u ? RunAddress.OriginOf(u) : null);

    /// <summary>
    /// For a run that was reopened: why its rows would not go to the server the run was started for, else null. Scheme, host,
    /// port, the path and what comes after the "?" have to be the same, without the values of the row: "?db=" can choose
    /// another database on the same server. When a part of the address is a secret value, only the hash of a row that was
    /// sent can prove it; without that proof nothing is sent.
    /// </summary>
    string? AddressProblem(Uri? now)
    {
        if (!_reopened || _header is null || now is null) return null;   // never reopened: the frozen plan and secrets are the ones that were checked
        const string instead = " Start a new run with the same file: rows that were sent OK, or got no clear answer, are left out.";
        var was = _header.Plan.Target ?? RunAddress.Of(_header.Plan);
        var plan = RunAddress.Of(_plan);
        var origin = RunAddress.OriginOf(now);
        var hidden = was.HasSecretPart || plan.HasSecretPart;
        if ((was.Origin is { } o ? o != origin : HostName.Of(now) != _host) || was.Path != plan.Path)
            return hidden ? $"The server address was changed since this run started. This run was sent to {RunAddress.Display(was.Origin ?? _host)}." + instead
                : $"The server address was changed since this run started. It was {was}, and now it is {origin + plan.Path}." + instead;
        var recorded = RunAddress.Of(_header.Plan);   // from the variables in the record, so also for a run of an older version
        if (recorded.Query != plan.Query)
            return $"A value after the \"?\" in the address was changed since this run started: {RunAddress.QueryChange(recorded, plan)}." + instead;
        hidden |= recorded.HasSecretQuery || plan.HasSecretQuery;
        if ((was.Origin is null || hidden) && !LastSentIsSame())
            return "A part of the address is a secret value, and it cannot be proven that it is still the same as when this run started." + instead;
        lock (_gate) _origin ??= origin;
        return null;
    }

    /// <summary>Renders the row that was sent last again, with its own generated values and without an edit. Null when no row can be compared.</summary>
    (RowState Sent, PreparedRequest Now)? LastSentAgain()
    {
        RowState? last;
        lock (_gate)
            last = _state.Rows.Where(r => r is { Attempts: > 0, SentEdit: null, RequestHash.Length: > 0 }).MaxBy(r => r.At) is { } r ? RunJson.Clone(r) : null;
        if (last is null || _plan.DataFile.Row(last.Row) is not { } data) return null;
        try { return (last, _pipe.PrepareRow(_plan, data, last.Dynamic.Count > 0 ? last.Dynamic : null, new RowOverride())); }
        catch { return null; }
    }

    bool LastSentIsSame() => LastSentAgain() is { } x && x.Now.RequestHash == x.Sent.RequestHash;

    /// <summary>
    /// Are the secret values the ones the last row of this run was sent with? Found out from the hash of that whole request,
    /// which is in the run record anyway; nothing about a secret alone is ever written down. Renders one row; sends nothing.
    /// </summary>
    public SecretCheck CheckSecrets()
    {
        var last = LastSentAgain();
        if (last is { } l && l.Now.RequestHash == l.Sent.RequestHash) return SecretCheck.Same;
        PreparedRequest? now = last?.Now;
        if (now is null)
            try { now = _plan.DataFile.Rows.Count > 0 ? _pipe.PrepareRow(_plan, _plan.DataFile.Rows[0], null, null) : null; }
            catch { return SecretCheck.CannotTell; }
        if (now is { CanSend: true, SecretValues.Count: 0 }) return SecretCheck.NoSecrets;
        if (last is null || now is not { CanSend: true } || _header is not { } header) return SecretCheck.CannotTell;
        // the hash differs: only when nothing else was changed, it must be a secret
        var was = header.Plan;
        var plan = RunPlanSnapshot.Create(_plan, was.RunId, was.Host, was.IsProduction, [], [], was.CreatedAt);
        static string Text(RunPlanSnapshot p) => string.Join("\n", RunJson.Serialize(p.RequestTemplate.Headers), RunJson.Serialize(p.RequestTemplate.Body), RunJson.Serialize(p.Auth),
            RunJson.Serialize(p.Globals), RunJson.Serialize(p.CollectionVariables), RunJson.Serialize(p.EnvironmentVariables), RunJson.Serialize(p.Mapping));
        return Text(was) == Text(plan) ? SecretCheck.Changed : SecretCheck.CannotTell;
    }

    /// <summary>A secret value was saved after this run started. The run goes on with the values it was started with. Reads the secret store.</summary>
    public bool SecretsChanged() => _secrets.Changed();

    /// <summary>A copy of the frozen plan this run renders from (changing it does not change the run).</summary>
    public RunPlan Plan => Freeze(_plan);
    public string? RunId { get { lock (_gate) return _runId; } }
    public RunStatus Status { get { lock (_gate) return _state.Status; } }
    public PreflightReport? LastPreflight { get { lock (_gate) return _lastPreflight; } }
    /// <summary>
    /// Raised (any thread) after a state change with a full snapshot. Every change for runs of up to
    /// <see cref="SnapshotEveryChangeUpToRows"/> rows; larger runs get at most one per <see cref="StateSnapshotInterval"/>
    /// (status changes at once, plus a trailing one). Prefer <see cref="Updated"/> for per-row progress.
    /// </summary>
    public event Action<RunState>? StateChanged;
    /// <summary>Raised (any thread) after every state change with a light update: status, counts and the changed row.</summary>
    public event Action<RunUpdate>? Updated;
    /// <summary>Deep copy of the current state.</summary>
    public RunState Snapshot() { lock (_gate) return _state.Clone(); }
    /// <summary>Copy of one row's state (light: a results screen opens one row of a large run); null when the row is not in the run.</summary>
    public RowState? Row(int row) { lock (_gate) return _state.Get(row) is { } r ? RunJson.Clone(r) : null; }

    // ───────────────────────── Gate ─────────────────────────

    /// <summary>
    /// Gate (spec 0.7): no PlanErrors; no Blocked rows (they must be excluded); at least one Ready row; host known;
    /// production (report.IsProduction): rule HasBodyCondition, ConfirmationText == report.ExpectedConfirmation (ordinal),
    /// TestFirstRows &gt; 0 or TestFirstRowsAcknowledged; RetryNotSent only with MaxNotSentRetries in 1..3.
    /// Production is also assumed when the plan's environment marks the host as production, whatever the report says.
    /// </summary>
    public static GateResult CheckGate(RunPlan plan, PreflightReport report)
    {
        var ready = report.Rows.Where(r => r.Status == RowCheckStatus.Ready).Select(r => r.Row).ToList();
        var host = report.Host;
        bool prod = report.IsProduction || (plan.Environment?.IsProductionHost(host) ?? false);
        return new GateResult { Errors = GateErrors(plan, report, report.Rows, ready, host, OriginOf(report), prod, plan.EffectiveRule()) };
    }

    static List<string> GateErrors(RunPlan plan, PreflightReport report, IEnumerable<RowCheck> relevantRows,
        IReadOnlyList<int> rowsToSend, string? host, string? origin, bool isProduction, SuccessRule rule)
    {
        var errors = new List<string>(report.PlanErrors);
        if (plan.Request is null) errors.Add("The plan's request is not in the collection.");
        foreach (var e in plan.DataFile.Errors) errors.Add("Data file: " + e.Message);
        foreach (var r in relevantRows.Where(r => r.Status == RowCheckStatus.Blocked))
            errors.Add($"Row {r.Row} is blocked ({(r.Reasons.Count > 0 ? string.Join("; ", r.Reasons) : "problems")}). Fix it or exclude it from the run.");
        if (rowsToSend.Count == 0) errors.Add("No rows are ready to send.");
        else if (string.IsNullOrWhiteSpace(host)) errors.Add("The target host is not known (rows target different hosts).");
        foreach (var n in rowsToSend)
        {
            var rc = report.Row(n);
            if (rc is null) { errors.Add($"Row {n} was not checked by preflight."); continue; }
            if (rc.Status != RowCheckStatus.Ready) { errors.Add($"Row {n} is {rc.Status}: {string.Join("; ", rc.Reasons)}"); continue; }
            if (rc.Request is { } pr)
            {
                if (!pr.CanSend) errors.Add($"Row {n} has problems and cannot be sent.");
                else if (!string.Equals(pr.Host, host, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Row {n} targets {pr.Host}, not {host}.");
                else if (origin is not null && pr.Uri is { } uri && RunAddress.OriginOf(uri) != origin)
                    errors.Add($"Row {n} targets {RunAddress.OriginOf(uri)}, not {origin}.");
            }
            if (plan.DataFile.Row(n) is null) errors.Add($"Row {n} is not in the data file.");
        }
        if (plan.TestFirstRows < 0) errors.Add("TestFirstRows cannot be negative.");
        if (plan.DelayMs < 0) errors.Add("DelayMs cannot be negative.");
        if (plan.StopAfterConsecutiveFailures < 1) errors.Add("StopAfterConsecutiveFailures must be at least 1.");
        if (plan.RetryNotSent && (plan.MaxNotSentRetries < 1 || plan.MaxNotSentRetries > 3))
            errors.Add("MaxNotSentRetries must be between 1 and 3 when RetryNotSent is on.");
        if (isProduction)
        {
            if (!rule.HasBodyCondition)
                errors.Add("Production run: the success rule needs at least one body condition (a status code alone cannot prove the record was saved).");
            var expected = RunPlan.ConfirmationFor(rowsToSend.Count, origin ?? host ?? "");
            if (!string.Equals(plan.ConfirmationText, expected, StringComparison.Ordinal))
                errors.Add($"Production run: type exactly \"{expected}\" to confirm.");
            if (plan.TestFirstRows <= 0 && !plan.TestFirstRowsAcknowledged)
                errors.Add("Production run: TestFirstRows is 0; acknowledge running without test rows first.");
        }
        return errors;
    }

    // ───────────────────────── Start / loop ─────────────────────────

    /// <summary>
    /// Runs Preflight, CheckGate (refused -> Status Refused, Errors set, nothing written), acquires the active lock,
    /// creates the run folder + data snapshot + journal header + run.json, then for each Ready row: render (PrepareRow)
    /// -> journal sending (fsync; on failure stop, do not send) -> send -> evaluate -> journal done -> ledger (Success/
    /// AlreadyExists) -> progress. Delay DelayMs between rows (IClock.Delay). Pauses: after TestFirstRows sent rows
    /// (AwaitingContinue), on Unknown, on PauseFor. Stops: StopAfterConsecutiveFailures consecutive Failed/Unknown,
    /// 401/403 when StopOnAuthFailure. NotSent writes retried only when RetryNotSent (new attempt, journaled).
    /// Returns when finished (finish record) or stopped. Cancelling <paramref name="ct"/> = Abort().
    /// For a reopened run continues remaining Pending rows (production needs ConfirmationText for the remaining count).
    /// </summary>
    public async Task<RunState> StartAsync(IProgress<RowResult>? progress = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_started) throw new InvalidOperationException("This run was already started. Use RunEngine.Reopen to continue it.");
            _started = true;
        }
        if (ct.IsCancellationRequested) return Refuse(["Cancelled before start."]);
        using var reg = ct.Register(OnCancel);
        try
        {
            await RunCoreAsync(progress).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Unexpected bug: stop (journaled when possible). Never leaves a row silently Pending as "sent".
            WriteStop(StopReason.Error, "Internal error: " + ex.Message, null);
        }
        finally
        {
            // Wait for a resend that may be using the journal, so it is never closed under it.
            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                SaveInfo();
                CloseResources();
            }
            finally { _sendLock.Release(); }
        }
        return Snapshot();
    }

    void OnCancel()
    {
        lock (_gate) { _stopRequested = true; _aborted = true; }
        Abort();
    }

    RunState Refuse(List<string> errors)
    {
        lock (_gate)
        {
            _state.Status = RunStatus.Refused;
            _state.Errors = errors;
        }
        Raise();
        return Snapshot();
    }

    async Task RunCoreAsync(IProgress<RowResult>? progress)
    {
        // Take the run lock BEFORE preflight. Preflight is the ledger check: a check made before the lock could be
        // outdated by another run that sends (and records) the same rows meanwhile, and both would send them.
        string? newRunId = null;
        if (!_reopened)
        {
            try { newRunId = _svc.Store.NewRunId(_svc.Clock.UtcNow); }
            catch (Exception ex) { Refuse([ex.Message]); return; }
        }
        var lk0 = _svc.Store.AcquireActiveLock(newRunId ?? _runId!);
        if (!lk0.Ok)
        {
            if (_reopened) RefuseKeepState([lk0.Error!]); else Refuse([lk0.Error!]);
            return;
        }
        _lock = lk0.Value;

        // Now nobody else can send rows of this run: what was sent since it was opened here has to be known first.
        if (_reopened && RowsChangedMeanwhile() is { } moved) { RefuseKeepState([moved]); return; }
        _secrets.Hold();   // from here on every row gets the secret values of now, whatever is saved during the run

        PreflightReport report;
        try { report = _pipe.Check(_plan); }
        catch (Exception ex) { Refuse([$"Preflight failed: {ex.Message}"]); return; }
        lock (_gate) _lastPreflight = report;

        if (_reopened) { await ContinueReopenedAsync(report, progress).ConfigureAwait(false); return; }

        var ready = report.Rows.Where(r => r.Status == RowCheckStatus.Ready).OrderBy(r => r.Row).Select(r => r.Row).ToList();
        var host = report.Host;
        bool prod = report.IsProduction || (_plan.Environment?.IsProductionHost(host) ?? false);
        var origin = OriginOf(report);
        var errors = GateErrors(_plan, report, report.Rows, ready, host, origin, prod, _rule);
        if (errors.Count > 0) { Refuse(errors); return; }
        if (StopRequestedNow()) { Refuse(["Cancelled before start."]); return; }

        var now = _svc.Clock.UtcNow;
        string runId = newRunId!;

        var dir = _svc.Store.CreateRunDirectory(runId, _plan.DataFile);
        if (!dir.Ok) { Refuse([dir.Error!]); return; }

        var readySet = ready.ToHashSet();
        var skipped = new List<RowSkip>();
        foreach (var dr in _plan.DataFile.Rows.OrderBy(r => r.Number))
        {
            if (readySet.Contains(dr.Number)) continue;
            var rc = report.Row(dr.Number);
            var reason = rc is null ? "not checked by preflight" : rc.Reasons.Count > 0 ? string.Join("; ", rc.Reasons) : "excluded";
            skipped.Add(new RowSkip(dr.Number, reason));
        }

        HeaderRecord header;
        try
        {
            header = new HeaderRecord
            {
                At = now,
                Plan = RunPlanSnapshot.Create(_plan, runId, host!.ToLowerInvariant(), prod, ready, skipped, now),
                AppVersion = _svc.AppVersion,
                Machine = _svc.Machine,
            };
            header.Plan.Rule = RunJson.Clone(_rule);
            header.Plan.Target = RunAddress.Of(_plan);
            header.Plan.Target.Origin = origin;   // as rendered, not as worked out from the variables
        }
        catch (Exception ex) { Refuse([$"Could not freeze the plan: {ex.Message}"]); TryDeleteRunDir(runId); return; }

        var j = _svc.Store.CreateJournal(runId);
        if (!j.Ok) { Refuse([j.Error!]); TryDeleteRunDir(runId); return; }
        _journal = Wrap(j.Value!);
        try { _journal!.Append(header); }
        catch (Exception ex)
        {
            Refuse([$"Could not write the journal header: {ex.Message}. Nothing was sent."]);
            CloseResources();
            TryDeleteRunDir(runId);
            return;
        }

        var st = RunJournal.Replay([header]);
        st.Status = RunStatus.Running;
        lock (_gate)
        {
            _runId = runId;
            _header = header;
            _host = header.Plan.Host;
            _origin = origin;
            _isProduction = prod;
            _templateHash = header.Plan.RequestTemplateHash;
            _state = st;
        }
        var info = _svc.Store.SaveRunInfo(MakeInfo());
        if (!info.Ok)
        {
            WriteStop(StopReason.Error, "Could not save run.json: " + info.Error + ". Nothing was sent.", null);
            return;
        }
        Raise();
        await LoopAsync(ready, progress).ConfigureAwait(false);
    }

    void TryDeleteRunDir(string runId)
    {
        // Only used before any sending record exists: nothing was sent, so the folder holds no history worth keeping.
        try { Directory.Delete(_svc.Store.RunDir(runId), recursive: true); } catch { }
        _runId = null;
    }

    async Task ContinueReopenedAsync(PreflightReport report, IProgress<RowResult>? progress)
    {
        var header = _header!;
        List<int> remaining;
        lock (_gate)
            remaining = header.Plan.PlannedRows.Where(r => _state.Get(r)?.State == Outcome.Pending).ToList();

        bool prod = _isProduction || report.IsProduction || (_plan.Environment?.IsProductionHost(_host) ?? false);
        var remainingSet = remaining.ToHashSet();
        Preflight.JudgeSameRequests(report, remainingSet, LostEdits(header.Plan, _plan));
        var relevant = report.Rows.Where(r => remainingSet.Contains(r.Row)).ToList();
        var elsewhere = AddressProblem(AnyUri(report));
        var errors = elsewhere is not null ? [elsewhere] : remaining.Count == 0 ? new List<string>() : GateErrors(_plan, report, relevant, remaining, _host, _origin, prod, _rule);
        // Edits are not kept in the record, only their hash: without them the row would go out unedited.
        foreach (var n in remaining)
            if (header.Plan.RowOverrideHashes.TryGetValue(n, out var hash) && !(_plan.RowOverrides.TryGetValue(n, out var o) && o.Hash() == hash))
                errors.Add($"Row {n} was going to be sent with an edited body or headers, and that edit is not part of this plan. Start a new run for it.");
        if (errors.Count == 0 && StopRequestedNow()) errors.Add("Cancelled before start.");
        if (errors.Count > 0) { RefuseKeepState(errors); return; }

        // the run lock was taken before preflight (RunCoreAsync)
        var j = _svc.Store.OpenJournal(_runId!);
        if (!j.Ok) { RefuseKeepState([j.Error!]); return; }
        _journal = Wrap(j.Value!);

        if (remaining.Count == 0)
        {
            bool finished;
            lock (_gate) finished = _state.Finished;
            if (!finished) WriteFinish();
            return;
        }

        try { _journal!.Append(new ResumeRecord { At = _svc.Clock.UtcNow, Reopened = true }); }
        catch (Exception ex) { WriteStop(StopReason.JournalError, $"Could not write the journal: {ex.Message}. Nothing was sent.", null); return; }
        lock (_gate)
        {
            _state.Status = RunStatus.Running;
            _state.StopReason = null;
            _state.PauseReason = null;
            _state.Message = null;
            _state.ConsecutiveFailures = 0;
        }
        Raise();
        await LoopAsync(remaining, progress).ConfigureAwait(false);
    }

    /// <summary>Rows of the run (and of the runs before it) that were planned with an edit which is not in <paramref name="plan"/> any more: only its hash is in the record.</summary>
    static Dictionary<int, string> LostEdits(RunPlanSnapshot h, RunPlan plan)
    {
        var lost = new Dictionary<int, string>(h.EarlierRowEdits);
        foreach (var n in h.PlannedRows)
            if (h.RowOverrideHashes.TryGetValue(n, out var hash) && !(plan.RowOverrides?.GetValueOrDefault(n) is { } o && o.Hash() == hash)) lost[n] = hash;
        return lost;
    }

    void RefuseKeepState(List<string> errors)
    {
        lock (_gate)
        {
            _state.Errors.AddRange(errors);
            _state.Status = RunStatus.Refused;
        }
        Raise();
    }

    bool StopRequestedNow() { lock (_gate) return _stopRequested; }

    async Task LoopAsync(List<int> rows, IProgress<RowResult>? progress)
    {
        int sentThisSession = 0;
        bool testPauseDone = false;
        for (int idx = 0; idx < rows.Count; idx++)
        {
            int rowNo = rows[idx];
            if (!await BetweenRowsAsync().ConfigureAwait(false)) return;
            lock (_gate)
            {
                // A row resent by the user while paused is no longer Pending: never send it again here.
                if (_state.Get(rowNo)?.State != Outcome.Pending) continue;
            }
            var dataRow = _plan.DataFile.Row(rowNo);
            if (dataRow is null) { WriteStop(StopReason.Error, $"Row {rowNo} is not in the data file.", rowNo); return; }

            Attempt a;
            int notSentRetries = 0;
            while (true)
            {
                await _sendLock.WaitAsync().ConfigureAwait(false);
                try { a = await SendRowOnceAsync(rowNo, dataRow, EditFor(rowNo), resendReason: null, isResend: false, CancellationToken.None).ConfigureAwait(false); }
                finally { _sendLock.Release(); }

                if (a.Refused)
                {
                    // Not sent. Preflight said Ready but the real render disagrees: something changed; stop.
                    WriteStop(a.StopReason ?? StopReason.Error, a.Error, rowNo);
                    return;
                }
                if (a.Outcome == Outcome.NotSent && a.ProvablyNotSent && _plan.RetryNotSent &&
                    notSentRetries < _plan.MaxNotSentRetries && !StopRequestedNow() && a.FatalMessage is null)
                {
                    notSentRetries++;
                    Report(progress, a.Result);
                    if (!await DelayAsync().ConfigureAwait(false)) break;
                    continue;
                }
                break;
            }

            lock (_gate)
            {
                if (a.Outcome is Outcome.Failed or Outcome.Unknown or Outcome.NotSent) _state.ConsecutiveFailures++;
                else if (a.Outcome is Outcome.Success or Outcome.AlreadyExists) _state.ConsecutiveFailures = 0;
                if (a.Outcome != Outcome.NotSent) { _state.SentCount++; sentThisSession++; }
                if (a.Result is not null) a.Result.RunStatus = _state.Status;
            }
            Report(progress, a.Result);
            Raise(rowNo);

            if (a.FatalMessage is not null) { WriteStop(a.StopReason ?? StopReason.Error, a.FatalMessage, rowNo); return; }
            if (a.Eval?.AuthFailure == true && _plan.StopOnAuthFailure)
            {
                WriteStop(StopReason.AuthFailure, $"Row {rowNo}: authentication failed (HTTP {a.Result?.Status}). Fix the credentials before continuing.", rowNo);
                return;
            }
            int consecutive;
            lock (_gate) consecutive = _state.ConsecutiveFailures;
            if (consecutive >= _plan.StopAfterConsecutiveFailures)
            {
                WriteStop(StopReason.ConsecutiveFailures, consecutive == 1 ? $"Row {rowNo} did not succeed." : $"{consecutive} rows in a row did not succeed (last: row {rowNo}).", rowNo);
                return;
            }

            bool more;
            lock (_gate) more = rows.Skip(idx + 1).Any(r => _state.Get(r)?.State == Outcome.Pending);
            if (!more) break;
            if (StopRequestedNow())
            {
                WriteStop(AbortedNow() ? StopReason.Aborted : StopReason.User, AbortedNow() ? "Aborted." : "Stopped by user.", null);
                return;
            }

            if (!testPauseDone && _plan.TestFirstRows > 0 && sentThisSession >= _plan.TestFirstRows)
            {
                testPauseDone = true;
                var msg = $"{(sentThisSession == 1 ? "Test row sent." : $"Test rows sent ({sentThisSession}).")} Check the result on the server, then Continue.";
                if (a.Outcome == Outcome.Unknown) msg += $" Row {rowNo} outcome is Unknown: check the server before continuing.";
                if (!await PauseAsync(PauseReason.TestRows, msg, rowNo, null).ConfigureAwait(false)) return;
            }
            else if (a.Outcome == Outcome.Unknown)
            {
                if (!await PauseAsync(PauseReason.UnknownOutcome,
                        $"Row {rowNo} outcome is Unknown (the request may have reached the server). Check the server, then resume.", rowNo, null).ConfigureAwait(false))
                    return;
            }
            else if (a.Eval?.PauseFor is TimeSpan pf)
            {
                if (!await PauseAsync(PauseReason.RetryAfter,
                        $"The server asked to wait {pf.TotalSeconds:0} s (Retry-After). Row {rowNo} was not resent.", rowNo, pf).ConfigureAwait(false))
                    return;
            }

            if (!await DelayAsync().ConfigureAwait(false))
            {
                // Delay cut short by Stop/Pause/Abort: handled at the top of the next iteration.
            }
        }

        // Every planned row has an outcome: the run is finished even if Stop arrived during the last send.
        WriteFinish();
    }

    void WriteFinish()
    {
        RunCounts counts;
        bool allDone;
        lock (_gate)
        {
            var planned = _header?.Plan.PlannedRows ?? [];
            allDone = planned.All(r => _state.Get(r)?.State is not (Outcome.Pending or Outcome.Sending or null));
            counts = _state.Counts();
        }
        if (!allDone) { WriteStop(StopReason.Error, "Some planned rows were not sent.", null); return; }
        try { _journal?.Append(new FinishRecord { At = _svc.Clock.UtcNow, Counts = counts }); }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _state.Errors.Add($"Could not journal the finish record: {ex.Message}. The run will show as unfinished.");
                _state.Status = RunStatus.Stopped;
                _state.StopReason = StopReason.JournalError;
                _state.EndedAt = _svc.Clock.UtcNow;
            }
            Raise();
            return;
        }
        lock (_gate)
        {
            _state.Finished = true;
            _state.Status = RunStatus.Finished;
            _state.EndedAt = _svc.Clock.UtcNow;
            _state.PauseReason = null;
        }
        Raise();
    }

    bool AbortedNow() { lock (_gate) return _aborted; }

    async Task<bool> BetweenRowsAsync()
    {
        bool stop, pause;
        lock (_gate)
        {
            stop = _stopRequested;
            pause = _pauseRequested;
            _pauseRequested = false;
        }
        if (stop) { WriteStop(AbortedNow() ? StopReason.Aborted : StopReason.User, AbortedNow() ? "Aborted." : "Stopped by user.", null); return false; }
        if (pause) return await PauseAsync(PauseReason.User, "Paused by user.", null, null).ConfigureAwait(false);
        return true;
    }

    async Task<bool> PauseAsync(PauseReason reason, string message, int? row, TimeSpan? pauseFor)
    {
        try { _journal!.Append(new PauseRecord { At = _svc.Clock.UtcNow, Reason = reason, Message = message, Row = row, PauseFor = pauseFor }); }
        catch (Exception ex) { WriteStop(StopReason.JournalError, $"Could not write the journal: {ex.Message}", row); return false; }
        lock (_gate)
        {
            _state.Status = reason == PauseReason.TestRows ? RunStatus.AwaitingContinue : RunStatus.Paused;
            _state.PauseReason = reason;
            _state.Message = message;
            _resumeRequested = false;
            _pauseRequested = false;
        }
        Raise();
        bool resumed;
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_stopRequested) { resumed = false; break; }
                if (_resumeRequested) { _resumeRequested = false; resumed = true; break; }
                _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _wake.Task;
            }
            await wait.ConfigureAwait(false);
        }
        if (!resumed)
        {
            WriteStop(AbortedNow() ? StopReason.Aborted : StopReason.User, AbortedNow() ? "Aborted." : "Stopped by user.", row);
            return false;
        }
        try { _journal!.Append(new ResumeRecord { At = _svc.Clock.UtcNow, Continue = reason == PauseReason.TestRows }); }
        catch (Exception ex) { WriteStop(StopReason.JournalError, $"Could not write the journal: {ex.Message}", row); return false; }
        lock (_gate)
        {
            _state.Status = RunStatus.Running;
            _state.PauseReason = null;
            _state.Message = null;
            _pauseRequested = false;
        }
        Raise();
        return true;
    }

    async Task<bool> DelayAsync()
    {
        if (_plan.DelayMs <= 0) return !StopRequestedNow();
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_stopRequested || _pauseRequested) return false;
            cts = _delayCts = new CancellationTokenSource();
        }
        try
        {
            await _svc.Clock.Delay(TimeSpan.FromMilliseconds(_plan.DelayMs), cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        finally
        {
            lock (_gate) { if (_delayCts == cts) _delayCts = null; }
            cts.Dispose();
        }
    }

    void WriteStop(StopReason reason, string? message, int? row)
    {
        var now = _svc.Clock.UtcNow;
        string? journalError = null;
        if (_journal is not null)
        {
            try { _journal.Append(new StopRecord { At = now, Reason = reason, Message = message, Row = row }); }
            catch (Exception ex) { journalError = $"Could not journal the stop: {ex.Message}"; }
        }
        lock (_gate)
        {
            if (journalError is not null) _state.Errors.Add(journalError);
            if (message is not null && reason is StopReason.Error or StopReason.JournalError) _state.Errors.Add(message);
            // A row still marked Sending has no known result: never leave it looking unsent.
            foreach (var r in _state.Rows.Where(r => r.State == Outcome.Sending))
            {
                r.State = Outcome.Unknown;
                r.Reason = RunJournal.NoResultReason;
            }
            _state.Status = RunStatus.Stopped;
            _state.StopReason = reason;
            _state.Message = message;
            _state.EndedAt = now;
            _state.PauseReason = null;
        }
        Raise();
    }

    // ───────────────────────── One send ─────────────────────────

    sealed class Attempt
    {
        /// <summary>Nothing was sent and nothing about the row changed (render problems, journal failure before send).</summary>
        public bool Refused;
        public string? Error;
        public StopReason? StopReason;
        public List<Problem> Problems = new();
        public Outcome Outcome;
        public RuleEvaluation? Eval;
        public RowResult? Result;
        public bool ProvablyNotSent;
        /// <summary>Sent, but something after the send failed (journal done / ledger): the run must stop.</summary>
        public string? FatalMessage;
    }

    RowOverride? EditFor(int row)
    {
        lock (_gate) return _edits.TryGetValue(row, out var e) ? e : null;
    }

    async Task<Attempt> SendRowOnceAsync(int rowNo, DataRow dataRow, RowOverride? edit, string? resendReason, bool isResend, CancellationToken ct)
    {
        var a = new Attempt();
        Dictionary<string, string>? dynamic;
        int attemptsBefore;
        Outcome previous;
        lock (_gate)
        {
            var rs = _state.Get(rowNo);
            if (rs is null) { a.Refused = true; a.Error = $"Row {rowNo} is not part of this run."; return a; }
            dynamic = rs.Dynamic.Count > 0 ? new Dictionary<string, string>(rs.Dynamic) : null;
            attemptsBefore = rs.Attempts;
            previous = rs.State;
        }

        // Second guard behind the frozen plan: the request must still be the one in the journal header.
        var reqNow = _plan.Request;
        var headerPlan = _header?.Plan;
        if (reqNow is null || !string.Equals(Hashing.TemplateHash(reqNow), _templateHash, StringComparison.Ordinal)
            || (headerPlan?.RequestTemplate is { } tpl && !string.Equals(tpl.Method?.Trim(), reqNow.Method?.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            a.Refused = true;
            a.Error = $"Row {rowNo} cannot be sent: the request (method or URL template) is not the one this run started with. Nothing was sent.";
            return a;
        }

        PreparedRequest prepared;
        try { prepared = _pipe.PrepareRow(_plan, dataRow, dynamic, edit); }
        catch (Exception ex) { a.Refused = true; a.Error = $"Row {rowNo} could not be rendered: {ex.Message}. Nothing was sent."; return a; }

        var problems = new List<string>();
        if (!prepared.CanSend)
        {
            a.Problems = prepared.Problems.ToList();
            problems.Add(prepared.Problems.Count > 0
                ? string.Join("; ", prepared.Problems.Select(p => Redaction.MaskSecrets(p.Message, prepared.SecretValues)))
                : "the URL is not valid");
        }
        else if (!string.Equals(prepared.Host, _host, StringComparison.OrdinalIgnoreCase))
            problems.Add($"it targets {prepared.Host}, but this run targets {_host}");
        else if (_origin is null || RunAddress.OriginOf(prepared.Uri!) != _origin)
            problems.Add($"it targets {RunAddress.OriginOf(prepared.Uri!)}, but this run targets {_origin ?? _host}");
        if (attemptsBefore > 0 || dynamic is not null)
        {
            foreach (var kv in prepared.Dynamic)
            {
                if (dynamic is null || !dynamic.TryGetValue(kv.Key, out var old))
                    problems.Add($"dynamic value {kv.Key} was not recorded when the row was first sent, so a resend would not be identical");
                else if (!string.Equals(old, kv.Value, StringComparison.Ordinal))
                    problems.Add($"dynamic value {kv.Key} changed since the row was first sent");
            }
        }
        if (problems.Count > 0)
        {
            a.Refused = true;
            a.Error = $"Row {rowNo} cannot be sent: {string.Join("; ", problems)}. Nothing was sent.";
            return a;
        }

        lock (_gate)
        {
            if (!isResend && _stopRequested)
            {
                a.Refused = true;
                a.StopReason = _aborted ? Runner.StopReason.Aborted : Runner.StopReason.User;
                a.Error = _aborted ? "Aborted." : "Stopped by user.";
                return a;
            }
        }

        var journal = _journal!;
        if (isResend)
        {
            try
            {
                journal.Append(new ResendRecord
                {
                    At = _svc.Clock.UtcNow, Row = rowNo, Reason = resendReason, PreviousOutcome = previous,
                    EditedBodyHash = edit?.Body is { } b ? Hashing.Sha256Hex(b) : null,
                    HeadersEdited = edit?.Headers is not null,
                });
            }
            catch (Exception ex)
            {
                a.Refused = true; a.StopReason = Runner.StopReason.JournalError;
                a.Error = $"Could not write the journal: {ex.Message}. Nothing was sent.";
                return a;
            }
        }

        int attempt = attemptsBefore + 1;
        var redacted = prepared.Redacted();
        var dyn = new Dictionary<string, string>(prepared.Dynamic);
        try
        {
            journal.Append(new SendingRecord
            {
                At = _svc.Clock.UtcNow, Row = rowNo, Attempt = attempt, RequestHash = prepared.RequestHash,
                Dynamic = dyn, Method = prepared.Method, Url = redacted.Url,
            });
        }
        catch (Exception ex)
        {
            a.Refused = true; a.StopReason = Runner.StopReason.JournalError;
            a.Error = $"Could not write the journal before sending row {rowNo}: {ex.Message}. Row {rowNo} was not sent.";
            return a;
        }

        // Ledger marker before the request goes out: if the process dies (or the result is lost) a later run of the same
        // data sees "outcome unknown" for this row instead of sending it again.
        var rowHash = SendOnce.RowHash(new RequestPreparer(_secrets, _svc.Clock), _plan, dataRow);
        LedgerEntry LedgerLine(Outcome outcome, DateTime at) => new()
        {
            Host = _host, RequestTemplateHash = _templateHash, KeyHash = dataRow.KeyHash(_plan.BusinessKeyColumns),
            RowHash = rowHash, RunId = _runId ?? "", Row = rowNo, At = at,
            FileSha256 = _plan.DataFile.Sha256, Outcome = outcome, Attempt = attempt, HashVersion = LedgerEntry.CurrentHashVersion,
        };
        OpResult marker;
        try { marker = _svc.Ledger.Append(LedgerLine(Outcome.Sending, _svc.Clock.UtcNow)); }
        catch (Exception ex) { marker = OpResult.Fail(ex.Message); }
        if (!marker.Ok)
        {
            try
            {
                journal.Append(new DoneRecord
                {
                    At = _svc.Clock.UtcNow, Row = rowNo, Attempt = attempt, Outcome = Outcome.NotSent,
                    Reason = $"Not sent: the ledger could not be written ({marker.Error}).", FailedAt = SendPhase.BeforeSend,
                });
            }
            catch { /* the journal's sending record without done replays as Unknown: still safe */ }
            a.Refused = true; a.StopReason = Runner.StopReason.Error;
            a.Error = $"Could not write the ledger before sending row {rowNo}: {marker.Error}. Row {rowNo} was not sent.";
            return a;
        }

        lock (_gate)
        {
            var rs = _state.Get(rowNo)!;
            rs.State = Outcome.Sending;
            rs.Attempts = attempt;
            rs.RequestHash = prepared.RequestHash;
            rs.SentEdit = SentEdit.Of(edit);
            rs.At = _svc.Clock.UtcNow;
            if (rs.Dynamic.Count == 0 && dyn.Count > 0) rs.Dynamic = new Dictionary<string, string>(dyn);
        }
        Raise(rowNo);

        // ── the one and only send ──
        SendResult result;
        CancellationTokenSource sendCts;
        bool abortedBefore;
        lock (_gate)
        {
            sendCts = _sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            abortedBefore = _aborted && !isResend;
        }
        try
        {
            if (abortedBefore)
                result = new SendResult { Transport = TransportOutcome.NotSent, Error = "Aborted before sending.", FailedAt = SendPhase.BeforeSend };
            else
            {
                try
                {
                    result = await _svc.Sender.SendAsync(prepared, _plan.SendOptions, sendCts.Token).ConfigureAwait(false)
                             ?? new SendResult { Transport = TransportOutcome.Unknown, Error = "The sender returned no result.", FailedAt = SendPhase.AwaitingResponse };
                }
                catch (Exception ex)
                {
                    // We cannot know whether bytes left: Unknown, never NotSent.
                    result = new SendResult { Transport = TransportOutcome.Unknown, Error = "Send failed: " + ex.Message, FailedAt = SendPhase.AwaitingResponse };
                }
            }
        }
        finally
        {
            lock (_gate) { if (_sendCts == sendCts) _sendCts = null; }
            sendCts.Dispose();
        }

        // NotSent is only trusted when it failed before any request byte could have been written.
        if (result.Transport == TransportOutcome.NotSent &&
            result.FailedAt is not (SendPhase.BeforeSend or SendPhase.Dns or SendPhase.Connect or SendPhase.Tls))
        {
            result.Transport = TransportOutcome.Unknown;
            result.Error = (result.Error ?? "") + $" (reported not sent at phase {result.FailedAt}; treated as Unknown)";
        }
        a.ProvablyNotSent = result.Transport == TransportOutcome.NotSent;

        RuleEvaluation eval;
        var now = _svc.Clock.UtcNow;
        if (result.Transport == TransportOutcome.Responded)
        {
            try { eval = _pipe.Evaluate(result, _rule, prepared.Method, now) ?? throw new InvalidOperationException("no evaluation"); }
            catch (Exception ex) { eval = new RuleEvaluation { Outcome = Outcome.Unknown, Reason = $"A response arrived but could not be evaluated: {ex.Message}" }; }
            if (eval.Outcome is not (Outcome.Success or Outcome.Failed or Outcome.AlreadyExists or Outcome.Unknown))
                eval = new RuleEvaluation { Outcome = Outcome.Unknown, Reason = $"Unexpected evaluation {eval.Outcome} for a response; treated as Unknown.", AuthFailure = eval.AuthFailure };
        }
        else
        {
            eval = new RuleEvaluation
            {
                Outcome = result.Transport == TransportOutcome.NotSent ? Outcome.NotSent : Outcome.Unknown,
                Reason = result.Error ?? (result.Transport == TransportOutcome.NotSent ? "Not sent." : "No complete response."),
            };
        }
        a.Eval = eval;
        a.Outcome = eval.Outcome;

        var secrets = prepared.SecretValues;
        string? Mask(string? s) => s is null ? null : Redaction.MaskSecrets(s, secrets);
        var snippet = SafeSnippet(result.Body, secrets);
        var reason = Mask(eval.Reason);
        var createdId = Mask(eval.CreatedId);
        long ms = (long)Math.Max(0, result.Duration.TotalMilliseconds);

        string? fatal = null;
        try
        {
            journal.Append(new DoneRecord
            {
                At = now, Row = rowNo, Attempt = attempt, Outcome = eval.Outcome, Status = result.Status, Reason = reason, Ms = ms,
                CreatedId = createdId, ResponseSnippet = snippet,
                ResponseSha256 = string.IsNullOrEmpty(result.BodySha256) ? null : result.BodySha256, FailedAt = result.FailedAt,
            });
        }
        catch (Exception ex)
        {
            fatal = $"Row {rowNo} was sent (outcome {eval.Outcome}) but its result could not be journaled: {ex.Message}. " +
                    "After a restart it will show as Unknown.";
            a.StopReason = Runner.StopReason.JournalError;
        }

        lock (_gate)
        {
            var rs = _state.Get(rowNo)!;
            rs.State = eval.Outcome;
            rs.Status = result.Status;
            rs.Reason = reason;
            rs.Ms = ms;
            rs.CreatedId = createdId;
            rs.At = now;
            rs.ResponseSnippet = snippet;
            rs.History.Add(new AttemptInfo
            {
                Attempt = attempt, Outcome = eval.Outcome, Status = result.Status, Reason = reason, Ms = ms,
                RequestHash = prepared.RequestHash, At = now, Resend = isResend,
            });
        }

        {
            // Every final outcome is recorded: Failed/NotSent clear the marker, Success/AlreadyExists mark the row sent OK,
            // Unknown keeps it "outcome unknown" for later runs.
            OpResult lr;
            try { lr = _svc.Ledger.Append(LedgerLine(eval.Outcome, now)); }
            catch (Exception ex) { lr = OpResult.Fail(ex.Message); }
            if (!lr.Ok)
            {
                string msg;
                if (eval.Outcome is Outcome.Success or Outcome.AlreadyExists)
                {
                    msg = $"Row {rowNo} succeeded but could not be recorded in the ledger ({lr.Error}); a later run of this file will treat it as outcome unknown.";
                    fatal = fatal is null ? msg : fatal + " " + msg;
                    a.StopReason ??= Runner.StopReason.Error;
                }
                else
                {
                    // the Sending marker stays: later runs skip the row as "outcome unknown" (safe direction)
                    msg = $"Row {rowNo} ({eval.Outcome}) could not be recorded in the ledger ({lr.Error}); later runs will treat it as outcome unknown.";
                    lock (_gate) _state.Errors.Add(msg);
                }
            }
        }
        a.FatalMessage = fatal;
        if (fatal is not null) lock (_gate) _state.Errors.Add(fatal);

        a.Result = new RowResult
        {
            Row = rowNo, Outcome = eval.Outcome, Attempt = attempt, Status = result.Status, Reason = reason, Ms = ms,
            CreatedId = createdId, At = now, AuthFailure = eval.AuthFailure, PauseFor = eval.PauseFor,
            ResponseSnippet = snippet, RunStatus = Status,
        };
        Raise(rowNo);
        return a;
    }

    /// <summary>
    /// Redacted snippet of at most <see cref="SnippetBytes"/> bytes. Masks on a wider window first so a secret that
    /// straddles the cut is masked as a whole (a plain cut-then-mask would leak its first characters).
    /// </summary>
    internal static string? SafeSnippet(byte[]? body, IReadOnlyCollection<string> secrets)
    {
        if (body is null || body.Length == 0) return null;
        int longest = secrets.Count == 0 ? 0 : secrets.Max(s => s?.Length ?? 0);
        // Any encoded form of a secret is at most 12 bytes per character (percent-encoded 4-byte UTF-8).
        int margin = longest * 12 + 16;
        long window = SnippetBytes + margin;
        string text;
        while (true)
        {
            bool whole = window >= body.Length;
            // For a body longer than the snippet, stop one byte short so Snippet can back off a split character
            // (a capped body may end mid-character).
            int max = whole ? (body.Length > SnippetBytes ? body.Length - 1 : body.Length) : (int)window;
            text = Redaction.Snippet(body, max, secrets);
            // Masking can shorten the text, pulling bytes from the end of the window (where a secret may be cut)
            // into the first SnippetBytes: widen the window until that cannot happen.
            if (whole || Encoding.UTF8.GetByteCount(text) >= SnippetBytes + margin) break;
            window *= 2;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= SnippetBytes) return text;
        int n = SnippetBytes;
        while (n > 0 && (bytes[n] & 0xC0) == 0x80) n--;
        return Encoding.UTF8.GetString(bytes, 0, n);
    }

    void Report(IProgress<RowResult>? progress, RowResult? r)
    {
        if (progress is null || r is null) return;
        try { progress.Report(r); } catch { /* a UI callback must never break the run */ }
    }

    /// <summary>
    /// Tells subscribers the state changed. <see cref="Updated"/> gets a light update (status, counts and the changed
    /// row) every time. <see cref="StateChanged"/> gets a full deep copy, which costs time in proportion to the run's
    /// size: for a large run it is coalesced to at most one per <see cref="StateSnapshotInterval"/> (a status change
    /// always goes out at once, and a skipped change is followed by a trailing copy), so the engine does not spend most
    /// of a big run cloning, and the lock is held only while the state is written out, not while the copy is read back.
    /// </summary>
    void Raise(int? row = null)
    {
        var u = Updated;
        if (u is not null)
        {
            RunUpdate? update = null;
            try
            {
                lock (_gate)
                    update = new RunUpdate
                    {
                        RunId = _runId, Status = _state.Status, PauseReason = _state.PauseReason, StopReason = _state.StopReason,
                        Message = _state.Message, Counts = _state.Counts(),
                        Row = row is int n && _state.Get(n) is { } rs ? RunJson.Clone(rs) : null,
                    };
            }
            catch { /* never break the run for an event */ }
            if (update is not null)
                try { u(update); } catch { /* a UI callback must never break the run */ }
        }
        RaiseSnapshot(force: false);
    }

    /// <summary>Runs with at most this many rows get a full snapshot on every change.</summary>
    public int SnapshotEveryChangeUpToRows { get; set; } = 2000;
    /// <summary>For larger runs, the shortest time between two full snapshots sent to <see cref="StateChanged"/>.</summary>
    public TimeSpan StateSnapshotInterval { get; set; } = TimeSpan.FromMilliseconds(250);
    readonly System.Diagnostics.Stopwatch _snapClock = System.Diagnostics.Stopwatch.StartNew();
    TimeSpan _lastSnapAt = TimeSpan.MinValue;
    RunStatus? _lastSnapStatus;
    bool _trailingSnapPending;
    long _snapSeq;                                  // under _gate: the order in which the copies were taken
    // Under _snapQueue: copies waiting for the subscriber, oldest first. Never held while the subscriber runs.
    readonly Queue<RunState> _snapQueue = new();
    long _lastQueuedSnap;
    bool _deliveringSnaps;

    void RaiseSnapshot(bool force)
    {
        var h = StateChanged;
        if (h is null) return;
        string json;
        long seq;
        try
        {
            lock (_gate)
            {
                if (force) _trailingSnapPending = false;
                var now = _snapClock.Elapsed;
                var wait = _lastSnapAt == TimeSpan.MinValue ? TimeSpan.Zero : StateSnapshotInterval - (now - _lastSnapAt);
                bool due = force || _state.Rows.Count <= SnapshotEveryChangeUpToRows || _state.Status != _lastSnapStatus || wait <= TimeSpan.Zero;
                if (!due)
                {
                    if (!_trailingSnapPending)
                    {
                        _trailingSnapPending = true;
                        _ = Task.Delay(wait).ContinueWith(_ => RaiseSnapshot(force: true), TaskScheduler.Default);
                    }
                    return;
                }
                json = RunJson.Serialize(_state);
                seq = ++_snapSeq;
                _lastSnapAt = now;
                _lastSnapStatus = _state.Status;
            }
        }
        catch { return; }
        RunState snap;
        try { snap = RunJson.Deserialize<RunState>(json)!; } catch { return; }
        DeliverSnapshot(seq, snap);
    }

    /// <summary>
    /// Hands snapshots to the subscriber one at a time and never an older one after a newer one: a copy that was
    /// overtaken is dropped. If another thread is already delivering, it also delivers this one, so a slow subscriber
    /// never blocks the engine on a lock (the snapshot can then arrive just after the call that caused it returned).
    /// </summary>
    void DeliverSnapshot(long seq, RunState snap)
    {
        lock (_snapQueue)
        {
            if (seq < _lastQueuedSnap) return;
            _lastQueuedSnap = seq;
            _snapQueue.Enqueue(snap);
            if (_deliveringSnaps) return;
            _deliveringSnaps = true;
        }
        while (true)
        {
            RunState? next;
            lock (_snapQueue)
                if (!_snapQueue.TryDequeue(out next)) { _deliveringSnaps = false; return; }
            try { StateChanged?.Invoke(next); } catch { /* a UI callback must never break the run */ }
        }
    }

    RunInfo MakeInfo()
    {
        lock (_gate)
            return new RunInfo
            {
                RunId = _runId ?? "", Plan = _header!.Plan, Status = _state.Status, Counts = _state.Counts(),
                CreatedAt = _header.At, EndedAt = _state.EndedAt,
            };
    }

    void SaveInfo()
    {
        bool have;
        lock (_gate) have = _runId is not null && _header is not null;
        if (!have) return;
        var r = _svc.Store.SaveRunInfo(MakeInfo());
        if (!r.Ok) lock (_gate) _state.Errors.Add("Could not update run.json: " + r.Error);
    }

    void CloseResources()
    {
        try { _journal?.Dispose(); } catch { }
        _journal = null;
        try { _lock?.Dispose(); } catch { }
        _lock = null;
    }

    // ───────────────────────── Control ─────────────────────────

    /// <summary>Pause between rows (journaled). False when not running.</summary>
    public bool Pause()
    {
        CancellationTokenSource? d;
        lock (_gate)
        {
            if (_state.Status != RunStatus.Running || _stopRequested) return false;
            _pauseRequested = true;
            d = _delayCts;
        }
        TryCancel(d);
        return true;
    }

    /// <summary>Resume from Paused (any reason except TestRows). False otherwise.</summary>
    public bool Resume()
    {
        lock (_gate)
        {
            if (_state.Status == RunStatus.Paused && _state.PauseReason != PauseReason.TestRows && !_stopRequested)
            {
                _resumeRequested = true;
                _wake?.TrySetResult();
                return true;
            }
            if (_state.Status == RunStatus.Running && _pauseRequested)
            {
                _pauseRequested = false;
                return true;
            }
            return false;
        }
    }

    /// <summary>Continue from AwaitingContinue (after test rows). False otherwise.</summary>
    public bool Continue()
    {
        lock (_gate)
        {
            if (_state.Status != RunStatus.AwaitingContinue || _stopRequested) return false;
            _resumeRequested = true;
            _wake?.TrySetResult();
            return true;
        }
    }

    /// <summary>Stop after the current send finishes (journaled stop). False when not running/paused.</summary>
    public bool Stop()
    {
        CancellationTokenSource? d;
        lock (_gate)
        {
            if (_state.Status is not (RunStatus.Running or RunStatus.Paused or RunStatus.AwaitingContinue or RunStatus.Stopping)) return false;
            _stopRequested = true;
            if (_state.Status == RunStatus.Running) _state.Status = RunStatus.Stopping;
            _wake?.TrySetResult();
            d = _delayCts;
        }
        TryCancel(d);
        Raise();
        return true;
    }

    /// <summary>
    /// <see cref="Stop"/> that also counts while the run is still being checked or not started yet: then no row is sent.
    /// For closing the app at any moment.
    /// </summary>
    public void RequestStop()
    {
        lock (_gate) _stopRequested = true;
        Stop();
    }

    /// <summary>Hard abort: cancels the in-flight send; that row becomes Unknown (NotSent only if the sender proved nothing was written).</summary>
    public bool Abort()
    {
        CancellationTokenSource? s, d;
        bool active;
        lock (_gate)
        {
            active = _state.Status is RunStatus.Running or RunStatus.Paused or RunStatus.AwaitingContinue or RunStatus.Stopping;
            if (!active && !_aborted) return false;
            _stopRequested = true;
            _aborted = true;
            if (_state.Status == RunStatus.Running) _state.Status = RunStatus.Stopping;
            _wake?.TrySetResult();
            s = _sendCts;
            d = _delayCts;
        }
        TryCancel(s);
        TryCancel(d);
        if (active) Raise();
        return active;
    }

    static void TryCancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    // ───────────────────────── Resend / rerun ─────────────────────────

    /// <summary>
    /// Re-renders the row with its journaled Dynamic values plus the edits, journals resend then sending/done with
    /// attempt+1, updates the state and ledger. Reason required (non-empty after trim) when the current state is
    /// Success/AlreadyExists/Unknown. Refused while a send is in flight, when the run is Running, or when the request has
    /// problems. Never throws for those cases.
    /// Also requires a reason when the ledger already has the row as sent OK, or the row was skipped for any reason other
    /// than "excluded" (duplicate key, already sent). Pending rows are refused (the run itself will send them).
    /// </summary>
    public async Task<ResendResult> ResendRowAsync(int row, string? editedBody, IReadOnlyList<KeyValueItem>? editedHeaders, string? reason, CancellationToken ct = default)
    {
        RunStatus status;
        lock (_gate) status = _state.Status;
        if (status is not (RunStatus.Paused or RunStatus.AwaitingContinue or RunStatus.Stopped or RunStatus.Finished or RunStatus.Interrupted))
            return new ResendResult { Error = status is RunStatus.Running or RunStatus.Stopping
                ? "The run is sending; pause or stop it before resending a row."
                : "There is no run to resend in." };
        if (!_sendLock.Wait(0)) return new ResendResult { Error = "A send is in flight; wait for it to finish." };
        bool ownResources = false;
        try
        {
            lock (_gate)
            {
                status = _state.Status;
                if (status is not (RunStatus.Paused or RunStatus.AwaitingContinue or RunStatus.Stopped or RunStatus.Finished or RunStatus.Interrupted))
                    return new ResendResult { Error = "The run is sending; pause or stop it before resending a row." };
                if (_runId is null || _header is null) return new ResendResult { Error = "There is no run to resend in." };
                if (_state.Get(row) is null) return new ResendResult { Error = $"Row {row} is not in this run." };
            }

            if (_journal is null)
            {
                // Not holding the run: take the lock first (all checks below must see what other engines wrote), then
                // re-read the journal. Another engine for the same run (e.g. one from RunEngine.Reopen) may have
                // resent rows since this one last looked.
                ownResources = true;
                var lk = _svc.Store.AcquireActiveLock(_runId!);
                if (!lk.Ok) return new ResendResult { Error = lk.Error };
                _lock = lk.Value;
                var j = _svc.Store.OpenJournal(_runId!);
                if (!j.Ok) return new ResendResult { Error = j.Error };
                _journal = Wrap(j.Value!);
                if (RefreshFromJournal(row) is { } changed) return new ResendResult { Error = changed };
            }

            // A run that was started here still has the secret values of then; one opened from disk uses the ones of now.
            if (_started && _secrets.Changed())
                return new ResendResult { Error = "A secret value, such as a password or token, was changed since this run started, and this run still has the old one. Open the run in Run history to send rows with the value as it is now." };
            _secrets.Hold();   // one set of values for the checks and for what is sent

            RowState rs;
            lock (_gate) rs = RunJson.Clone(_state.Get(row)!);
            if (rs.State is Outcome.Pending) return new ResendResult { Error = $"Row {row} has not been sent yet; the run will send it." };
            if (rs.State is Outcome.Sending) return new ResendResult { Error = $"Row {row} is being sent." };
            var dataRow = _plan.DataFile.Row(row);
            if (dataRow is null) return new ResendResult { Error = $"Row {row} is not in the data file." };

            // The row-level checks preflight applies (cell errors, empty business key...): an "excluded" row may have
            // been excluded precisely because preflight blocked it. A reason does not override a data error.
            List<string> blockers;
            try { blockers = Preflight.RowBlockers(_plan, dataRow); }
            catch (Exception ex) { return new ResendResult { Error = $"Row {row} could not be checked: {ex.Message}" }; }
            if (blockers.Count > 0)
                return new ResendResult { Error = $"Row {row} cannot be sent: {string.Join("; ", blockers)}. Fix the data file and start a new run." };

            if (_reopened)
            {
                Uri? now;
                try { now = _pipe.PrepareRow(_plan, dataRow, rs.Dynamic.Count > 0 ? rs.Dynamic : null, null).Uri; }
                catch (Exception ex) { return new ResendResult { Error = $"Row {row} could not be checked: {ex.Message}" }; }
                if (AddressProblem(now) is { } elsewhere) return new ResendResult { Error = elsewhere };
            }

            bool hasReason = !string.IsNullOrWhiteSpace(reason);
            if (!hasReason && Preflight.EarlierResultBlocker(dataRow) is { } earlier)
                return new ResendResult { NeedsReason = true, Error = $"Row {row}: {earlier}. Give a reason to send it." };
            if (!hasReason)
            {
                if (rs.State is Outcome.Success or Outcome.AlreadyExists or Outcome.Unknown)
                    return new ResendResult { NeedsReason = true, Error = $"Row {row} is {rs.State}: give a reason to resend it (it may create a duplicate)." };
                if (rs.State is Outcome.Skipped && !string.Equals(rs.SkipReason, "excluded", StringComparison.Ordinal))
                    return new ResendResult { NeedsReason = true, Error = $"Row {row} was skipped ({rs.SkipReason}): give a reason to send it." };
                LedgerVerdict? verdict = null;
                try
                {
                    // A damaged ledger could hide an earlier successful send of this row: refuse rather than assume.
                    var all = _svc.Ledger.ReadAll();
                    if (all.Errors.Count > 0)
                        return new ResendResult { NeedsReason = true, Error = $"The ledger could not be fully read ({string.Join(" ", all.Errors)}), so it is unknown whether row {row} was sent before: give a reason to resend it." };
                    // This run's own lines count too: an earlier attempt of this row that ended Unknown (or was left open)
                    // is not cleared by a later Failed/NotSent, and another engine may have written them.
                    var noColumns = DataRow.IdentityColumnCount(_plan.DataFile.Columns) == 0;
                    // a request sent once is known by its content, which may have been changed since: look for what this run sent, and for what would be sent now
                    var (hashNow, hashesBefore) = SendOnce.RowHashes(new RequestPreparer(_secrets, _svc.Clock), _plan, dataRow);
                    var rowHash = (noColumns ? all.Items.LastOrDefault(e => e.RunId == _runId && e.Row == row)?.RowHash : null) ?? hashNow;
                    verdict = RunLedger.Classify(all.Items, _host, _templateHash, dataRow.KeyHash(_plan.BusinessKeyColumns), rowHash,
                        legacyKeyHash: dataRow.LegacyKeyHash(_plan.BusinessKeyColumns), legacyRowHash: noColumns ? rowHash : dataRow.LegacyRowHash(),
                        earlierRowHashes: noColumns ? [hashNow, .. hashesBefore] : null);
                }
                catch (Exception ex) { return new ResendResult { Error = $"Could not check the ledger: {ex.Message}" }; }
                if (verdict is { Kind: LedgerVerdictKind.SentOk, Entry: var sent })
                    return new ResendResult { NeedsReason = true, Error = $"Row {row} was already sent OK on {sent.At:yyyy-MM-dd} in run {sent.RunId}: give a reason to resend it." };
                if (verdict is { Kind: LedgerVerdictKind.Uncertain, Entry: var unsure })
                    return new ResendResult { NeedsReason = true, Error = $"Row {row} was sent on {unsure.At:yyyy-MM-dd} in run {unsure.RunId} without a confirmed result: give a reason to resend it." };
            }

            RowOverride? edit = EditFor(row);
            if (editedBody is not null || editedHeaders is not null)
            {
                edit = new RowOverride
                {
                    Body = editedBody ?? edit?.Body,
                    Headers = editedHeaders is not null ? editedHeaders.Select(h => new KeyValueItem(h.Key, h.Value, h.Enabled)).ToList() : edit?.Headers,
                };
            }

            var a = await SendRowOnceAsync(row, dataRow, edit, hasReason ? reason!.Trim() : null, isResend: true, ct).ConfigureAwait(false);
            if (a.Refused) return new ResendResult { Error = a.Error, Problems = a.Problems };
            lock (_gate)
            {
                if (edit is not null) _edits[row] = edit;
                var cur = _state.Get(row);
                if (cur is not null) cur.Edit = edit;
                if (a.Result is not null) a.Result.RunStatus = _state.Status;
            }
            Raise(row);
            return new ResendResult { Ok = true, Result = a.Result, Error = a.FatalMessage };
        }
        catch (Exception ex)
        {
            return new ResendResult { Error = $"Resend failed: {ex.Message}" };
        }
        finally
        {
            if (!_started) _secrets.Release();
            if (ownResources)
            {
                SaveInfo();
                CloseResources();
            }
            else SaveInfo();
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Re-reads this run's journal and replaces the row states with it (status kept). Returns a refusal message when
    /// <paramref name="row"/> changed (another engine sent it since this one last looked), else null.
    /// </summary>
    string? RefreshFromJournal(int row)
    {
        var read = RunJournal.Read(_svc.Store.JournalPath(_runId!));
        if (read.Errors.Count > 0)
            return $"The journal of run {_runId} is damaged ({string.Join(" ", read.Errors)}); it is unknown what was sent, so nothing is resent.";
        var fresh = RunJournal.Replay(read.Records);
        if (fresh.Header is null) return string.Join(" ", fresh.Errors);
        lock (_gate)
        {
            var mine = _state.Get(row);
            var theirs = fresh.Get(row);
            bool changed = mine is null || theirs is null || mine.State != theirs.State || mine.Attempts != theirs.Attempts;
            Merge(fresh, keepKnownResults: false);
            if (changed)
                return $"Row {row} changed since this window loaded the run (now {theirs?.State} after {theirs?.Attempts} attempt{(theirs?.Attempts == 1 ? "" : "s")}); " +
                       "another window or process sent it. Review the row's current state, then try again.";
        }
        return null;
    }

    /// <summary>
    /// Reads the journal again under the run lock. Why the run cannot be continued as it was opened, when another window sent
    /// rows of it since: a row that failed there would be sent a second time. The new states are taken over. Else null.
    /// </summary>
    string? RowsChangedMeanwhile()
    {
        var read = RunJournal.Read(_svc.Store.JournalPath(_runId!));
        if (read.Errors.Count > 0) return $"The journal of run {_runId} is damaged ({string.Join(" ", read.Errors)}); it is unknown what was sent, so nothing is sent.";
        var fresh = RunJournal.Replay(read.Records);
        if (fresh.Header is null) return string.Join(" ", fresh.Errors);
        lock (_gate)
        {
            bool changed = fresh.Finished != _state.Finished || fresh.Rows.Any(f => _state.Get(f.Row) is not { } mine || mine.State != f.State || mine.Attempts != f.Attempts);
            if (!changed) return null;
            Merge(fresh, keepKnownResults: false);
            _state.Finished = fresh.Finished;
        }
        return "Rows of this run were sent in another Tapline window since it was opened here. Open the run again to see what is left.";
    }

    /// <summary>Takes over the rows that changed in the journal. Call under _gate.</summary>
    void Merge(RunState fresh, bool keepKnownResults)
    {
        var rows = _state.Rows.ToDictionary(r => r.Row);
        foreach (var fr in fresh.Rows)
        {
            if (rows.TryGetValue(fr.Row, out var cur))
            {
                if (cur.State == fr.State && cur.Attempts == fr.Attempts) continue;
                // an answer this engine got but could not write down is better than "no result" in the journal
                if (keepKnownResults && (cur.Attempts > fr.Attempts || (cur.Attempts == fr.Attempts && fr is { State: Outcome.Unknown, Reason: RunJournal.NoResultReason }))) continue;
                fr.Edit = cur.Edit;
            }
            rows[fr.Row] = fr;
        }
        _state.Rows = rows.Values.OrderBy(r => r.Row).ToList();
    }

    /// <summary>
    /// Takes over what another engine of the same run (Run history, another window) recorded since this one last looked.
    /// Does nothing while this engine holds the run: then nobody else can send its rows. Reads the disk; sends nothing.
    /// </summary>
    public OpResult ReloadRows()
    {
        if (!_sendLock.Wait(0)) return OpResult.Success;   // this engine is sending, so it holds the run
        try
        {
            lock (_gate) if (_runId is null || _journal is not null) return OpResult.Success;
            var read = RunJournal.Read(_svc.Store.JournalPath(_runId!));
            if (read.Errors.Count > 0) return OpResult.Fail(string.Join(" ", read.Errors));
            var fresh = RunJournal.Replay(read.Records);
            if (fresh.Header is null) return OpResult.Fail(string.Join(" ", fresh.Errors));
            lock (_gate) Merge(fresh, keepKnownResults: true);
            return OpResult.Success;
        }
        catch (Exception ex) { return OpResult.Fail(ex.Message); }
        finally { _sendLock.Release(); }
    }

    /// <summary>
    /// Failed or Unknown rows whose last attempt was sent with another body or headers than this engine would send now:
    /// edits live in memory only, so after a reopen (or an edit in another window) they are not known here.
    /// </summary>
    public IReadOnlyList<int> RowsWithLostEdit()
    {
        lock (_gate) return _state.Rows.Where(r => r.State is Outcome.Failed or Outcome.Unknown && LostEdit(r)).Select(r => r.Row).ToList();
    }

    bool LostEdit(RowState r) => _edits.TryGetValue(r.Row, out var e) ? r.SentEdit?.Matches(e) != true : r.SentEdit is not null;

    /// <summary>
    /// New plan (copy) with ParentRunId = RunId, RowsIncluded = Failed rows (+ the listed Unknown rows only), RowOverrides
    /// from current edits, ConfirmationText cleared. A Failed row with an earlier Unknown attempt (or an attempt with no
    /// result) is treated like an Unknown row: only included when listed, because the earlier attempt may have created it.
    /// Rows of <see cref="RowsWithLostEdit"/> are never included: they would go out without the edit.
    /// </summary>
    public RunPlan CreateRerunOfFailed(IEnumerable<int>? unknownRowsToInclude = null)
    {
        lock (_gate)
        {
            if (_runId is null) throw new InvalidOperationException("The run has not started; there is nothing to re-run.");
            var unknownWanted = (unknownRowsToInclude ?? []).ToHashSet();
            static bool WasUncertain(RowState r) => r.History.Any(h => h.Outcome is Outcome.Unknown or Outcome.Sending);
            var rows = _state.Rows
                .Where(r => (r.State == Outcome.Failed && !WasUncertain(r))
                            || ((r.State == Outcome.Unknown || (r.State == Outcome.Failed && WasUncertain(r))) && unknownWanted.Contains(r.Row)))
                .Where(r => !LostEdit(r))
                .Select(r => r.Row).OrderBy(r => r).ToList();
            var overrides = new Dictionary<int, RowOverride>();
            foreach (var r in rows)
                if (_edits.TryGetValue(r, out var e)) overrides[r] = RunJson.Clone(e);
            var earlier = _header is { } h ? LostEdits(h.Plan, new RunPlan()) : new();   // every edit this run was started with
            foreach (var r in rows) earlier.Remove(r);
            var p = Freeze(_plan); // never hand out this run's own frozen objects
            return new RunPlan
            {
                Collection = p.Collection, RequestId = p.RequestId, Environment = p.Environment, Globals = new(p.Globals),
                DataFile = p.DataFile, Mapping = p.Mapping.Select(RunJson.Clone).ToList(), RowsIncluded = rows,
                IncludeAlreadySent = new(), SuccessRule = p.SuccessRule is null ? null : RunJson.Clone(p.SuccessRule),
                DelayMs = p.DelayMs, StopAfterConsecutiveFailures = p.StopAfterConsecutiveFailures,
                StopOnAuthFailure = p.StopOnAuthFailure, TestFirstRows = p.TestFirstRows,
                TestFirstRowsAcknowledged = false, ConfirmationText = null, SendOptions = RunJson.Clone(p.SendOptions),
                BusinessKeyColumns = new(p.BusinessKeyColumns), ParentRunId = _runId, RetryNotSent = p.RetryNotSent,
                MaxNotSentRetries = p.MaxNotSentRetries, AcknowledgeUnsupportedScripts = p.AcknowledgeUnsupportedScripts,
                RowOverrides = overrides, EarlierRowEdits = earlier,
            };
        }
    }
}
