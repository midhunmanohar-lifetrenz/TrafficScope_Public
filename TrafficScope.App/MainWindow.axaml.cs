using Avalonia.Controls;
using Avalonia.Platform.Storage;
using TrafficScope.Core;
using TrafficScope.ViewModels;

namespace TrafficScope;

public partial class MainWindow : Window, IUiServices
{
    readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.Ui = this;
        InitRunner();
        _vm.ApplyTheme();
        // When the user is back (window activated, a click or a key), a proxy switch-off that waits for a password is asked for.
        Activated += (_, _) => _vm.UserIsBack(activated: true);
        AddHandler(PointerPressedEvent, (_, _) => _vm.UserIsBack(activated: false), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, _) => _vm.UserIsBack(activated: false), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        // handledEventsToo: a control inside a row may already have handled the right-click.
        foreach (var tree in new[] { RequestTreeView, ResponseTreeView })
            tree.AddHandler(ContextRequestedEvent, OnTreeContextRequested, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        FlowGrid.SelectionChanged += (_, _) => _vm.SetMultiSelection(FlowGrid.SelectedItems.OfType<FlowVm>());
        // The JSON trees reuse their rows for the next request, so a row picked in the last one must not stay highlighted.
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.SelectedFlow)) return;
            RequestTreeView.SelectedItem = null; ResponseTreeView.SelectedItem = null;
        };
        Closing += (_, e) => { if (!e.Cancel) _vm.Dispose(); };   // not when the user chose to stay (unsaved changes)
        // Responsive layout (view only): the sidebar scrolls instead of squeezing the app list to nothing in a short window,
        // and a narrow request card moves Replay / Edit and resend into its More menu instead of clipping them.
        // The run card sits under that scrolling area, so it is always on screen; the proxy state is at the top right.
        Shell.SizeChanged += (_, e) => FitSidebarWidth(e.NewSize.Width);
        SidebarScroll.SizeChanged += (_, _) => FitSidebar();
        ViewModel.Favorites.CollectionChanged += (_, _) => FitSidebar();
        AppsPanel.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) FitSidebar(); };
        BodyScroll.SizeChanged += (_, e) =>
        {
            BodyGrid.Height = Math.Max(BodyMinHeight, e.NewSize.Height);
            BodyGrid.Margin = new Avalonia.Thickness(0, 0, e.NewSize.Height < BodyMinHeight ? 8 : 0, 0);   // room for the scroll bar
        };
        // One body box in full size: over the whole page, until the button is pressed again, Esc, another tab or no request.
        RequestFullButton.Click += (_, _) => ShowFull(_full == RequestPane ? null : RequestPane);
        ResponseFullButton.Click += (_, _) => ShowFull(_full == ResponsePane ? null : ResponsePane);
        Inspector.SelectionChanged += (_, e) => { if (ReferenceEquals(e.Source, Inspector)) ShowFull(null); };
        KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape && _full != null) { ShowFull(null); e.Handled = true; } };
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.HasSelection) && !_vm.HasSelection) ShowFull(null); };
        foreach (var splitter in Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(Inspector).OfType<GridSplitter>()) ResetOnDoubleClick(splitter);
        Inspector.TemplateApplied += (_, e) => WireTabOverflow(e.NameScope.Find<ScrollViewer>("PART_TabScroll")!, e.NameScope.Find<Button>("PART_TabMore")!);
        RequestsCard.SizeChanged += (_, e) => SetNarrowToolbar(e.NewSize.Width < NarrowToolbarWidth);
        // ...and the request list shows only the columns that fit, so Status and Time are never cut off (the column
        // minimums in MainWindow.axaml leave Host and path at least 100 px at the smallest window).
        FlowGrid.SizeChanged += (_, e) => FitColumns(e.NewSize.Width);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        FitToScreen();
    }

    /// <summary>A small or scaled screen (1366x768 at 150%, say) must not leave the bottom or right edge out of reach.</summary>
    void FitToScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null || WindowState != WindowState.Normal) return;
        // Title bar and borders; a usual allowance where the system does not say.
        var frame = FrameSize is { } f
            ? new Avalonia.Size(Math.Max(0, f.Width - ClientSize.Width), Math.Max(0, f.Height - ClientSize.Height))
            : new Avalonia.Size(16, 40);
        // DesktopScaling: screen pixels per unit (1 on macOS, where the screen is already measured in units).
        var fit = WindowFit.Fit(new(Width, Height), new(MinWidth, MinHeight), frame, screen.WorkingArea, DesktopScaling, Position);
        MinWidth = fit.MinWidth;
        MinHeight = fit.MinHeight;
        Width = fit.Width;
        Height = fit.Height;
        if (fit.Position != Position) Position = fit.Position;
    }

    /// <summary>Room the host-and-path column keeps before App, #, Type or Size are shown.</summary>
    const double HostComfortWidth = 168;
    /// <summary>Vertical scroll bar and borders.</summary>
    const double GridSlack = 16;

    DataGridColumn Column(string header) => FlowGrid.Columns.First(c => Equals(c.Header, header));

    /// <summary>
    /// View only. Method, Host and path, Status and Time always fit. Then, while the host column keeps a comfortable
    /// width, App (which app sent it), #, Type and Size are added in that order. Widen the list (drag the divider or
    /// the window) to see them all.
    /// </summary>
    void FitColumns(double width)
    {
        if (width <= 0) return;
        static double W(DataGridColumn c) => c.Width.IsAbsolute ? c.Width.Value : Math.Max(c.ActualWidth, c.MinWidth);
        var used = new[] { Column("Method"), Column("Status"), Column("Time") }.Sum(W);
        var room = width - GridSlack;
        var show = true;
        foreach (var name in new[] { "App", "#", "Type", "Size" })   // in this order: a later one never shows without the earlier ones
        {
            var c = Column(name);
            show = show && used + W(c) + HostComfortWidth <= room;
            c.IsVisible = show;
            if (show) used += W(c);
        }
    }

    Border? _full;
    GridLength[] _rowsBefore = [], _columnsBefore = [];

    /// <summary>Shows one body box over the whole page (the request list and the other box step aside), or both again with their sizes from before.</summary>
    void ShowFull(Border? pane)
    {
        if (pane == _full) return;
        var rows = BodyGrid.RowDefinitions; var columns = CaptureCards.ColumnDefinitions;
        if (_full == null) { _rowsBefore = rows.Select(r => r.Height).ToArray(); _columnsBefore = columns.Select(c => c.Width).ToArray(); }
        _full = pane;
        bool request = pane == null || pane == RequestPane, response = pane == null || pane == ResponsePane;
        RequestHead.IsVisible = RequestPane.IsVisible = request;
        ResponseHead.IsVisible = ResponsePane.IsVisible = response;
        BodySplitter.IsVisible = RequestsCard.IsVisible = CardsSplitter.IsVisible = pane == null;
        rows[2].MinHeight = request ? 60 : 0; rows[4].MinHeight = response ? 80 : 0;
        rows[2].Height = pane == null ? _rowsBefore[2] : request ? GridLength.Star : new GridLength(0);
        rows[4].Height = pane == null ? _rowsBefore[4] : response ? GridLength.Star : new GridLength(0);
        for (var i = 0; i < columns.Count; i++) columns[i].Width = pane == null ? _columnsBefore[i] : i == 2 ? GridLength.Star : new GridLength(0);
        foreach (var (button, on) in new[] { (RequestFullButton, pane == RequestPane), (ResponseFullButton, pane == ResponsePane) })
        {
            button.Classes.Set("on", on);
            ToolTip.SetTip(button, on ? "Back to both boxes (Esc)" : "Full size");
        }
    }

    static void ResetOnDoubleClick(GridSplitter splitter)
    {
        if (splitter.Parent is not Grid grid) return;
        var start = grid.RowDefinitions.Select(r => r.Height).ToArray();
        splitter.DoubleTapped += (_, _) => { for (var i = 0; i < start.Length; i++) grid.RowDefinitions[i].Height = start[i]; };
    }

    /// <summary>With the app list shown, the sidebar scrolls below this height (brand, navigation and about four app rows).</summary>
    const double SidebarMinHeight = 480;
    /// <summary>Below this height the Body tab scrolls (both labels and both panes at their minimum).</summary>
    const double BodyMinHeight = 220;

    /// <summary>Below this height an empty Favourites heading gives its room to the app list, so that apps show without scrolling.</summary>
    const double RoomyHeight = 700;

    /// <summary>The app list gets more room (longer names) in a wide window, but only what the request list can spare.</summary>
    const double PagesWidth = 1184, WideSidebar = 256, NarrowSidebar = 224;

    void FitSidebarWidth(double window)
    {
        var width = new GridLength(Math.Clamp(window - PagesWidth, NarrowSidebar, WideSidebar));
        if (Shell.ColumnDefinitions[0].Width != width) Shell.ColumnDefinitions[0].Width = width;
    }

    void FitSidebar()
    {
        // The page buttons are the same height everywhere: they must not move when the page or the window changes.
        FavouritesHead.IsVisible = SidebarScroll.Bounds.Height >= RoomyHeight || ViewModel.Favorites.Count > 0;   // an empty heading is the first thing to go
        var min = AppsPanel.IsVisible ? SidebarMinHeight : 0;   // without the app list there is nothing to make room for
        SidebarGrid.Height = Math.Max(0, Math.Max(min, SidebarScroll.Bounds.Height) - SidebarGrid.Margin.Top - SidebarGrid.Margin.Bottom);
    }

    /// <summary>View only: a button at the end of the inspector's tab row while some tabs are out of view; it scrolls on, then back.</summary>
    static void WireTabOverflow(ScrollViewer tabs, Button more)
    {
        void Update() => more.IsVisible = tabs.Extent.Width > tabs.Bounds.Width + (more.IsVisible ? more.Bounds.Width : 0) + 0.5;
        tabs.ScrollChanged += (_, _) => Update();
        tabs.SizeChanged += (_, _) => Update();
        more.Click += (_, _) =>
        {
            var last = tabs.Extent.Width - tabs.Viewport.Width;
            tabs.Offset = new Avalonia.Vector(tabs.Offset.X >= last - 0.5 ? 0 : Math.Min(last, tabs.Offset.X + tabs.Viewport.Width * 0.7), 0);
        };
    }
    /// <summary>Below this width the request card's text buttons no longer fit next to its icon buttons.</summary>
    const double NarrowToolbarWidth = 440;

    void SetNarrowToolbar(bool narrow)
    {
        ReplayToolButton.IsVisible = EditToolButton.IsVisible = !narrow;
        ReplayMenuItem.IsVisible = EditMenuItem.IsVisible = narrow;
    }

    public MainViewModel ViewModel => _vm;

    public async Task SetClipboardAsync(string text) { if (Clipboard != null) await Clipboard.SetTextAsync(text); }

    public async Task<string?> PickSaveFileAsync(string suggestedName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = suggestedName, DefaultExtension = Path.GetExtension(suggestedName).TrimStart('.'),
            FileTypeChoices = suggestedName.EndsWith(".har", StringComparison.OrdinalIgnoreCase)
                ? new[] { new FilePickerFileType("HTTP Archive") { Patterns = new[] { "*.har" } } }
                : new[] { new FilePickerFileType("File") { Patterns = new[] { "*" + Path.GetExtension(suggestedName) } }, FilePickerFileTypes.All },
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>The menu the last right-click in a JSON tree opened (tests check its items).</summary>
    public ContextMenu? LastTreeMenu { get; private set; }

    /// <summary>The JSON tree's right-click menu is built when it is needed, not once per row (that made large trees slow).</summary>
    void OnTreeContextRequested(object? sender, Avalonia.Controls.ContextRequestedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is not JsonNodeVm { IsValue: true } node || e.Source is not Control target) return;
        target.ContextFlyout?.Hide();
        var items = new List<MenuItem>();
        if (node.CanDownloadCsv) items.Add(new MenuItem { Header = "Download this list as CSV…", Command = node.DownloadCsvCommand });
        items.Add(new MenuItem { Header = node.IsContainer ? (node.IsArray ? "Copy list as JSON" : "Copy object as JSON") : "Copy value", Command = node.CopyValueCommand });
        LastTreeMenu = new ContextMenu { ItemsSource = items };
        LastTreeMenu.Open(target);
        e.Handled = true;
    }

    public async Task<bool> ChooseCsvAsync(CsvExportVm model)
    {
        await new CsvExportWindow(model).ShowDialog(this);
        return model.Choice != CsvAction.None;   // Download CSV or Copy table
    }

    public async Task<string?> PickOpenFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a saved session or HAR file", AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("HTTP Archive") { Patterns = new[] { "*.har", "*.json" } }, FilePickerFileTypes.All },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task EditAsync(EditModel model) => await new EditWindow(model).ShowDialog(this);

    public async Task<bool> OpenRulesAsync(AppSettings settings, int tab)
    {
        await new RulesWindow(new RulesVm(settings, tab)).ShowDialog(this);
        return true;
    }

    public void ShowCompare(Flow a, Flow b) => new CompareWindow(a, b).Show(this);

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        var result = false;
        var dlg = new Window
        {
            Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var ok = new Button { Content = confirmText, Classes = { "primary", "stop" } };
        var cancel = new Button { Content = "Cancel", Classes = { "secondary" }, IsCancel = true };
        ok.Click += (_, _) => { result = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.Content = Runner.RunnerDialogs.Layout(title, [Runner.RunnerDialogs.Message(message)], Runner.RunnerDialogs.Buttons(cancel, ok));
        await dlg.ShowDialog(this);
        return result;
    }
}
