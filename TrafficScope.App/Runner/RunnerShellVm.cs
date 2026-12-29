using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.ViewModels;

namespace TrafficScope.Runner;

/// <summary>What "Run with data file" asks the Runner page to open. Ids only: the Runner reads the saved request.</summary>
public sealed record RunTarget(Guid CollectionId, Guid RequestId, Guid? EnvironmentId);

/// <summary>
/// The Runner part of the app: one library shared by its pages, and the links to the rest of the window
/// (notices, page changes, the request picked on the Capture page). Created on first use.
/// </summary>
public partial class RunnerShellVm : ObservableObject
{
    readonly Action<string, NoticeKind, string?> _notify;
    readonly Action<ShellPage> _showPage;

    public RunnerShellVm(RunnerHost host, Action<string, NoticeKind, string?> notify, Action<ShellPage> showPage)
    {
        Library = new RunnerLibrary(host);
        _notify = notify; _showPage = showPage;
        Collections = new CollectionsVm(this);
        Run = new RunnerVm(this);
        History = new HistoryVm(this);
        Library.UnsavedCollection = () => Collections.Editor is { } e && e.CheckDirty() ? e.CollectionId : null;
        Library.Reread += Collections.Reread;
    }

    public RunnerLibrary Library { get; }
    public CollectionsVm Collections { get; }
    public RunnerVm Run { get; }
    public HistoryVm History { get; }
    public ShellPage CurrentPage { get; private set; }
    /// <summary>Set by the window (tests set a fake).</summary>
    public IRunnerUi? Ui { get; set; }
    public bool HasUnsavedChanges => Collections.HasUnsavedChanges;

    public void Notify(string text, NoticeKind kind, string? file = null) => _notify(text, kind, file);

    /// <summary>A row was sent again on one page: the other page may show the same run.</summary>
    public void RowsRecorded(RunResultsVm by)
    {
        foreach (var r in new[] { Run.Session?.Results, History.Open?.Results })
            if (r is not null && r != by && r.RunId == by.RunId) _ = r.RefreshAsync();
    }

    /// <summary>Called when a page is shown.</summary>
    public async Task PageShownAsync(ShellPage page)
    {
        CurrentPage = page;
        Run.PageChanged();
        if (page != ShellPage.Capture) await Collections.LoadAsync();
        if (page == ShellPage.RunHistory && CurrentPage == page) 
        {
            if (History.Open is { } open) await open.Results.RefreshAsync();
            await History.RefreshAsync();
        }
    }

    // ───────── Runner page ─────────
    /// <summary>The request the Runner page works on.</summary>
    [ObservableProperty] RunTarget? _target;
    public string TargetText => Target is { } t && Library.Collection(t.CollectionId) is { } c && c.FindRequest(t.RequestId) is { } r ? $"{r.Name}, from {c.Name}" : "";
    public bool HasTarget => TargetText.Length > 0;
    partial void OnTargetChanged(RunTarget? value) { OnPropertyChanged(nameof(TargetText)); OnPropertyChanged(nameof(HasTarget)); }
    public void OpenRunner(RunTarget target) { Target = target; Run.Open(target); _showPage(ShellPage.Runner); }
    public void ShowRunnerPage() => _showPage(ShellPage.Runner);
    /// <summary>Opens a request on the Collections page, for example to complete its success rule.</summary>
    public async void OpenRequest(Guid collection, Guid request)
    {
        _showPage(ShellPage.Collections);
        if (await Collections.LeaveEditorAsync()) Collections.Show(collection, request);
    }

    // ───────── Add to collection (Capture page) ─────────
    Flow? _flow;
    int _check;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToCollectionCommand))]
    bool _canAdd;
    [ObservableProperty] string _addTip = "Select a request first";

    /// <summary>The selected request changed, or more of it arrived. The check reads the whole body, so it runs in the background.</summary>
    public async Task SelectFlowAsync(Flow? flow)
    {
        var check = ++_check;
        if (!ReferenceEquals(flow, _flow)) { _flow = flow; CanAdd = false; AddTip = flow is null ? "Select a request first" : "Checking the request"; }
        if (flow is null) return;
        FlowToRequestResult r;
        try { r = await Task.Run(() => FlowToRequest.FromFlow(flow)); }
        catch (Exception ex)   // for example still being recorded; checked again when its status changes
        {
            if (check == _check) { CanAdd = false; AddTip = "This request cannot be added yet: " + ex.Message; }
            return;
        }
        if (check != _check) return;
        CanAdd = r.Ok;
        AddTip = r.Ok ? "Save this request to a collection, to run it with a data file" : r.Error ?? "This request cannot be added.";
    }

    [RelayCommand(CanExecute = nameof(CanAdd))]
    async Task AddToCollection()
    {
        if (_flow is not { } flow || Ui is null) return;
        await Collections.LoadAsync();
        var model = new AddToCollectionVm(Library, flow, Collections.Editor?.CollectionId);
        if (!await Ui.ShowAddToCollectionAsync(model) || model.Added is not { } added) return;
        Collections.Show(added.Collection.Id, added.RequestId);
        Notify($"Added to \"{added.Collection.Name}\". Open Collections to run it with a data file.", NoticeKind.Success);
    }
}
