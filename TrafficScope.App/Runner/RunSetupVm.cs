using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;
using TrafficScope.ViewModels;

namespace TrafficScope.Runner;

public sealed record RunCollectionChoice(Guid Id, string Name) { public override string ToString() => Name; }
public sealed record RequestChoice(Guid Id, string Name) { public override string ToString() => Name; }

/// <summary>One of the four steps in the page header.</summary>
public sealed partial class StepVm(int number, string label) : ObservableObject
{
    public string Number { get; } = number.ToString(CultureInfo.InvariantCulture);
    public string Label { get; } = label;
    [ObservableProperty] bool _isDone;
    [ObservableProperty] bool _isNow;
}

/// <summary>
/// Preparing a run: request, environment and data file, the column table, the check of every row, and the confirmation.
/// Nothing here can send. Any change after a check throws the check and the typed text away.
/// </summary>
public sealed partial class RunSetupVm : ObservableObject
{
    readonly RunnerVm _owner;
    readonly RunnerShellVm _shell;
    RunCollection? _seenCollection;
    RunEnvironment? _seenEnvironment;
    bool _syncing;
    int _version;   // counts the changes; work started for an older version is dropped

    public RunSetupVm(RunnerVm owner, RunnerShellVm shell)
    {
        _owner = owner; _shell = shell;
        Library.Changed += LibraryChanged;
        ShowSteps();
    }

    RunnerLibrary Library => _shell.Library;
    RunnerHost Host => Library.Host;

    public IReadOnlyList<StepVm> Steps { get; } = [new(1, "Data file"), new(2, "Columns"), new(3, "Check rows"), new(4, "Confirm")];

    // ───────── step 1: request, environment, data file ─────────
    [ObservableProperty] IReadOnlyList<RunCollectionChoice> _collections = [];
    [ObservableProperty] RunCollectionChoice? _collection;
    [ObservableProperty] IReadOnlyList<RequestChoice> _requests = [];
    [ObservableProperty] RequestChoice? _request;
    [ObservableProperty] IReadOnlyList<EnvironmentChoice> _environments = [CollectionsVm.NoEnvironment];
    [ObservableProperty] EnvironmentChoice? _environment = CollectionsVm.NoEnvironment;
    [ObservableProperty] bool _acknowledgeScripts;
    [ObservableProperty] int _scriptCount;
    [ObservableProperty] string _unsavedText = "";
    [ObservableProperty] string _ruleText = "";
    [ObservableProperty] string _title = "New run";

    RunCollection? StoredCollection => Collection is { } c ? Library.Collection(c.Id) : null;
    RequestItem? StoredRequest => Request is { } r ? StoredCollection?.FindRequest(r.Id) : null;
    RunEnvironment? StoredEnvironment => Library.Environments.FirstOrDefault(e => e.Id == Environment?.Id);
    public bool HasRequest => Request is not null;
    public bool NoCollections => Library.Loaded && Collections.Count == 0;
    public bool EnvironmentIsProduction => Environment?.IsProduction == true;
    public bool NoEnvironmentPicked => Environment?.Id is null;
    public bool HasScripts => ScriptCount > 0;
    public string ScriptText => ScriptCount == 1 ? "I know that 1 Postman script of this request will not run" : $"I know that {ScriptCount} Postman scripts of this request will not run";
    public bool HasUnsavedText => UnsavedText.Length > 0;
    partial void OnUnsavedTextChanged(string value) => OnPropertyChanged(nameof(HasUnsavedText));
    partial void OnScriptCountChanged(int value) { OnPropertyChanged(nameof(HasScripts)); OnPropertyChanged(nameof(ScriptText)); }
    partial void OnAcknowledgeScriptsChanged(bool value) { if (!_syncing) Changed(); }

    partial void OnCollectionChanged(RunCollectionChoice? value)
    {
        if (_syncing) return;
        _syncing = true;
        FillRequests(null);
        _syncing = false;
        PlanChanged();
    }
    partial void OnRequestChanged(RequestChoice? value) { if (!_syncing) PlanChanged(); }
    partial void OnEnvironmentChanged(EnvironmentChoice? value) { if (!_syncing) PlanChanged(); }

    void FillRequests(Guid? keep)
    {
        var c = StoredCollection;
        var list = c is null ? [] : c.AllRequests().Select(r => new RequestChoice(r.Id,
            string.Concat((c.FolderPath(r.Id) ?? []).Select(f => f.Name + " / ")) + r.Name + "  (" + r.Method + ")")).ToList();
        if (!list.SequenceEqual(Requests)) Requests = list;
        Request = list.FirstOrDefault(r => r.Id == keep) ?? (list.Count == 1 ? list[0] : null);
    }

    void FillChoices(Guid? collection, Guid? request, Guid? environment)
    {
        _syncing = true;
        var cs = Library.Collections.Select(c => new RunCollectionChoice(c.Id, c.Name)).ToList();
        if (!cs.SequenceEqual(Collections)) Collections = cs;
        Collection = cs.FirstOrDefault(c => c.Id == collection) ?? (cs.Count == 1 ? cs[0] : null);
        FillRequests(request);
        var es = Library.Environments.Select(e => new EnvironmentChoice(e.Id, e.Name, e.IsProduction)).Prepend(CollectionsVm.NoEnvironment).ToList();
        if (!es.SequenceEqual(Environments)) Environments = es;
        Environment = es.FirstOrDefault(e => e.Id == environment) ?? CollectionsVm.NoEnvironment;
        _syncing = false;
        OnPropertyChanged(nameof(NoCollections));
    }

    /// <summary>A collection or environment was saved, here or on the Collections page.</summary>
    void LibraryChanged()
    {
        var first = _seenCollection is null && _seenEnvironment is null && Request is null;
        FillChoices(Collection?.Id, Request?.Id, first ? Library.SelectedEnvironmentId : Environment?.Id);
        if (_rerun is { } p && (Collection?.Id != p.Collection.Id || Request?.Id != p.RequestId || Environment?.Id != p.Environment?.Id))
        {
            CancelRerun();   // never with another request or environment than the run had
            CheckHint = "The re-run was cancelled: its request or environment was deleted.";
            return;
        }
        if (ReferenceEquals(StoredCollection, _seenCollection) && ReferenceEquals(StoredEnvironment, _seenEnvironment)) return;
        var checkedBefore = Check is not null;
        PlanChanged();
        if (checkedBefore) CheckHint = "The request or the environment was changed. Check the rows again.";
    }

    public void Open(RunTarget t) { if (IsRerun) CancelRerun(); FillChoices(t.CollectionId, t.RequestId, t.EnvironmentId); PlanChanged(); }

    /// <summary>The page is shown: say so when the Collections page holds edits this run would not use.</summary>
    public void PageShown() =>
        UnsavedText = _shell.HasUnsavedChanges ? "There are unsaved changes on the Collections page. A run uses the saved request." : "";

    [RelayCommand] void EditRequest() { if (Collection is { } c && Request is { } r) _shell.OpenRequest(c.Id, r.Id); }

    // ───────── data file ─────────
    [ObservableProperty] DataFile? _file;
    [ObservableProperty] bool _isReading;
    [ObservableProperty] bool _fileChangedOnDisk;
    string? _path;
    int _reads;
    public bool HasFile => File is not null;
    public bool CanReload => HasFile && !IsRerun && _path is not null;
    /// <summary>One request without a data file: a run with one row and no columns.</summary>
    public bool IsSendOnce => File is { Ok: true, Rows.Count: 1, Columns.Count: 0 };
    public bool CanSendOnce => !IsRerun && !IsSendOnce;
    public bool FileIsBad => File is { Ok: false };
    public bool FileIsGood => File is { Ok: true };
    public string FileName => IsSendOnce ? "No file: send once" : File?.FileName ?? "No data file yet";
    public string FileSummary => File switch
    {
        null => "One request is sent for every row of the file. CSV (UTF-8) or JSON (a list of flat objects).",
        { Ok: false } => "This file cannot be used.",
        _ when IsSendOnce => "The request is sent one time, exactly as it is saved.",
        { } f => $"{RunCheck.RowsText(f.Rows.Count)} · {DataColumns(f)} column{(DataColumns(f) == 1 ? "" : "s")} · {(f.Format == DataFormat.Json ? "JSON" : "UTF-8 · " + (f.Delimiter switch { ';' => "semicolon", '\t' => "tab", _ => "comma" }) + " separated")}"
                 + (f.Sha256.Length > 12 ? $" · fingerprint {f.Sha256[..4]}…{f.Sha256[^3..]}" : ""),
    };
    public string FileErrorText => File is null ? "" : string.Join("\n", File.Errors.Take(6).Select(e => e.Message));
    public string FileWarningText
    {
        get
        {
            if (File is not { Ok: true } f) return "";
            var lines = f.Warnings.Take(6).Select(w => w.Message).ToList();
            if (f.Warnings.Count > 6) lines.Add($"and {f.Warnings.Count - 6:N0} more");
            var bad = f.Rows.Count(r => r.Errors.Count > 0);
            if (bad > 0) lines.Add($"{RunCheck.RowsText(bad)} with a different number of values than the header. They are not sent.");
            if (DataColumns(f) < f.Columns.Count) lines.Add("This is a results file of an earlier run. Its result columns are not used as data.");
            return string.Join("\n", lines);
        }
    }
    public bool HasFileWarnings => FileWarningText.Length > 0;
    static int DataColumns(DataFile f) => DataRow.IdentityColumnCount(f.Columns);

    [RelayCommand]
    async Task ChooseFile()
    {
        if (_shell.Ui is not { } ui || await ui.PickDataFileAsync() is not { } path) return;
        await ReadAsync(path);
    }

    /// <summary>No separate way to send: the request becomes a run with one row, checked and confirmed like any other.</summary>
    [RelayCommand]
    void UseNoFile()
    {
        if (IsRerun) return;
        _reads++; IsReading = false;   // a file that is still being read is not wanted any more
        _path = null; FileChangedOnDisk = false;
        ShowFile(SendOnce.File());
        PlanChanged();
    }

    [RelayCommand] Task ReloadFile() => _path is { } p ? ReadAsync(p) : Task.CompletedTask;

    async Task ReadAsync(string path)
    {
        var read = ++_reads;
        IsReading = true;
        Changed();
        try
        {
            var file = await Task.Run(() => DataFileReader.Read(path));
            if (read != _reads) return;   // another file was chosen meanwhile
            _path = path; FileChangedOnDisk = false;
            ShowFile(file);
            PlanChanged();
        }
        finally { if (read == _reads) IsReading = false; }
    }

    void ShowFile(DataFile? file)
    {
        File = file;
        foreach (var p in new[] { nameof(HasFile), nameof(CanReload), nameof(IsSendOnce), nameof(CanStepRows), nameof(CanSendOnce), nameof(FileIsBad), nameof(FileIsGood), nameof(FileName), nameof(FileSummary), nameof(FileErrorText), nameof(FileWarningText), nameof(HasFileWarnings) }) OnPropertyChanged(p);
    }

    /// <summary>The loaded copy is what is sent. When the file on disk is no longer the same, the user has to know.</summary>
    static bool IsChanged(string? path, DataFile file)
    {
        if (path is null) return false;
        try { return System.IO.File.Exists(path) && Hashing.Sha256Hex(System.IO.File.ReadAllBytes(path)) != file.Sha256; }
        catch { return false; }   // not readable now: the loaded copy still counts
    }

    // ───────── step 2: columns ─────────
    [ObservableProperty] IReadOnlyList<RunColumnVm> _columns = [];
    [ObservableProperty] IReadOnlyList<VariableUseVm> _otherVariables = [];
    public bool HasColumns => Columns.Count > 0;
    public bool HasOtherVariables => OtherVariables.Count > 0;
    partial void OnColumnsChanged(IReadOnlyList<RunColumnVm> value) => OnPropertyChanged(nameof(HasColumns));
    partial void OnOtherVariablesChanged(IReadOnlyList<VariableUseVm> value) => OnPropertyChanged(nameof(HasOtherVariables));
    public Task VariablesReady { get; private set; } = Task.CompletedTask;

    void BuildColumns()
    {
        var old = Columns.ToDictionary(c => c.Column, StringComparer.Ordinal);
        if (File is not { Ok: true } f || StoredCollection is not { } c || StoredRequest is not { } r) { Columns = []; return; }
        var names = RequestAnalysis.Names(c, r).Where(n => !n.StartsWith('$')).ToList();
        List<VariableChoice> choices = [VariableChoice.NotUsed, .. names.Select(n => new VariableChoice(n))];
        var declared = new VariableScopes { Collection = c.Variables, Environment = StoredEnvironment?.Variables ?? new() };
        var list = new List<RunColumnVm>();
        for (var i = 0; i < DataColumns(f); i++)
        {
            var kind = KindOf(f, i);
            // the same rule the engine uses for a column that has no mapping
            Variable Defaults(string variable) => VariableResolver.DataVariables(new DataRow { Number = 1, Cells = [""], Kinds = [kind], Columns = [variable] }, [], declared)[0];
            var column = new RunColumnVm(f.Columns[i], f.Rows.Count > 0 && i < f.Rows[0].Cells.Count ? f.Rows[0].Cells[i] : "", choices, Defaults, Changed);
            if (old.TryGetValue(column.Column, out var before)) column.TakeFrom(before);
            list.Add(column);
        }
        Columns = list;
    }

    /// <summary>The kind all values of a JSON column have; mixed kinds count as text.</summary>
    static CellKind KindOf(DataFile f, int column)
    {
        if (f.Format != DataFormat.Json) return CellKind.Text;
        CellKind? kind = null;
        foreach (var r in f.Rows)
        {
            if (column >= r.Cells.Count || r.KindAt(column) == CellKind.Null) continue;
            if (kind is { } k && k != r.KindAt(column)) return CellKind.Text;
            kind = r.KindAt(column);
        }
        return kind ?? CellKind.Text;
    }

    /// <summary>Variables no column fills: every row sends the same value, so the user should see which.</summary>
    async Task ShowOtherVariablesAsync()
    {
        if (StoredCollection is not { } c || StoredRequest is not { } r) { OtherVariables = []; return; }
        var version = _version;
        var env = StoredEnvironment;
        var filled = Columns.Where(x => x.IsUsed).Select(x => x.Variable.Name!).ToHashSet(StringComparer.Ordinal);
        var all = await Task.Run(() => RequestAnalysis.Run(Host, c, r, env).Variables);
        if (version == _version) OtherVariables = all.Where(v => !filled.Contains(v.Name)).ToList();
    }

    // ───────── step 3: check ─────────
    [ObservableProperty] RunCheck? _check;
    [ObservableProperty] bool _isChecking;
    [ObservableProperty] string _checkHint = "";
    [ObservableProperty] IReadOnlyList<CheckRowVm> _leftOut = [];
    [ObservableProperty] CheckGroup? _leftOutFilter;
    [ObservableProperty] CheckRowVm? _selectedLeftOut;
    public bool HasCheck => Check is not null;
    public bool HasCheckHint => CheckHint.Length > 0;
    public string CheckTitle => IsSendOnce && !IsRerun ? "Check the request" : _rerun is { RowsIncluded.Count: var n } ? n == 1 ? "Check the row" : $"Check the {n:N0} rows" : File is { Ok: true } f && f.Rows.Count > 0 ? f.Rows.Count == 1 ? "Check the row" : $"Check all {f.Rows.Count:N0} rows" : "Check all rows";
    /// <summary>What to do next, shown where the confirmation will be until the rows are checked.</summary>
    public string CheckFirstText => File is { Ok: true } && StoredRequest is not null ? $"Now press \"{CheckTitle}\". Nothing is sent by checking."
        : "Choose the request and a data file, or send it once without a file. Then check it.";
    public string ReadyText => Number(CheckGroup.Ready);
    public string BlockedText => Number(CheckGroup.Blocked);
    public string DuplicateText => Number(CheckGroup.Duplicate);
    public string SentBeforeText => Number(CheckGroup.SentBefore);
    string Number(CheckGroup g) => (Check?.Count(g) ?? 0).ToString("N0", CultureInfo.CurrentCulture);
    public bool HasLeftOut => Check is { LeftOut.Count: > 0 };
    public bool FilterBlocked => LeftOutFilter == CheckGroup.Blocked;
    public bool FilterDuplicate => LeftOutFilter == CheckGroup.Duplicate;
    public bool FilterSentBefore => LeftOutFilter == CheckGroup.SentBefore;
    public string ErrorText => Check is null ? "" : Lines(Check.Errors, 8);
    public bool HasErrors => ErrorText.Length > 0;
    public string WarningText => Check is not { } c ? "" : Lines([.. c.Unclear > 0 ? [$"{RunCheck.RowsText(c.Unclear)} of an earlier run never got a clear answer and may have been saved. Look in the target system. To send one again, open its run in Run history and resend the row with a reason."] : Array.Empty<string>(), .. c.Report.Warnings], 10);
    public bool HasWarnings => WarningText.Length > 0;

    // ───────── every row would send the same: the user may put them into the body ─────────
    [ObservableProperty] string _useColumnsError = "";
    [ObservableProperty] bool _isUsingColumns;
    public bool HasUseColumnsError => UseColumnsError.Length > 0;
    partial void OnUseColumnsErrorChanged(string value) => OnPropertyChanged(nameof(HasUseColumnsError));
    partial void OnIsUsingColumnsChanged(bool value) => ShowStart();
    public bool CanUseColumns => Check is { UsableFields.Count: > 0 };
    public string UseColumnsText => Check is not { UsableFields: { Count: > 0 } f } ? "" :
        $"The body has {(f.Count == 1 ? "a field" : "fields")} with the name of a column: {string.Join(", ", f)}. The button puts {(f.Count == 1 ? "a variable in its" : "variables in their")} place in the saved request, so each row sends its own {(f.Count == 1 ? "value" : "values")}. Other fields stay as they are.";

    /// <summary>Changes the saved request, only when the user presses the button. The rows then have to be checked again.</summary>
    [RelayCommand]
    async Task UseColumns()
    {
        if (IsUsingColumns || Check is not { UsableFields: { Count: > 0 } offered } check || Collection is not { } collection || Request is not { } request) return;
        if (_shell.HasUnsavedChanges) { UseColumnsError = "There are unsaved changes on the Collections page. Save or discard them first."; return; }
        var file = check.FullPlan.DataFile;
        IsUsingColumns = true; UseColumnsError = "";
        try
        {
            IReadOnlyList<Variable> fields = [];
            var r = await Library.ChangeCollectionAsync(collection.Id, c =>
            {
                if (c.FindRequest(request.Id) is not { } saved) return "The request is no longer in the collection.";
                (var body, fields) = RunCheck.FieldsFor(saved, file);
                if (!fields.Select(f => f.Key).SequenceEqual(offered)) return "The request was changed. Check the rows again.";   // never more than what was shown
                saved.Body.Raw = body;
                foreach (var f in fields)
                    if (c.Variables.All(v => v.Key != f.Key)) c.Variables.Add(new Variable(f.Key, "", f.Type));   // no value: a missing column blocks the row
                return null;
            });
            if (!r.Ok) { UseColumnsError = r.Error ?? "The request was not changed."; return; }
            _shell.Collections.Reread(collection.Id);
            if (Collection?.Id != collection.Id || Request?.Id != request.Id || !ReferenceEquals(File, file)) return;
            // the type the field had in the body, also when a variable of that name is saved with another one
            foreach (var f in fields)
                if (Columns.FirstOrDefault(c => c.Column == f.Key && c.Variable.Name == f.Key) is { } column) column.Type = VariableRowVm.Types.First(t => t.Value == (int)f.Type);
            CheckHint = $"The request now uses {string.Join(", ", offered)} from the file. Check the rows again.";
        }
        finally { IsUsingColumns = false; }
    }

    static string Lines(IReadOnlyList<string> l, int max) => PlainText.Of(string.Join("\n", l.Take(max).Select(x => l.Count > 1 ? "• " + x : x))) + (l.Count > max ? $"\n• and {l.Count - max:N0} more" : "");
    public bool CanCheck => !IsChecking && !IsUsingColumns && !IsReading && !_owner.IsActive && File is { Ok: true } && StoredRequest is not null;
    partial void OnIsCheckingChanged(bool value) => ShowSteps();
    partial void OnIsReadingChanged(bool value) => ShowSteps();
    partial void OnCheckHintChanged(string value) => OnPropertyChanged(nameof(HasCheckHint));

    partial void OnCheckChanged(RunCheck? value)
    {
        LeftOutFilter = null;
        LeftOut = value?.LeftOut ?? [];
        foreach (var c in Columns) if (value is null) c.ShowHint(); else c.ShowCheck(value);
        foreach (var p in new[] { nameof(HasCheck), nameof(ReadyText), nameof(BlockedText), nameof(DuplicateText), nameof(SentBeforeText), nameof(HasLeftOut), nameof(ErrorText), nameof(HasErrors), nameof(CanUseColumns), nameof(UseColumnsText),
                     nameof(WarningText), nameof(HasWarnings), nameof(HostText), nameof(AddressText), nameof(IsProduction), nameof(NeedsConfirmation), nameof(ExpectedText), nameof(ProductionOffText), nameof(HasProductionOff),
                     nameof(KeyText), nameof(NoKeys), nameof(SendText), nameof(IsPlainHttp), nameof(DryRunText) }) OnPropertyChanged(p);
        ShowStart();
        ShowSteps();
    }

    partial void OnLeftOutFilterChanged(CheckGroup? value)
    {
        LeftOut = Check is not { } c ? [] : value is { } g ? c.LeftOut.Where(r => r.Group == g).ToList() : c.LeftOut;
        OnPropertyChanged(nameof(FilterBlocked)); OnPropertyChanged(nameof(FilterDuplicate)); OnPropertyChanged(nameof(FilterSentBefore));
    }
    [RelayCommand] void ShowOnly(string group) { if (Enum.TryParse<CheckGroup>(group, out var g)) LeftOutFilter = LeftOutFilter == g ? null : g; }
    partial void OnSelectedLeftOutChanged(CheckRowVm? value) { if (value is not null) _ = PreviewAsync(value.Row); }

    /// <summary>Request, environment or file is another one: the column table has to be made again.</summary>
    void PlanChanged()
    {
        _seenCollection = StoredCollection; _seenEnvironment = StoredEnvironment;
        _syncing = true;
        AcknowledgeScripts = false;
        ScriptCount = StoredCollection is { } c && Request is { } r ? c.ScriptsAffecting(r.Id).Count : 0;
        _syncing = false;
        var rule = StoredRequest?.SuccessRule ?? new SuccessRule();
        RuleText = StoredRequest is null ? "" : RuleEditorVm.RuleText(rule) + (rule.AlreadyExists is { } a ? $" Already exists when {a}." : "");
        Title = StoredRequest is { } q ? "New run · " + q.Name : "New run";
        BuildColumns();
        foreach (var p in new[] { nameof(HasRequest), nameof(EnvironmentIsProduction), nameof(NoEnvironmentPicked), nameof(CheckTitle) }) OnPropertyChanged(p);
        Changed();
    }

    /// <summary>Something the check depends on changed: the check, the preview and the typed text no longer count.</summary>
    void Changed()
    {
        UseColumnsError = "";
        _version++;
        var had = Check is not null;
        Check = null;
        Confirmation = "";
        StartError = "";
        Preview = ""; PreviewProblems = "";
        CheckHint = had ? "Something changed since the last check. Check the rows again." : "";
        ShowSteps();
        VariablesReady = ShowOtherVariablesAsync();
    }

    // ───────── re-run of the failed rows ─────────
    /// <summary>The engine's plan for the failed rows of a run: its data, columns, rows and edited bodies are used; the request and the environment are the saved ones.</summary>
    RunPlan? _rerun;
    int _rerunLeftOut;
    IReadOnlyList<int> _rerunLost = [];
    public bool IsRerun => _rerun is not null;
    public string RerunText
    {
        get
        {
            if (_rerun is not { } p) return "";
            var edits = p.RowOverrides.Count;
            return $"Only the {RunCheck.RowsText(p.RowsIncluded?.Count ?? 0)} that failed in the earlier run {((p.RowsIncluded?.Count ?? 0) == 1 ? "is" : "are")} sent again, with the saved request as it is now."
                + (edits > 0 ? $" {RunCheck.RowsText(edits)} {(edits == 1 ? "is" : "are")} sent with the body you edited." : "")
                + (_rerunLeftOut > 0 ? $" {RunCheck.RowsText(_rerunLeftOut)} had an earlier attempt without a clear answer and {(_rerunLeftOut == 1 ? "is" : "are")} not included." : "")
                + (_rerunLost.Count > 0 ? " " + RunResultsVm.LostEditText(_rerunLost) : "")
                + " Rows with the status Unknown are never included: open each one in its run and resend it with a reason.";
        }
    }

    /// <summary>Null = the page is ready for the re-run; else why it cannot be prepared.</summary>
    public string? OpenRerun(RunPlan plan, int leftOut, IReadOnlyList<int> lostEdits)
    {
        if (Library.Collection(plan.Collection.Id)?.FindRequest(plan.RequestId) is null) return "The request of this run is no longer in the collection. Download the failed rows and run them with another request.";
        if (plan.Environment is { } e && Library.Environments.All(x => x.Id != e.Id)) return $"The environment \"{e.Name}\" of this run was deleted. Download the failed rows and run them in another environment.";
        _reads++; IsReading = false;
        _path = null; FileChangedOnDisk = false;   // the copy kept with the run is used, not the file on disk
        _rerun = plan; _rerunLeftOut = leftOut; _rerunLost = lostEdits;
        Columns = [];
        ShowFile(plan.DataFile);
        FillChoices(plan.Collection.Id, plan.RequestId, plan.Environment?.Id);
        PlanChanged();
        foreach (var c in Columns) c.Take(plan.Mapping.FirstOrDefault(m => m.Column == c.Column), plan.BusinessKeyColumns.Contains(c.Column));
        DelayText = plan.DelayMs.ToString(CultureInfo.InvariantCulture);
        StopAfterText = plan.StopAfterConsecutiveFailures.ToString(CultureInfo.InvariantCulture);
        TestRowsText = Math.Max(1, plan.TestFirstRows).ToString(CultureInfo.InvariantCulture);
        TimeoutText = Math.Max(1, (int)plan.SendOptions.Timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        Changed();
        RerunChanged();
        return null;
    }

    /// <summary>Back to a normal run. The data file goes too, so the other rows of it are never sent by accident.</summary>
    [RelayCommand]
    void CancelRerun()
    {
        _rerun = null; _rerunLeftOut = 0; _rerunLost = [];
        Columns = [];
        ShowFile(null);
        PlanChanged();
        RerunChanged();
    }

    void RerunChanged() { foreach (var p in new[] { nameof(IsRerun), nameof(RerunText), nameof(CheckTitle), nameof(CheckFirstText), nameof(CanReload), nameof(CanSendOnce) }) OnPropertyChanged(p); }

    RunPlan BuildPlan() => new()
    {
        RowsIncluded = _rerun?.RowsIncluded?.ToList(), ParentRunId = _rerun?.ParentRunId,
        RowOverrides = _rerun is { } p ? p.RowOverrides.ToDictionary(x => x.Key, x => x.Value) : new(), EarlierRowEdits = new(_rerun?.EarlierRowEdits ?? new()),
        Collection = StoredCollection!, RequestId = Request!.Id, Environment = StoredEnvironment, DataFile = File!,
        Mapping = Columns.Select(c => c.ToMapping()).OfType<ColumnMapping>().ToList(),
        BusinessKeyColumns = Columns.Where(c => c.IsKey).Select(c => c.Column).ToList(),
        AcknowledgeUnsupportedScripts = HasScripts && AcknowledgeScripts,
    };

    [RelayCommand(CanExecute = nameof(CanCheck))]
    async Task CheckRows()
    {
        Changed();
        CheckHint = "";
        IsChecking = true;
        try { if (await ChangedOnDiskAsync()) return; }
        finally { IsChecking = false; }
        if (!CanCheck) return;   // something else was chosen meanwhile
        CheckHint = "";
        var version = _version;
        var plan = BuildPlan();
        var environments = Library.Environments;
        var valueColumn = plan.BusinessKeyColumns.FirstOrDefault() ?? plan.DataFile.Columns.FirstOrDefault() ?? "";
        var path = _path;
        IsChecking = true;
        try
        {
            var (check, changed) = await Task.Run(() => (RunCheck.Run(Host, plan, environments, valueColumn), IsChanged(path, plan.DataFile)));
            if (version != _version) return;   // changed while it ran; the hint says to check again
            FileChangedOnDisk = changed;
            Check = check;
            PreviewRow = (check.Report.Rows.FirstOrDefault(r => r.Status == RowCheckStatus.Ready)?.Row ?? plan.DataFile.Rows.FirstOrDefault()?.Number ?? 1).ToString(CultureInfo.InvariantCulture);
            await ShowPreviewAsync();
        }
        catch (Exception ex) { if (version == _version) CheckHint = "The rows could not be checked: " + ex.Message; }
        finally { IsChecking = false; }
    }

    /// <summary>The saved request or environment is not the one known here (another window changed or deleted it): the check does not count, and the page says why.</summary>
    async Task<bool> ChangedOnDiskAsync()
    {
        if (Collection is not { } c) return false;
        var disk = await Library.CheckDiskAsync(c.Id, Environment?.Id);
        if (disk is { Changed: false, Problem: null }) return false;
        Changed();
        CheckHint = disk.Problem is { } p ? "Nothing was sent. " + p : DiskCheck.ChangedText + " Nothing was sent. Look at it here, then check the rows again.";
        return true;
    }

    // ───────── request preview ─────────
    [ObservableProperty] string _previewRow = "1";
    [ObservableProperty] string _preview = "";
    [ObservableProperty] string _previewProblems = "";
    /// <summary>One request without a file has no other row to look at.</summary>
    public bool CanStepRows => !IsSendOnce;
    public bool HasPreview => Preview.Length > 0;
    public bool HasPreviewProblems => PreviewProblems.Length > 0;
    partial void OnPreviewChanged(string value) => OnPropertyChanged(nameof(HasPreview));
    partial void OnPreviewProblemsChanged(string value) => OnPropertyChanged(nameof(HasPreviewProblems));
    int _previewCall;

    Task PreviewAsync(int row) { PreviewRow = row.ToString(CultureInfo.InvariantCulture); return ShowPreviewAsync(); }
    [RelayCommand] Task PreviewNext() => StepAsync(1);
    [RelayCommand] Task PreviewPrevious() => StepAsync(-1);
    Task StepAsync(int by)
    {
        if (Check is not { } c) return Task.CompletedTask;
        var rows = c.FullPlan.DataFile.Rows;
        var at = int.TryParse(PreviewRow, out var n) ? rows.FindIndex(r => r.Number >= n) : 0;
        return PreviewAsync(rows[Math.Clamp((at < 0 ? rows.Count - 1 : at) + by, 0, rows.Count - 1)].Number);
    }

    [RelayCommand]
    async Task ShowPreview() => await ShowPreviewAsync();

    async Task ShowPreviewAsync()
    {
        if (Check is not { } c) return;
        var call = ++_previewCall;
        if (!int.TryParse(PreviewRow, out var n) || c.FullPlan.DataFile.Row(n) is not { } row) { Preview = ""; PreviewProblems = $"There is no row {PreviewRow} in the file."; return; }
        var safe = await Task.Run(() => Host.Preparer.PrepareRow(c.FullPlan, row).Redacted());
        if (call != _previewCall || !ReferenceEquals(c, Check)) return;
        Preview = RequestText.Of(safe) + (safe.Dynamic.Count > 0 ? $"\n\n({string.Join(", ", safe.Dynamic.Keys)}: made new when the row is sent)" : "");
        PreviewProblems = PlainText.Of(string.Join("\n", safe.Problems.Distinct()));
    }

    // ───────── step 4: confirm ─────────
    [ObservableProperty] string _confirmation = "";
    [ObservableProperty] string _delayText = "100";
    [ObservableProperty] string _stopAfterText = "3";
    [ObservableProperty] string _testRowsText = "1";
    [ObservableProperty] string _timeoutText = "60";
    [ObservableProperty] string _startError = "";
    [ObservableProperty] bool _isStarting;
    [ObservableProperty] bool _isDryRunning;

    public bool IsProduction => Check?.Report.IsProduction ?? EnvironmentIsProduction;
    public bool NeedsConfirmation => Check?.Report.IsProduction == true && Check.Ready > 0;
    /// <summary>Shown for the user to type. It is never put into the box.</summary>
    public string ExpectedText => Check?.Report.ExpectedConfirmation ?? "";
    public string HostText => Check?.Report.Server ?? "";
    public string AddressText => Check?.Address ?? "";
    public bool IsPlainHttp => AddressText.StartsWith("http://", StringComparison.Ordinal);
    public string ProductionOffText => Check is { Report.IsProduction: false } ? NoEnvironmentPicked
        ? "No environment is picked, so the production checks are off. If this is a production server, pick or create its environment first."
        : $"The environment \"{Environment?.Name}\" is not marked as production, so the production checks are off." : "";
    public bool HasProductionOff => ProductionOffText.Length > 0;
    public bool NoKeys => Check is { Plan.BusinessKeyColumns.Count: 0 };
    public string KeyText => Check is not { } c ? "" : IsSendOnce ? "This request is known by its address and body. When it was sent before, it is left out." : c.Plan.BusinessKeyColumns.Count == 0
        ? "Duplicates: a row counts as the same only when every value is the same. Tick Key in the column table to use a code or number instead."
        : "Duplicates: two rows are the same when they have the same " + string.Join(" and ", c.Plan.BusinessKeyColumns) + ".";
    public string SendText => Check is not { } c ? "" : c is { Ready: > 0, Errors.Count: > 0 }
        ? c.Report.EveryRowSendsTheSame ? c.Report.OnlyGeneratedValuesDiffer ? "Nothing can be sent yet: only generated values (an ID, the time or a random number) would differ." : "Nothing can be sent yet: every row would send the same request." : "Nothing can be sent yet. The reason is under Check before sending."
        : IsSendOnce ? c.Ready == 1 ? "The request will be sent once." : "The request will not be sent." : $"{RunCheck.RowsText(c.Ready)} will be sent" + (c.LeftOut.Count > 0 ? $", {RunCheck.RowsText(c.LeftOut.Count)} will not." : ".");
    public string DryRunText => "A dry run writes every request to a file and sends nothing.";
    public string StartText => IsStarting ? "Starting" : "Start run";
    public bool HasStartError => StartError.Length > 0;
    public string OptionError => Options().Error ?? "";
    public bool HasOptionError => OptionError.Length > 0;
    public string TestText => Options() is { Error: null } o && Check is { Ready: > 0 } c
        ? o.Test == 0 ? "The run does not pause after a test row." : o.Test >= c.Ready ? "All rows are test rows, so the run does not pause." : $"The run sends {RunCheck.RowsText(o.Test)}, then waits until you have looked at the result and press Continue."
        : "";
    public string ConfirmationHint => NeedsConfirmation && Confirmation.Length > 0 && Confirmation != ExpectedText ? "This is not the same text yet." : "";
    public bool HasConfirmationHint => ConfirmationHint.Length > 0;
    public bool CanStart => Check is { Ready: > 0, Errors.Count: 0 } c && !IsStarting && !IsUsingColumns && !IsDryRunning && !FileChangedOnDisk && !_owner.IsActive && !HasOptionError
                            && (!c.Report.IsProduction || string.Equals(Confirmation, c.Report.ExpectedConfirmation, StringComparison.Ordinal));
    public bool CanDryRun => HasCheck && !IsDryRunning && !IsStarting;

    partial void OnConfirmationChanged(string value) => ShowStart();
    partial void OnDelayTextChanged(string value) => ShowStart();
    partial void OnStopAfterTextChanged(string value) => ShowStart();
    partial void OnTestRowsTextChanged(string value) => ShowStart();
    partial void OnTimeoutTextChanged(string value) => ShowStart();
    partial void OnIsStartingChanged(bool value) => ShowStart();
    partial void OnIsDryRunningChanged(bool value) => ShowStart();
    partial void OnFileChangedOnDiskChanged(bool value) => ShowStart();
    partial void OnStartErrorChanged(string value) => OnPropertyChanged(nameof(HasStartError));

    public void ShowStart()
    {
        foreach (var p in new[] { nameof(StartText), nameof(OptionError), nameof(HasOptionError), nameof(TestText), nameof(ConfirmationHint), nameof(HasConfirmationHint), nameof(CanStart), nameof(CanDryRun), nameof(CanCheck) }) OnPropertyChanged(p);
        StartCommand.NotifyCanExecuteChanged(); DryRunCommand.NotifyCanExecuteChanged(); CheckRowsCommand.NotifyCanExecuteChanged();
    }

    (int Delay, int StopAfter, int Test, int Timeout, string? Error) Options()
    {
        string? error = null;
        int Read(string text, string what, int min, int max)
        {
            if (int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max) return n;
            error ??= $"{what}: type a number from {min} to {max}.";
            return min;
        }
        var delay = Read(DelayText, "Wait between rows", 0, 600_000);
        var stop = Read(StopAfterText, "Stop after failures", 1, 1000);
        var test = Read(TestRowsText, "Test rows", IsProduction ? 1 : 0, 1000);   // on production there is always a test row
        var timeout = Read(TimeoutText, "Longest wait for an answer", 1, 3600);
        return (delay, stop, test, timeout, error);
    }

    void ShowSteps()
    {
        var done = new[] { File is { Ok: true } && StoredRequest is not null, HasCheck && !Columns.Any(c => c.HasError), HasCheck, false };
        var now = !done[0] ? 0 : !HasCheck ? 1 : 3;
        for (var i = 0; i < Steps.Count; i++) { Steps[i].IsDone = done[i]; Steps[i].IsNow = i == now; }
        OnPropertyChanged(nameof(CheckFirstText));
        ShowStart();
    }

    [RelayCommand(CanExecute = nameof(CanDryRun))]
    async Task DryRun()
    {
        if (_shell.Ui is not { } ui || Check is not { } c) return;
        var name = $"{ExportFile.SafeName(c.FullPlan.Request!.Name)}_dry-run_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl";
        if (await ui.PickSaveFileAsync("Save the dry run", name) is not { } path) return;
        IsDryRunning = true;
        try
        {
            var r = await Task.Run(() => Core.Runner.DryRun.Write(c.FullPlan, path, Host.Services.Secrets, Host.Services.Clock, Host.Services.Ledger));
            if (!r.Ok) _shell.Notify("The dry run was not written: " + r.Error, NoticeKind.Error);
            else _shell.Notify($"Dry run written: {RunCheck.RowsText(r.Ready)} ready, {r.Blocked:N0} blocked, {r.Skipped:N0} skipped. Nothing was sent.", NoticeKind.Success, path);
        }
        finally { IsDryRunning = false; }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    async Task Start()
    {
        if (!CanStart || Check is not { } c || _owner.BeginStart() is not { } ticket) return;
        var o = Options();
        IsStarting = true; StartError = "";
        var version = _version;
        try
        {
            var plan = c.Plan;
            var path = _path;
            if (await Task.Run(() => IsChanged(path, plan.DataFile))) { FileChangedOnDisk = true; return; }
            if (version != _version || o.Error is not null || await ChangedOnDiskAsync() || version != _version) return;
            plan.DelayMs = o.Delay; plan.StopAfterConsecutiveFailures = o.StopAfter; plan.TestFirstRows = o.Test;
            plan.SendOptions = new SendOptions { Timeout = TimeSpan.FromSeconds(o.Timeout) };
            plan.ConfirmationText = c.Report.IsProduction ? Confirmation : null;   // exactly as typed; the engine compares it again
            var errors = await _owner.StartAsync(plan, ticket);
            if (errors is null) return;
            Changed();
            CheckHint = "";
            StartError = "Nothing was sent. " + Lines(errors, 6);
        }
        finally { _owner.EndStart(ticket); IsStarting = false; ShowSteps(); }
    }

    /// <summary>After a run: the same choices, but the rows have to be checked again (some of them are sent now).</summary>
    public void AfterRun() { if (IsRerun) { CancelRerun(); return; } Changed(); CheckHint = File is null ? "" : "Check the rows again. Rows that were sent OK, or got no clear answer, are left out."; }
}
