using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>What is open on the right of the Collections page: a collection, a folder or a request. Nothing is stored until Save.</summary>
public abstract partial class NodeEditorVm : ObservableObject
{
    public Guid CollectionId { get; protected init; }
    public Guid NodeId { get; protected init; }
    [ObservableProperty] string _name = "";
    [ObservableProperty] bool _isDirty;
    /// <summary>Why the last Save did not work.</summary>
    [ObservableProperty] string _saveError = "";
    public bool HasSaveError => SaveError.Length > 0;
    public string StateText => IsDirty ? "Not saved" : "Saved";
    protected bool Loading { get; set; }
    /// <summary>Raised on every edit (the request editor refreshes its preview).</summary>
    public event Action? Edited;

    partial void OnNameChanged(string value) => Edit();
    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(StateText));
    partial void OnSaveErrorChanged(string value) => OnPropertyChanged(nameof(HasSaveError));

    protected void Edit()
    {
        if (Loading) return;
        IsDirty = true;
        Edited?.Invoke();
    }

    /// <summary>Text that changes when anything that would be saved changes.</summary>
    protected abstract string Fingerprint();
    string _saved = "";
    /// <summary>The current values are the stored ones.</summary>
    protected void MarkSaved() { _saved = Fingerprint(); IsDirty = false; SaveError = ""; }
    /// <summary>True when something really differs from what is stored (typing a letter and removing it does not count).</summary>
    public bool CheckDirty()
    {
        if (IsDirty && Fingerprint() == _saved) IsDirty = false;
        return IsDirty;
    }

    /// <summary>Why this cannot be saved, or null.</summary>
    public abstract string? Problem();
    /// <summary>Freezes the values and returns the change to apply to the stored collection.</summary>
    public abstract Func<RunCollection, string?> Snapshot(IReadOnlyList<string> environmentNames);
    /// <summary>Shows the stored values.</summary>
    public abstract void Load(RunCollection collection);

    /// <summary>Called with the saved collection. Edits made while saving stay (and stay unsaved).</summary>
    public void Saved(RunCollection collection, string before)
    {
        if (Fingerprint() == before) Load(collection);
        else SaveError = "";
    }
    public string Freeze() => Fingerprint();

    protected static string? NameProblem(string name) => string.IsNullOrWhiteSpace(name) ? "Type a name first." : null;
}

public sealed class CollectionEditorVm : NodeEditorVm
{
    public CollectionEditorVm(RunCollection c)
    {
        CollectionId = NodeId = c.Id;
        Variables.Edited += Edit; Auth.Edited += Edit;
        Load(c);
    }

    public VariableListVm Variables { get; } = new("No variables yet. Add one here and use it in a request as {{name}}.");
    public AuthEditorVm Auth { get; } = new(canInherit: false);
    public int ScriptCount { get; private set; }
    public bool HasScripts => ScriptCount > 0;
    public string ScriptText { get; private set; } = "";
    public string CountText { get; private set; } = "";

    public override void Load(RunCollection c)
    {
        Loading = true;
        Name = c.Name; Variables.Load(c.Variables); Auth.Load(c.Auth);
        ScriptCount = c.UnsupportedScripts.Count; ScriptText = string.Join("\n\n", c.UnsupportedScripts);
        var n = c.AllRequests().Count();
        CountText = $"{n} request{(n == 1 ? "" : "s")}";
        foreach (var p in new[] { nameof(ScriptCount), nameof(HasScripts), nameof(ScriptText), nameof(CountText) }) OnPropertyChanged(p);
        Loading = false;
        MarkSaved();
    }

    protected override string Fingerprint() =>
        Name + "\n" + string.Concat(Variables.ToVariables().Select(v => RunJson.Serialize(v))) + "\n" + (Auth.Build() is { } a ? RunJson.Serialize(a) : "");

    public override string? Problem() => NameProblem(Name) ?? Variables.Problem();

    public override Func<RunCollection, string?> Snapshot(IReadOnlyList<string> environmentNames)
    {
        var name = Name.Trim(); var vars = Variables.ToVariables(); var auth = Auth.Build();
        return c =>
        {
            c.Name = name; c.Variables = vars; c.Auth = auth;
            SecretMover.Move(c, [auth], [], environmentNames);
            return null;
        };
    }
}

public sealed class FolderEditorVm : NodeEditorVm
{
    public FolderEditorVm(RunCollection c, CollectionFolder f)
    {
        CollectionId = c.Id; NodeId = f.Id;
        Auth.Edited += Edit;
        Load(c);
    }

    public AuthEditorVm Auth { get; } = new(canInherit: true);
    public bool HasScripts { get; private set; }
    public string ScriptText { get; private set; } = "";

    public override void Load(RunCollection c)
    {
        if (c.FindNode(NodeId) is not CollectionFolder f) return;
        Loading = true;
        Name = f.Name; Auth.Load(f.Auth);
        HasScripts = f.UnsupportedScripts.Count > 0; ScriptText = string.Join("\n\n", f.UnsupportedScripts);
        OnPropertyChanged(nameof(HasScripts)); OnPropertyChanged(nameof(ScriptText));
        Loading = false;
        MarkSaved();
    }

    protected override string Fingerprint() => Name + "\n" + (Auth.Build() is { } a ? RunJson.Serialize(a) : "");
    public override string? Problem() => NameProblem(Name);

    public override Func<RunCollection, string?> Snapshot(IReadOnlyList<string> environmentNames)
    {
        var name = Name.Trim(); var auth = Auth.Build(); var id = NodeId;
        return c =>
        {
            if (c.FindNode(id) is not CollectionFolder f) return "This folder is no longer in the collection.";
            f.Name = name; f.Auth = auth;
            SecretMover.Move(c, [auth], [], environmentNames);
            return null;
        };
    }
}
