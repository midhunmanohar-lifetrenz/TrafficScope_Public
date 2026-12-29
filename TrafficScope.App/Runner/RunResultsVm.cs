using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;
using TrafficScope.ViewModels;

namespace TrafficScope.Runner;

/// <summary>
/// The rows of a run with everything that can be done with them: filter, search, open one, edit and resend it, download,
/// copy and re-run the failed ones. The run that is going on and a run opened from the history both use it. All rules
/// about what may be sent are the engine's; without an engine (a run that cannot be reopened) this is read-only.
/// </summary>
public sealed partial class RunResultsVm : ObservableObject
{
    readonly RunnerShellVm _shell;
    RunState? _state;   // read-only runs
    readonly SavedState? _saved;
    /// <summary>Text typed into the body box per row, so looking at another row does not lose it.</summary>
    readonly Dictionary<int, string> _drafts = new();

    public RunResultsVm(RunnerShellVm shell, RunPlan plan, RunEngine engine, string host, bool isProduction)
        : this(shell, plan.DataFile, plan.BusinessKeyColumns, plan.Request?.Name ?? "", host, isProduction)
    {
        Plan = plan; Engine = engine;
        _saved = new SavedState(shell.Library, plan.Collection.Id, plan.RequestId, plan.Environment?.Id, plan.Collection, plan.Environment, host, isProduction);
    }

    /// <summary>A run that can only be looked at; <paramref name="reason"/> says why.</summary>
    public RunResultsVm(RunnerShellVm shell, DataFile file, RunState state, IReadOnlyList<string> keys, string requestName, string host, bool isProduction, string reason, bool hasData)
        : this(shell, file, keys, requestName, host, isProduction) { _state = state; ReadOnlyText = reason; HasData = hasData; }

    RunResultsVm(RunnerShellVm shell, DataFile file, IReadOnlyList<string> keys, string requestName, string host, bool isProduction)
    {
        _shell = shell; File = file; RequestName = requestName; Host = host; IsProduction = isProduction;
        Rows = new RunRowsVm(file, keys);
        Rows.CountsChanged += ShowCommands;
        Rows.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(RunRowsVm.Selected) && Rows.Selected is { } r) OpenRow(r); };
    }

    public RunRowsVm Rows { get; }
    public DataFile File { get; }
    public RunEngine? Engine { get; }
    /// <summary>What the engine renders from (the engine has its own frozen copy).</summary>
    public RunPlan? Plan { get; }
    public string RequestName { get; }
    public string Host { get; }
    public bool IsProduction { get; }
    public string ReadOnlyText { get; } = "";
    /// <summary>False when the copy of the data file is lost: then there is nothing to download.</summary>
    public bool HasData { get; } = true;
    public RequestPreparer Preparer => _shell.Library.Host.Preparer;

    /// <summary>The run is over (or was opened from disk): rows can be re-run.</summary>
    [ObservableProperty] bool _isOver;
    [ObservableProperty] bool _isResending;
    partial void OnIsOverChanged(bool value) => StateChanged();
    partial void OnIsResendingChanged(bool value) => StateChanged();

    public string RunId => Engine?.RunId ?? _state?.RunId ?? "";
    /// <summary>The saved request or environment is not the one this run works with any more: nothing is sent from here.</summary>
    public bool IsOutdated => _secretsChanged || _saved?.Changed() == true;
    bool _secretsChanged;
    /// <summary>
    /// Secret values are not part of the saved files, so a changed one is asked for here. The engine keeps the values the run
    /// was started with (in memory only). Reads the secret store, off the UI thread.
    /// </summary>
    public async Task CheckSecretsAsync()
    {
        if (Engine is not { } engine) return;
        bool changed;
        try { changed = await Task.Run(engine.SecretsChanged); } catch { return; }   // cannot be read now: the run has its values
        if (changed == _secretsChanged) return;
        _secretsChanged = changed;
        StateChanged();
    }
    /// <summary>Before a send: did another window change the saved request or environment? Null = go on; else why not.</summary>
    public async Task<string?> DiskProblemAsync()
    {
        if (Plan is not { } p) return null;
        var disk = await _shell.Library.CheckDiskAsync(p.Collection.Id, p.Environment?.Id);
        await CheckSecretsAsync();
        return disk.Problem ?? (IsOutdated ? OutdatedText : null);
    }
    public string OutdatedText => !IsOutdated ? "" : "The request or the environment was changed since this run started, and this run still has the old values. "
        + (IsOver ? "" : "Stop the run first. ") + "Open the run in Run history to send rows with the values as they are now.";

    /// <summary>Results of rows sent by hand that could not be written to the run record or the ledger.</summary>
    [ObservableProperty] string _recordErrors = "";

    /// <summary>Takes over what was recorded for this run elsewhere (the other page, another window). Null = done; else why the record cannot be read.</summary>
    public async Task<string?> RefreshAsync()
    {
        if (!IsOver || IsResending) return null;   // while the run goes on, nobody else can send its rows
        try
        {
            var (state, error) = await Task.Run(() =>
            {
                if (Engine is { } e) return e.ReloadRows() is { Ok: false } no ? (null, no.Error) : (e.Snapshot(), null);
                var r = _shell.Library.Host.Runs.LoadRunState(RunId);
                return (r.Value, r.Ok ? null : r.Error);
            });
            if (state is null) return "The record of this run cannot be read: " + error;
            if (Engine is null) _state = state;
            if (!IsResending) ShowChanged(state, null);
            return null;
        }
        catch (Exception ex) { return "The record of this run cannot be read: " + ex.Message; }
    }

    void ShowChanged(RunState state, int? always)
    {
        var changed = state.Rows.Where(r => Rows.Find(r.Row) is { } vm && (vm.State != r.State || vm.Attempts != r.Attempts || r.Row == always)).ToList();
        if (changed.Count > 0) Rows.Apply(changed);
    }

    /// <summary>The run was paused, went on or ended: what may be done with a row changes with it.</summary>
    public void StateChanged() { Detail?.ShowState(); ShowCommands(); }

    public bool EngineMaySend => Engine?.Status is RunStatus.Paused or RunStatus.AwaitingContinue or RunStatus.Stopped or RunStatus.Finished or RunStatus.Interrupted;
    public RunState State() => Engine?.Snapshot() ?? _state!;                  // slow for a large run: off the UI thread
    public RowState? RowState(int row) => Engine is { } e ? e.Row(row) : _state!.Get(row);

    // ───────── one row ─────────
    [ObservableProperty] RowDetailVm? _detail;
    public bool HasDetail => Detail is not null;
    partial void OnDetailChanged(RowDetailVm? oldValue, RowDetailVm? newValue) { oldValue?.Detach(); OnPropertyChanged(nameof(HasDetail)); }

    void OpenRow(RunRowVm r) { if (Detail?.Row != r) Detail = new RowDetailVm(this, r); }
    [RelayCommand] void CloseDetail() { Detail = null; Rows.Selected = null; }

    public string? Draft(int row) => _drafts.GetValueOrDefault(row);
    public void SetDraft(int row, string? text) { if (text is null) _drafts.Remove(row); else _drafts[row] = text; }

    public bool HasDrafts => _drafts.Count > 0;

    /// <summary>Sends one row again through the engine and shows its new state at once.</summary>
    public async Task<ResendResult> ResendAsync(int row, string? editedBody, string? reason)
    {
        if (Engine is not { } engine) return new ResendResult { Error = ReadOnlyText };
        if (IsOutdated) return new ResendResult { Error = OutdatedText };
        if (IsResending) return new ResendResult { Error = "Another row is being sent. Wait until it is done." };
        void Show(RunUpdate u) { if (u.Row is { } r) Dispatcher.UIThread.Post(() => Rows.Apply([r])); }
        engine.Updated += Show;
        IsResending = true;
        try
        {
            if (await DiskProblemAsync() is { } stop) return new ResendResult { Error = stop };
            var send = Task.Run(() => engine.ResendRowAsync(row, editedBody, null, reason));
            _shell.Run.Track(send);
            var result = await send;
            // The engine reads the run record again before it sends, so rows changed by another window show up too.
            var state = await Task.Run(engine.Snapshot);
            ShowChanged(state, row);
            if (result.Ok) SetDraft(row, null);
            if (result is { Ok: true, Error: { Length: > 0 } lost })
            {
                RecordErrors = RecordErrors.Length == 0 ? lost : RecordErrors + "\n" + lost;
                _shell.Notify(lost, NoticeKind.Error);
            }
            return result;
        }
        catch (Exception ex) { return new ResendResult { Error = ex.Message }; }
        finally { engine.Updated -= Show; IsResending = false; _shell.RowsRecorded(this); }
    }

    // ───────── downloads ─────────
    void ShowCommands()
    {
        foreach (var c in new IRelayCommand[] { DownloadFailedCommand, DownloadSuccessCommand, DownloadShownCommand, CopyFailedCommand, CopyShownCommand, RerunFailedCommand }) c.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(DownloadShownText)); OnPropertyChanged(nameof(CopyShownText)); OnPropertyChanged(nameof(RerunTip));
    }

    bool HasFailed => HasData && Rows.Count(RowGroup.Failed) > 0;
    bool HasSuccess => HasData && Rows.Count(RowGroup.Success) > 0;
    bool HasShown => HasData && Rows.Shown.Count > 0;
    public string DownloadShownText => $"Download the {RunCheck.RowsText(Rows.Shown.Count)} shown";
    public string CopyShownText => $"Copy the {RunCheck.RowsText(Rows.Shown.Count)} shown";

    [RelayCommand(CanExecute = nameof(HasFailed))]
    Task DownloadFailed() => DownloadAsync("failed rows", ExportFilter.Failed.FileTag(), (s, p) => RunResultExporter.WriteFile(File, s, ExportFilter.Failed, p));
    [RelayCommand(CanExecute = nameof(HasSuccess))]
    Task DownloadSuccess() => DownloadAsync("successful rows", ExportFilter.Success.FileTag(), (s, p) => RunResultExporter.WriteFile(File, s, ExportFilter.Success, p));
    [RelayCommand(CanExecute = nameof(HasShown))]
    Task DownloadShown()
    {
        HashSet<int> rows = [];
        return DownloadAsync("shown rows", ShownTag(), (s, p) => RunResultExporter.WriteFile(File, s, rows, p), () => rows = ShownRows());
    }

    HashSet<int> ShownRows() => Rows.Shown.Select(r => r.Row).ToHashSet();   // exactly what is on the screen now

    string ShownTag() => Rows.IsSearching ? "search" : Rows.Filter switch
    {
        RowGroup.All => "all", RowGroup.Success => "success", RowGroup.Failed => "failed", RowGroup.AlreadyExists => "already-exists",
        RowGroup.Unknown => "unknown", RowGroup.NotSent => "not-sent", RowGroup.Skipped => "skipped", _ => "waiting",
    };

    async Task DownloadAsync(string what, string tag, Func<RunState, string, OpResult<int>> write, Action? ready = null)
    {
        if (_shell.Ui is not { } ui) return;
        var name = RunResultExporter.FileName(RequestName, tag, DateTime.Now, _ => false);   // the save window asks before it replaces a file
        if (await ui.PickSaveFileAsync("Download the " + what, name) is not { } path) return;
        if (await RefreshAsync() is { } error) { _shell.Notify("The file was not saved. " + error, NoticeKind.Error); return; }
        ready?.Invoke();
        OpResult<int> r;
        try { r = await Task.Run(() => write(State(), path)); }
        catch (Exception ex) { r = OpResult<int>.Fail(ex.Message); }
        if (r.Ok) _shell.Notify($"Saved {RunCheck.RowsText(r.Value)} with your columns, the status, HTTP code and reason.", NoticeKind.Success, path);
        else _shell.Notify("The file was not saved: " + r.Error, NoticeKind.Error);
    }

    [RelayCommand(CanExecute = nameof(HasFailed))]
    Task CopyFailed() => CopyAsync(s => RunResultExporter.ToClipboardText(File, s, ExportFilter.Failed));
    [RelayCommand(CanExecute = nameof(HasShown))]
    Task CopyShown() { HashSet<int> rows = []; return CopyAsync(s => RunResultExporter.ToClipboardText(File, s, rows), () => rows = ShownRows()); }

    async Task CopyAsync(Func<RunState, string> text, Action? ready = null)
    {
        if (_shell.Ui is not { } ui) return;
        if (await RefreshAsync() is { } error) { _shell.Notify("The rows were not copied. " + error, NoticeKind.Error); return; }
        ready?.Invoke();
        try
        {
            var t = await Task.Run(() => text(State()));
            if (t.Length > MainViewModel.MaxClipboardChars) { _shell.Notify("This is too much to copy. Download the rows instead.", NoticeKind.Warning); return; }
            await ui.SetClipboardAsync(t);
            _shell.Notify("Copied. Paste it into a spreadsheet.", NoticeKind.Success);
        }
        catch (Exception ex) { _shell.Notify("The rows were not copied: " + ex.Message, NoticeKind.Error); }
    }

    // ───────── re-run ─────────
    /// <summary>Edits are kept in memory only, so a run opened again does not have them. Such a row is never sent without its edit.</summary>
    public static string LostEditText(IReadOnlyList<int> rows) => rows.Count == 0 ? ""
        : $"{(rows.Count == 1 ? "Row" : "Rows")} {string.Join(", ", rows.Take(10).Select(n => n.ToString("N0")))}{(rows.Count > 10 ? $" and {rows.Count - 10:N0} more" : "")} {(rows.Count == 1 ? "is" : "are")} not included: the body {(rows.Count == 1 ? "it was" : "they were")} last sent with was edited, and that edit is not kept here. Open {(rows.Count == 1 ? "the row" : "each row")}, correct the body and resend it.";

    bool CanRerun => Engine is not null && IsOver && !IsResending && Rows.Count(RowGroup.Failed) > 0 && !_shell.Run.IsActive;
    public string RerunTip => Engine is null ? ReadOnlyText : !IsOver ? "Available when the run has ended" : _shell.Run.IsActive ? "Another run is going on"
        : Rows.Count(RowGroup.Failed) == 0 ? "There are no failed rows" : "Prepare a new run with only the failed rows. They are checked again, and nothing is sent before you confirm.";

    [RelayCommand(CanExecute = nameof(CanRerun))]
    async Task RerunFailed()
    {
        if (!CanRerun || Engine is not { } engine) return;
        try
        {
            if (await RefreshAsync() is { } unread) { _shell.Notify("The re-run could not be prepared. " + unread, NoticeKind.Error); return; }
            var (plan, lost) = await Task.Run(() => (engine.CreateRerunOfFailed(), engine.RowsWithLostEdit()));
            lost = lost.Where(n => Rows.Find(n) is { IsFailed: true }).ToList();
            var rows = plan.RowsIncluded?.Count ?? 0;
            var left = Rows.Count(RowGroup.Failed) - rows - lost.Count;
            if (rows == 0 && lost.Count > 0) { _shell.Notify("There is nothing to re-run. " + LostEditText(lost), NoticeKind.Warning); return; }
            if (rows == 0) { _shell.Notify("The failed rows had an earlier attempt without a clear answer, so they may exist already. Open each row, check the target system, and resend it with a reason.", NoticeKind.Warning); return; }
            if (await _shell.Run.OpenRerunAsync(plan, left, lost) is { } error) _shell.Notify(error, NoticeKind.Warning);
        }
        catch (Exception ex) { _shell.Notify("The re-run could not be prepared: " + ex.Message, NoticeKind.Error); }
    }
}

/// <summary>
/// One opened row: its result, its attempts, the answer of the server and the request body to edit and send again.
/// The body comes from <see cref="RequestPreparer"/> with secrets masked; the engine decides whether it may be sent.
/// </summary>
public sealed partial class RowDetailVm : ObservableObject
{
    readonly RunResultsVm _owner;
    string _base = "";
    int _loads;
    bool _askedForReason, _filling;
    RowState? _state;

    public RowDetailVm(RunResultsVm owner, RunRowVm row)
    {
        _owner = owner; Row = row;
        row.PropertyChanged += RowChanged;
        Loaded = LoadAsync();
    }

    void RowChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e) => Loaded = LoadAsync();
    public void Detach() => Row.PropertyChanged -= RowChanged;

    public RunRowVm Row { get; }
    public Task Loaded { get; private set; }
    public string Title => $"Row {Row.Row:N0}";
    public string Host => _owner.Host;
    public bool IsProduction => _owner.IsProduction;

    [ObservableProperty] bool _isReady;
    [ObservableProperty] string _reasonText = "";
    [ObservableProperty] string _response = "";
    [ObservableProperty] IReadOnlyList<string> _attempts = [];
    [ObservableProperty] string _requestHead = "";
    [ObservableProperty] string _note = "";
    [ObservableProperty] string _body = "";
    [ObservableProperty] string _why = "";
    [ObservableProperty] string _error = "";
    [ObservableProperty] bool _isSending;
    /// <summary>The request can be built again, so there is a body to show.</summary>
    [ObservableProperty] bool _hasRequest;

    public string AttemptText => Row.Attempts == 0 ? "Not sent" : $"Attempt {Row.Attempts}";
    public bool HasAttempts => Attempts.Count > 0;
    public bool HasNote => Note.Length > 0;
    public bool HasError => Error.Length > 0;
    public bool HasReasonText => ReasonText.Length > 0;
    public bool IsEdited => HasRequest && Body != _base;

    partial void OnBodyChanged(string value) { if (IsReady) _owner.SetDraft(Row.Row, IsEdited ? value : null); if (!_filling) Error = ""; ShowState(); }
    partial void OnWhyChanged(string value) => ShowState();
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnNoteChanged(string value) => OnPropertyChanged(nameof(HasNote));
    partial void OnReasonTextChanged(string value) => OnPropertyChanged(nameof(HasReasonText));
    partial void OnAttemptsChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasAttempts));

    sealed record Loading(RowState? State, RedactedRequest? Request, bool SameAsSent, string? Error);

    async Task LoadAsync()
    {
        var load = ++_loads;
        var l = await Task.Run(() =>
        {
            var state = _owner.RowState(Row.Row);
            if (_owner.Plan is not { } plan || plan.DataFile.Row(Row.Row) is not { } data) return new Loading(state, null, true, null);
            try
            {
                var r = _owner.Preparer.PrepareRow(plan, data, state is { Dynamic.Count: > 0 } ? state.Dynamic : null, state?.Edit);
                return new Loading(state, r.Redacted(), state?.RequestHash is not { Length: > 0 } sent || sent == r.RequestHash, null);
            }
            catch (Exception ex) { return new Loading(state, null, true, ex.Message); }
        });
        if (load != _loads) return;
        var edited = IsReady ? IsEdited ? Body : null : _owner.Draft(Row.Row);
        _state = l.State;
        ReasonText = Row.Reason;
        Response = l.State?.ResponseSnippet is { Length: > 0 } text ? text
            : Row.Attempts == 0 ? "(not sent)" : Row.IsSending ? "(waiting for the answer)" : Row.IsUnknown ? "(no answer)" : "(no text in the answer)";
        Attempts = l.State is { } s && (s.History.Count > 1 || s.History.Any(h => h.Resend)) ? s.History.Select(AttemptLine).ToList() : [];
        _base = l.Request?.Body ?? "";
        HasRequest = l.Request is not null;
        RequestHead = l.Request is { } q ? RequestText.Of(new RedactedRequest { Method = q.Method, Url = q.Url, Headers = q.Headers }).TrimEnd() : "";
        Note = l.Error ?? (l.Request is null ? "" : string.Join("\n", new[]
        {
            l.Request.Problems.Count > 0 ? "This request cannot be sent as it is: " + PlainText.Join(l.Request.Problems.Distinct()) : "",
            !l.SameAsSent ? "The request below is not the same as the one that was sent. The body was edited then, or the request, a variable or the token was changed since." : "",
            _base.Contains(Redaction.Mask) ? "Secret values are hidden. Sending without a change uses the real ones; if you edit the body, type them in." : "",
        }.Where(x => x.Length > 0)));
        _filling = true;   // not typed by the user: an error on the screen stays
        try { Body = edited ?? _base; } finally { _filling = false; }
        IsReady = true;
        ShowState();
    }

    static string AttemptLine(AttemptInfo a) =>
        $"{a.Attempt}. {a.At.ToLocalTime():HH:mm:ss}  {RunRowsVm.Label(a.Outcome switch { Outcome.Success => RowGroup.Success, Outcome.Failed => RowGroup.Failed, Outcome.AlreadyExists => RowGroup.AlreadyExists, Outcome.NotSent => RowGroup.NotSent, _ => RowGroup.Unknown })}"
        + (a.Status is { } h ? $", HTTP {h}" : "") + (a.Resend ? ", sent by hand" : "") + (string.IsNullOrWhiteSpace(a.Reason) ? "" : ": " + RunRowsVm.Short(a.Reason));

    // ───────── resend ─────────
    bool WasUnclear => _state?.History.Any(h => h.Outcome is Outcome.Unknown or Outcome.Sending) == true;
    bool IsLeftOut => Row.State == Outcome.Skipped && _state?.SkipReason != "excluded";
    public bool IsWaiting => Row.State == Outcome.Pending;
    public bool NeedsReason => IsReady && !IsWaiting && (Row.State is Outcome.Success or Outcome.AlreadyExists or Outcome.Unknown || IsLeftOut || WasUnclear || _askedForReason);
    public string Guard => !NeedsReason ? "" : Row.State switch
    {
        Outcome.Unknown => "This row may already be saved. Look for it in the target system first. If it is not there, type why you send it again.",
        Outcome.Success or Outcome.AlreadyExists => "This row was already accepted. Sending it again can create a duplicate. Type why you send it again.",
        Outcome.Skipped => "This row was left out of the run. Read the reason above, then type why you send it now.",
        _ => "An earlier attempt of this row had no clear answer, so it may already be saved. Look in the target system first, then type why you send it again.",
    };
    /// <summary>Why the row cannot be sent from here at all.</summary>
    public string Blocked => !IsReady || IsSending ? ""
        : _owner.Engine is null ? _owner.ReadOnlyText
        : _owner.IsOutdated ? _owner.OutdatedText
        : IsWaiting ? _owner.IsOver ? "This row was not sent. Continue the run from Run history, or start a new run with the same file." : "This row is waiting. The run sends it."
        : Row.IsSending ? "" : !_owner.EngineMaySend ? "Pause the run to edit and resend a row." : "";
    public bool IsBlocked => Blocked.Length > 0;
    public bool CanEdit => IsReady && HasRequest && !IsBlocked && !IsSending;
    public bool IsBodyReadOnly => !CanEdit;
    public string ResendText => IsSending ? "Sending" : NeedsReason ? "Resend with reason" : IsEdited ? "Resend edited row" : "Resend this row";
    public string BodyLabel => IsEdited ? "Request body, edited" : "Request body";
    public bool CanResend => CanEdit && !_owner.IsResending && !Row.IsSending && (!NeedsReason || !string.IsNullOrWhiteSpace(Why));
    public bool CanReset => IsEdited && !IsSending;

    public void ShowState()
    {
        foreach (var p in new[] { nameof(AttemptText), nameof(IsEdited), nameof(IsWaiting), nameof(NeedsReason), nameof(Guard), nameof(Blocked), nameof(IsBlocked), nameof(CanEdit), nameof(IsBodyReadOnly), nameof(ResendText), nameof(BodyLabel) }) OnPropertyChanged(p);
        ResendCommand.NotifyCanExecuteChanged(); ResetCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanReset))]
    void Reset() => Body = _base;

    [RelayCommand(CanExecute = nameof(CanResend))]
    async Task Resend()
    {
        if (!CanResend) return;
        IsSending = true; Error = ""; ShowState();
        try
        {
            var r = await _owner.ResendAsync(Row.Row, IsEdited ? Body : null, NeedsReason ? Why : null);
            if (r.Ok)
            {
                // what was sent is the row's body now, not an edit any more
                _base = Body; Why = ""; _askedForReason = false;
                Error = r.Error ?? "";
            }
            else
            {
                _askedForReason |= r.NeedsReason;
                Error = PlainText.Of(r.Error ?? "The row could not be sent.");
            }
        }
        finally { IsSending = false; Loaded = LoadAsync(); ShowState(); }
    }
}
