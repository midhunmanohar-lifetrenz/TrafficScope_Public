using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;

namespace TrafficScope.Runner;

public partial class RunnerPage : UserControl { public RunnerPage() => InitializeComponent(); }
public partial class RunStatusCard : UserControl { public RunStatusCard() => InitializeComponent(); }

public partial class RunSetupView : UserControl
{
    /// <summary>From this width the confirmation stands next to the other cards; below it, it is the last card.</summary>
    const double WideFrom = 860;

    public RunSetupView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Fit(e.NewSize.Width >= WideFrom);
        RerunBanner.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && RerunBanner.IsVisible) SetupScroll.Offset = default; };   // read this first
    }

    void Fit(bool wide)
    {
        SetupGrid.ColumnDefinitions[1].Width = new GridLength(wide ? 304 : 0);
        SetupGrid.ColumnSpacing = wide ? 12 : 0;
        Grid.SetColumn(ConfirmCard, wide ? 1 : 0);
        Grid.SetRow(ConfirmCard, wide ? 0 : 1);
    }

    /// <summary>The confirmation has to be typed: that is its whole point.</summary>
    void OnPasteConfirmation(object? sender, RoutedEventArgs e) => e.Handled = true;
}

/// <summary>
/// In a short window an open row needs the height: what stands above the rows shrinks to its title until the row is
/// closed. Errors of the run stay. The hidden text is the tooltip of the banner and follows it.
/// </summary>
sealed class ShortWindow
{
    const double ShortBelow = 640;
    readonly UserControl _view;
    readonly Action<bool> _compact;
    readonly Control _banner;
    readonly TextBlock _text;
    RunResultsVm? _results;
    IDisposable? _tip;

    /// <param name="compact">Shrinks (true) or restores the view.</param>
    public ShortWindow(UserControl view, RunResultsView results, Control banner, TextBlock text, Action<bool> compact)
    {
        (_view, _banner, _text, _compact) = (view, banner, text, compact);
        text.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) Fit(); };   // another text may have to stay in sight
        view.SizeChanged += (_, _) => Fit();
        results.DataContextChanged += (_, _) => Watch(results.DataContext as RunResultsVm);
        view.DetachedFromVisualTree += (_, _) => Watch(null);
        view.AttachedToVisualTree += (_, _) => Watch(results.DataContext as RunResultsVm);
    }

    void Watch(RunResultsVm? results)
    {
        if (_results is not null) _results.PropertyChanged -= Changed;
        _results = results;
        if (_results is not null) _results.PropertyChanged += Changed;
        Fit();
    }

    void Changed(object? s, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(RunResultsVm.HasDetail)) Fit(); }
    void Fit()
    {
        var shrunk = _results?.HasDetail == true && _view.Bounds.Height < ShortBelow;
        _compact(shrunk);
        if (shrunk) _tip ??= _banner.Bind(ToolTip.TipProperty, _text.GetObservable(TextBlock.TextProperty));
        else if (_tip is not null) { _tip.Dispose(); _tip = null; _banner.ClearValue(ToolTip.TipProperty); }
    }
}

public partial class RunLiveView : UserControl
{
    public RunLiveView()
    {
        InitializeComponent();
        _ = new ShortWindow(this, ResultsView, StateBanner, StateText, compact =>
        {
            ProgressCard.IsVisible = !compact;
            StateDetails.IsVisible = !compact || DataContext is RunSessionVm { KeepsExplanation: true };
        });
    }
}

/// <summary>The rows of a run and the opened row: next to each other in a wide window, one over the other in a narrow one.</summary>
public partial class RunResultsView : UserControl
{
    const double WideFrom = 900;
    RunRowsVm? _rows;
    RunResultsVm? _results;

    public RunResultsView()
    {
        InitializeComponent();
        DetailHost.ContentTemplate = new FreshDetail();
        DataContextChanged += (_, _) => Watch();
        DetachedFromVisualTree += (_, _) => Unwatch();
        AttachedToVisualTree += (_, _) => Watch();
        SizeChanged += (_, _) => Fit();
    }

    /// <summary>A new view per row: a reused text box keeps its undo history, and Undo could put another row's body into this one.</summary>
    sealed class FreshDetail : IDataTemplate
    {
        public bool Match(object? data) => data is RowDetailVm;
        public Control? Build(object? data) => data is null ? null : new RowDetailView();
    }

    void Unwatch()
    {
        if (_rows is not null) _rows.Followed -= Follow;
        if (_results is not null) _results.PropertyChanged -= ResultsChanged;
        _rows = null; _results = null;
    }

    void Watch()
    {
        Unwatch();
        _results = DataContext as RunResultsVm;
        _rows = _results?.Rows;
        if (_rows is null) return;
        _results!.PropertyChanged += ResultsChanged;
        _rows.Followed += Follow;
        RowGrid.Columns[1].Header = _rows.FirstColumn;
        RowGrid.Columns[2].Header = _rows.SecondColumn;
        RowGrid.Columns[1].IsVisible = _rows.FirstColumn.Length > 0;
        RowGrid.Columns[2].IsVisible = _rows.SecondColumn.Length > 0;
        Fit();
    }

    void ResultsChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(RunResultsVm.HasDetail)) Fit(); }

    void Fit()
    {
        var open = _results?.HasDetail == true;
        var wide = Bounds.Width >= WideFrom;
        ListPart.IsVisible = wide || !open;
        ListPart.Margin = new Thickness(0, 0, wide && open ? 8 : 0, 0);
        Grid.SetColumn(DetailHost, wide ? 1 : 0);
        DetailHost.Width = wide ? Math.Clamp(Bounds.Width * 0.38, 380, 520) : double.NaN;
        RowGrid.Columns[2].IsVisible = _rows?.SecondColumn.Length > 0 && !(wide && open && Bounds.Width < 1150);
        // A small window: the values of the file come first. The time is left to the downloads.
        var small = Bounds.Width < WideFrom;
        RowGrid.Columns[0].Width = new DataGridLength(small ? 52 : 56);
        RowGrid.Columns[1].MinWidth = RowGrid.Columns[2].MinWidth = small ? 116 : 70;
        RowGrid.Columns[4].Width = new DataGridLength(60);
        RowGrid.Columns[5].IsVisible = !small;
    }

    void Follow(RunRowVm row) { if (IsEffectivelyVisible) RowGrid.ScrollIntoView(row, null); }
}

public partial class RowDetailView : UserControl { public RowDetailView() => InitializeComponent(); }
public partial class HistoryPage : UserControl { public HistoryPage() => InitializeComponent(); }

public partial class HistoryRunView : UserControl
{
    public HistoryRunView()
    {
        InitializeComponent();
        _ = new ShortWindow(this, ResultsView, HistoryBanner, HistoryStateText, compact =>
            StateDetails.IsVisible = !compact || string.IsNullOrEmpty(HistoryState.Text)   // without a title the text is all there is
                                     || DataContext is HistoryRunVm { KeepsStateText: true });
    }
    /// <summary>The confirmation has to be typed: that is its whole point.</summary>
    void OnPasteConfirmation(object? sender, RoutedEventArgs e) => e.Handled = true;
}
