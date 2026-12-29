using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;
using TrafficScope.ViewModels;

namespace TrafficScope.Runner;

public sealed record CountPill(RowGroup Group, int Count)
{
    public string Text => $"{Count:N0} {RunRowsVm.Label(Group).ToLowerInvariant()}";
    public bool IsSuccess => Group == RowGroup.Success;
    public bool IsFailed => Group == RowGroup.Failed;
    public bool IsExists => Group == RowGroup.AlreadyExists;
    public bool IsUnknown => Group == RowGroup.Unknown;
    public bool IsNotSent => Group == RowGroup.NotSent;
}

/// <summary>One run in the list. <paramref name="unfinished"/>: rows are left, or a row was on its way when the app ended.</summary>
public sealed class HistoryItemVm(string id, RunPlanSnapshot plan, DateTime createdUtc, RunCounts counts, RunStatus status, UnfinishedRun? unfinished, bool running, bool here)
{
    public string RunId { get; } = id;
    public RunPlanSnapshot Plan { get; } = plan;
    public DateTime At { get; } = createdUtc.ToLocalTime();
    public string AtText => At.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
    public string Title => Plan.RequestName;
    public string Where => string.Join(" · ", new[] { Plan.EnvironmentName, Plan.Server }.Where(s => !string.IsNullOrEmpty(s)));
    public string What => $"{Plan.CollectionName} · {RunCheck.DataName(Plan.DataFileName)}";
    public bool IsProduction => Plan.IsProduction;
    public bool IsRerun => Plan.ParentRunId is not null;
    /// <summary>Another Tapline window (or this one) is sending rows of this run now.</summary>
    public bool IsRunning { get; } = running;
    public bool IsHere { get; } = here;
    public bool IsUnfinished => !IsRunning && (unfinished is not null || status != RunStatus.Finished);
    public int Pending => counts.Pending;
    public string StateText => IsRunning ? IsHere ? "Running" : "Running elsewhere" : !IsUnfinished ? "Finished"
        : unfinished is { State.Finished: true } ? "Check a row" : status == RunStatus.Stopped ? "Stopped" : "Interrupted";
    public IReadOnlyList<CountPill> Counts { get; } = new CountPill[]
    {
        new(RowGroup.Success, counts.Success), new(RowGroup.Failed, counts.Failed), new(RowGroup.AlreadyExists, counts.AlreadyExists),
        new(RowGroup.Unknown, counts.Unknown), new(RowGroup.NotSent, counts.NotSent + (running ? 0 : counts.Pending + counts.Sending)),
    }.Where(c => c.Count > 0).ToList();
    public string FullText => $"{Title}, {AtText}, {Where}, {StateText}, {string.Join(", ", Counts.Select(c => c.Text))}";
}

/// <summary>The Run history page: every run on this computer, newest first, and one opened run.</summary>
public sealed partial class HistoryVm : ObservableObject
{
    readonly RunnerShellVm shell;
    public HistoryVm(RunnerShellVm shell) { this.shell = shell; shell.Library.Changed += LibraryChanged; }

    [ObservableProperty] IReadOnlyList<HistoryItemVm> _items = [];
    [ObservableProperty] bool _isLoading;
    [ObservableProperty] bool _isOpening;
    [ObservableProperty] bool _loaded;
    [ObservableProperty] string _errorText = "";
    [ObservableProperty] string _unfinishedText = "";
    [ObservableProperty] HistoryRunVm? _open;
    int _loads;

    public bool ShowList => Open is null;
    public bool ShowOpen => Open is not null;
    public bool IsEmpty => Loaded && Items.Count == 0;
    public bool HasError => ErrorText.Length > 0;
    public bool HasUnfinished => UnfinishedText.Length > 0;
    partial void OnOpenChanged(HistoryRunVm? oldValue, HistoryRunVm? newValue) { oldValue?.Detach(); OnPropertyChanged(nameof(ShowList)); OnPropertyChanged(nameof(ShowOpen)); }
    partial void OnItemsChanged(IReadOnlyList<HistoryItemVm> value) => OnPropertyChanged(nameof(IsEmpty));
    partial void OnLoadedChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));
    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnUnfinishedTextChanged(string value) => OnPropertyChanged(nameof(HasUnfinished));

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var load = ++_loads;
        IsLoading = true;
        try
        {
            var store = shell.Library.Host.Runs;
            var active = shell.Run.Session is { IsEnded: false } s ? s.RunId : null;
            var (items, errors) = await Task.Run(() => Read(store, active));
            if (load != _loads) return;
            Items = items;
            ErrorText = errors.Count == 0 ? "" : $"{(errors.Count == 1 ? "One run" : $"{errors.Count:N0} runs")} could not be read: " + string.Join("\n", errors.Take(3)) + (errors.Count > 3 ? "\nand more" : "");
            var broken = items.Count(i => i.StateText == "Interrupted");
            var check = items.Count(i => i.StateText == "Check a row");
            UnfinishedText = string.Join(" ", new[]
            {
                broken > 0 ? $"{(broken == 1 ? "One run was" : $"{broken:N0} runs were")} interrupted: Tapline closed while rows were being sent. Open {(broken == 1 ? "it" : "them")} to see which row was on its way. Nothing is sent again by itself." : "",
                check > 0 ? $"{(check == 1 ? "One run has a row" : $"{check:N0} runs have a row")} that was on its way when Tapline closed and still has no clear result. Look for it in the target system." : "",
            }.Where(x => x.Length > 0));
            Loaded = true;
        }
        catch (Exception ex) { if (load == _loads) ErrorText = "The runs could not be read: " + ex.Message; }
        finally { if (load == _loads) IsLoading = false; }
    }

    static (List<HistoryItemVm>, List<string>) Read(RunStore store, string? activeHere)
    {
        var infos = store.ListRuns();
        var open = store.LoadUnfinished();
        var held = store.ReadActiveLock() is { Stale: false } l ? l.RunId : null;
        bool Running(string id) => id == held || id == activeHere;
        var unfinished = open.Items.ToDictionary(u => u.RunId);
        var list = infos.Items.Select(i =>
        {
            var u = unfinished.GetValueOrDefault(i.RunId);
            // run.json is written at the start and the end; after a crash only the run record is right
            return new HistoryItemVm(i.RunId, i.Plan, i.CreatedAt, u?.State.Counts() ?? i.Counts, i.Status, u, Running(i.RunId), i.RunId == activeHere);
        }).ToList();
        var known = list.Select(i => i.RunId).ToHashSet();
        list.AddRange(open.Items.Where(u => !known.Contains(u.RunId)).Select(u =>
            new HistoryItemVm(u.RunId, u.Header.Plan, u.Header.At, u.State.Counts(), u.State.Status, u, Running(u.RunId), u.RunId == activeHere)));
        // a run whose run.json is damaged but whose record is fine is in the list, so it is no error
        return (list.OrderByDescending(i => i.At).ThenByDescending(i => i.RunId, StringComparer.Ordinal).ToList(), open.Errors.Concat(infos.Errors.Where(e => !unfinished.Keys.Any(e.Contains))).Distinct().ToList());
    }

    [RelayCommand]
    async Task OpenRun(HistoryItemVm? item)
    {
        if (item is null || IsOpening) return;
        if (shell.Run.Session is { IsEnded: false } s && s.RunId == item.RunId) { shell.ShowRunnerPage(); return; }
        IsOpening = true;
        try
        {
            await shell.Library.EnsureLoadedAsync();
            Open = await HistoryRunVm.OpenAsync(shell, this, item.RunId);
            await ReopenIfChangedAsync();
        }
        catch (Exception ex) { shell.Notify("The run could not be opened: " + ex.Message, NoticeKind.Error); }
        finally { IsOpening = false; }
    }

    void LibraryChanged() { Open?.LibraryChanged(); _ = ReopenIfChangedAsync(); }

    bool _reopening;
    /// <summary>
    /// The saved request or environment of the opened run was changed: opens the run again, so the page shows, checks and
    /// sends the values as they are now. Until that is done nothing can be sent from it.
    /// </summary>
    public async Task ReopenIfChangedAsync()
    {
        if (_reopening) return;
        _reopening = true;
        try
        {
            while (Open is { IsOutdated: true, IsBusy: false } old)
            {
                var fresh = await HistoryRunVm.OpenAsync(shell, this, old.RunId);
                if (!ReferenceEquals(Open, old) || old.IsBusy) { fresh.Detach(); continue; }
                fresh.TakeOver(old);
                Open = fresh;
            }
        }
        catch (Exception ex) { shell.Notify("The run could not be opened again after the change: " + ex.Message, NoticeKind.Error); }
        finally { _reopening = false; }
    }

    [RelayCommand]
    async Task Back() { if (Open is { Results.IsResending: true }) return; Open = null; await RefreshAsync(); }
    public void Close() => Open = null;
}

/// <summary>
/// A run opened from disk. The engine reopens it with the saved request and environment; when it refuses (the request, the
/// server or the data copy changed), the results stay readable and downloadable, but nothing can be sent from here.
/// </summary>
public sealed partial class HistoryRunVm : ObservableObject
{
    readonly RunnerShellVm _shell;
    readonly HistoryVm _owner;
    readonly RunPlanSnapshot _header;
    readonly IReadOnlyList<int> _remaining;
    readonly IReadOnlyList<string> _changes;
    readonly RunState _state;
    readonly bool _requestChanged;
    readonly RunPlan? _plan;
    readonly SavedState _saved;

    HistoryRunVm(RunnerShellVm shell, HistoryVm owner, Read r)
    {
        _shell = shell; _owner = owner; _header = r.State.Header!.Plan; _state = r.State; _changes = r.Changes; _requestChanged = r.RequestChanged; _plan = r.Plan;
        _remaining = r.State.Finished ? [] : _header.PlannedRows.Where(n => r.State.Get(n)?.State == Outcome.Pending).ToList();
        IsProduction = _header.IsProduction || r.Engine?.LastPreflight?.IsProduction == true || RunCheck.ProductionOwner(_header.Host, shell.Library.Environments) is not null;
        _saved = new SavedState(shell.Library, _header.CollectionId, _header.RequestId, _header.EnvironmentId, r.Collection, r.Environment, _header.Host, IsProduction);
        Host = r.Engine is { } run ? RunAddress.Display(run.Server) : _header.Server;   // the engine asks for the text with its own server; the record of an older version may not name the port
        _secrets = r.Secrets;
        Results = r.Engine is { } e
            ? new RunResultsVm(shell, r.Plan!, e, Host, IsProduction)
            : new RunResultsVm(shell, r.Data, r.State, _header.BusinessKeyColumns, _header.RequestName, Host, IsProduction, r.ReadOnly, r.HasData);
        Results.Rows.Finish(r.State);
        Results.IsOver = true;
        Results.PropertyChanged += (_, x) => { if (x.PropertyName == nameof(RunResultsVm.IsResending)) { ShowContinue(); _ = _owner.ReopenIfChangedAsync(); } else if (x.PropertyName == nameof(RunResultsVm.RecordErrors)) ShowContinue(); };
        Results.Rows.CountsChanged += ShowContinue;
        shell.Run.PropertyChanged += RunChanged;
        ContinueBlock = FindBlock(r.Engine);
        _sameRequests = r.Engine?.LastPreflight?.SameRequestWarnings ?? [];
    }
    void RunChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RunnerVm.IsActive)) { ShowContinue(); Results.StateChanged(); }
    }
    public void Detach() => _shell.Run.PropertyChanged -= RunChanged;

    sealed record Read(RunState State, DataFile Data, bool HasData, RunPlan? Plan, RunEngine? Engine, string ReadOnly, IReadOnlyList<string> Changes, bool RequestChanged, RunCollection? Collection, RunEnvironment? Environment, SecretCheck Secrets = SecretCheck.NoSecrets);

    public static async Task<HistoryRunVm> OpenAsync(RunnerShellVm shell, HistoryVm owner, string runId)
    {
        var library = shell.Library;
        var (collections, environments) = (library.Collections, library.Environments);
        var read = await Task.Run(() => Load(library.Host, runId, collections, environments));
        return new HistoryRunVm(shell, owner, read);
    }

    static Read Load(RunnerHost host, string runId, IReadOnlyList<RunCollection> collections, IReadOnlyList<RunEnvironment> environments)
    {
        var st = host.Runs.LoadRunState(runId);
        if (!st.Ok) throw new InvalidOperationException(st.Error);
        var state = st.Value!;
        var h = state.Header!.Plan;
        var collection = collections.FirstOrDefault(c => c.Id == h.CollectionId);
        var environment = h.EnvironmentId is { } id ? environments.FirstOrDefault(e => e.Id == id) : null;
        var data = host.Runs.LoadDataSnapshot(runId);
        if (!data.Ok)
            return new Read(state, new DataFile { FileName = h.DataFileName, Rows = state.Rows.Select(r => new DataRow { Number = r.Row }).ToList() }, false, null, null,
                "The copy of the data file cannot be used, so rows cannot be sent or downloaded: " + data.Error, [], false, collection, environment);
        Read ReadOnly(string why) => new(state, data.Value!, true, null, null, why, [], false, collection, environment);
        if (collection?.FindRequest(h.RequestId) is null)
            return ReadOnly("The request of this run is no longer in a collection, so rows cannot be sent from here. You can still download them.");
        if (h.EnvironmentId is not null && environment is null)
            return ReadOnly($"The environment \"{h.EnvironmentName}\" of this run was deleted, so rows cannot be sent from here. You can still download them.");
        var plan = PlanOf(h, data.Value!, collection, environment, null);
        var engine = RunEngine.Reopen(runId, plan, host.Services);
        if (!engine.Ok) return ReadOnly("Rows of this run cannot be sent from here. " + engine.Error);
        var now = RunPlanSnapshot.Create(plan, runId, h.Host, h.IsProduction, [], [], h.CreatedAt);
        var changes = new List<string>();
        void Compare<T>(string what, T a, T b) { if (RunJson.Serialize(a) != RunJson.Serialize(b)) changes.Add(what); }
        Compare("headers", h.RequestTemplate.Headers, now.RequestTemplate.Headers);
        Compare("body", h.RequestTemplate.Body, now.RequestTemplate.Body);
        var requestChanged = changes.Count > 0;
        Compare("sign-in", h.Auth, now.Auth);
        Compare("collection variables", h.CollectionVariables, now.CollectionVariables);
        Compare("environment variables", h.EnvironmentVariables, now.EnvironmentVariables);
        return new Read(engine.Value!.Snapshot(), data.Value!, true, plan, engine.Value, "", changes, requestChanged, collection, environment, engine.Value.CheckSecrets());
    }

    /// <summary>The run's own settings with the saved request and environment (secrets are only there, never in the run record).</summary>
    static RunPlan PlanOf(RunPlanSnapshot h, DataFile data, RunCollection collection, RunEnvironment? environment, string? confirmation) => new()
    {
        Collection = collection, RequestId = h.RequestId, Environment = environment, DataFile = data, Mapping = h.Mapping,
        RowsIncluded = h.RowsIncluded, ExcludedReasons = h.Skipped.ToDictionary(s => s.Row, s => s.Reason), IncludeAlreadySent = h.IncludeAlreadySent,
        SuccessRule = h.Rule, DelayMs = h.DelayMs, StopAfterConsecutiveFailures = h.StopAfterConsecutiveFailures, StopOnAuthFailure = h.StopOnAuthFailure,
        TestFirstRows = Math.Max(1, h.TestFirstRows), SendOptions = h.SendOptions, BusinessKeyColumns = h.BusinessKeyColumns, ParentRunId = h.ParentRunId,
        ConfirmationText = confirmation, AcknowledgeUnsupportedScripts = true,   // acknowledged when the run was started
    };

    public RunResultsVm Results { get; }
    /// <summary>The saved request or environment changed after this run was opened here.</summary>
    public bool IsOutdated => _saved.Changed();
    /// <summary>Something is being sent or started: not the moment to open the run again.</summary>
    public bool IsBusy => IsStarting || Results.IsResending;
    public void LibraryChanged() { if (!IsOutdated) return; Confirmation = ""; ShowContinue(); Results.StateChanged(); }
    /// <summary>Keeps the user's place when the run is opened again. The typed confirmation is not kept.</summary>
    public void TakeOver(HistoryRunVm old)
    {
        if (old.Results.HasDrafts) _shell.Notify("The request or the environment was changed, so the body you typed was replaced by the new one.", NoticeKind.Warning);   // it had the old values in it
        Results.Rows.Search = old.Results.Rows.Search;
        Results.Rows.Filter = old.Results.Rows.Filter;
        if (old.Results.Detail?.Row.Row is { } row) Results.Rows.Selected = Results.Rows.Find(row);
        IsContinuing = old.IsContinuing;
        ContinueError = old.ContinueError;
    }
    public string RunId => _header.RunId;
    public bool IsProduction { get; }
    public string Title => _header.RequestName;
    public string Subtitle => string.Join(" · ", new[]
    {
        _header.EnvironmentName, Host, RunCheck.DataName(_header.DataFileName), _header.CreatedAt.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture),
        _header.ParentRunId is not null ? "re-run of failed rows" : null,
    }.Where(s => !string.IsNullOrEmpty(s)));

    int Unknown => Results.Rows.Count(RowGroup.Unknown);
    public string StateTitle => _state.Finished ? "" : _state.StopReason switch
    {
        Core.Runner.StopReason.User => "Stopped by you", Core.Runner.StopReason.Aborted => "Aborted", Core.Runner.StopReason.AuthFailure => "Stopped: the server refused the sign-in",
        Core.Runner.StopReason.ConsecutiveFailures => "Stopped: too many rows in a row did not succeed", null => "Interrupted: Tapline closed during this run", _ => "Stopped: something went wrong",
    };
    public string StateText
    {
        get
        {
            var lines = new List<string>();
            var open = _state.Rows.Where(r => r.State == Outcome.Unknown && r.Reason == RunJournal.NoResultReason && Results.Rows.Find(r.Row) is { IsUnknown: true }).Select(r => r.Row).ToList();
            if (open.Count > 0) lines.Add($"Row {string.Join(", ", open.Take(10))} was on its way when Tapline closed, so its result is unknown. Look for it in the target system. It is not sent again by itself.");
            else if (Unknown > 0) lines.Add($"{RunCheck.RowsText(Unknown)} got no clear answer and may have been saved. Look in the target system before you send {(Unknown == 1 ? "it" : "them")} again.");
            if (_remaining.Count > 0) lines.Add($"{RunCheck.RowsText(_remaining.Count)} {(_remaining.Count == 1 ? "was" : "were")} not sent.");
            if (IsOutdated) lines.Add("The request or the environment was changed since this run was opened here, so nothing is sent from here until it is opened again.");
            if (Results.ReadOnlyText.Length > 0) lines.Add(Results.ReadOnlyText);
            else if (_changes.Count > 0) lines.Add($"Changed on the Collections page since this run: {string.Join(", ", _changes)}. Rows sent from here use the values as they are now.");
            foreach (var e in _state.Errors.Append(Results.RecordErrors).Where(e => e.Length > 0).Distinct().Take(3)) lines.Add(e);
            return string.Join("\n", lines);
        }
    }
    /// <summary>The values are not the ones the run was started with: that stays in sight, also in a short window.</summary>
    public bool KeepsStateText => IsOutdated || _changes.Count > 0;
    public bool HasState => StateTitle.Length > 0 || StateText.Length > 0;
    public bool HasStateTitle => StateTitle.Length > 0;
    public bool HasStateText => StateText.Length > 0;

    // ───────── continue an unfinished run ─────────
    public bool CanContinueLater => _remaining.Count > 0;
    /// <summary>Why the rest of the run cannot be sent from here.</summary>
    public string ContinueBlock { get; }
    [ObservableProperty] bool _isContinuing;   // the card is open
    [ObservableProperty] bool _isStarting;
    [ObservableProperty] string _confirmation = "";
    [ObservableProperty] string _continueError = "";
    public bool HasContinueError => ContinueError.Length > 0;
    /// <summary>The server, with its port or http when it is not plain https.</summary>
    public string Host { get; }
    public string ContinueTitle => _remaining.Count == 1 ? "Send the last row" : $"Send the other {RunCheck.RowsText(_remaining.Count)}";
    public string ContinueText => (_remaining.Count == 1 ? $"Row {_remaining[0]:N0} of {_header.DataFileName} was never sent." : $"Rows {_remaining.FirstOrDefault():N0} to {_remaining.LastOrDefault():N0} of {_header.DataFileName} that were never sent.") + $" Rows that have a result, or got no clear answer, are not sent again. "
        + $"The rows are checked once more, then the run sends {RunCheck.RowsText(Math.Min(_remaining.Count, Math.Max(1, _header.TestFirstRows)))} and waits until you have looked at the result."
        + (SecretText.Length > 0 ? "\n" + SecretText : "") + string.Concat(_sameRequests.Select(w => "\n" + w));
    SecretCheck _secrets;
    string SecretText => _secrets switch
    {
        SecretCheck.Changed => "A secret value, such as a password or token, is not the one the last row was sent with. The rows left are sent with the value that is saved now.",
        SecretCheck.CannotTell => "Secret values, such as a password or token, are sent as they are saved now.",
        _ => "",
    };
    readonly IReadOnlyList<string> _sameRequests;   // the user confirms here, and the check page with its warnings is not shown
    /// <summary>Shown for the user to type. It is never put into the box.</summary>
    public string ExpectedText => RunPlan.ConfirmationFor(_remaining.Count, Host);
    public string ConfirmationHint => IsProduction && Confirmation.Length > 0 && Confirmation != ExpectedText ? "This is not the same text yet." : "";
    public bool HasConfirmationHint => ConfirmationHint.Length > 0;
    public bool ShowContinueButton => CanContinueLater && !IsContinuing;
    /// <summary>The list makes room while a run is being confirmed.</summary>
    public bool ShowResults => !IsContinuing || IsContinueBlocked;
    public bool CanStartContinue => IsContinuing && !IsStarting && !IsOutdated && ContinueBlock.Length == 0 && !_shell.Run.IsActive && !Results.IsResending
                                    && (!IsProduction || string.Equals(Confirmation, ExpectedText, StringComparison.Ordinal));
    public string ProductionOffText => IsProduction ? "" : "This run was not marked as production, so the production checks are off.";
    public bool HasProductionOff => ProductionOffText.Length > 0;
    public bool IsContinueBlocked => ContinueBlock.Length > 0;
    public bool CanConfirm => !IsContinueBlocked;

    partial void OnConfirmationChanged(string value) => ShowContinue();
    partial void OnIsStartingChanged(bool value) => ShowContinue();
    partial void OnIsContinuingChanged(bool value) { OnPropertyChanged(nameof(ShowResults)); ShowContinue(); }
    partial void OnContinueErrorChanged(string value) => OnPropertyChanged(nameof(HasContinueError));

    void ShowContinue()
    {
        foreach (var p in new[] { nameof(ConfirmationHint), nameof(HasConfirmationHint), nameof(ShowContinueButton), nameof(CanStartContinue), nameof(StateText), nameof(HasStateText), nameof(HasState) }) OnPropertyChanged(p);
        StartContinueCommand.NotifyCanExecuteChanged();
    }

    string FindBlock(RunEngine? engine)
    {
        const string instead = " Start a new run with the same file instead: rows that were sent OK, or got no clear answer, are left out.";
        if (_remaining.Count == 0) return "";
        if (engine is null) return Results.ReadOnlyText;
        if (_requestChanged) return "The headers or the body of the request were changed since this run started, so the rest of the rows would not be sent like the first ones." + instead;
        if (!_header.IsProduction && RunCheck.ProductionOwner(_header.Host, _shell.Library.Environments) is { } owner)
            return $"{_header.Host} is now a production host of the environment \"{owner.Name}\", but this run was started without the production checks." + instead;
        var report = engine.LastPreflight;
        var bad = _remaining.Select(n => report?.Row(n)).Where(r => r is not { Status: RowCheckStatus.Ready }).ToList();
        if (report?.PlanErrors.Count > 0) return string.Join("\n", report.PlanErrors.Take(4));
        if (bad.Count > 0) return $"{RunCheck.RowsText(bad.Count)} cannot be sent any more: " + string.Join("; ", bad.Take(3).Select(r => $"row {r?.Row}: {PlainText.Join(r?.Reasons ?? [])}")) + "." + instead;
        if (_remaining.Any(_header.RowOverrideHashes.ContainsKey)) return "Some of the rows left had an edited body, and edits are not kept with the run. Re-run the failed rows of the earlier run again.";
        return "";
    }

    [RelayCommand] void ShowContinueCard() { Confirmation = ""; ContinueError = ""; IsContinuing = true; }
    [RelayCommand] void HideContinueCard() { Confirmation = ""; IsContinuing = false; }

    [RelayCommand(CanExecute = nameof(CanStartContinue))]
    async Task StartContinue()
    {
        if (!CanStartContinue || _plan is not { } p || _shell.Run.BeginStart() is not { } ticket) return;
        IsStarting = true; ContinueError = "";
        try
        {
            var disk = await _shell.Library.CheckDiskAsync(p.Collection.Id, p.Environment?.Id);
            if (disk.Problem is { } problem) { ContinueError = "Nothing was sent. " + problem; return; }
            if (IsOutdated) { ContinueError = "Nothing was sent. " + (disk.Changed ? DiskCheck.ChangedText : "The request or the environment was changed.") + " Look at the run again."; return; }
            var plan = PlanOf(_header, p.DataFile, p.Collection, p.Environment, IsProduction ? Confirmation : null);   // exactly as typed; the engine compares it again
            var engine = await Task.Run(() => RunEngine.Reopen(RunId, plan, _shell.Library.Host.Services));
            if (!engine.Ok) { ContinueError = "Nothing was sent. " + engine.Error; return; }
            var (left, secrets) = await Task.Run(() => (engine.Value!.Snapshot().Rows.Where(r => r.State == Outcome.Pending).Select(r => r.Row).ToList(), engine.Value!.CheckSecrets()));
            if (!left.SequenceEqual(_remaining)) { ContinueError = "Nothing was sent. The run changed since it was opened here. Go back and open it again."; return; }
            if (IsOutdated) { ContinueError = "Nothing was sent. The request or the environment was changed. Look at the run again."; return; }
            if (secrets != _secrets)
            {
                _secrets = secrets; Confirmation = "";
                OnPropertyChanged(nameof(ContinueText));
                ContinueError = "Nothing was sent. A secret value was changed since this run was opened here. Read the text above again, then press the button again.";
                return;
            }
            var errors = await _shell.Run.ContinueAsync(plan, engine.Value!, Host, IsProduction, _remaining, ticket);
            if (errors is null) { _owner.Close(); return; }
            Confirmation = "";
            ContinueError = "Nothing was sent. " + PlainText.Of(string.Join("\n", errors.Take(6)));
        }
        catch (Exception ex) { ContinueError = "The run could not be continued: " + ex.Message; }
        finally { _shell.Run.EndStart(ticket); IsStarting = false; _ = _owner.ReopenIfChangedAsync(); }
    }
}
