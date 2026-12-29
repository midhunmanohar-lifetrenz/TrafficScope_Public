using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;
using TrafficScope.ViewModels;

namespace TrafficScope.Runner;

/// <summary>
/// A run that was asked for but does not send yet: its rows are being checked again. It counts as a run, so closing the
/// app asks first and can still call it off. Used on the UI thread only.
/// </summary>
public sealed class StartTicket
{
    readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    RunEngine? _engine;
    bool _cancelled;
    public Task Done => _done.Task;
    public void End() => _done.TrySetResult();
    public void Cancel() { _cancelled = true; _engine?.RequestStop(); }
    /// <summary>False when the start was called off: the engine must not be started.</summary>
    public bool Take(RunEngine engine) { _engine = engine; return !_cancelled; }
}

/// <summary>
/// The Runner page: preparing a run, or the run itself. The run belongs to this object and not to the page, so it goes
/// on while other pages are open; the sidebar card shows it there.
/// </summary>
public sealed partial class RunnerVm : ObservableObject
{
    readonly RunnerShellVm _shell;

    public RunnerVm(RunnerShellVm shell) { _shell = shell; Setup = new RunSetupVm(this, shell); shell.Library.Changed += () => Session?.LibraryChanged(); }

    public RunSetupVm Setup { get; }
    /// <summary>The run that is going on, or the last one until a new run is prepared.</summary>
    [ObservableProperty] RunSessionVm? _session;
    bool _seen;

    public bool ShowSetup => Session is null;
    public bool ShowSession => Session is not null;
    /// <summary>A run is going on or is being started.</summary>
    public bool IsActive => _starting is not null || HasLiveSession;
    bool HasLiveSession => Session is { IsEnded: false };

    StartTicket? _starting;
    /// <summary>Taken from the click on Start until the run goes on or is refused. Null: another run is going on or starting.</summary>
    public StartTicket? BeginStart()
    {
        if (IsActive) return null;
        _starting = new StartTicket();
        Refresh();
        return _starting;
    }
    public void EndStart(StartTicket ticket) { if (ReferenceEquals(ticket, _starting)) _starting = null; ticket.End(); Refresh(); }
    /// <summary>On other pages: while a run goes on, and after its end until the user has seen the result.</summary>
    public bool ShowCard => Session is { } s && _shell.CurrentPage != ShellPage.Runner && (!s.IsEnded || !_seen);
    public string CardTitle => Session is not { } s ? "" : s.IsEnded ? s.Status == RunStatus.Finished ? "Run finished" : "Run stopped" : s.IsWaiting ? "Run waits for you" : s.IsStopping ? "Run is stopping" : "Run in progress";
    public bool CardIsActive => IsActive && !CardNeedsUser;
    public bool CardNeedsUser => Session is { IsWaiting: true } or { IsError: true };
    public bool CardIsDone => Session is { IsEnded: true, IsError: false };

    partial void OnSessionChanged(RunSessionVm? value) => Refresh();

    void Refresh()
    {
        foreach (var p in new[] { nameof(ShowSetup), nameof(ShowSession), nameof(IsActive), nameof(ShowCard), nameof(CardTitle), nameof(CardIsActive), nameof(CardNeedsUser), nameof(CardIsDone) }) OnPropertyChanged(p);
        NewRunCommand.NotifyCanExecuteChanged();
        Setup.ShowStart();
    }

    /// <summary>Starts exactly this plan. Null = it is running; else why it was refused.</summary>
    public async Task<IReadOnlyList<string>?> StartAsync(RunPlan plan, StartTicket ticket)
    {
        if (HasLiveSession) return ["Another run is still going on."];
        var check = Setup.Check;
        if (check is null || !ReferenceEquals(check.Plan, plan)) return ["The rows have to be checked first."];
        var planned = check.Report.Rows.Where(r => r.Status == RowCheckStatus.Ready).Select(r => r.Row).ToList();
        var (session, errors) = await RunSessionVm.StartAsync(_shell, plan, check.Report.Server, check.Report.IsProduction, planned, ticket);
        if (session is null) return errors;
        Follow(session);
        return null;
    }

    void Follow(RunSessionVm session)
    {
        _seen = false;
        session.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(RunSessionVm.IsActive)) Refresh(); };
        session.NeedsAttention += Attention;
        Session = session;
        if (session.IsEnded) Attention(session);   // a very short run may be over already
    }

    void Attention(RunSessionVm s)
    {
        if (!ReferenceEquals(s, Session)) return;
        if (_shell.CurrentPage == ShellPage.Runner) _seen = s.IsEnded;
        else _shell.Notify($"{s.StateTitle}. {(s.IsEnded ? s.CardCounts + "." : "Open the Runner page.")}", s.IsError ? NoticeKind.Error : s.IsSuccess ? NoticeKind.Success : NoticeKind.Warning);
        Refresh();
    }

    public void PageChanged()
    {
        if (_shell.CurrentPage == ShellPage.Runner) { if (Session is { IsEnded: true } s) { _seen = true; _ = s.Results.RefreshAsync(); } Setup.PageShown(); }
        Refresh();
    }

    /// <summary>Back to the form for the next run. The finished run stays on disk with its results.</summary>
    [RelayCommand(CanExecute = nameof(CanMakeNewRun))]
    void NewRun() { if (!CanMakeNewRun) return; Session = null; Setup.AfterRun(); }
    public bool CanMakeNewRun => !IsActive && !IsResending;

    // ───────── one row sent again (here or in Run history) ─────────
    int _resends;
    TaskCompletionSource? _resendsDone;
    public bool IsResending => _resends > 0;
    /// <summary>A row is on its way: the app must not close before its answer is written down.</summary>
    public async void Track(Task resend)
    {
        _resends++; _resendsDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously); Refresh();
        try { await resend; } catch { /* shown by the caller */ }
        if (--_resends > 0) return;
        var done = _resendsDone; _resendsDone = null;
        Refresh();
        done?.TrySetResult();   // only now: who waits for it must not see a resend any more
    }

    /// <summary>Prepares a run with the failed rows of an earlier one: the engine's plan, checked and confirmed like any other. Null = shown; else why not.</summary>
    public async Task<string?> OpenRerunAsync(RunPlan plan, int leftOut, IReadOnlyList<int> lostEdits)
    {
        await _shell.Library.EnsureLoadedAsync();
        if (IsActive) return "Another run is going on. Wait until it ends, or stop it.";
        if (Setup.OpenRerun(plan, leftOut, lostEdits) is { } error) return error;
        Session = null;
        _shell.ShowRunnerPage();
        return null;
    }

    /// <summary>Goes on with an unfinished run that was reopened from disk. Null = it is running; else why it was refused.</summary>
    public async Task<IReadOnlyList<string>?> ContinueAsync(RunPlan plan, RunEngine reopened, string host, bool isProduction, IReadOnlyList<int> remaining, StartTicket ticket)
    {
        if (HasLiveSession) return ["Another run is still going on."];
        var (session, errors) = await RunSessionVm.StartAsync(_shell, plan, host, isProduction, remaining, ticket, reopened);
        if (session is null) return errors;
        Follow(session);
        _shell.ShowRunnerPage();
        return null;
    }

    [RelayCommand] void OpenPage() => _shell.ShowRunnerPage();

    public void Open(RunTarget target)
    {
        if (IsActive) { _shell.Notify("A run is still going on. Wait until it ends, or stop it, before you prepare the next one.", NoticeKind.Warning); return; }
        Session = null;
        Setup.Open(target);
    }

    /// <summary>The computer shuts down and there is no time to ask or wait: no further row is sent.</summary>
    public void StopNow() { _starting?.Cancel(); if (HasLiveSession) Session!.Engine.RequestStop(); }

    /// <summary>Before the app closes: lets the row on its way finish, then ends the run.</summary>
    public async Task StopAndWaitAsync()
    {
        if (_starting is { } start) { start.Cancel(); await start.Done; }
        if (Session is { IsEnded: false } s)
        {
            await Task.Run(s.Engine.RequestStop);
            await s.Completion;
        }
        while (_resendsDone is { } resends) await resends.Task;
    }
}
