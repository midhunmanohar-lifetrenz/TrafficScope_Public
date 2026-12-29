using CommunityToolkit.Mvvm.ComponentModel;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

public sealed partial class RequestEditorVm : NodeEditorVm
{
    static readonly string[] StandardMethods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];
    public static readonly IReadOnlyList<Choice> BodyModes =
        [new((int)BodyMode.None, "No body"), new((int)BodyMode.Raw, "Text or JSON"), new((int)BodyMode.UrlEncoded, "Form fields"), new((int)BodyMode.FormData, "Multipart form")];
    static readonly IReadOnlyList<Choice> LanguageChoices = [new(0, "JSON"), new(1, "XML"), new(2, "Text"), new(3, "HTML"), new(4, "JavaScript"), new(5, "Not set")];
    static readonly string?[] LanguageValues = ["json", "xml", "text", "html", "javascript", null];

    readonly RunnerLibrary _library;
    RequestItem _original = new();
    bool _syncingUrl;
    CancellationTokenSource? _refresh;

    public RequestEditorVm(RunnerLibrary library, RunCollection c, RequestItem r)
    {
        _library = library; CollectionId = c.Id; NodeId = r.Id;
        Params.Edited += ParamsEdited;
        Headers.Edited += Edit; Fields.Edited += Edit; Auth.Edited += Edit; Rule.Edited += Edit;
        Edited += Refresh;
        Load(c);
    }

    public KeyValueListVm Params { get; } = new("Add parameter", "Name", "Value");
    public KeyValueListVm Headers { get; } = new("Add header", "Header", "Value", hidesSecrets: true);
    public KeyValueListVm Fields { get; } = new("Add field", "Field", "Value");
    public AuthEditorVm Auth { get; } = new(canInherit: true);
    public RuleEditorVm Rule { get; } = new();

    [ObservableProperty] IReadOnlyList<string> _methods = StandardMethods;
    [ObservableProperty] string _method = "GET";
    [ObservableProperty] string _url = "";
    [ObservableProperty] Choice _bodyKind = BodyModes[0];
    [ObservableProperty] Choice _language = LanguageChoices[0];
    [ObservableProperty] string _raw = "";
    [ObservableProperty] string _notes = "";
    [ObservableProperty] string _scriptText = "";
    [ObservableProperty] int _scriptCount;
    [ObservableProperty] string _sourceText = "";
    [ObservableProperty] int _selectedTab;

    public IReadOnlyList<Choice> BodyModeChoices => BodyModes;
    public IReadOnlyList<Choice> Languages => LanguageChoices;
    BodyMode Mode => (BodyMode)(BodyKind?.Value ?? 0);
    public bool IsRaw => Mode == BodyMode.Raw;
    public bool IsFields => Mode is BodyMode.UrlEncoded or BodyMode.FormData;
    public bool IsMultipart => Mode == BodyMode.FormData;
    public bool NoBody => Mode == BodyMode.None;
    public bool HasScripts => ScriptCount > 0;
    public string ScriptTitle => ScriptCount == 1 ? "1 Postman script is not run" : $"{ScriptCount} Postman scripts are not run";
    public string HeadersTab => Headers.ActiveCount > 0 ? $"Headers {Headers.ActiveCount}" : "Headers";
    public string ParamsTab => Params.ActiveCount > 0 ? $"Params {Params.ActiveCount}" : "Params";

    // ───────── variables and preview (filled off the UI thread) ─────────
    [ObservableProperty] IReadOnlyList<VariableUseVm> _variables = [];
    [ObservableProperty] string _preview = "";
    [ObservableProperty] IReadOnlyList<string> _problems = [];
    public bool HasVariables => Variables.Count > 0;
    public bool HasProblems => Problems.Count > 0;
    partial void OnVariablesChanged(IReadOnlyList<VariableUseVm> value) => OnPropertyChanged(nameof(HasVariables));
    partial void OnProblemsChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasProblems));
    /// <summary>Completes when the variables and the preview match the current text.</summary>
    public Task PreviewReady { get; private set; } = Task.CompletedTask;
    public static TimeSpan RefreshDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    partial void OnMethodChanged(string value) => Edit();
    partial void OnRawChanged(string value) => Edit();
    partial void OnLanguageChanged(Choice value) => Edit();
    partial void OnNotesChanged(string value) => Edit();
    partial void OnScriptCountChanged(int value) { OnPropertyChanged(nameof(HasScripts)); OnPropertyChanged(nameof(ScriptTitle)); }
    partial void OnBodyKindChanged(Choice value)
    {
        foreach (var p in new[] { nameof(IsRaw), nameof(IsFields), nameof(IsMultipart), nameof(NoBody) }) OnPropertyChanged(p);
        Edit();
    }
    partial void OnUrlChanged(string value) { if (!_syncingUrl) ParamsFromUrl(); Edit(); }

    // ───────── URL and the parameter list say the same thing ─────────

    static (string Head, string Hash, List<KeyValueRowVm> Rows) SplitUrl(KeyValueListVm list, string url)
    {
        var parts = PostmanUrlParts.Parse(url);   // the same split as import and export
        var hash = parts.Hash is null ? "" : "#" + parts.Hash;
        var rest = url[..(url.Length - hash.Length)];
        var query = string.Join("&", parts.Query.Select(q => q.Value is null ? q.Key : q.Key + "=" + q.Value));
        var head = parts.Query.Count == 0 ? rest.EndsWith('?') ? rest[..^1] : rest : rest[..(rest.Length - query.Length - 1)];
        return (head, hash, parts.Query.Select(q => new KeyValueRowVm(list, new KeyValueItem(q.Key, q.Value ?? "")) { NoEquals = q.Value is null }).ToList());
    }

    void ParamsFromUrl()
    {
        var off = Params.Rows.Where(r => !r.Enabled).ToList();
        Params.Load(SplitUrl(Params, Url ?? "").Rows.Concat(off).ToList());
        OnPropertyChanged(nameof(ParamsTab));
    }

    void ParamsEdited()
    {
        if (Loading) return;
        var (head, hash, _) = SplitUrl(Params, Url ?? "");
        var on = Params.Rows.Where(r => r.Enabled && (r.Key.Length > 0 || r.Value.Length > 0))
            .Select(r => r.NoEquals && r.Value.Length == 0 ? Part(r.Key, true) : Part(r.Key, true) + "=" + Part(r.Value, false));
        var query = string.Join("&", on);
        _syncingUrl = true;
        Url = head + (query.Length > 0 ? "?" + query : "") + hash;
        _syncingUrl = false;
        OnPropertyChanged(nameof(ParamsTab));
        Edit();
    }

    /// <summary>Characters that would start another parameter are encoded, so one row is always one parameter. Placeholders are kept.</summary>
    static string Part(string? text, bool isName)
    {
        text ??= "";
        var sb = new System.Text.StringBuilder(text.Length);
        var pos = 0;
        void Plain(string s) => sb.Append(isName ? Encode(s).Replace("=", "%3D") : Encode(s));
        foreach (var p in VariableResolver.FindPlaceholders(text))
        {
            Plain(text[pos..p.Start]); sb.Append(text, p.Start, p.Length); pos = p.Start + p.Length;
        }
        Plain(text[pos..]);
        return sb.ToString();
        static string Encode(string s) => s.Replace("&", "%26").Replace("#", "%23").Replace(" ", "%20");
    }

    // ───────── load and save ─────────

    public override void Load(RunCollection c)
    {
        if (c.FindRequest(NodeId) is not { } r) return;
        Loading = true;
        _original = r;
        Name = r.Name;
        Methods = StandardMethods.Contains(r.Method) ? StandardMethods : [.. StandardMethods, r.Method];
        Method = r.Method;
        _syncingUrl = true; Url = r.Url; _syncingUrl = false;
        Params.Load(SplitUrl(Params, r.Url).Rows.Concat(r.DisabledQuery.Select(d => new KeyValueRowVm(Params, new KeyValueItem(d.Key, d.Value, false) { Description = d.Description }))).ToList());
        Headers.Load(r.Headers);
        BodyKind = BodyModes.First(m => m.Value == (int)r.Body.Mode);
        var lang = Array.IndexOf(LanguageValues, r.Body.Language?.ToLowerInvariant());
        Language = LanguageChoices[lang < 0 ? 2 : lang];
        Raw = r.Body.Raw ?? "";
        Fields.Load(r.Body.Fields);
        Auth.Load(r.Auth);
        Rule.Load(r.SuccessRule);
        Notes = r.Notes ?? "";
        var scripts = c.ScriptsAffecting(r.Id);
        ScriptCount = scripts.Count; ScriptText = string.Join("\n\n", scripts);
        SourceText = r.SourceFlowId is { } id ? $"From capture #{id}" : "";
        Loading = false;
        OnPropertyChanged(nameof(HeadersTab)); OnPropertyChanged(nameof(ParamsTab));
        MarkSaved();
        Refresh();
    }

    /// <summary>The request as typed. Everything the editor does not show comes from the stored one.</summary>
    public RequestItem Build()
    {
        var r = RunJson.Clone(_original);
        r.Name = (Name ?? "").Trim(); r.Method = Method ?? ""; r.Url = Url ?? "";
        r.DisabledQuery = Params.Rows.Where(p => !p.Enabled && (p.Key.Length > 0 || p.Value.Length > 0)).Select(p => p.ToItem()).ToList();
        r.Headers = Headers.ToItems();
        r.Body.Mode = Mode;
        if (Raw.Length > 0 || r.Body.Raw is not null) r.Body.Raw = Raw;
        var i = Language?.Value ?? 5;
        if (LanguageChoices[i] != LanguageOf(_original.Body.Language)) r.Body.Language = LanguageValues[i];
        r.Body.Fields = Fields.ToItems();
        r.Auth = Auth.Build();
        r.SuccessRule = Rule.Build() is { Error: null } ok ? ok.Rule : _original.SuccessRule;   // Save is refused while the rule has an error
        r.Notes = string.IsNullOrEmpty(Notes) && _original.Notes is null ? null : Notes;
        return r;
    }

    static Choice LanguageOf(string? stored)
    {
        var i = Array.IndexOf(LanguageValues, stored?.ToLowerInvariant());
        return LanguageChoices[i < 0 ? 2 : i];
    }

    protected override string Fingerprint() => RunJson.Serialize(Build()) + (Rule.HasError ? $"\n{Rule.StatusFrom}|{Rule.StatusTo}|{Rule.ErrorText}" : "");

    public override string? Problem() => NameProblem(Name) ?? (string.IsNullOrWhiteSpace(Url) ? "Type a URL first." : null) ?? Rule.Build().Error;

    public override Func<RunCollection, string?> Snapshot(IReadOnlyList<string> environmentNames)
    {
        var draft = Build();
        return c =>
        {
            SecretMover.Move(c, [draft.Auth], draft.Headers, environmentNames);
            return CollectionEdits.Replace(c, draft);
        };
    }

    // ───────── preview ─────────

    public void Refresh()
    {
        OnPropertyChanged(nameof(HeadersTab));
        if (_library.Collection(CollectionId) is not { } stored) return;
        _refresh?.Cancel();
        var cts = _refresh = new CancellationTokenSource();
        PreviewReady = RefreshAsync(stored, _library.SelectedEnvironment, cts.Token);
    }

    async Task RefreshAsync(RunCollection stored, RunEnvironment? env, CancellationToken ct)
    {
        try
        {
            await Task.Delay(RefreshDelay, ct);
            var draft = Build();
            var r = await Task.Run(() => RequestAnalysis.Run(_library.Host, stored, draft, env), ct);
            if (ct.IsCancellationRequested) return;
            Variables = r.Variables; Preview = r.Preview; Problems = r.Problems;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) { Preview = ""; Problems = ["The preview could not be made: " + ex.Message]; } }
    }
}
