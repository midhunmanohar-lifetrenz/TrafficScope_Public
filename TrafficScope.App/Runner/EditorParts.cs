using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>A choice in a drop-down: the value and the words shown for it.</summary>
public sealed record Choice(int Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Reports every edit of an editor part to its owner.</summary>
public abstract class EditorPart : ObservableObject
{
    public event Action? Edited;
    /// <summary>Loading values into the controls is not an edit.</summary>
    protected bool Loading { get; set; }
    protected void MarkEdited() { if (!Loading) Edited?.Invoke(); }
}

// ───────────────────────── key/value rows (headers, params, form fields) ─────────────────────────

public partial class KeyValueRowVm : ObservableObject
{
    readonly KeyValueListVm _owner;
    public KeyValueRowVm(KeyValueListVm owner, KeyValueItem item)
    {
        _owner = owner;
        _key = item.Key; _value = item.Value; _enabled = item.Enabled; Description = item.Description;
    }

    [ObservableProperty] bool _enabled;
    [ObservableProperty] string _key;
    [ObservableProperty] string _value;
    public string? Description { get; }
    /// <summary>A query parameter without "=" ("?flag") stays that way until it gets a value.</summary>
    public bool NoEquals { get; init; }

    /// <summary>A password or token typed as plain text is hidden; it becomes a secret variable on save.</summary>
    public bool IsPlainSecret => _owner.HidesSecrets && SecretMover.IsSensitiveHeader(Key) && SecretMover.IsLiteral(Value);
    public char MaskChar => IsPlainSecret ? '•' : '\0';
    public string RemoveName => string.IsNullOrEmpty(Key) ? "Remove this row" : "Remove " + Key;

    partial void OnEnabledChanged(bool value) => _owner.RowEdited();
    partial void OnKeyChanged(string value) { Hidden(); OnPropertyChanged(nameof(RemoveName)); _owner.RowEdited(); }
    partial void OnValueChanged(string value) { Hidden(); _owner.RowEdited(); }
    void Hidden() { OnPropertyChanged(nameof(IsPlainSecret)); OnPropertyChanged(nameof(MaskChar)); }

    [RelayCommand] void Remove() => _owner.Remove(this);

    public KeyValueItem ToItem() => new(Key ?? "", Value ?? "", Enabled) { Description = Description };
}

public partial class KeyValueListVm(string addText, string keyHint, string valueHint, bool hidesSecrets = false) : EditorPart
{
    public ObservableCollection<KeyValueRowVm> Rows { get; } = new();
    public string AddText { get; } = addText;
    public string KeyHint { get; } = keyHint;
    public string ValueHint { get; } = valueHint;
    public bool HidesSecrets { get; } = hidesSecrets;
    public bool IsEmpty => Rows.Count == 0;
    /// <summary>Rows that are switched on and have a name.</summary>
    public int ActiveCount => Rows.Count(r => r.Enabled && r.Key.Length > 0);

    /// <summary>Shows these items; rows that already say the same are left alone, so the cursor stays where it is.</summary>
    public void Load(IReadOnlyList<KeyValueItem> items) => Load(items.Select(i => new KeyValueRowVm(this, i)).ToList());

    public void Load(IReadOnlyList<KeyValueRowVm> rows)
    {
        if (rows.Count == Rows.Count && rows.Zip(Rows).All(p => p.First.Key == p.Second.Key && p.First.Value == p.Second.Value
                && p.First.Enabled == p.Second.Enabled && p.First.NoEquals == p.Second.NoEquals && p.First.Description == p.Second.Description)) return;
        Rows.Clear();
        foreach (var r in rows) Rows.Add(r);
        CountsChanged();
    }

    [RelayCommand]
    void Add() { Rows.Add(new KeyValueRowVm(this, new KeyValueItem())); RowEdited(); }
    public void Remove(KeyValueRowVm row) { Rows.Remove(row); RowEdited(); }
    public void RowEdited() { CountsChanged(); MarkEdited(); }
    void CountsChanged() { OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(ActiveCount)); }

    /// <summary>The rows without the completely empty ones.</summary>
    public List<KeyValueItem> ToItems() => Rows.Where(r => !string.IsNullOrEmpty(r.Key) || !string.IsNullOrEmpty(r.Value)).Select(r => r.ToItem()).ToList();
}

// ───────────────────────── variables ─────────────────────────

public partial class VariableRowVm : ObservableObject
{
    public static readonly IReadOnlyList<Choice> Types =
        [new((int)VarType.Text, "Text"), new((int)VarType.Number, "Number"), new((int)VarType.Boolean, "True or false"), new((int)VarType.Json, "JSON")];
    public static readonly IReadOnlyList<Choice> EmptyChoices =
        [new((int)EmptyPolicy.Block, "If empty: block the row"), new((int)EmptyPolicy.EmptyString, "If empty: send empty text"), new((int)EmptyPolicy.Null, "If empty: send null")];

    readonly VariableListVm _owner;
    readonly Variable _original;

    public VariableRowVm(VariableListVm owner, Variable v)
    {
        _owner = owner; _original = v;
        HasSavedSecret = v.IsSecretRef;
        _key = v.Key; _secret = v.Secret; _enabled = v.Enabled; _required = v.Required;
        _value = v.IsSecretRef ? "" : v.Value ?? "";
        _type = Types.First(t => t.Value == (int)v.Type);
        _emptyChoice = EmptyChoices.First(t => t.Value == (int)v.Empty);
    }

    [ObservableProperty] bool _enabled;
    [ObservableProperty] string _key;
    [ObservableProperty] string _value;
    [ObservableProperty] bool _secret;
    [ObservableProperty] bool _required;
    [ObservableProperty] Choice _type;
    [ObservableProperty] Choice _emptyChoice;
    /// <summary>The value is in the secret store. It is never shown again, only replaced.</summary>
    public bool HasSavedSecret { get; }
    public IReadOnlyList<Choice> TypeChoices => Types;
    public IReadOnlyList<Choice> EmptyOptions => EmptyChoices;
    public char MaskChar => Secret ? '•' : '\0';
    public string ValueHint => Secret ? HasSavedSecret ? "Saved. Type to replace it" : "Secret value" : HasSavedSecret ? "Type the value again to store it as plain text" : "Value";
    public string RemoveName => string.IsNullOrEmpty(Key) ? "Remove this variable" : "Remove " + Key;

    partial void OnEnabledChanged(bool value) => _owner.RowEdited();
    partial void OnKeyChanged(string value) { OnPropertyChanged(nameof(RemoveName)); _owner.RowEdited(); }
    partial void OnValueChanged(string value) => _owner.RowEdited();
    partial void OnRequiredChanged(bool value) => _owner.RowEdited();
    partial void OnTypeChanged(Choice value) => _owner.RowEdited();
    partial void OnEmptyChoiceChanged(Choice value) => _owner.RowEdited();
    partial void OnSecretChanged(bool value) { OnPropertyChanged(nameof(MaskChar)); OnPropertyChanged(nameof(ValueHint)); _owner.RowEdited(); }

    [RelayCommand] void Remove() => _owner.Remove(this);

    public bool IsBlank => string.IsNullOrEmpty(Key) && string.IsNullOrEmpty(Value) && !HasSavedSecret;

    public Variable ToVariable() => new()
    {
        Key = Key ?? "", Secret = Secret, Enabled = Enabled, Required = Required, Description = _original.Description,
        Type = (VarType)(Type?.Value ?? 0), Empty = (EmptyPolicy)(EmptyChoice?.Value ?? 0),
        Value = Secret && HasSavedSecret && string.IsNullOrEmpty(Value) ? _original.Value
            : string.IsNullOrEmpty(Value) && _original.Value is null ? null : Value ?? "",
    };
}

public partial class VariableListVm(string emptyText) : EditorPart
{
    public ObservableCollection<VariableRowVm> Rows { get; } = new();
    public string EmptyText { get; } = emptyText;
    public bool IsEmpty => Rows.Count == 0;

    public void Load(IEnumerable<Variable> variables)
    {
        Rows.Clear();
        foreach (var v in variables) Rows.Add(new VariableRowVm(this, v));
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    void Add() { Rows.Add(new VariableRowVm(this, new Variable())); RowEdited(); }
    public void Remove(VariableRowVm row) { Rows.Remove(row); RowEdited(); }
    public void RowEdited() { OnPropertyChanged(nameof(IsEmpty)); MarkEdited(); }

    public List<Variable> ToVariables() => Rows.Where(r => !r.IsBlank).Select(r => r.ToVariable()).ToList();

    /// <summary>Why these variables cannot be saved, or null.</summary>
    public string? Problem()
    {
        foreach (var r in Rows.Where(r => !r.IsBlank))
        {
            if (string.IsNullOrEmpty(r.Key)) return "A variable has a value but no name.";
            if (NameProblem(r.Key) is { } p) return p;
        }
        var twice = Rows.Where(r => r.Enabled && !r.IsBlank).GroupBy(r => r.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        return twice is null ? null : $"\"{twice.Key}\" is in the list more than once. Remove one, or switch it off.";
    }

    public static string? NameProblem(string name) =>
        name.Length == 0 ? "Type a name."
        : name.Contains('{') || name.Contains('}') ? $"\"{name}\": a variable name cannot contain {{ or }}."
        : name.StartsWith('$') ? $"\"{name}\": names that start with $ are made by the app, for example $guid."
        : name != name.Trim() ? $"\"{name}\" has a space before or after it. Remove the space."
        : null;
}

// ───────────────────────── auth ─────────────────────────

public partial class AuthEditorVm : EditorPart
{
    static readonly Choice Inherit = new((int)AuthType.Inherit, "Same as the folder or collection"), None = new((int)AuthType.None, "No sign-in"),
        Bearer = new((int)AuthType.Bearer, "Bearer token"), Basic = new((int)AuthType.Basic, "Basic (user name and password)"), Api = new((int)AuthType.ApiKey, "API key"),
        Other = new((int)AuthType.Unsupported, "Not supported");
    static readonly IReadOnlyList<Choice> Places = [new(0, "In a header"), new(1, "In the URL")];

    AuthSpec? _original;
    readonly bool _canInherit;

    public AuthEditorVm(bool canInherit) { _canInherit = canInherit; _type = canInherit ? Inherit : None; _choices = Options(false); }

    [ObservableProperty] IReadOnlyList<Choice> _choices;
    [ObservableProperty] Choice _type;
    [ObservableProperty] string _token = "";
    [ObservableProperty] string _username = "";
    [ObservableProperty] string _password = "";
    [ObservableProperty] string _keyName = "";
    [ObservableProperty] string _keyValue = "";
    [ObservableProperty] Choice _place = Places[0];
    public IReadOnlyList<Choice> PlaceChoices => Places;

    AuthType Kind => (AuthType)(Type?.Value ?? (int)AuthType.None);
    public bool IsInherit => Kind == AuthType.Inherit;
    public bool IsBearer => Kind == AuthType.Bearer;
    public bool IsBasic => Kind == AuthType.Basic;
    public bool IsApiKey => Kind == AuthType.ApiKey;
    public bool IsUnsupported => Kind == AuthType.Unsupported;
    public string UnsupportedText => $"The imported sign-in type \"{_original?.Get(AuthSpec.PostmanType) ?? "unknown"}\" cannot be used here, so this request will not be sent. Pick another type.";
    public char TokenMask => Mask(Token);
    public char PasswordMask => Mask(Password);
    public char KeyValueMask => Mask(KeyValue);
    static char Mask(string? s) => SecretMover.IsLiteral(s) ? '•' : '\0';
    /// <summary>A secret typed as plain text: say what happens to it.</summary>
    public bool WillMoveSecret => IsBearer && SecretMover.IsLiteral(Token) || IsBasic && SecretMover.IsLiteral(Password) || IsApiKey && SecretMover.IsLiteral(KeyValue);

    IReadOnlyList<Choice> Options(bool unsupported)
    {
        var l = new List<Choice>();
        if (_canInherit) l.Add(Inherit);
        l.AddRange([None, Bearer, Basic, Api]);
        if (unsupported) l.Add(Other);
        return l;
    }

    public void Load(AuthSpec? auth)
    {
        Loading = true;
        _original = auth;
        var kind = auth?.Type ?? (_canInherit ? AuthType.Inherit : AuthType.None);
        if (kind == AuthType.Inherit && !_canInherit) kind = AuthType.None;
        Choices = Options(kind == AuthType.Unsupported);
        Type = Choices.First(c => c.Value == (int)kind);
        Token = auth?.Get(AuthSpec.Token) ?? "";
        Username = auth?.Get(AuthSpec.Username) ?? "";
        Password = auth?.Get(AuthSpec.Password) ?? "";
        KeyName = auth?.Get(AuthSpec.Key) ?? "";
        KeyValue = auth?.Get(AuthSpec.Value) ?? "";
        Place = Places[string.Equals(auth?.Get(AuthSpec.In), "query", StringComparison.OrdinalIgnoreCase) ? 1 : 0];
        OnPropertyChanged(nameof(UnsupportedText));
        Loading = false;
    }

    public AuthSpec? Build()
    {
        var kind = Kind;
        // "nothing set" is written back the way it was
        if (_original is null && kind == (_canInherit ? AuthType.Inherit : AuthType.None)) return null;
        var a = new AuthSpec { Type = kind, Values = _original is null ? new() : new Dictionary<string, string>(_original.Values) };
        if (_original?.Type == AuthType.Unsupported && kind != AuthType.Unsupported) a.Values.Remove(AuthSpec.PostmanType);
        void Set(string key, string? text) { if (!string.IsNullOrEmpty(text) || a.Values.ContainsKey(key)) a.Values[key] = text ?? ""; }
        if (kind == AuthType.Bearer) Set(AuthSpec.Token, Token);
        else if (kind == AuthType.Basic) { Set(AuthSpec.Username, Username); Set(AuthSpec.Password, Password); }
        else if (kind == AuthType.ApiKey)
        {
            Set(AuthSpec.Key, KeyName); Set(AuthSpec.Value, KeyValue);
            var query = Place?.Value == 1;
            if (query || a.Values.ContainsKey(AuthSpec.In)) a.Values[AuthSpec.In] = query ? "query" : "header";
        }
        // values of a type that is not in use are dropped, so an old password never stays behind in the file
        string[] keep = kind switch
        {
            AuthType.Bearer => [AuthSpec.Token], AuthType.Basic => [AuthSpec.Username, AuthSpec.Password],
            AuthType.ApiKey => [AuthSpec.Key, AuthSpec.Value, AuthSpec.In], AuthType.Unsupported => a.Values.Keys.ToArray(), _ => [],
        };
        foreach (var k in a.Values.Keys.Except(keep).ToList()) a.Values.Remove(k);
        return a;
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Type) or nameof(Token) or nameof(Username) or nameof(Password) or nameof(KeyName) or nameof(KeyValue) or nameof(Place))
        {
            foreach (var p in new[] { nameof(IsInherit), nameof(IsBearer), nameof(IsBasic), nameof(IsApiKey), nameof(IsUnsupported), nameof(TokenMask), nameof(PasswordMask), nameof(KeyValueMask), nameof(WillMoveSecret) })
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(p));
            MarkEdited();
        }
    }
}

// ───────────────────────── success rule ─────────────────────────

public partial class ConditionRowVm : ObservableObject
{
    const int TextEquals = 0, ValueEquals = 1, Contains = 2, NotContains = 3, Header = 4;
    static readonly IReadOnlyList<Choice> AllKinds =
    [
        new(TextEquals, "JSON field is the text"), new(ValueEquals, "JSON field is the number, true, false or null"), new(Contains, "JSON field contains"),
        new(NotContains, "Response does not contain"), new(Header, "Response header is"),
    ];
    static readonly IReadOnlyList<Choice> ExistsKinds = AllKinds.Where(k => k.Value != NotContains).ToList();

    readonly RuleEditorVm _owner;
    readonly Condition? _original;
    readonly int _originalKind;
    readonly string _originalValue;

    public ConditionRowVm(RuleEditorVm owner, Condition? c, bool forExists = false)
    {
        _owner = owner; _original = c; ForExists = forExists;
        (_originalKind, _originalValue) = c?.Kind switch
        {
            null => (forExists ? Contains : ValueEquals, ""),
            ConditionKind.JsonEquals => AsText(c.Value) is { } t ? (TextEquals, t) : (ValueEquals, c.Value ?? ""),
            ConditionKind.JsonContains => (Contains, c.Value ?? ""),
            ConditionKind.BodyNotContains => (NotContains, c.Value ?? ""),
            _ => (Header, c.Value ?? ""),
        };
        _kind = AllKinds[_originalKind]; _value = _originalValue; _path = c?.Path ?? "$."; _headerName = c?.Header ?? "";
    }

    static string? AsText(string? literal)
    {
        if (literal is null || !literal.TrimStart().StartsWith('"')) return null;
        try { using var d = JsonDocument.Parse(literal); return d.RootElement.GetString(); } catch (JsonException) { return null; }
    }

    public bool ForExists { get; }
    public IReadOnlyList<Choice> Kinds => ForExists ? ExistsKinds : AllKinds;
    [ObservableProperty] Choice _kind;
    [ObservableProperty] string _path;
    [ObservableProperty] string _headerName;
    [ObservableProperty] string _value;
    public bool ShowPath => Kind?.Value is TextEquals or ValueEquals or Contains;
    public bool ShowHeader => Kind?.Value == Header;
    public string ValueHint => Kind?.Value switch { ValueEquals => "200, true, false or null", TextEquals => "OK", NotContains => "error", _ => "Text" };

    partial void OnKindChanged(Choice value)
    {
        OnPropertyChanged(nameof(ShowPath)); OnPropertyChanged(nameof(ShowHeader)); OnPropertyChanged(nameof(ValueHint));
        _owner.RowEdited();
    }
    partial void OnPathChanged(string value) => _owner.RowEdited();
    partial void OnHeaderNameChanged(string value) => _owner.RowEdited();
    partial void OnValueChanged(string value) => _owner.RowEdited();
    [RelayCommand] void Remove() => _owner.RemoveCondition(this);

    public Condition Build()
    {
        var kind = Kind?.Value ?? ValueEquals; var value = Value ?? "";
        if (_original is not null && kind == _originalKind && value == _originalValue && (!ShowPath || Path == _original.Path) && (!ShowHeader || HeaderName == _original.Header))
            return _original;   // untouched: keep the stored text exactly
        return kind switch
        {
            TextEquals => Condition.JsonEqualsText(Path ?? "", value),
            ValueEquals => Condition.JsonEquals(Path ?? "", value.Trim()),
            Contains => Condition.JsonContains(Path ?? "", value),
            NotContains => Condition.BodyNotContains(value),
            _ => Condition.HeaderEquals(HeaderName ?? "", value),
        };
    }
}

public partial class RuleEditorVm : EditorPart
{
    SuccessRule? _original;

    public ObservableCollection<ConditionRowVm> Conditions { get; } = new();
    [ObservableProperty] string _statusFrom = "200";
    [ObservableProperty] string _statusTo = "299";
    [ObservableProperty] bool _hasExists;
    [ObservableProperty] ConditionRowVm? _exists;
    [ObservableProperty] string _errorPath = "";
    [ObservableProperty] string _createdIdPath = "";

    [ObservableProperty] string _errorText = "";
    [ObservableProperty] string _summary = "";
    [ObservableProperty] string _existsSummary = "";
    /// <summary>A production run is refused by the engine until the rule looks at the response body.</summary>
    [ObservableProperty] bool _needsBodyCheck = true;
    public bool HasError => ErrorText.Length > 0;
    public bool NoConditions => Conditions.Count == 0;

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnStatusFromChanged(string value) => RowEdited();
    partial void OnStatusToChanged(string value) => RowEdited();
    partial void OnErrorPathChanged(string value) => RowEdited();
    partial void OnCreatedIdPathChanged(string value) => RowEdited();
    partial void OnHasExistsChanged(bool value) { if (value) Exists ??= new ConditionRowVm(this, null, forExists: true); RowEdited(); }

    public void Load(SuccessRule? rule)
    {
        Loading = true;
        _original = rule;
        var r = rule ?? new SuccessRule();
        StatusFrom = Num(r.StatusMin); StatusTo = Num(r.StatusMax);
        Conditions.Clear();
        foreach (var c in r.All) Conditions.Add(new ConditionRowVm(this, c));
        Exists = r.AlreadyExists is { } e ? new ConditionRowVm(this, e, forExists: true) : null;
        HasExists = Exists is not null;
        ErrorPath = r.ErrorMessagePath ?? ""; CreatedIdPath = r.CreatedIdPath ?? "";
        Loading = false;
        Describe();
    }

    static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static bool Status(string? text, out int n) => int.TryParse((text ?? "").Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n);

    [RelayCommand] void AddCondition() { Conditions.Add(new ConditionRowVm(this, null)); RowEdited(); }
    public void RemoveCondition(ConditionRowVm row) { Conditions.Remove(row); RowEdited(); }
    public void RowEdited() { if (Loading) return; Describe(); MarkEdited(); }

    /// <summary>The rule as typed, and why it cannot be used (null when it can).</summary>
    public (SuccessRule? Rule, string? Error) Build()
    {
        if (!Status(StatusFrom, out var from) || !Status(StatusTo, out var to)) return (null, "The HTTP status range must be two numbers, for example 200 to 299.");
        var r = new SuccessRule
        {
            StatusMin = from, StatusMax = to, All = Conditions.Select(c => c.Build()).ToList(),
            AlreadyExists = HasExists ? Exists?.Build() : null,
            ErrorMessagePath = string.IsNullOrWhiteSpace(ErrorPath) ? null : ErrorPath, CreatedIdPath = string.IsNullOrWhiteSpace(CreatedIdPath) ? null : CreatedIdPath,
        };
        var errors = SuccessRuleEvaluator.Validate(r);
        if (errors.Count > 0) return (null, "Success rule: " + string.Join("; ", errors) + ".");
        var isDefault = from == 200 && to == 299 && r.All.Count == 0 && r.AlreadyExists is null && r.ErrorMessagePath is null && r.CreatedIdPath is null;
        return (isDefault && _original is null ? null : r, null);
    }

    void Describe()
    {
        OnPropertyChanged(nameof(NoConditions));
        var (rule, error) = Build();
        ErrorText = error ?? "";
        if (error is not null) { Summary = "The rule is not complete."; ExistsSummary = ""; NeedsBodyCheck = true; return; }
        rule ??= new SuccessRule();
        Summary = RuleText(rule);
        ExistsSummary = rule.AlreadyExists is { } a ? $"Already exists when {a}." : "";
        NeedsBodyCheck = !rule.HasBodyCondition;
    }

    public static string RuleText(SuccessRule rule) =>
        $"Success when HTTP is {(rule.StatusMin == rule.StatusMax ? Num(rule.StatusMin) : $"{Num(rule.StatusMin)} to {Num(rule.StatusMax)}")}" + string.Concat(rule.All.Select(c => $" and {c}")) + ".";
}
