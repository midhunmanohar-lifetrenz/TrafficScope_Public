using CommunityToolkit.Mvvm.ComponentModel;
using TrafficScope.Core;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

public sealed record AddOptions(bool BaseUrl, string BaseUrlName, bool Secrets, string TokenName, string CookieName, bool Fields, bool KeepFieldValues, bool UseSaved);

/// <summary>The request and variables that adding a captured request to one collection would store.</summary>
public sealed class AddPlan
{
    public string? Error { get; private init; }
    public RequestItem? Request { get; private init; }
    public List<Variable> NewVariables { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>Names the collection already has with another value.</summary>
    public List<string> Conflicts { get; } = new();

    /// <summary>
    /// <see cref="FlowToRequest"/> builds the request; this fits its variables into the collection. A name the
    /// collection already uses for another value is never reused silently: it gets a new name, the user chooses the
    /// saved value, or (for body fields, whose name has to match a data column) adding is refused.
    /// Body fields are stored without the captured value unless asked: a value left there would be sent for every row
    /// of a data file that lacks the column. Reads the secret store, so call it off the UI thread.
    /// </summary>
    public static AddPlan Make(Flow flow, AddOptions o, RunCollection target, CollectionStore store)
    {
        string baseName = o.BaseUrlName.Trim(), token = o.TokenName.Trim(), cookie = o.CookieName.Trim();
        var taken = new HashSet<string>(target.Variables.Select(v => v.Key), StringComparer.Ordinal);
        var conflicts = new List<string>();
        string Free(string name) { var i = 2; while (taken.Contains($"{name}_{i}")) i++; return $"{name}_{i}"; }

        for (var round = 0; round < 20; round++)
        {
            var r = FlowToRequest.FromFlow(flow, new FlowToRequestOptions
            {
                ParameterizeBaseUrl = o.BaseUrl, BaseUrlVariable = baseName, MoveAuthToSecrets = o.Secrets, TokenVariable = token, CookieVariable = cookie, ParameterizeJsonFields = o.Fields,
            });
            if (!r.Ok || r.Request is null) return new AddPlan { Error = r.Error ?? "This request cannot be added." };

            var plan = new AddPlan { Request = r.Request };
            var again = false;
            var blocked = new List<string>();
            for (var i = 0; i < r.NewVariables.Count; i++)
            {
                var v = r.NewVariables[i];
                var isBase = o.BaseUrl && i == 0;
                var isField = !isBase && !v.Secret;
                if (isField && !o.KeepFieldValues) v.Value = "";
                var same = target.Variables.Where(x => x.Key == v.Key).ToList();
                if (same.Count == 0) { plan.NewVariables.Add(v); continue; }
                if (same.Count == 1 && same[0] is { Enabled: true } x && x.Secret == v.Secret && x.Type == v.Type
                    && (store.ReadSecret(x) ?? "\0") == (v.Value ?? "")) continue;   // the same thing is already there
                if (!conflicts.Contains(v.Key)) conflicts.Add(v.Key);
                if (o.UseSaved && same.Any(s => s.Enabled)) continue;
                if (isField) { blocked.Add(v.Key); continue; }
                if (isBase) baseName = Free(v.Key);
                else if (v.Key == cookie || v.Key.StartsWith(cookie + "_", StringComparison.Ordinal)) cookie = Free(v.Key);
                else token = Free(v.Key);
                again = true;
                break;
            }
            if (again) continue;
            plan.Conflicts.AddRange(conflicts);
            if (blocked.Count > 0)
            {
                var bad = new AddPlan { Error = $"This collection already uses {Names(blocked)} with another value. Use the saved values, choose another collection, or leave the body fields as they are." };
                bad.Conflicts.AddRange(conflicts);
                return bad;
            }
            plan.Warnings.AddRange(r.Warnings);
            return plan;
        }
        return new AddPlan { Error = "No free variable name was found. Type other names." };
    }

    public static string Names(IEnumerable<string> names) => string.Join(", ", names.Select(n => "{{" + n + "}}"));

    public string? ApplyTo(RunCollection c, Guid? folder, string name)
    {
        if (Error is not null || Request is null) return Error ?? "This request cannot be added.";
        Request.Name = name;
        // The captured request already carries its own sign-in. The collection's sign-in must not be added on top (it would
        // block the request, or send the collection's token to the captured server). The Auth tab can change it later.
        if (Request.Auth is null && c.Auth is not null and not { Type: AuthType.None } || folder is not null) Request.Auth ??= new AuthSpec { Type = AuthType.None };
        c.Variables.AddRange(NewVariables);
        return CollectionEdits.Add(c, folder, Request);
    }
}

public sealed record CollectionChoice(Guid? Id, string Name) { public override string ToString() => Name; }

/// <summary>"Add to collection": where to put a captured request, what becomes a variable, and what will be stored.</summary>
public partial class AddToCollectionVm : ObservableObject
{
    readonly RunnerLibrary _library;
    readonly Flow _flow;
    CancellationTokenSource? _refresh;
    static readonly CollectionChoice NewOne = new(null, "New collection"), TopLevel = new(null, "Top level");

    public AddToCollectionVm(RunnerLibrary library, Flow flow, Guid? preferred)
    {
        _library = library; _flow = flow;
        Collections = library.Collections.Select(c => new CollectionChoice(c.Id, c.Name)).Append(NewOne).ToList();
        _collection = Collections.FirstOrDefault(c => c.Id == preferred && c.Id is not null) ?? Collections[0];
        _newName = flow.Host;
        var path = flow.Path.Split('?')[0].TrimEnd('/');
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // "orders/88" says more than "88"
        var last = parts.Length == 0 ? "" : parts.Length > 1 && !parts[^1].Any(char.IsLetter) ? parts[^2] + "/" + parts[^1] : parts[^1];
        _requestName = last.Length > 0 ? $"{flow.Method} {last}" : $"{flow.Method} {flow.Host}";
        HasAuth = flow.RequestHeaders.Any(h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
        HasJson = flow.RequestBody is { Length: > 0 } && (flow.RequestContentType ?? "").Contains("json", StringComparison.OrdinalIgnoreCase);
        // on unless the user switches it off: without variables in the body, every row of a data file sends the captured record again
        _useFields = HasJson && FlowToRequest.IsJsonObject(FlowToRequest.FromFlow(flow).Request?.Body.Raw);
        RebuildFolders();
        Refresh();
    }

    public string Subtitle => $"{_flow.Method} {_flow.Url}";
    public IReadOnlyList<CollectionChoice> Collections { get; }
    [ObservableProperty] CollectionChoice _collection;
    [ObservableProperty] string _newName;
    [ObservableProperty] IReadOnlyList<CollectionChoice> _folders = [TopLevel];
    [ObservableProperty] CollectionChoice? _folder = TopLevel;
    [ObservableProperty] string _requestName;
    public bool IsNew => Collection?.Id is null;
    public bool HasFolders => Folders.Count > 1;

    public bool HasAuth { get; }
    public bool HasJson { get; }
    [ObservableProperty] bool _useBaseUrl = true;
    [ObservableProperty] string _baseUrlName = "baseUrl";
    [ObservableProperty] bool _moveSecrets = true;
    [ObservableProperty] string _tokenName = "token";
    [ObservableProperty] string _cookieName = "cookie";
    [ObservableProperty] bool _useFields;
    [ObservableProperty] bool _keepFieldValues;
    [ObservableProperty] bool _useSaved;
    /// <summary>The body then stays the same whatever the data file holds.</summary>
    public bool ShowFixedBody => HasJson && !UseFields;
    /// <summary>The credentials stay in the file as plain text when this is switched off.</summary>
    public bool WarnPlainSecrets => HasAuth && !MoveSecrets;

    [ObservableProperty] string _preview = "";
    [ObservableProperty] IReadOnlyList<VariableUseVm> _variables = [];
    [ObservableProperty] IReadOnlyList<string> _warnings = [];
    [ObservableProperty] string _error = "";
    [ObservableProperty] string _conflictText = "";
    [ObservableProperty] bool _isBusy;
    public bool HasVariables => Variables.Count > 0;
    public bool HasWarnings => Warnings.Count > 0;
    public bool HasError => Error.Length > 0;
    public bool HasConflict => ConflictText.Length > 0;
    public bool CanAdd => !IsBusy && !HasError;

    public Task PreviewReady { get; private set; } = Task.CompletedTask;
    public (RunCollection Collection, Guid RequestId)? Added { get; private set; }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        void Also(params string[] names) { foreach (var n in names) base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(n)); }
        switch (e.PropertyName)
        {
            case nameof(Collection): Also(nameof(IsNew)); RebuildFolders(); Refresh(); break;
            case nameof(MoveSecrets): Also(nameof(WarnPlainSecrets)); Refresh(); break;
            case nameof(UseFields): Also(nameof(ShowFixedBody)); Refresh(); break;
            case nameof(UseBaseUrl) or nameof(BaseUrlName) or nameof(TokenName) or nameof(CookieName) or nameof(KeepFieldValues) or nameof(UseSaved)
                or nameof(RequestName) or nameof(NewName): Refresh(); break;
            case nameof(Variables): Also(nameof(HasVariables)); break;
            case nameof(Warnings): Also(nameof(HasWarnings)); break;
            case nameof(Error): Also(nameof(HasError), nameof(CanAdd)); break;
            case nameof(IsBusy): Also(nameof(CanAdd)); break;
            case nameof(ConflictText): Also(nameof(HasConflict)); break;
        }
    }

    void RebuildFolders()
    {
        var list = new List<CollectionChoice> { TopLevel };
        if (Collection?.Id is { } id && _library.Collection(id) is { } c) Walk(c.Items, "");
        void Walk(List<CollectionNode> items, string prefix)
        {
            foreach (var f in items.OfType<CollectionFolder>()) { list.Add(new(f.Id, prefix + f.Name)); Walk(f.Items, prefix + f.Name + " / "); }
        }
        Folders = list; Folder = TopLevel;
        OnPropertyChanged(nameof(HasFolders));
    }

    AddOptions Options() => new(UseBaseUrl, BaseUrlName ?? "", MoveSecrets && HasAuth, TokenName ?? "", CookieName ?? "", UseFields && HasJson, KeepFieldValues, UseSaved);

    string? InputError()
    {
        if (IsNew && string.IsNullOrWhiteSpace(NewName)) return "Type a name for the collection.";
        if (string.IsNullOrWhiteSpace(RequestName)) return "Type a name for the request.";
        var o = Options();
        return (o.BaseUrl ? VariableListVm.NameProblem(o.BaseUrlName) : null) ?? (o.Secrets ? VariableListVm.NameProblem(o.TokenName) ?? VariableListVm.NameProblem(o.CookieName) : null);
    }

    void Refresh()
    {
        _refresh?.Cancel();
        var cts = _refresh = new CancellationTokenSource();
        PreviewReady = RefreshAsync(cts.Token);
    }

    async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(RequestEditorVm.RefreshDelay, ct);
            if (InputError() is { } input) { Error = input; return; }
            var o = Options(); var name = RequestName.Trim();
            var stored = Collection.Id is { } id ? _library.Collection(id) : null;
            var (plan, seen) = await Task.Run(() =>
            {
                var c = stored is null ? new RunCollection() : RunJson.Clone(stored);
                var p = AddPlan.Make(_flow, o, c, _library.Host.Collections);
                return (p, p.ApplyTo(c, null, name) is null ? RequestAnalysis.Run(_library.Host, c, p.Request!, null) : null);
            }, ct);
            if (ct.IsCancellationRequested) return;
            ConflictText = plan.Conflicts.Count == 0 ? "" : $"This collection already has {AddPlan.Names(plan.Conflicts)} with another value.";
            Error = plan.Error ?? "";
            Warnings = plan.Warnings.Concat(seen?.Problems ?? []).ToList();
            Variables = seen?.Variables ?? [];
            Preview = seen?.Preview ?? "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Error = "The preview could not be made: " + ex.Message; }
    }

    /// <summary>Stores the request (and the collection when it is new). False when it was not stored; Error says why.</summary>
    public async Task<bool> AddAsync()
    {
        if (IsBusy) return false;
        if (InputError() is { } input) { Error = input; return false; }
        IsBusy = true;
        try
        {
            var o = Options(); var name = RequestName.Trim(); var folder = Folder?.Id; var store = _library.Host.Collections;
            var requestId = Guid.Empty;
            string? Change(RunCollection c)
            {
                // made again for the collection as it is stored now, not taken from the preview
                var plan = AddPlan.Make(_flow, o, c, store);
                requestId = plan.Request?.Id ?? Guid.Empty;
                return plan.ApplyTo(c, folder, name);
            }
            var r = Collection.Id is { } id ? await _library.ChangeCollectionAsync(id, Change)
                : await _library.AddCollectionAsync(new RunCollection { Name = NewName.Trim() }, Change);
            if (r is not { Ok: true, Value: { } saved }) { Error = r.Error ?? "Not saved."; return false; }
            Added = (saved, requestId);
            return true;
        }
        finally { IsBusy = false; }
    }
}
