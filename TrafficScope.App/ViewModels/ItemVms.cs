using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core;

namespace TrafficScope.ViewModels;

public partial class FlowVm : ObservableObject
{
    public FlowVm(Flow flow) { Flow = flow; }
    public Flow Flow { get; }
    /// <summary>Order in which the request was added; the request list is always sorted by it.</summary>
    internal long Seq { get; set; }
    /// <summary>True while the row is in <see cref="MainViewModel.Flows"/> (the filtered list), so membership is O(1).</summary>
    internal bool Listed { get; set; }
    public long Id => Flow.Id;
    public string App => Flow.AppName;
    public string Method => Flow.Method;
    public bool IsGet => Flow.Method == "GET";
    public bool IsPost => Flow.Method == "POST";
    public bool IsPut => Flow.Method is "PUT" or "PATCH";
    public bool IsDelete => Flow.Method == "DELETE";
    /// <summary>Display only: PATCH gets its own badge colour (it is still counted in <see cref="IsPut"/>).</summary>
    public bool IsPatch => Flow.Method == "PATCH";
    public string Host => Flow.Host;
    public string PathText => Flow.IsTunnel ? "(tunnel, not decrypted)" : Flow.Path;
    public string Url => Flow.Url;
    public bool IsError => Flow.StatusCode >= 400 || Flow.Error != null;
    public string Status => Flow.Error != null && Flow.StatusCode == null ? "ERR" : Flow.StatusCode?.ToString() ?? "…";
    bool Done => Flow.StatusCode != null || Flow.Error != null;
    public bool StatusOk => Done && !IsError && Flow.StatusCode < 300;
    public bool StatusBad => Done && IsError;
    public bool StatusInfo => Done && !IsError && Flow.StatusCode >= 300;
    public string Time => Flow.Duration is { } d && !Flow.IsTunnel ? (d.TotalMilliseconds >= 1000 ? $"{d.TotalSeconds:0.0} s" : $"{d.TotalMilliseconds:0} ms") : "";
    public string Size => Formatting.Size(Flow.ResponseBody?.Length);
    public string Type => (Flow.ResponseContentType ?? "").Split(';')[0].Replace("application/", "").Replace("text/", "");
    public string Tag => Flow.IsTunnel ? "Tunnel" : Flow.Mapped.Length > 0 ? Flow.Mapped : Flow.Mocked ? "Mock" : Flow.Edited ? "Edited" : Flow.Source.Length > 0 ? Flow.Source : "";
    public bool HasTag => Tag.Length > 0;

    public void Refresh()
    {
        foreach (var p in new[] { nameof(Status), nameof(StatusOk), nameof(StatusBad), nameof(StatusInfo), nameof(IsGet), nameof(IsPost), nameof(IsPut), nameof(IsPatch), nameof(IsDelete), nameof(Time), nameof(Size), nameof(Type), nameof(Tag), nameof(HasTag), nameof(IsError), nameof(Method), nameof(Host), nameof(PathText), nameof(Url) })
            OnPropertyChanged(p);
    }
}

/// <summary>
/// The filtered request list. Adds the two bulk operations the grid needs to stay fast with thousands of rows:
/// replacing every row with one Reset (a new search) instead of one event per row.
/// </summary>
public sealed class FlowList : ObservableCollection<FlowVm>
{
    /// <summary>Replaces the contents and raises a single Reset.</summary>
    public void ReplaceAll(IEnumerable<FlowVm> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var i in items) Items.Add(i);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }

    /// <summary>Index of the row with this <see cref="FlowVm.Seq"/>, or the bitwise complement of where it would go (rows are sorted by Seq).</summary>
    public int SearchSeq(long seq)
    {
        int lo = 0, hi = Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var s = Items[mid].Seq;
            if (s == seq) return mid;
            if (s < seq) lo = mid + 1; else hi = mid - 1;
        }
        return ~lo;
    }
}

/// <summary>
/// One row of the JSON tree. Children are created only when the row is opened, and a long list shows
/// <see cref="PageSize"/> items at a time, so a response with thousands of rows stays fast.
/// </summary>
public partial class JsonNodeVm : ObservableObject
{
    public const int PageSize = 100;
    JsonNodeInfo? _info;
    int _depth;
    int _openDepth;
    readonly JsonNodeVm? _owner;      // set on a "show more" row: the list it belongs to
    IReadOnlyList<CsvPathSegment> _path;
    bool _built;
    int _shown;

    /// <param name="openDepth">Levels opened at the start: 3 for normal responses, 1 for large ones.</param>
    public JsonNodeVm(JsonNodeInfo n, int depth, int openDepth = 3, IReadOnlyList<CsvPathSegment>? path = null, bool isRequest = false)
    {
        _info = n; _depth = depth; _openDepth = openDepth;
        _path = path ?? Array.Empty<CsvPathSegment>(); IsRequest = isRequest;
        IsArray = n.Kind == "array";
        Name = n.Name; Value = n.Value;
        IsContainer = n.Kind is "object" or "array";
        IsString = n.Kind == "string"; IsNumber = n.Kind == "number"; IsBool = n.Kind == "bool";
        if (IsContainer && n.Children.Count > 0)
        {
            if (depth < openDepth) { _isExpanded = true; Build(); }
            else Children.Add(new JsonNodeVm());               // placeholder so the row can be opened
        }
    }

    JsonNodeVm() { Name = "…"; Value = ""; IsPlaceholder = true; _path = Array.Empty<CsvPathSegment>(); }

    JsonNodeVm(JsonNodeVm owner, int shown, int total)
    {
        _owner = owner; IsMore = true; Value = ""; _path = Array.Empty<CsvPathSegment>();
        var next = Math.Min(PageSize, total - shown);
        Name = $"Show next {next}  ({shown:N0} of {total:N0} shown)";
    }

    public string Name { get; private set; }
    public string Value { get; private set; }
    public bool IsContainer { get; private set; }
    public bool IsString { get; private set; }
    public bool IsNumber { get; private set; }
    public bool IsBool { get; private set; }
    public bool IsMore { get; }
    public bool IsPlaceholder { get; }
    public bool IsValue => !IsMore && !IsPlaceholder;
    public bool IsArray { get; private set; }
    public bool IsRequest { get; }
    /// <summary>Where this row sits in the body, for "Download this list as CSV".</summary>
    public IReadOnlyList<CsvPathSegment> Path => _path;
    public bool CanDownloadCsv => IsArray && TotalChildren > 0;

    /// <summary>Set by the main view model; the tree only asks for a download or a copy.</summary>
    public static Func<JsonNodeVm, Task>? CsvHandler { get; set; }
    /// <summary>Copies a value, or for an object or list its JSON text.</summary>
    public static Func<JsonNodeVm, Task>? CopyHandler { get; set; }
    public string PlainValue => Value.Length >= 2 && IsString ? Value[1..^1] : Value;

    [RelayCommand] Task DownloadCsv() => CanDownloadCsv && CsvHandler != null ? CsvHandler(this) : Task.CompletedTask;
    [RelayCommand] Task CopyValue() => CopyHandler == null || !IsValue ? Task.CompletedTask : CopyHandler(this);
    public int TotalChildren => _info?.Children.Count ?? 0;
    public ObservableCollection<JsonNodeVm> Children { get; } = new();
    [ObservableProperty] bool _isExpanded;

    partial void OnIsExpandedChanged(bool value) { if (value) Build(); }

    void Build()
    {
        if (_built || _info == null) return;
        _built = true;
        Children.Clear();
        AddPage();
    }

    /// <summary>
    /// Gives this row (and its rows) the values of another body, so the tree on screen is updated instead of built again.
    /// Afterwards the row is exactly what <c>new JsonNodeVm(n, depth, openDepth, path, isRequest)</c> would be.
    /// False when this row cannot be reused (a "show more" or placeholder row, or the other tree).
    /// </summary>
    public bool Reuse(JsonNodeInfo n, int depth, int openDepth, IReadOnlyList<CsvPathSegment> path, bool isRequest)
    {
        if (IsMore || IsPlaceholder || isRequest != IsRequest) return false;
        _info = n; _depth = depth; _openDepth = openDepth; _path = path;
        Set(Name, n.Name, v => Name = v, nameof(Name));
        Set(Value, n.Value, v => Value = v, nameof(Value));
        Set(IsArray, n.Kind == "array", v => IsArray = v, nameof(IsArray));
        Set(IsContainer, n.Kind is "object" or "array", v => IsContainer = v, nameof(IsContainer));
        Set(IsString, n.Kind == "string", v => IsString = v, nameof(IsString));
        Set(IsNumber, n.Kind == "number", v => IsNumber = v, nameof(IsNumber));
        Set(IsBool, n.Kind == "bool", v => IsBool = v, nameof(IsBool));
        OnPropertyChanged(nameof(PlainValue)); OnPropertyChanged(nameof(TotalChildren)); OnPropertyChanged(nameof(CanDownloadCsv)); OnPropertyChanged(nameof(Path));
        _shown = 0; _built = false;
        var open = false;
        if (IsContainer && n.Children.Count > 0)
        {
            if (depth < openDepth)
            {
                open = true; _built = true;
                ReusePage();
            }
            else if (Children.Count == 1 && Children[0].IsPlaceholder) { }
            else { Children.Clear(); Children.Add(new JsonNodeVm()); }   // placeholder so the row can be opened
        }
        else Children.Clear();
        IsExpanded = open;          // Build() does nothing here: the rows are already set
        return true;
    }

    void Set<T>(T current, T value, Action<T> set, string name)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        set(value); OnPropertyChanged(name);
    }

    /// <summary>The first page of rows, reusing the rows already there (same rows as <see cref="AddPage"/> on an empty list).</summary>
    void ReusePage()
    {
        var info = _info!;
        var end = Math.Min(PageSize, info.Children.Count);
        for (var i = 0; i < end; i++)
        {
            var child = info.Children[i];
            var occurrence = 1;
            if (info.Kind != "array") for (var k = 0; k < i; k++) if (info.Children[k].Name == child.Name) occurrence++;
            var seg = info.Kind == "array" ? CsvPathSegment.At(i) : CsvPathSegment.Prop(child.Name, occurrence);
            var path = _path.Append(seg).ToArray();
            if (i < Children.Count && Children[i].Reuse(child, _depth + 1, _openDepth, path, IsRequest)) continue;
            var fresh = new JsonNodeVm(child, _depth + 1, _openDepth, path, IsRequest);
            if (i < Children.Count) Children[i] = fresh; else Children.Add(fresh);
        }
        while (Children.Count > end) Children.RemoveAt(Children.Count - 1);
        _shown = end;
        if (_shown < info.Children.Count) Children.Add(new JsonNodeVm(this, _shown, info.Children.Count));
    }

    void AddPage()
    {
        if (_info == null) return;
        if (Children.Count > 0 && Children[^1].IsMore) Children.RemoveAt(Children.Count - 1);
        var end = Math.Min(_shown + PageSize, _info.Children.Count);
        for (; _shown < end; _shown++)
        {
            var name = _info.Children[_shown].Name;
            var occurrence = 1;
            if (_info.Kind != "array") for (var i = 0; i < _shown; i++) if (_info.Children[i].Name == name) occurrence++;
            var seg = _info.Kind == "array" ? CsvPathSegment.At(_shown) : CsvPathSegment.Prop(name, occurrence);
            Children.Add(new JsonNodeVm(_info.Children[_shown], _depth + 1, _openDepth, _path.Append(seg).ToArray(), IsRequest));
        }
        if (_shown < _info.Children.Count) Children.Add(new JsonNodeVm(this, _shown, _info.Children.Count));
    }

    /// <summary>On a "show more" row: adds the next page to its list.</summary>
    [RelayCommand]
    void ShowMore() { if (_owner != null) { _owner.Build(); _owner.AddPage(); } }

    /// <summary>Opens or closes this row and the rows below it. Opening stops once the budget is used, so "Expand all" cannot freeze on a huge response.</summary>
    public void SetExpanded(bool value, ref int budget)
    {
        if (IsMore || IsPlaceholder || !IsContainer) return;
        if (value && budget <= 0) return;
        IsExpanded = value;
        if (!_built) return;
        if (value) budget -= Children.Count;
        foreach (var c in Children) c.SetExpanded(value, ref budget);
    }

    public void SetExpanded(bool value) { var budget = int.MaxValue; SetExpanded(value, ref budget); }
}

public partial class MockRuleVm : ObservableObject
{
    public MockRuleVm(MockRule r) { Rule = r; }
    public MockRule Rule { get; }
    public bool Enabled { get => Rule.Enabled; set { Rule.Enabled = value; OnPropertyChanged(); } }
    public string Name { get => Rule.Name; set { Rule.Name = value; OnPropertyChanged(); } }
    public string Method { get => Rule.Method; set { Rule.Method = value?.Trim().ToUpperInvariant() ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string UrlContains { get => Rule.UrlContains; set { Rule.UrlContains = value ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string Status { get => Rule.Status.ToString(); set { if (int.TryParse(value, out var s) && s is >= 100 and <= 599) Rule.Status = s; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string ContentType { get => Rule.ContentType; set { Rule.ContentType = value ?? ""; OnPropertyChanged(); } }
    public string Body { get => Rule.Body; set { Rule.Body = value ?? ""; OnPropertyChanged(); } }
    public string ExtraHeaders { get => Rule.ExtraHeaders; set { Rule.ExtraHeaders = value ?? ""; OnPropertyChanged(); } }
    public string Summary => $"{(string.IsNullOrEmpty(Rule.Method) ? "Any" : Rule.Method)} · {Rule.UrlContains} → {Rule.Status}";
}

public partial class MapRuleVm : ObservableObject
{
    public MapRuleVm(MapRule r) { Rule = r; }
    public MapRule Rule { get; }
    public bool Enabled { get => Rule.Enabled; set { Rule.Enabled = value; OnPropertyChanged(); } }
    public string Name { get => Rule.Name; set { Rule.Name = value ?? ""; OnPropertyChanged(); } }
    public string Method { get => Rule.Method; set { Rule.Method = value?.Trim().ToUpperInvariant() ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string UrlContains { get => Rule.UrlContains; set { Rule.UrlContains = value ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string LocalPath { get => Rule.LocalPath; set { Rule.LocalPath = value ?? ""; OnPropertyChanged(); Changed(); } }
    public string RemoteUrl { get => Rule.RemoteUrl; set { Rule.RemoteUrl = value ?? ""; OnPropertyChanged(); Changed(); } }
    public string Status { get => Rule.Status.ToString(); set { if (int.TryParse(value, out var s) && s is >= 100 and <= 599) Rule.Status = s; OnPropertyChanged(); } }
    public bool IsRemote => Rule.IsRemote;
    public bool IsLocal => !Rule.IsRemote;
    public string Kind => Rule.IsRemote ? "Map Remote" : "Map Local";
    public string Summary => $"{Kind} · {(string.IsNullOrEmpty(Rule.Method) ? "Any" : Rule.Method)} · {Rule.UrlContains}";
    /// <summary>Plain-language check of the target, shown under the field.</summary>
    public string Check
    {
        get
        {
            if (Rule.IsRemote)
            {
                if (string.IsNullOrWhiteSpace(Rule.RemoteUrl)) return "Enter the server to send matching requests to, for example https://staging.example.com";
                if (!Uri.TryCreate(Rule.RemoteUrl.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return "This must start with http:// or https://";
                return "Example: https://api.example.com/v2/orders?id=1 → " + MapRule.Remap("https://api.example.com/v2/orders?id=1", Rule.RemoteUrl);
            }
            if (string.IsNullOrWhiteSpace(Rule.LocalPath)) return "Choose the file to answer with.";
            return File.Exists(Rule.LocalPath.Trim()) ? "File found. Content type: " + MapRule.ContentTypeFor(Rule.LocalPath) : "This file does not exist. Matching requests will get an error until it does.";
        }
    }
    void Changed() { OnPropertyChanged(nameof(Check)); OnPropertyChanged(nameof(Summary)); }
}

public partial class BreakpointRuleVm : ObservableObject
{
    public BreakpointRuleVm(BreakpointRule r) { Rule = r; }
    public BreakpointRule Rule { get; }
    public bool Enabled { get => Rule.Enabled; set { Rule.Enabled = value; OnPropertyChanged(); } }
    public string Method { get => Rule.Method; set { Rule.Method = value?.Trim().ToUpperInvariant() ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string UrlContains { get => Rule.UrlContains; set { Rule.UrlContains = value ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public bool OnRequest { get => Rule.OnRequest; set { Rule.OnRequest = value; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public bool OnResponse { get => Rule.OnResponse; set { Rule.OnResponse = value; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string Summary => $"{(string.IsNullOrEmpty(Rule.Method) ? "Any" : Rule.Method)} · {Rule.UrlContains} · " +
        (Rule.OnRequest && Rule.OnResponse ? "request and response" : Rule.OnResponse ? "response" : "request");
}

public sealed record DiffLineVm(string Prefix, string Text, IBrush Background);
