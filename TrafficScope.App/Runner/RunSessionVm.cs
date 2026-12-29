using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>
/// One run that was started here: a view on its <see cref="RunEngine"/>. The engine works on its own threads and is not
/// tied to any page; its light updates are collected and shown in batches on the UI thread.
/// </summary>
public sealed partial class RunSessionVm : ObservableObject
{
    static readonly TimeSpan BatchTime = TimeSpan.FromMilliseconds(60);

    readonly RunnerShellVm _shell;
    readonly RunPlan _plan;
    readonly RunEngine _engine;
    readonly DispatcherTimer _clock;
    readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object _gate = new();
    readonly Dictionary<int, RowState> _changedRows = new();
    HashSet<int> _planned;
    RunUpdate? _latest;
    bool _batchQueued;
    DateTime? _pauseUntil;   // from the engine's thread, under _gate
    DateTime _startedAt = DateTime.Now;
    DateTime? _endedAt;

    RunSessionVm(RunnerShellVm shell, RunPlan plan, RunEngine engine, string host, bool isProduction, HashSet<int> planned)
    {
        Results = new RunResultsVm(shell, plan, engine, host, isProduction);
        _shell = shell; _plan = plan; _engine = engine; _planned = planned;
        Host = host; IsProduction = isProduction;
        _engine.Updated += OnUpdated;
        Results.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(RunResultsVm.RecordErrors)) ShowErrors(); };
        _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => ShowTime());
        _clock.Stop();
    }

    public string Host { get; }
    public bool IsProduction { get; }
    public string RequestName => _plan.Request?.Name ?? "";
    public string Title => "Run · " + RequestName;
    public string Subtitle => $"{(_plan.Environment is { } e ? e.Name + " · " : "")}{Host} · {RunCheck.DataName(_plan.DataFile.FileName)}";
    public string? RunId => _engine.RunId;
    public RunEngine Engine => _engine;
    /// <summary>The rows, and what can be done with them.</summary>
    public RunResultsVm Results { get; }
    public RunRowsVm Rows => Results.Rows;
    public int Planned => _planned.Count;
    /// <summary>Completes on the UI thread after the final state is shown.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;
    /// <summary>The run waits for the user, or is over (raised on the UI thread).</summary>
    public event Action<RunSessionVm>? NeedsAttention;

    /// <summary>Starts the run. Returns the session, or why the engine refused it (then nothing was sent).</summary>
    public static async Task<(RunSessionVm? Session, IReadOnlyList<string> Errors)> StartAsync(RunnerShellVm shell, RunPlan plan, string host, bool isProduction, IReadOnlyList<int> planned, StartTicket ticket, RunEngine? reopened = null)
    {
        var engine = reopened ?? await Task.Run(() => new RunEngine(plan, shell.Library.Host.Services));   // copies the whole plan
        if (!ticket.Take(engine)) return (null, ["Tapline was asked to close."]);
        var s = new RunSessionVm(shell, plan, engine, host, isProduction, planned.ToHashSet());
        var run = Task.Run(() => engine.StartAsync(new RowProgress(s)));
        s.Completion = s.FollowAsync(run);
        await Task.WhenAny(s._begun.Task, run);
        if (!s._begun.Task.IsCompleted)
        {
            var state = await run;
            if (state.Status == RunStatus.Refused) { s._clock.Stop(); return (null, state.Errors.Count > 0 ? state.Errors : ["The run was refused."]); }
        }
        // the engine checked the rows once more when it started: count what it really sends
        if (reopened is null && engine.LastPreflight is { } p) s._planned = p.Rows.Where(r => r.Status == RowCheckStatus.Ready).Select(r => r.Row).ToHashSet();
        return (s, []);
    }

    /// <summary>Only the engine's row report says how long the server asked to wait.</summary>
    sealed class RowProgress(RunSessionVm s) : IProgress<RowResult>
    {
        public void Report(RowResult r) { lock (s._gate) s._pauseUntil = r.PauseFor is { } p ? DateTime.Now + p : null; }
    }

    // ───────── engine to screen ─────────

    void OnUpdated(RunUpdate u)   // any thread
    {
        if (u.Status is RunStatus.Refused or RunStatus.NotStarted) return;
        lock (_gate)
        {
            _latest = u;
            if (u.Row is { } r) _changedRows[r.Row] = r;
            if (_batchQueued) return;
            _batchQueued = true;
        }
        _begun.TrySetResult();
        _ = Task.Delay(BatchTime).ContinueWith(_ => Dispatcher.UIThread.Post(ShowBatch, DispatcherPriority.Background), TaskScheduler.Default);
    }

    void ShowBatch()
    {
        RunUpdate? u; List<RowState> rows; DateTime? until;
        lock (_gate)
        {
            u = _latest; rows = _changedRows.Values.OrderBy(r => r.Row).ToList(); until = _pauseUntil;
            _changedRows.Clear(); _batchQueued = false;
        }
        if (IsEnded || u is null) return;
        if (!_skippedShown) { _skippedShown = true; _ = ShowSkippedAsync(); }
        Rows.Apply(rows);
        foreach (var r in rows) if (r.State == Outcome.Sending) CurrentRow = r.Row; else if (CurrentRow == r.Row) CurrentRow = null;
        WaitUntil = until;
        Show(u.Status, u.PauseReason, u.StopReason, u.Message);
    }

    bool _skippedShown;
    /// <summary>The engine's own list of rows it will not send, with the reasons it wrote to the run record (and, in a run that is continued, the results so far).</summary>
    async Task ShowSkippedAsync()
    {
        var state = await Task.Run(_engine.Snapshot);
        if (IsEnded) return;
        Rows.Apply(state.Rows.Where(r => r.State is not (Outcome.Pending or Outcome.Sending) && Rows.Find(r.Row) is { State: Outcome.Pending }).ToList());
        ShowProgress();
    }

    async Task FollowAsync(Task<RunState> run)
    {
        RunState state;
        try { state = await run; }
        catch (Exception ex)
        {
            state = await Task.Run(_engine.Snapshot);
            state.Status = RunStatus.Stopped; state.StopReason = Core.Runner.StopReason.Error; state.Message = "Internal error: " + ex.Message;
        }
        _engine.Updated -= OnUpdated;
        if (state.Status == RunStatus.Refused) return;
        _clock.Stop();
        _endedAt = DateTime.Now;
        IsEnded = true; CurrentRow = null; WaitUntil = null;
        _runErrors = state.Errors.Distinct().Where(e => e != state.Message).ToList();
        ShowErrors();
        Rows.Finish(state);
        Results.IsOver = true;
        Show(state.Status, null, state.StopReason, state.Message);
        NeedsAttention?.Invoke(this);
    }

    IReadOnlyList<string> _runErrors = [];
    void ShowErrors() { Errors = string.Join("\n", _runErrors.Append(Results.RecordErrors).Where(e => e.Length > 0).Distinct()); OnPropertyChanged(nameof(HasErrors)); }

    /// <summary>A collection or environment was saved: this run may have old values now.</summary>
    public async void LibraryChanged() { Refresh(); await Results.CheckSecretsAsync(); Refresh(); }

    // ───────── state ─────────
    [ObservableProperty] RunStatus _status = RunStatus.Running;
    [ObservableProperty] PauseReason? _pauseReason;
    [ObservableProperty] StopReason? _stopReason;
    [ObservableProperty] string _message = "";
    [ObservableProperty] string _errors = "";
    [ObservableProperty] bool _isEnded;
    [ObservableProperty] int? _currentRow;
    [ObservableProperty] DateTime? _waitUntil;
    [ObservableProperty] bool _pauseAsked;

    public bool IsActive => !IsEnded;
    public bool IsRunning => !IsEnded && Status == RunStatus.Running;
    public bool IsStopping => !IsEnded && Status == RunStatus.Stopping;
    public bool IsWaiting => !IsEnded && Status is RunStatus.Paused or RunStatus.AwaitingContinue && !IsEnded;
    public bool CanPause => IsRunning && !PauseAsked;
    public bool CanResume => !IsEnded && Status == RunStatus.Paused && !Results.IsOutdated;
    public bool CanContinue => !IsEnded && Status == RunStatus.AwaitingContinue && !Results.IsOutdated;
    public bool CanStop => IsRunning || IsWaiting;
    /// <summary>Only useful while a row is on its way; a waiting run is ended with Stop.</summary>
    public bool CanAbort => IsRunning || IsStopping;
    public bool HasErrors => Errors.Length > 0;

    public int Done => Planned - Rows.All.Count(r => _planned.Contains(r.Row) && r.State is Outcome.Pending or Outcome.Sending);
    [ObservableProperty] double _percent;
    [ObservableProperty] string _progressText = "";
    [ObservableProperty] string _currentText = "";
    [ObservableProperty] string _elapsedText = "0:00";
    [ObservableProperty] string _waitText = "";
    public bool HasWaitText => WaitText.Length > 0;
    partial void OnWaitTextChanged(string value) => OnPropertyChanged(nameof(HasWaitText));

    void Show(RunStatus status, PauseReason? pause, StopReason? stop, string? message)
    {
        var before = (Status, PauseReason);
        Status = status; PauseReason = pause; StopReason = stop; Message = message ?? "";
        if (status != RunStatus.Running) PauseAsked = false;
        ShowProgress();
        Refresh();
        if (IsWaiting && before != (Status, PauseReason) && pause != Core.Runner.PauseReason.User) NeedsAttention?.Invoke(this);
    }

    partial void OnPauseAskedChanged(bool value) { ShowProgress(); Refresh(); }

    void Refresh()
    {
        foreach (var p in new[] { nameof(IsActive), nameof(IsRunning), nameof(IsStopping), nameof(IsWaiting), nameof(CanPause), nameof(CanResume), nameof(CanContinue), nameof(CanStop), nameof(CanAbort), nameof(HasErrors),
                     nameof(StateTitle), nameof(Explanation), nameof(HasExplanation), nameof(IsWarning), nameof(IsError), nameof(IsSuccess), nameof(CardText), nameof(CardCounts) }) OnPropertyChanged(p);
        Results.StateChanged();
        foreach (var c in new IRelayCommand[] { PauseCommand, ResumeCommand, ContinueCommand, StopCommand, AbortCommand }) c.NotifyCanExecuteChanged();
    }

    void ShowProgress()
    {
        var done = Done;
        Percent = Planned == 0 ? 100 : 100.0 * done / Planned;
        ProgressText = $"{done:N0} of {RunCheck.RowsText(Planned)}";
        CurrentText = IsEnded ? "" : CurrentRow is { } r ? PauseAsked ? $"Pausing after row {r:N0}" : IsStopping ? $"Stopping after row {r:N0}" : $"Sending row {r:N0}"
            : PauseAsked ? "Pausing" : IsWaiting ? "Nothing is being sent" : IsStopping ? "Stopping" : "";
        ShowTime();
    }

    void ShowTime()
    {
        var t = (_endedAt ?? DateTime.Now) - _startedAt;
        ElapsedText = t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        WaitText = WaitUntil is not { } u || !IsWaiting ? "" : u > DateTime.Now
            ? $"Wait until {u.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} ({Math.Ceiling((u - DateTime.Now).TotalSeconds):N0} s left)." : "The time the server asked for is over.";
        if (!IsEnded && !_clock.IsEnabled) _clock.Start();
    }

    // ───────── explanations ─────────

    int Left => Planned - Done;
    int Count(RowGroup g) => Rows.Count(g);
    RunRowVm? Last(params RowGroup[] groups) => Rows.All.LastOrDefault(r => r.Attempts > 0 && groups.Contains(r.Group));

    public string StateTitle => IsEnded
        ? Status == RunStatus.Finished ? "Finished" : StopReason switch
        {
            Core.Runner.StopReason.User => "Stopped by you", Core.Runner.StopReason.Aborted => "Aborted",
            Core.Runner.StopReason.AuthFailure => "Stopped: the server refused the sign-in",
            Core.Runner.StopReason.ConsecutiveFailures => _plan.StopAfterConsecutiveFailures == 1 ? "Stopped: a row did not succeed" : $"Stopped: {_plan.StopAfterConsecutiveFailures} rows in a row did not succeed",
            Core.Runner.StopReason.JournalError => "Stopped: the run record could not be written",
            _ => "Stopped: something went wrong",
        }
        : Status switch
        {
            RunStatus.AwaitingContinue => "Test row sent. Please check it",
            RunStatus.Paused => PauseReason switch
            {
                Core.Runner.PauseReason.UnknownOutcome => "Paused: a row has no clear result", Core.Runner.PauseReason.RetryAfter => "Paused: the server asked to wait", _ => "Paused",
            },
            RunStatus.Stopping => "Stopping", _ => PauseAsked ? "Pausing" : "Running",
        };

    const string RunAgain = "To send the rest, continue this run from Run history, or start a new run with the same file. Rows that were sent OK, or got no clear answer, are left out.";

    public string Explanation
    {
        get
        {
            if (IsWaiting && _notNow.Length > 0) return "The run does not go on. " + _notNow;
            if (!IsEnded && Results.IsOutdated) return IsWaiting
                ? "The request or the environment was changed since this run started, and this run still has the old values, so it does not go on. Press Stop, then open the run in Run history to send the rest with the values as they are now."
                : "The request or the environment was changed since this run started. The run still sends the values it was started with. Press Stop if that is not right.";
            if (!IsEnded) return Status switch
            {
                RunStatus.AwaitingContinue => TestExplanation(),
                RunStatus.Paused => PauseReason switch
                {
                    Core.Runner.PauseReason.UnknownOutcome => $"{(Last(RowGroup.Unknown) is { } r ? $"Row {r.Row}: {Dot(r.Reason)} " : "")}The server may have saved it. Look for this record in the target system. Resume goes on with the next row and does not send this one again.",
                    Core.Runner.PauseReason.RetryAfter => Dot(Message) + " Resume goes on with the next row.",
                    _ => $"Nothing is being sent. {RunCheck.RowsText(Left)} left.",
                },
                RunStatus.Stopping => "The row that is on its way is finished first, so its result is known. Then the run stops.",
                _ => PauseAsked ? "The row that is on its way is finished first." : "",
            };
            var unknown = Count(RowGroup.Unknown) is > 0 and var n ? $" {RunCheck.RowsText(n)} with the status Unknown may have been saved: look in the target system before sending {(n == 1 ? "it" : "them")} again." : "";
            if (Status == RunStatus.Finished) return $"All {RunCheck.RowsText(Planned)} were handled.".Replace("All 1 row were", "The row was") + unknown;
            var left = Left > 0 ? $" {RunCheck.RowsText(Left)} {(Left == 1 ? "was" : "were")} not sent." : "";
            return StopReason switch
            {
                Core.Runner.StopReason.AuthFailure => $"{(Last(RowGroup.Failed) is { } r ? $"Row {r.Row} got HTTP {r.Http}. " : "")}Every following row would get the same answer.{left} Update the token or password on the Collections page. {RunAgain}{unknown}",
                Core.Runner.StopReason.ConsecutiveFailures => $"The run stopped itself so the same mistake is not repeated.{left} Read the reasons below, fix the cause and start again. {RunAgain}{unknown}",
                Core.Runner.StopReason.Aborted => $"The connection was cut.{left}{unknown} {RunAgain}",
                Core.Runner.StopReason.User => $"The rows sent so far are kept with their results.{left}{unknown} {RunAgain}",
                Core.Runner.StopReason.JournalError => $"{Dot(Message)}{left}{unknown} Check that the disk is not full before you start again.",
                _ => $"{Dot(Message)}{left}{unknown}",
            };
        }
    }

    string TestExplanation()
    {
        var sent = Rows.All.Where(r => r.Attempts > 0 && _planned.Contains(r.Row)).ToList();
        var text = sent.Count == 1 ? $"Row {sent[0].Row}: {sent[0].StatusText}{(sent[0].Http.Length > 0 ? $" (HTTP {sent[0].Http})" : "")}{(sent[0].Reason.Length > 0 ? ". " + Dot(sent[0].Reason) : ".")}"
            : $"{RunCheck.RowsText(sent.Count)} sent: {sent.Count(r => r.IsSuccess || r.IsExists):N0} went well, {sent.Count(r => !r.IsSuccess && !r.IsExists):N0} did not.";
        if (sent.Any(r => r.IsUnknown)) text += " An Unknown row may have been saved.";
        return $"{text} Open the record in the target system and look at every field. If it is right, press Continue to send {(Left == 1 ? "the last row" : "the other " + RunCheck.RowsText(Left))}. If not, press Stop.";
    }

    static string Dot(string s) { s = s.Trim(); return s.Length == 0 || s[^1] is '.' or '!' or '?' ? s : s + "."; }

    /// <summary>The run waits or goes on with old values: the reason stays in sight, also in a short window.</summary>
    public bool KeepsExplanation => !IsEnded && (Results.IsOutdated || (IsWaiting && _notNow.Length > 0));
    public bool HasExplanation => Explanation.Length > 0;
    public bool IsSuccess => IsEnded && Status == RunStatus.Finished && Count(RowGroup.Failed) + Count(RowGroup.Unknown) + Count(RowGroup.NotSent) == 0;
    public bool IsError => IsEnded && Status != RunStatus.Finished && StopReason != Core.Runner.StopReason.User;
    public bool IsWarning => !IsSuccess && !IsError && (IsEnded || IsWaiting);

    /// <summary>For the small card in the sidebar.</summary>
    public string CardText => $"{ProgressText}{(CurrentText.Length > 0 && !IsWaiting ? " · " + CurrentText : "")}";
    public string CardCounts => string.Join(" · ", new[] { RowGroup.Success, RowGroup.Failed, RowGroup.AlreadyExists, RowGroup.Unknown, RowGroup.NotSent }
        .Where(g => Count(g) > 0).Select(g => $"{Count(g):N0} {RunRowsVm.Label(g).ToLowerInvariant()}"));

    // ───────── control ─────────

    [RelayCommand(CanExecute = nameof(CanPause))]
    async Task Pause() { PauseAsked = true; if (!await Task.Run(_engine.Pause)) PauseAsked = false; }

    [RelayCommand(CanExecute = nameof(CanResume))]
    async Task Resume() { if (CanResume && await MayGoOnAsync() && CanResume) await Task.Run(_engine.Resume); }

    [RelayCommand(CanExecute = nameof(CanContinue))]
    async Task Continue() { if (CanContinue && await MayGoOnAsync() && CanContinue) await Task.Run(_engine.Continue); }

    /// <summary>Why the run cannot go on although nothing it uses is known to be changed: a file is gone, for example.</summary>
    string _notNow = "";
    /// <summary>Another Tapline window may have changed the request or the environment while this run waited.</summary>
    async Task<bool> MayGoOnAsync()
    {
        var problem = await Results.DiskProblemAsync();
        _notNow = problem is null || Results.IsOutdated ? "" : problem + " Or press Stop.";   // outdated has its own text
        Refresh();
        return problem is null;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    Task Stop() => Task.Run(_engine.Stop);

    [RelayCommand(CanExecute = nameof(CanAbort))]
    async Task Abort()
    {
        if (_shell.Ui is not { } ui) return;
        var row = CurrentRow is { } r ? $"Row {r} is on its way to {Host}. " : "";
        if (!await ui.ConfirmAsync("Cut the connection now?",
                $"{row}The server may have saved the row already, but its answer will be lost. The row becomes Unknown, and you have to look in the target system yourself.\n\nStop is safer: it waits for the answer and then stops.", "Abort")) return;
        if (!IsEnded) await Task.Run(_engine.Abort);
    }
}
