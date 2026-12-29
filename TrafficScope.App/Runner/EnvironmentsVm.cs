using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

public partial class EnvironmentEditVm : ObservableObject
{
    RunEnvironment _original;
    bool _loading = true;
    string _saved = "";

    public EnvironmentEditVm(RunEnvironment e, bool isNew)
    {
        _original = e; IsNew = isNew;
        Variables.Edited += Edit;
        Load(e);
    }

    void Load(RunEnvironment e)
    {
        _loading = true;
        _original = e;
        Name = e.Name; IsProduction = e.IsProduction; HostsText = string.Join("\n", e.ProductionHosts);
        Variables.Load(e.Variables);
        _loading = false;
        _saved = Fingerprint();
        IsDirty = IsNew;
        Error = "";
    }

    public Guid Id => _original.Id;
    public bool IsNew { get; private set; }
    /// <summary>When it was last written, to notice a change made by another window.</summary>
    public DateTime? KnownUpdated => IsNew ? null : _original.Updated;
    public VariableListVm Variables { get; } = new("No variables yet. Add one, for example baseUrl.");
    [ObservableProperty] string _name = "";
    [ObservableProperty] bool _isProduction;
    [ObservableProperty] string _hostsText = "";
    [ObservableProperty] bool _isDirty;
    [ObservableProperty] string _error = "";
    public bool HasError => Error.Length > 0;
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "(no name)" : Name;
    /// <summary>The name says production but the switch is off: the safety checks would not apply.</summary>
    public bool LooksLikeProduction => !IsProduction && new[] { "prod", "live" }.Any(w => Name.Contains(w, StringComparison.OrdinalIgnoreCase)) && !Name.Contains("non", StringComparison.OrdinalIgnoreCase);

    partial void OnNameChanged(string value) { OnPropertyChanged(nameof(DisplayName)); OnPropertyChanged(nameof(LooksLikeProduction)); Edit(); }
    partial void OnIsProductionChanged(bool value) { OnPropertyChanged(nameof(LooksLikeProduction)); Edit(); }
    partial void OnHostsTextChanged(string value) => Edit();
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    void Edit() { if (_loading) return; IsDirty = true; }

    string Fingerprint() => $"{Name}\n{IsProduction}\n{HostsText}\n" + string.Concat(Variables.ToVariables().Select(v => RunJson.Serialize(v)));
    public bool CheckDirty() { if (IsDirty && !IsNew && Fingerprint() == _saved) IsDirty = false; return IsDirty; }

    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Type a name for the environment.";
        return Hosts().Error ?? Variables.Problem();
    }

    /// <summary>One host per line. A pasted URL is cut down to its host: anything else would never match and the production checks would be skipped.</summary>
    (List<string> Hosts, string? Error) Hosts()
    {
        var list = new List<string>();
        foreach (var line in HostsText.Split('\n', ',', ';').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var text = line.Contains("://") ? line : "https://" + line;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Host.Length == 0 || u.HostNameType == UriHostNameType.Unknown || line.Contains('*'))
                return (list, $"\"{line}\" is not a host name. Type it like api.example.com.");
            if (!list.Contains(u.Host, StringComparer.OrdinalIgnoreCase)) list.Add(u.Host);
        }
        return (list, null);
    }

    public RunEnvironment Build()
    {
        var e = RunJson.Clone(_original);
        e.Name = Name.Trim(); e.IsProduction = IsProduction; e.ProductionHosts = Hosts().Hosts; e.Variables = Variables.ToVariables();
        return e;
    }

    public void Saved(RunEnvironment e) { IsNew = false; Load(e); }
}

/// <summary>The Environments window. Changes are stored by Save.</summary>
public partial class EnvironmentsVm : ObservableObject
{
    readonly RunnerLibrary _library;
    readonly IRunnerUi _ui;

    public EnvironmentsVm(RunnerLibrary library, IRunnerUi ui, Guid? select)
    {
        _library = library; _ui = ui;
        foreach (var e in library.Environments) Items.Add(new EnvironmentEditVm(e, false));
        Selected = Items.FirstOrDefault(i => i.Id == select) ?? Items.FirstOrDefault();
    }

    public ObservableCollection<EnvironmentEditVm> Items { get; } = new();
    [ObservableProperty] EnvironmentEditVm? _selected;
    [ObservableProperty] bool _isBusy;
    [ObservableProperty] string _message = "";
    public bool HasSelected => Selected is not null;
    public bool NoneSelected => Selected is null;
    partial void OnSelectedChanged(EnvironmentEditVm? value) { OnPropertyChanged(nameof(HasSelected)); OnPropertyChanged(nameof(NoneSelected)); }

    [RelayCommand]
    void Add()
    {
        var e = new EnvironmentEditVm(new RunEnvironment { Name = "New environment" }, true);
        Items.Add(e); Selected = e; Message = "";
    }

    [RelayCommand]
    async Task Delete()
    {
        if (Selected is not { } e) return;
        if (!e.IsNew)
        {
            if (!await _ui.ConfirmAsync($"Delete \"{e.DisplayName}\"?", "This removes the environment and its variables. Collections are not changed.", "Delete")) return;
            var r = await _library.DeleteEnvironmentAsync(e.Id);
            if (!r.Ok) { e.Error = r.Error!; return; }
        }
        var i = Items.IndexOf(e);
        Items.Remove(e);
        Selected = Items.Count == 0 ? null : Items[Math.Min(i, Items.Count - 1)];
    }

    [RelayCommand] Task Save() => SaveAllAsync();

    /// <summary>Stores every changed environment. Stops at the first one that cannot be saved and shows why.</summary>
    public async Task<bool> SaveAllAsync()
    {
        if (IsBusy) return false;
        IsBusy = true; Message = "";
        try
        {
            foreach (var e in Items.Where(i => i.CheckDirty()).ToList())
            {
                e.Error = e.Problem() ?? "";
                if (e.HasError) { Selected = e; return false; }
                var r = await _library.SaveEnvironmentAsync(e.Build(), e.KnownUpdated);
                if (r is not { Ok: true, Value: { } saved }) { e.Error = r.Error ?? "Not saved."; Selected = e; return false; }
                e.Saved(saved);
            }
            Message = "Saved.";
            return true;
        }
        finally { IsBusy = false; }
    }

    /// <summary>True when the window may close.</summary>
    public async Task<bool> MayCloseAsync()
    {
        if (IsBusy) return false;
        var changed = Items.Where(i => i.CheckDirty()).ToList();
        if (changed.Count == 0) return true;
        return await _ui.AskUnsavedAsync(changed.Count == 1 ? $"\"{changed[0].DisplayName}\"" : $"{changed.Count} environments") switch
        {
            SaveChoice.Save => await SaveAllAsync(), SaveChoice.Discard => true, _ => false,
        };
    }
}
