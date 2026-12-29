using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

public enum RowGroup { All, Waiting, Success, Failed, AlreadyExists, Unknown, NotSent, Skipped }

/// <summary>One data row of a run, as shown in the results list.</summary>
public sealed class RunRowVm(int row, string first, string second) : ObservableObject
{
    public int Row { get; } = row;
    /// <summary>The value that identifies the row (its first key column), and the next column.</summary>
    public string First { get; } = first;
    public string Second { get; } = second;

    public Outcome State { get; private set; } = Outcome.Pending;
    public int Attempts { get; private set; }
    public string Http { get; private set; } = "";
    public string Time { get; private set; } = "";
    public string Reason { get; private set; } = "";
    /// <summary>The run is over: a row that was still waiting is "Not sent".</summary>
    public bool RunEnded { get; private set; }

    public RowGroup Group { get; private set; } = RowGroup.Waiting;
    static RowGroup GroupOf(Outcome state, bool ended) => state switch
    {
        Outcome.Success => RowGroup.Success, Outcome.Failed => RowGroup.Failed, Outcome.AlreadyExists => RowGroup.AlreadyExists,
        Outcome.Unknown => RowGroup.Unknown, Outcome.NotSent => RowGroup.NotSent, Outcome.Skipped => RowGroup.Skipped,
        _ => ended ? RowGroup.NotSent : RowGroup.Waiting,
    };
    public string StatusText => IsSending ? "Sending" : RunRowsVm.Label(Group);
    public bool IsSending => State == Outcome.Sending;
    public bool IsWaiting => Group == RowGroup.Waiting && !IsSending;
    public bool IsSuccess => Group == RowGroup.Success;
    public bool IsFailed => Group == RowGroup.Failed;
    public bool IsExists => Group == RowGroup.AlreadyExists;
    public bool IsUnknown => Group == RowGroup.Unknown;
    public bool IsNotSent => Group == RowGroup.NotSent;
    public bool IsSkipped => Group == RowGroup.Skipped;
    public string FullText => $"Row {Row}, {First}, {StatusText}{(Reason.Length > 0 ? ", " + Reason : "")}";

    public void Apply(RowState s, bool ended)
    {
        // a row that is sent again keeps its place in the counts and the list until the new answer is there
        if (s.State != Outcome.Sending || State == Outcome.Pending) Group = GroupOf(s.State, ended);
        State = s.State; Attempts = s.Attempts; RunEnded = ended;
        Http = s.Status?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        Time = s.Ms is { } ms && s.Attempts > 0 ? ms < 10_000 ? $"{ms:N0} ms" : $"{ms / 1000.0:N1} s" : "";
        Reason = s.State switch
        {
            Outcome.Skipped => s.SkipReason ?? "",
            Outcome.Pending => ended ? "The run ended before this row" : "",
            Outcome.Sending => "",
            Outcome.Success when string.IsNullOrEmpty(s.Reason) && !string.IsNullOrEmpty(s.CreatedId) => "Created " + s.CreatedId,
            _ => s.Reason ?? "",
        };
        OnPropertyChanged(string.Empty);
    }
}

public sealed partial class RowChipVm(RunRowsVm owner, RowGroup group) : ObservableObject
{
    public RowGroup Group { get; } = group;
    public string Label { get; } = RunRowsVm.Label(group);
    [ObservableProperty] int _count;
    [ObservableProperty] bool _isOn;
    [ObservableProperty] bool _isVisible = group is not (RowGroup.Skipped or RowGroup.NotSent);   // these chips come with the first such row
    public string FullText => $"{Label}, {RunCheck.RowsText(Count)}";
    partial void OnCountChanged(int value) { OnPropertyChanged(nameof(FullText)); if (Group is RowGroup.Skipped or RowGroup.NotSent) IsVisible = value > 0 || IsOn; }
    [RelayCommand] void Pick() => owner.Filter = Group;
}

/// <summary>
/// The rows of a run with one filter chip per status. Changes come in batches; only rows that enter or leave the shown
/// status touch the list, so 10,000 rows stay smooth while a run is going on.
/// </summary>
public sealed partial class RunRowsVm : ObservableObject
{
    /// <summary>More changes than this in one batch are shown with a single refresh.</summary>
    const int MaxSingleChanges = 200;

    readonly Dictionary<int, RunRowVm> _byRow;
    readonly DataFile _file;
    readonly int _dataColumns;
    readonly int[] _counts = new int[Enum.GetValues<RowGroup>().Length];
    bool _ended;

    public RunRowsVm(DataFile file, IReadOnlyList<string> keyColumns)
    {
        _file = file;
        _dataColumns = DataRow.IdentityColumnCount(file.Columns);
        var data = file.Columns.Take(_dataColumns).ToList();
        FirstColumn = keyColumns.FirstOrDefault(data.Contains) ?? data.FirstOrDefault() ?? "";
        SecondColumn = data.FirstOrDefault(c => c != FirstColumn) ?? "";
        int a = data.IndexOf(FirstColumn), b = data.IndexOf(SecondColumn);
        static string Cell(DataRow r, int i) => i < 0 || i >= r.Cells.Count ? "" : Short(r.Cells[i]);
        All = file.Rows.Select(r => new RunRowVm(r.Number, Cell(r, a), Cell(r, b))).ToList();
        _byRow = All.ToDictionary(r => r.Row);
        Chips = new[] { RowGroup.All, RowGroup.Waiting, RowGroup.Success, RowGroup.Failed, RowGroup.AlreadyExists, RowGroup.Unknown, RowGroup.NotSent, RowGroup.Skipped }
            .Select(g => new RowChipVm(this, g)).ToList();
        Chips[0].IsOn = true;
        _counts[(int)RowGroup.All] = _counts[(int)RowGroup.Waiting] = All.Count;
        Shown.ReplaceAll(All);
        ShowCounts();
    }

    public static string Label(RowGroup g) => g switch { RowGroup.AlreadyExists => "Already exists", RowGroup.NotSent => "Not sent", _ => g.ToString() };
    public static string Short(string? cell) => cell is null ? "null" : cell.Length <= 120 ? cell.ReplaceLineEndings(" ") : cell[..120].ReplaceLineEndings(" ") + "…";

    public string FirstColumn { get; }
    public string SecondColumn { get; }
    public IReadOnlyList<RunRowVm> All { get; }
    public IReadOnlyList<RowChipVm> Chips { get; }
    public ShownRows Shown { get; } = new();
    public sealed class ShownRows : ObservableCollection<RunRowVm>
    {
        public void ReplaceAll(IEnumerable<RunRowVm> rows)
        {
            Items.Clear();
            foreach (var r in rows) Items.Add(r);
            OnPropertyChanged(new(nameof(Count)));
            OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
        }
    }

    [ObservableProperty] RowGroup _filter = RowGroup.All;
    [ObservableProperty] RunRowVm? _selected;
    /// <summary>Keep the row that is being sent in sight.</summary>
    [ObservableProperty] bool _follow = true;
    public event Action<RunRowVm>? Followed;

    public int Count(RowGroup g) => _counts[(int)g];
    public RunRowVm? Find(int row) => _byRow.GetValueOrDefault(row);
    public bool IsEmpty => Shown.Count == 0;
    public string EmptyText => IsSearching ? $"No rows with \"{Search.Trim()}\"{(Filter == RowGroup.All ? "" : $" and the status \"{Label(Filter)}\"")}." : Filter == RowGroup.All ? "The data file has no rows." : $"No rows with the status \"{Label(Filter)}\".";

    partial void OnFilterChanged(RowGroup value)
    {
        foreach (var c in Chips) c.IsOn = c.Group == value;
        Refill();
    }

    /// <summary>Looks in every value of the data row, the message and the row number.</summary>
    [ObservableProperty] string _search = "";
    public bool IsSearching => !string.IsNullOrWhiteSpace(Search);
    partial void OnSearchChanged(string value) => Refill();

    /// <summary>The counts or the shown rows changed.</summary>
    public event Action? CountsChanged;

    bool Matches(RunRowVm r) => (Filter == RowGroup.All || r.Group == Filter) && (!IsSearching || Has(r, Search.Trim()));
    bool Has(RunRowVm r, string text)
    {
        if (r.Reason.Contains(text, StringComparison.OrdinalIgnoreCase) || r.Http == text || r.Row.ToString(System.Globalization.CultureInfo.InvariantCulture) == text) return true;
        if (_file.Row(r.Row) is not { } d) return false;
        for (var i = 0; i < d.Cells.Count && i < _dataColumns; i++) if (d.Cells[i]?.Contains(text, StringComparison.OrdinalIgnoreCase) == true) return true;
        return false;
    }
    void Refill() { Shown.ReplaceAll(All.Where(Matches)); EmptyChanged(); }
    void EmptyChanged() { OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(EmptyText)); CountsChanged?.Invoke(); }

    public void Apply(IReadOnlyCollection<RowState> changes)
    {
        List<RunRowVm>? enter = null, leave = null;
        RunRowVm? current = null;
        foreach (var s in changes)
        {
            if (!_byRow.TryGetValue(s.Row, out var vm)) continue;
            var (was, before) = (Matches(vm), vm.Group);
            vm.Apply(s, _ended);
            if (vm.IsSending || s.Attempts > 0) current = vm;
            if (before != vm.Group) { _counts[(int)before]--; _counts[(int)vm.Group]++; }
            var now = Matches(vm);
            if (now && !was) (enter ??= new()).Add(vm);
            else if (was && !now) (leave ??= new()).Add(vm);
        }
        ShowCounts();
        if ((enter?.Count ?? 0) + (leave?.Count ?? 0) > MaxSingleChanges) Refill();
        else
        {
            foreach (var r in leave ?? []) if (Position(r.Row) is >= 0 and var i) Shown.RemoveAt(i);
            foreach (var r in enter ?? []) if (Position(r.Row) is < 0 and var i) Shown.Insert(~i, r);
            if (enter is not null || leave is not null) EmptyChanged();
        }
        if (current is not null && Follow && Filter == RowGroup.All && !_ended) Followed?.Invoke(current);
    }

    /// <summary>The whole final state: from here on nothing is waiting any more.</summary>
    public void Finish(RunState state)
    {
        _ended = true;
        var final = state.Rows.ToDictionary(r => r.Row);
        Array.Clear(_counts);
        foreach (var vm in All)
        {
            vm.Apply(final.GetValueOrDefault(vm.Row) ?? new RowState { Row = vm.Row }, ended: true);
            _counts[(int)vm.Group]++;
        }
        _counts[(int)RowGroup.All] = All.Count;
        ShowCounts();
        if (Filter == RowGroup.Waiting) Filter = RowGroup.All;
        else if (Filter != RowGroup.All) Refill();
    }

    /// <summary>Index in the shown list, or the complement of where the row belongs.</summary>
    int Position(int row)
    {
        int lo = 0, hi = Shown.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var r = Shown[mid].Row;
            if (r == row) return mid;
            if (r < row) lo = mid + 1; else hi = mid - 1;
        }
        return ~lo;
    }

    void ShowCounts()
    {
        foreach (var c in Chips) c.Count = _counts[(int)c.Group];
        Chips.First(c => c.Group == RowGroup.Waiting).IsVisible = !_ended;
        CountsChanged?.Invoke();
    }
}
