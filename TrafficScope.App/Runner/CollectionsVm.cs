using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;
using TrafficScope.ViewModels;

namespace TrafficScope.Runner;

public enum TreeKind { Collection, Folder, Request }

/// <summary>One line of the collection tree (the tree is shown as an indented, virtualised list).</summary>
public sealed class TreeRowVm(CollectionsVm owner, TreeKind kind, Guid collectionId, Guid id, string name, string method, int depth, bool hasChildren, bool isOpen)
{
    public TreeKind Kind { get; } = kind;
    public Guid CollectionId { get; } = collectionId;
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public string Method { get; } = method;
    public string MethodText { get; } = method.Length > 7 ? method[..7] : method;
    public int Depth { get; } = depth;
    public bool HasChildren { get; } = hasChildren;
    public bool IsOpen { get; } = isOpen;
    public bool IsRequest => Kind == TreeKind.Request;
    public bool IsFolder => Kind == TreeKind.Folder;
    public bool IsCollection => Kind == TreeKind.Collection;
    public bool ShowClosed => HasChildren && !IsOpen;
    public bool ShowOpened => HasChildren && IsOpen;
    public Avalonia.Thickness Indent => new(Depth * 14, 0, 0, 0);
    public bool IsGet => Method == "GET";
    public bool IsPost => Method == "POST";
    public bool IsPut => Method == "PUT";
    public bool IsPatch => Method == "PATCH";
    public bool IsDelete => Method == "DELETE";
    public string KindText => Kind switch { TreeKind.Collection => "Collection", TreeKind.Folder => "Folder", _ => Method + " request" };
    public string FullText => $"{KindText} {Name}";
    public string ToggleName => (IsOpen ? "Close " : "Open ") + Name;
    public string MoreName => "Actions for " + Name;
    public IRelayCommand ToggleCommand { get; } = new RelayCommand(() => owner.Toggle(id));
}

public sealed record EnvironmentChoice(Guid? Id, string Name, bool IsProduction)
{
    public override string ToString() => Name;
}

/// <summary>The Collections page: the tree on the left, one open item on the right.</summary>
public partial class CollectionsVm : ObservableObject
{
    readonly RunnerShellVm _shell;
    readonly HashSet<Guid> _closed = new();
    bool _syncing;

    public CollectionsVm(RunnerShellVm shell)
    {
        _shell = shell;
        _environment = NoEnvironment;
        EnvironmentChoices.Add(NoEnvironment);
        Library.Changed += () => { RebuildEnvironments(); RebuildTree(); };
    }

    RunnerLibrary Library => _shell.Library;
    IRunnerUi? Ui => _shell.Ui;

    /// <summary>Raises one Reset instead of an event per row.</summary>
    public RowList Rows { get; } = new();
    public sealed class RowList : ObservableCollection<TreeRowVm>
    {
        public void ReplaceAll(IEnumerable<TreeRowVm> rows)
        {
            Items.Clear();
            foreach (var r in rows) Items.Add(r);
            OnPropertyChanged(new(nameof(Count)));
            OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    [ObservableProperty] TreeRowVm? _selectedRow;
    [ObservableProperty] NodeEditorVm? _editor;
    [ObservableProperty] bool _isLoading;
    [ObservableProperty] bool _isSaving;
    [ObservableProperty] string _loadErrorText = "";
    public bool HasLoadErrors => LoadErrorText.Length > 0;
    public bool HasEditor => Editor is not null;
    public bool ShowEmpty => Library.Loaded && Rows.Count == 0;
    public bool ShowPickHint => Library.Loaded && Rows.Count > 0 && Editor is null;
    public RequestEditorVm? Request => Editor as RequestEditorVm;
    public CollectionEditorVm? CollectionEditor => Editor as CollectionEditorVm;
    public FolderEditorVm? FolderEditor => Editor as FolderEditorVm;
    public bool HasRequest => Request is not null;
    partial void OnLoadErrorTextChanged(string value) => OnPropertyChanged(nameof(HasLoadErrors));

    partial void OnEditorChanged(NodeEditorVm? value)
    {
        foreach (var p in new[] { nameof(HasEditor), nameof(ShowPickHint), nameof(Request), nameof(CollectionEditor), nameof(FolderEditor), nameof(HasRequest), nameof(HasEnvironmentHint) }) OnPropertyChanged(p);
    }

    // ───────── environment ─────────
    public static readonly EnvironmentChoice NoEnvironment = new(null, "No environment", false);
    public ObservableCollection<EnvironmentChoice> EnvironmentChoices { get; } = new();
    [ObservableProperty] EnvironmentChoice? _environment;
    public bool IsProduction => Environment?.IsProduction == true;
    /// <summary>The production checks belong to an environment. Without one, say so.</summary>
    public string EnvironmentHint => Environment?.Id is not null ? "" : "No environment is picked, so the production checks are off for a run.";
    public bool HasEnvironmentHint => HasRequest && EnvironmentHint.Length > 0;

    partial void OnEnvironmentChanged(EnvironmentChoice? value)
    {
        if (_syncing) return;
        Library.SelectedEnvironmentId = value?.Id;
        EnvironmentShown();
        Request?.Refresh();
    }

    void EnvironmentShown() { OnPropertyChanged(nameof(IsProduction)); OnPropertyChanged(nameof(EnvironmentHint)); OnPropertyChanged(nameof(HasEnvironmentHint)); }

    void RebuildEnvironments()
    {
        _syncing = true;
        var all = Library.Environments.Select(e => new EnvironmentChoice(e.Id, e.Name, e.IsProduction)).Prepend(NoEnvironment).ToList();
        if (!all.SequenceEqual(EnvironmentChoices))
        {
            Environment = null;
            EnvironmentChoices.Clear();
            foreach (var e in all) EnvironmentChoices.Add(e);
        }
        Environment = all.FirstOrDefault(e => e.Id == Library.SelectedEnvironmentId) ?? NoEnvironment;
        Library.SelectedEnvironmentId = Environment.Id;
        _syncing = false;
        EnvironmentShown();
        Request?.Refresh();
    }

    // ───────── loading and the tree ─────────

    public async Task LoadAsync(bool again = false)
    {
        if (Library.Loaded && !again) return;
        IsLoading = true;
        try { if (again) await Library.ReloadAsync(); else await Library.EnsureLoadedAsync(); }
        catch (Exception ex) { LoadErrorText = "The collections could not be read: " + ex.Message; }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    async Task Reload()
    {
        if (!await LeaveEditorAsync()) return;
        await LoadAsync(again: true);
        ReopenEditor();
    }

    void RebuildTree(Guid? select = null)
    {
        LoadErrorText = Library.LoadErrors.Count == 0 ? "" : $"{Library.LoadErrors.Count} file{(Library.LoadErrors.Count == 1 ? "" : "s")} could not be opened and {(Library.LoadErrors.Count == 1 ? "was" : "were")} left as {(Library.LoadErrors.Count == 1 ? "it is" : "they are")}: " + string.Join(" ", Library.LoadErrors);
        var rows = new List<TreeRowVm>();
        foreach (var c in Library.Collections)
        {
            var open = !_closed.Contains(c.Id);
            rows.Add(new TreeRowVm(this, TreeKind.Collection, c.Id, c.Id, c.Name, "", 0, c.Items.Count > 0, open));
            if (open) Walk(c, c.Items, 1);
        }
        void Walk(RunCollection c, List<CollectionNode> items, int depth)
        {
            foreach (var n in items)
            {
                var f = n as CollectionFolder;
                var open = !_closed.Contains(n.Id);
                rows.Add(new TreeRowVm(this, f is null ? TreeKind.Request : TreeKind.Folder, c.Id, n.Id, n.Name, (n as RequestItem)?.Method ?? "", depth, f?.Items.Count > 0, open));
                if (f is not null && open) Walk(c, f.Items, depth + 1);
            }
        }
        _syncing = true;
        Rows.ReplaceAll(rows);
        var id = select ?? Editor?.NodeId;
        SelectedRow = id is null ? null : rows.FirstOrDefault(r => r.Id == id);
        _syncing = false;
        if (Editor is { } e && !Exists(e.CollectionId, e.NodeId)) Editor = null;   // deleted
        OnPropertyChanged(nameof(ShowEmpty)); OnPropertyChanged(nameof(ShowPickHint));
    }

    bool Exists(Guid collection, Guid node) => Library.Collection(collection) is { } c && (c.Id == node || c.FindNode(node) is not null);

    public void Toggle(Guid id)
    {
        if (!_closed.Remove(id)) _closed.Add(id);
        RebuildTree();
    }

    /// <summary>Left and right arrow keys in the tree.</summary>
    public void SetOpen(TreeRowVm row, bool open) { if (row.HasChildren && row.IsOpen != open) Toggle(row.Id); }

    partial void OnSelectedRowChanged(TreeRowVm? oldValue, TreeRowVm? newValue)
    {
        if (_syncing || newValue is null || newValue.Id == Editor?.NodeId) return;
        Opening = OpenRowAsync(newValue);
    }

    /// <summary>The last selection change; it may wait for the "Save changes?" question.</summary>
    public Task Opening { get; private set; } = Task.CompletedTask;

    async Task OpenRowAsync(TreeRowVm row)
    {
        if (await LeaveEditorAsync()) OpenEditor(row.CollectionId, row.Id);
        else if (Editor is { } stay) RebuildTree(stay.NodeId);   // stay where we were
    }

    void OpenEditor(Guid collectionId, Guid nodeId)
    {
        if (Library.Collection(collectionId) is not { } c) { Editor = null; return; }
        var tab = Request?.SelectedTab ?? 0;
        Editor = nodeId == c.Id ? new CollectionEditorVm(c) : c.FindNode(nodeId) switch
        {
            CollectionFolder f => new FolderEditorVm(c, f),
            RequestItem r => new RequestEditorVm(Library, c, r) { SelectedTab = tab },
            _ => null,
        };
        RevealRow(c, nodeId);
    }

    void RevealRow(RunCollection c, Guid nodeId)
    {
        var closed = _closed.Remove(c.Id) && nodeId != c.Id;
        foreach (var f in c.FolderPath(nodeId) ?? []) closed |= _closed.Remove(f.Id);
        if (closed || SelectedRow?.Id != nodeId) RebuildTree(nodeId);
    }

    void ReopenEditor() { if (Editor is { } e) OpenEditor(e.CollectionId, e.NodeId); }

    /// <summary>Another page changed the saved collection: an open editor of it must not keep, and later save, the old version.</summary>
    public void Reread(Guid collectionId) { if (Editor is { } e && e.CollectionId == collectionId && !e.CheckDirty()) ReopenEditor(); }

    /// <summary>Opens an item from another page. Leaves an editor with unsaved changes alone.</summary>
    public void Show(Guid collectionId, Guid nodeId)
    {
        if (Editor?.CheckDirty() != true) OpenEditor(collectionId, nodeId);
    }

    // ───────── save ─────────

    public bool HasUnsavedChanges => Editor?.CheckDirty() == true;

    /// <summary>Asks about unsaved changes. True when it is fine to go on.</summary>
    public async Task<bool> LeaveEditorAsync()
    {
        if (Editor is not { } e || !e.CheckDirty()) return true;
        if (Ui is null) return false;
        switch (await Ui.AskUnsavedAsync(string.IsNullOrWhiteSpace(e.Name) ? "this item" : $"\"{e.Name}\""))
        {
            case SaveChoice.Save: return await SaveEditorAsync();
            case SaveChoice.Discard: if (Library.Collection(e.CollectionId) is { } c) e.Load(c); return true;
            default: return false;
        }
    }

    [RelayCommand] Task Save() => SaveEditorAsync();

    [RelayCommand]
    void Discard() { if (Editor is { } e && Library.Collection(e.CollectionId) is { } c) e.Load(c); }

    async Task<bool> SaveEditorAsync()
    {
        if (Editor is not { } e || IsSaving) return false;
        if (e.Problem() is { } p) { e.SaveError = p; return false; }
        IsSaving = true;
        try
        {
            var before = e.Freeze();
            var known = Library.Collection(e.CollectionId)?.Variables.Count ?? 0;
            var r = await Library.ChangeCollectionAsync(e.CollectionId, e.Snapshot(EnvironmentNames()));
            if (r is not { Ok: true, Value: { } saved }) { e.SaveError = r.Error ?? "Not saved."; return false; }
            e.Saved(saved, before);
            var made = e is CollectionEditorVm ? [] : saved.Variables.Skip(known).Select(v => "{{" + v.Key + "}}").ToList();
            _shell.Notify(made.Count == 0 ? $"Saved \"{e.Name}\"." : $"Saved \"{e.Name}\". The password or token is now the secret variable {string.Join(", ", made)}.", NoticeKind.Success);
            return true;
        }
        finally { IsSaving = false; }
    }

    List<string> EnvironmentNames() => Library.Environments.SelectMany(e => e.Variables).Select(v => v.Key).Distinct().ToList();

    // ───────── tree actions ─────────

    static string? NeedName(string s) => string.IsNullOrWhiteSpace(s) ? "Type a name." : null;

    async Task<bool> Apply(Guid collectionId, Func<RunCollection, string?> change)
    {
        var r = await Library.ChangeCollectionAsync(collectionId, change);
        if (!r.Ok) _shell.Notify(r.Error ?? "Not saved.", NoticeKind.Error);
        return r.Ok;
    }

    [RelayCommand]
    async Task NewCollection()
    {
        if (Ui is null || !await LeaveEditorAsync()) return;
        if (await Ui.AskTextAsync("New collection", "Name", "", "Create", NeedName) is not { } name) return;
        var c = new RunCollection { Name = name.Trim() };
        var r = await Library.AddCollectionAsync(c);
        if (r.Ok) OpenEditor(c.Id, c.Id); else _shell.Notify(r.Error!, NoticeKind.Error);
    }

    /// <summary>Folder a new item goes into: the row itself for a folder, else the folder around a request; null = top level.</summary>
    Guid? FolderFor(TreeRowVm row) => row.Kind switch
    {
        TreeKind.Folder => row.Id, TreeKind.Collection => null, _ => Library.Collection(row.CollectionId)?.FolderPath(row.Id)?.LastOrDefault()?.Id,
    };

    [RelayCommand]
    async Task NewRequest(TreeRowVm? row)
    {
        if (row is null || Ui is null || !await LeaveEditorAsync()) return;
        if (await Ui.AskTextAsync("New request", "Name", "", "Create", NeedName) is not { } name) return;
        var item = new RequestItem { Name = name.Trim(), Method = "GET", Url = "https://", Body = new RequestBody { Language = "json" } };
        var folder = FolderFor(row);
        if (await Apply(row.CollectionId, c => CollectionEdits.Add(c, folder, item))) OpenEditor(row.CollectionId, item.Id);
    }

    [RelayCommand]
    async Task NewFolder(TreeRowVm? row)
    {
        if (row is null || Ui is null || !await LeaveEditorAsync()) return;
        if (await Ui.AskTextAsync("New folder", "Name", "", "Create", NeedName) is not { } name) return;
        var item = new CollectionFolder { Name = name.Trim() };
        var folder = FolderFor(row);
        if (await Apply(row.CollectionId, c => CollectionEdits.Add(c, folder, item))) OpenEditor(row.CollectionId, item.Id);
    }

    [RelayCommand]
    async Task Rename(TreeRowVm? row)
    {
        if (row is null || Ui is null || !await LeaveEditorAsync()) return;
        if (await Ui.AskTextAsync("Rename", "Name", row.Name, "Rename", NeedName) is not { } name || name.Trim() == row.Name) return;
        if (await Apply(row.CollectionId, c =>
            {
                if (row.IsCollection) c.Name = name.Trim();
                else if (c.FindNode(row.Id) is { } n) n.Name = name.Trim();
                else return "This item is no longer in the collection.";
                return null;
            }) && Editor is not null) ReopenEditor();
    }

    [RelayCommand]
    async Task Duplicate(TreeRowVm? row)
    {
        if (row is not { IsRequest: true } || !await LeaveEditorAsync()) return;
        var id = Guid.NewGuid();
        if (await Apply(row.CollectionId, c => CollectionEdits.Duplicate(c, row.Id, id))) OpenEditor(row.CollectionId, id);
    }

    [RelayCommand]
    async Task Delete(TreeRowVm? row)
    {
        if (row is null || Ui is null) return;
        var c = Library.Collection(row.CollectionId);
        var inside = row.IsCollection ? c?.AllRequests().Count() ?? 0 : c?.FindNode(row.Id) is CollectionFolder f ? new RunCollection { Items = f.Items }.AllRequests().Count() : 0;
        var what = inside == 0 ? "" : $" and the {inside} request{(inside == 1 ? "" : "s")} in it";
        if (!await Ui.ConfirmAsync($"Delete \"{row.Name}\"?", $"This removes the {(row.IsCollection ? "collection" : row.IsFolder ? "folder" : "request")}{what}. Results of earlier runs are kept.", "Delete")) return;
        // Changes in another open item of this collection stay open; only the deleted item closes.
        if (row.IsCollection)
        {
            var r = await Library.DeleteCollectionAsync(row.CollectionId);
            if (!r.Ok) { _shell.Notify(r.Error!, NoticeKind.Error); return; }
        }
        else if (!await Apply(row.CollectionId, x => CollectionEdits.Remove(x, row.Id))) return;
        _shell.Notify($"Deleted \"{row.Name}\".", NoticeKind.Success);
    }

    // ───────── import, export, environments, run ─────────

    [RelayCommand]
    async Task Import()
    {
        if (Ui is null || !await LeaveEditorAsync()) return;
        await LoadAsync();
        if (await Ui.PickImportFileAsync() is not { } path) return;
        var model = await ImportVm.ReadAsync(path, Library);
        if (model.Error is { } error) { _shell.Notify(error, NoticeKind.Error); return; }
        if (!await Ui.ShowImportAsync(model)) return;
        // the dialog saved it already
        if (model.SavedCollection is { } c) { OpenEditor(c.Id, c.Id); _shell.Notify($"Imported \"{c.Name}\". Nothing was sent.", NoticeKind.Success); }
        else if (model.SavedEnvironment is { } e)
        {
            Environment = EnvironmentChoices.FirstOrDefault(x => x.Id == e.Id) ?? Environment;
            _shell.Notify($"Imported the environment \"{e.Name}\".", NoticeKind.Success);
        }
    }

    [RelayCommand]
    async Task Export(TreeRowVm? row)
    {
        var id = row?.CollectionId ?? Editor?.CollectionId ?? SelectedRow?.CollectionId;
        if (Ui is null) return;
        if (id is null) { _shell.Notify("Select a collection first.", NoticeKind.Warning); return; }
        if (!await LeaveEditorAsync() || Library.Collection(id.Value) is not { } c) return;
        if (await Ui.PickExportFileAsync(ExportFile.SafeName(c.Name) + ".postman_collection.json") is not { } path) return;
        var error = await Task.Run(() => ExportFile.Write(path, () => PostmanCollectionFormat.Export(c)));
        if (error is not null) { _shell.Notify("Could not export: " + error, NoticeKind.Error); return; }
        var secrets = c.Variables.Count(v => v.Secret);
        _shell.Notify($"Exported \"{c.Name}\"." + (secrets > 0 ? $" {secrets} secret value{(secrets == 1 ? " was" : "s were")} left blank." : ""), NoticeKind.Success, path);
    }

    [RelayCommand]
    async Task EditEnvironments()
    {
        if (Ui is null) return;
        await LoadAsync();
        await Ui.ShowEnvironmentsAsync(new EnvironmentsVm(Library, Ui, Library.SelectedEnvironmentId));
    }

    [RelayCommand]
    async Task RunWithDataFile(TreeRowVm? row)
    {
        if (!await LeaveEditorAsync()) return;
        var (collection, request) = row is { IsRequest: true } ? (row.CollectionId, row.Id) : Request is { } r ? (r.CollectionId, r.NodeId) : default;
        if (Library.Collection(collection)?.FindRequest(request) is null) return;
        _shell.OpenRunner(new RunTarget(collection, request, Library.SelectedEnvironmentId));
    }
}

/// <summary>Writes an export next to its final place first, so a failed export never leaves half a file under the chosen name.</summary>
public static class ExportFile
{
    public static string SafeName(string name)
    {
        var bad = new HashSet<char>("<>:\"/\\|?*");
        var s = new string(name.Select(c => bad.Contains(c) || c < ' ' ? '-' : c).ToArray()).Trim(' ', '.');
        return s.Length == 0 ? "collection" : s.Length > 80 ? s[..80].Trim() : s;
    }

    public static string? Write(string path, Func<string> text)
    {
        var tmp = path + ".part-" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            File.WriteAllText(tmp, text(), new System.Text.UTF8Encoding(false));
            AtomicFile.Replace(tmp, path);
            return null;
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            return ex.Message;
        }
    }
}
