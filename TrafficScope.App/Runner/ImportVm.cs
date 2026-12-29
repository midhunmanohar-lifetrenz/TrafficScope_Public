using CommunityToolkit.Mvvm.ComponentModel;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

public partial class RuleSuggestionVm(RuleSuggestion s) : ObservableObject
{
    public RuleSuggestion Suggestion { get; } = s;
    [ObservableProperty] bool _use;
    public string RequestName => Suggestion.RequestName;
    public string RuleText => RuleEditorVm.RuleText(Suggestion.Rule);
    public bool HasNotConverted => Suggestion.NotConverted.Count > 0;
    public string NotConvertedText => "Not understood, so not part of the rule: " + string.Join("  ", Suggestion.NotConverted);
}

/// <summary>A Postman file that was read but not stored yet: what is in it, what will not work, and the choices.</summary>
public partial class ImportVm : ObservableObject
{
    const long MaxBytes = 100L * 1024 * 1024;
    readonly RunnerLibrary _library;
    RunCollection? _collection;
    RunEnvironment? _environment;

    ImportVm(RunnerLibrary library) => _library = library;

    public string? Error { get; private set; }
    public string Title { get; private set; } = "";
    public string Subtitle { get; private set; } = "";
    public IReadOnlyList<string> Warnings { get; private set; } = [];
    public IReadOnlyList<RuleSuggestionVm> Suggestions { get; private set; } = [];
    public bool HasWarnings => Warnings.Count > 0;
    public string WarningTitle => Warnings.Count == 1 ? "1 thing to know" : $"{Warnings.Count} things to know";
    public bool NoWarnings => Warnings.Count == 0;
    public bool HasSuggestions => Suggestions.Count > 0;
    public bool IsEnvironment => _environment is not null;
    public string SameNameText { get; private set; } = "";
    public bool HasSameName => SameNameText.Length > 0;
    /// <summary>Passwords and tokens written in the file as plain text.</summary>
    public int PlainSecrets { get; private set; }
    public bool HasPlainSecrets => PlainSecrets > 0;
    public string PlainSecretsText => PlainSecrets == 1 ? "Keep the password or token in this file as a secret variable (recommended)" : $"Keep the {PlainSecrets} passwords and tokens in this file as secret variables (recommended)";
    [ObservableProperty] bool _moveSecrets = true;
    [ObservableProperty] bool _isProduction;
    [ObservableProperty] bool _isBusy;
    [ObservableProperty] string _saveError = "";
    public bool HasSaveError => SaveError.Length > 0;
    partial void OnSaveErrorChanged(string value) => OnPropertyChanged(nameof(HasSaveError));

    public RunCollection? SavedCollection { get; private set; }
    public RunEnvironment? SavedEnvironment { get; private set; }

    public static async Task<ImportVm> ReadAsync(string path, RunnerLibrary library)
    {
        var vm = new ImportVm(library);
        await Task.Run(() => vm.Read(path));
        return vm;
    }

    void Read(string path)
    {
        var file = Path.GetFileName(path);
        string text;
        try
        {
            if (new FileInfo(path).Length > MaxBytes) { Error = $"Could not import {file}: it is larger than 100 MB."; return; }
            var read = AtomicFile.ReadAllText(path);
            if (!read.Ok) { Error = $"Could not import {file}: {read.Error}"; return; }
            text = read.Value!;
        }
        catch (Exception ex) { Error = $"Could not import {file}: {ex.Message}"; return; }

        var c = PostmanCollectionFormat.Import(text);
        if (c is { Ok: true, Collection: { } collection })
        {
            _collection = collection;
            var requests = collection.AllRequests().Count();
            Title = collection.Name;
            Subtitle = $"Collection from {file}: {requests} request{(requests == 1 ? "" : "s")}, {collection.Variables.Count} variable{(collection.Variables.Count == 1 ? "" : "s")}";
            Warnings = c.Warnings;
            Suggestions = c.RuleSuggestions.Select(s => new RuleSuggestionVm(s)).ToList();
            PlainSecrets = SecretMover.MoveAll(RunJson.Clone(collection), []).Count;
            if (_library.Collections.Any(x => x.Name == collection.Name)) SameNameText = "A collection with this name is already here. This one is added next to it; nothing is replaced.";
            return;
        }
        var e = PostmanCollectionFormat.ImportEnvironment(text);
        if (e is { Ok: true, Environment: { } environment })
        {
            _environment = environment;
            IsProduction = environment.IsProduction;
            Title = environment.Name;
            Subtitle = $"Environment from {file}: {environment.Variables.Count} variable{(environment.Variables.Count == 1 ? "" : "s")}";
            Warnings = e.Warnings;
            if (_library.Environments.Any(x => x.Name == environment.Name)) SameNameText = "An environment with this name is already here. This one is added next to it; nothing is replaced.";
            return;
        }
        Error = $"Could not import {file}: {c.Error}";
    }

    /// <summary>Stores it. The window closes when this returns true; otherwise the reason is shown and nothing was stored.</summary>
    public async Task<bool> SaveAsync()
    {
        if (IsBusy) return false;
        IsBusy = true; SaveError = "";
        try
        {
            if (_environment is { } env)
            {
                var copy = RunJson.Clone(env);
                copy.IsProduction = IsProduction;
                var r = await _library.SaveEnvironmentAsync(copy, null);
                if (!r.Ok) { SaveError = r.Error!; return false; }
                SavedEnvironment = r.Value;
                return true;
            }
            var rules = Suggestions.Where(s => s.Use).Select(s => s.Suggestion).ToList();
            var move = MoveSecrets && HasPlainSecrets;
            var reserved = _library.Environments.SelectMany(e => e.Variables).Select(v => v.Key).ToList();
            var saved = await _library.AddCollectionAsync(RunJson.Clone(_collection!), c =>
            {
                foreach (var s in rules)
                    if (c.FindRequest(s.RequestId) is { } q) q.SuccessRule = s.Rule;
                if (move) SecretMover.MoveAll(c, reserved);
                return null;
            });
            if (!saved.Ok) { SaveError = saved.Error!; return false; }
            SavedCollection = saved.Value;
            return true;
        }
        finally { IsBusy = false; }
    }
}
