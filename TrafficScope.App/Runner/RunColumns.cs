using CommunityToolkit.Mvvm.ComponentModel;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>A variable of the request that a data column can fill; no name = the column is not used.</summary>
public sealed record VariableChoice(string? Name)
{
    public static readonly VariableChoice NotUsed = new((string?)null);
    public override string ToString() => Name ?? "Not used";
}

/// <summary>
/// One data column and what it fills. As long as the user changes nothing, no mapping is made and the engine binds the
/// column by its name, with the settings of the variable or the kind of each cell.
/// </summary>
public sealed partial class RunColumnVm : ObservableObject
{
    readonly Func<string, Variable> _defaults;
    readonly Action _changed;
    bool _loading = true;
    (string? Variable, int Type, int Empty, bool Required) _start;

    public RunColumnVm(string column, string? firstValue, IReadOnlyList<VariableChoice> choices, Func<string, Variable> defaults, Action changed)
    {
        Column = column; Choices = choices; _defaults = defaults; _changed = changed;
        Sample = firstValue is null ? "(null)" : firstValue.Length == 0 ? "(empty)" : RunRowsVm.Short(firstValue);
        _variable = choices.FirstOrDefault(c => c.Name == column) ?? VariableChoice.NotUsed;
        _type = VariableRowVm.Types[0]; _emptyChoice = EmptyChoices[0];
        TakeDefaults(column);
        _start = Now;
        _loading = false;
        ShowHint();
    }

    public string Column { get; }
    /// <summary>The value in the first row, as in the file.</summary>
    public string Sample { get; }
    public IReadOnlyList<VariableChoice> Choices { get; }
    public IReadOnlyList<Choice> Types => VariableRowVm.Types;
    public IReadOnlyList<Choice> EmptyOptions => EmptyChoices;
    /// <summary>Short: the column header says "If empty".</summary>
    static readonly IReadOnlyList<Choice> EmptyChoices = [new((int)EmptyPolicy.Block, "Block row"), new((int)EmptyPolicy.EmptyString, "Send empty"), new((int)EmptyPolicy.Null, "Send null")];

    VariableChoice _variable;
    Choice _type, _emptyChoice;
    // A combo box that is reused for another row reports "nothing selected" for a moment; that is not a choice of the user.
    public VariableChoice Variable { get => _variable; set { if (value is not null && SetProperty(ref _variable, value)) VariableChanged(value); } }
    public Choice Type { get => _type; set { if (value is not null && SetProperty(ref _type, value)) Edited(); } }
    public Choice EmptyChoice { get => _emptyChoice; set { if (value is not null && SetProperty(ref _emptyChoice, value)) Edited(); } }
    [ObservableProperty] bool _required;
    /// <summary>The column identifies a record: used to find duplicates and rows sent before.</summary>
    [ObservableProperty] bool _isKey;
    [ObservableProperty] string _note = "";
    [ObservableProperty] bool _hasError;

    public bool IsUsed => Variable.Name is not null;
    (string?, int, int, bool) Now => (Variable.Name, Type.Value, EmptyChoice.Value, Required);
    public bool IsTouched => Now != _start;

    void VariableChanged(VariableChoice value)
    {
        OnPropertyChanged(nameof(IsUsed));
        if (_loading) return;
        _loading = true;
        if (value.Name is { } name) TakeDefaults(name);
        _loading = false;
        Edited();
    }
    partial void OnRequiredChanged(bool value) => Edited();
    partial void OnIsKeyChanged(bool value) => Edited();
    void Edited() { if (_loading) return; _changed(); }

    void TakeDefaults(string variable)
    {
        var v = _defaults(variable);
        Type = VariableRowVm.Types.First(t => t.Value == (int)v.Type);
        EmptyChoice = EmptyChoices.First(t => t.Value == (int)v.Empty);
        Required = v.Required;
    }

    /// <summary>Before a check there is only the name to judge by.</summary>
    public void ShowHint()
    {
        HasError = false;
        var near = IsUsed ? null : Choices.FirstOrDefault(c => c.Name is { } n && string.Equals(n.Trim(), Column.Trim(), StringComparison.OrdinalIgnoreCase));
        Note = near is null ? "" : $"Did you mean {near.Name}? Names must match exactly";
    }

    public void ShowCheck(RunCheck check)
    {
        HasError = check.ColumnsWithErrors.Contains(Column);
        Note = check.ColumnNotes.TryGetValue(Column, out var n) ? n : IsUsed ? "OK" : "Not sent";
    }

    /// <summary>The user's choices of the same column in an earlier table (the file was loaded again).</summary>
    public void TakeFrom(RunColumnVm old)
    {
        _loading = true;
        IsKey = old.IsKey;
        if (old.IsTouched && Choices.Contains(old.Variable)) { Variable = old.Variable; Type = old.Type; EmptyChoice = old.EmptyChoice; Required = old.Required; }
        _loading = false;
        ShowHint();
    }

    /// <summary>The choices of an earlier run (null = the column was bound by its name).</summary>
    public void Take(ColumnMapping? m, bool isKey)
    {
        _loading = true;
        IsKey = isKey;
        if (m is { Ignore: true }) Variable = VariableChoice.NotUsed;
        else if (m is not null)
        {
            Variable = Choices.FirstOrDefault(c => c.Name == m.Variable) ?? VariableChoice.NotUsed;   // the variable is gone from the request: the check says what is missing
            Type = VariableRowVm.Types.First(t => t.Value == (int)m.Type); EmptyChoice = EmptyChoices.First(t => t.Value == (int)m.Empty); Required = m.Required;
        }
        _loading = false;
        ShowHint();
    }

    public ColumnMapping? ToMapping() => !IsTouched ? null
        : Variable.Name is not { } name ? new ColumnMapping { Column = Column, Ignore = true }
        : new ColumnMapping { Column = Column, Variable = name, Type = (VarType)Type.Value, Empty = (EmptyPolicy)EmptyChoice.Value, Required = Required };
}
