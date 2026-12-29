using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrafficScope.Core;
using TrafficScope.ViewModels;

namespace TrafficScope.Tests.Ui;

/// <summary>Review round 2, screens: nothing is cut off, hidden or off centre at the supported window sizes.</summary>
public class UiLayoutTests
{
    static readonly (double W, double H)[] Sizes = { (980, 600), (1280, 720), (1360, 860), (1440, 900) };

    static async Task Settle(int rounds = 8)
    {
        for (var i = 0; i < rounds; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Dispatcher.UIThread.RunJobs();
    }

    static async Task<(MainWindow W, MainViewModel Vm)> Open(double width, double height, bool fill = true)
    {
        var w = new MainWindow { Width = width, Height = height };
        var vm = w.ViewModel;
        vm.Ui = new FakeUi();
        if (fill) Samples.Fill(vm);
        w.Show();
        await Settle(4);
        return (w, vm);
    }

    static double Natural(TextBlock t)
    {
        var probe = new TextBlock { Text = t.Text, FontSize = t.FontSize, FontWeight = t.FontWeight, FontFamily = t.FontFamily };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    static Rect In(Visual c, Visual root) => new(c.TranslatePoint(new Point(0, 0), root)!.Value, c.Bounds.Size);

    [AvaloniaFact]
    public async Task RequestListTextFitsOrEndsInAnEllipsisWithATooltip()
    {
        var bad = new List<string>();
        foreach (var (width, height) in Sizes)
            foreach (var filledFirst in new[] { true, false })
            {
                var (w, vm) = await Open(width, height, filledFirst);
                if (!filledFirst) { Samples.Fill(vm); await Settle(4); }
                var at = $"{width}x{height} {(filledFirst ? "filled" : "empty first")}";
                var grid = w.FindControl<DataGrid>("FlowGrid")!;
                foreach (var header in grid.GetVisualDescendants().OfType<DataGridColumnHeader>().Where(h => h.IsEffectivelyVisible))
                    foreach (var t in header.GetVisualDescendants().OfType<TextBlock>().Where(t => !string.IsNullOrEmpty(t.Text)))
                        if (t.Bounds.Width + 0.5 < Natural(t)) bad.Add($"{at}: header {t.Text} {t.Bounds.Width:0.#} < {Natural(t):0.#}");
                var cells = grid.GetVisualDescendants().OfType<DataGridCell>().SelectMany(c => c.GetVisualDescendants().OfType<TextBlock>())
                    .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
                Assert.NotEmpty(cells);
                foreach (var t in cells.Where(t => t.Bounds.Width + 0.5 < Natural(t)))
                    if (t.TextTrimming == TextTrimming.None || ToolTip.GetTip(t) == null) bad.Add($"{at}: cell {t.Text} {t.Bounds.Width:0.#} < {Natural(t):0.#}");
                foreach (var app in cells.Where(t => t.Text == "Google Chrome"))
                    if (app.TextTrimming == TextTrimming.None || !Equals(ToolTip.GetTip(app), "Google Chrome")) bad.Add($"{at}: App has no ellipsis and tooltip");
                // Status and Time are fully on screen
                foreach (var t in cells.Where(t => t.Text is "200" or "500" or "41 ms"))
                    if (In(t, grid).Right > grid.Bounds.Width + 0.5 || t.Bounds.Width + 0.5 < Natural(t)) bad.Add($"{at}: {t.Text} cut");
                foreach (var name in new[] { "Status", "Time" })
                    if (!grid.GetVisualDescendants().OfType<DataGridColumnHeader>().Any(h => h.IsEffectivelyVisible && Equals(h.Content, name) && In(h, grid).Right <= grid.Bounds.Width + 1.5))   // a header is 1 px wider than its column (separator)
                        bad.Add($"{at}: {name} column off screen");
                w.Close();
            }
        Assert.True(bad.Count == 0, string.Join("\n", bad.Distinct()));
    }

    [AvaloniaFact]
    public async Task ProxyWarningIsSmallAndAtTheTopRightOfEveryPage()
    {
        MainViewModel.DetectLeftoverProxy = () => (true, "Wi-Fi: 127.0.0.1:59309");
        try
        {
            var (w, vm) = await Open(980, 600);
            await vm.CheckLeftoverProxyAsync();
            foreach (var page in new[] { "Capture", "Collections", "Runner", "RunHistory", "Capture" })
            {
                vm.ShowPageCommand.Execute(page);
                await Settle();
                foreach (var name in new[] { "ProxyPill", "FixProxyButton", "CertButton" })
                {
                    var r = In(w.FindControl<Control>(name)!, w);
                    Assert.True(r.Top >= 0 && r.Bottom <= w.Bounds.Height, $"{page}: {name} {r.Top:0}..{r.Bottom:0} in a {w.Bounds.Height:0} px window");
                    Assert.True(w.FindControl<Control>(name)!.IsEffectivelyVisible && r.Bottom <= 44 && r.Height <= 32 && r.Left > w.Bounds.Width / 2 && r.Right <= w.Bounds.Width - 20, $"{page}: {name} {r} is not small and top right");
                }
                // the rest of the sidebar stays reachable by scrolling
                var scroll = w.FindControl<ScrollViewer>("SidebarScroll")!;
                Assert.True(scroll.Bounds.Height >= 150, $"{page}: only {scroll.Bounds.Height:0} px left to scroll in");
                Assert.Equal("Proxy still on", w.FindControl<TextBlock>("ProxyStateTitleText")!.Text);
                if (page == "Capture") Assert.True(w.FindControl<Control>("AppsPanel")!.Bounds.Height >= 200, "app list squeezed");
                else Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 60, $"{page}: scrolls to blank space");
            }
            w.Close();
        }
        finally { MainViewModel.DetectLeftoverProxy = () => (false, ""); }
    }

    /// <summary>The check that the finished app runs on itself: it passes with the Inter typeface, and says so when one label uses another one.</summary>
    [AvaloniaFact]
    public async Task TheTypefaceCheckSeesInterAndNoticesAnotherTypeface()
    {
        var (w, _) = await Open(1440, 900);
        SelfTest.InterIsShown(w);
        var label = w.GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible && t.Text is { Length: > 0 });
        label.FontFamily = new Avalonia.Media.FontFamily("Courier New");
        Assert.Contains("Courier New", Assert.Throws<InvalidOperationException>(() => SelfTest.InterIsShown(w)).Message);
    }

    /// <summary>The sidebar is slim (compact rows, switches and stars), yet a name has at least the room it had in the 248-304 px sidebar
    /// of version 0.5.0 (81 px, and 137 px in a wide window), and more apps fit in the same height.</summary>
    [AvaloniaFact]
    public async Task TheAppListIsWiderAndTallerWhereTheWindowHasRoom()
    {
        foreach (var (width, height) in Sizes)
        {
            var (w, _) = await Open(width, height);
            var side = w.FindControl<Control>("Sidebar")!.Bounds.Width;
            Assert.Equal(width >= 1440 ? 256 : 224, side);
            var name = w.FindControl<Control>("AppsPanel")!.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("approw")).GetVisualDescendants().OfType<Grid>().First().ColumnDefinitions[1].ActualWidth;
            Assert.True(name >= (width >= 1440 ? 137 : 81), $"{width}: only {name:0} px for an app name");
            var search = w.FindControl<Control>("AppSearchBox")!;
            Assert.True(search.Bounds.Height >= 28 && search.Bounds.Width >= side - 40, $"{width}: search box {search.Bounds.Size}");
            var panel = w.FindControl<Control>("AppsPanel")!;
            var list = panel.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Classes.Contains("autohide")).Bounds.Height;
            if (height >= 860) Assert.True(list >= 260, $"{width}x{height}: only {list:0} px for the apps");
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task ASecondSettingsFolderIsMentionedUntilTheNoteIsClosed()
    {
        var keep = MainViewModel.OldFolder;
        try
        {
            var (w, vm) = await Open(980, 600);
            vm.DismissNoticeCommand.Execute(null);
            MainViewModel.OldFolder = () => null;
            vm.TellAboutOldFolder();
            Assert.Equal("", vm.NoticeText);
            MainViewModel.OldFolder = () => "/Users/someone/Library/Application Support/TrafficScope";
            vm.TellAboutOldFolder();
            Assert.Contains("Do not send anything from the old app", vm.NoticeText);
            await Settle();
            Assert.Contains("/Users/someone/Library/Application Support/TrafficScope", vm.NoticeText);
            Assert.Contains(TrafficScope.Core.FavoritesStore.DataDir, vm.NoticeText);
            Assert.StartsWith("4 requests", vm.FooterText);   // the counts are not cut off at this size
            if (Environment.GetEnvironmentVariable("TS_SHOT_DIR") is { Length: > 0 } dir) w.CaptureRenderedFrame()!.Save(System.IO.Path.Combine(dir, "x-old-folder-980.png"));
            // it comes back after another message, does not cover one, and closing it ends it
            vm.Notify("Could not save", NoticeKind.Error);
            Assert.Equal("Could not save", vm.NoticeText);
            vm.TellAboutOldFolder();
            Assert.Equal("Could not save", vm.NoticeText);
            vm.DismissNoticeCommand.Execute(null);
            Assert.Contains("TrafficScope settings folder", vm.NoticeText);
            vm.DismissNoticeCommand.Execute(null);
            Assert.Equal("", vm.NoticeText);
            w.Close();
        }
        finally { MainViewModel.OldFolder = keep; }
    }

    [AvaloniaFact]
    public async Task PageButtonsStayWhereTheyAreWhenThePageChanges()
    {
        foreach (var (width, height) in Sizes)
        {
            var (w, vm) = await Open(width, height);
            var names = new[] { "NavCapture", "NavCollections", "NavRunner", "NavRunHistory", "SettingsButton" };
            Rect[] Where() => names.Select(n => In(w.FindControl<Control>(n)!, w)).ToArray();
            var capture = Where();
            vm.ShowPageCommand.Execute("Collections"); await Settle(3);
            Assert.Equal(capture, Where());
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheSmallestWindowShowsAppsToRecord()
    {
        var (w, vm) = await Open(980, 600);
        Assert.True(vm.Others.Count >= 3, "the sample has three apps");
        var rows = w.FindControl<Control>("AppsPanel")!.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("approw")).Take(3).ToList();
        Assert.Equal(3, rows.Count);
        foreach (var row in rows)
        {
            var r = In(row, w);
            foreach (var clip in row.GetVisualAncestors().OfType<ScrollViewer>())
                Assert.True(r.Top >= In(clip, w).Top - 0.5 && r.Bottom <= In(clip, w).Bottom + 0.5, $"app row {r.Top:0}..{r.Bottom:0} is outside {clip.Name ?? "the list"} {In(clip, w).Top:0}..{In(clip, w).Bottom:0}");
            Assert.True(r.Bottom <= w.Bounds.Height, $"app row ends at {r.Bottom:0} in a {w.Bounds.Height:0} px window");
        }
        w.Close();
    }

    [AvaloniaFact]
    public async Task ProxyDetailsOpenFromThePill()
    {
        MainViewModel.DetectLeftoverProxy = () => (true, "Wi-Fi: 127.0.0.1:59309");
        try
        {
            var (w, vm) = await Open(980, 600);
            await vm.CheckLeftoverProxyAsync();
            var pill = w.FindControl<Button>("ProxyPill")!;
            pill.Flyout!.ShowAt(pill);
            await Settle();
            var texts = ((StackPanel)((Flyout)pill.Flyout).Content!).Children.OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text).ToList();
            Assert.Equal(new[] { "Proxy still on", vm.LeftoverDetail, vm.ProxyAutoStopText }, texts);
            Assert.Contains("127.0.0.1:59309", texts[1]);
            pill.Flyout.Hide();
            w.Close();
        }
        finally { MainViewModel.DetectLeftoverProxy = () => (false, ""); }
    }

    [AvaloniaFact]
    public async Task NothingSelectedIsCentredInTheInspector()
    {
        foreach (var (width, height) in Sizes)
        {
            var (w, _) = await Open(width, height, fill: false);
            var card = In(w.FindControl<Control>("InspectorCard")!, w);
            var empty = In(w.FindControl<Control>("InspectorEmpty")!, w);
            Assert.True(empty.Width > 0, "empty state not shown");
            Assert.True(Math.Abs(card.Center.X - empty.Center.X) <= 1.5, $"{width}: centred at {empty.Center.X:0}, card at {card.Center.X:0}");
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task HiddenInspectorTabsAreAnnouncedAndReachable()
    {
        var (w, vm) = await Open(980, 600);
        vm.SelectedFlow = vm.Flows[0];
        await Settle();
        var tabs = w.FindControl<TabControl>("Inspector")!;
        var more = tabs.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "PART_TabMore");
        Assert.True(more is { IsVisible: true }, "no cue that more tabs exist");
        var scroll = tabs.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "PART_TabScroll");
        var last = tabs.GetVisualDescendants().OfType<TabItem>().Last();
        bool Seen() => In(last, scroll).Right <= scroll.Bounds.Width + 0.5 && In(last, scroll).Left >= -0.5;
        for (var i = 0; i < 6 && !Seen(); i++) { more!.RaiseEvent(new(Button.ClickEvent)); await Settle(2); }
        Assert.True(Seen(), "the last tab cannot be reached with the button");
        w.Width = 1920; w.Height = 1080;
        await Settle();
        Assert.False(more!.IsVisible);
        w.Close();
    }

    [AvaloniaFact]
    public async Task ShortBodyTabDoesNotOverlapItsLabels()
    {
        MainViewModel.DetectLeftoverProxy = () => (true, "Wi-Fi: 127.0.0.1:59309");
        try
        {
            var (w, vm) = await Open(980, 600);
            await vm.CheckLeftoverProxyAsync();
            vm.SelectedFlow = vm.Flows[0];
            await Settle();
            var grid = (Grid)w.FindControl<TreeView>("RequestTreeView")!.GetVisualAncestors().OfType<Grid>().First(g => g.RowDefinitions.Count == 5);
            var rows = grid.Children.Where(c => c.IsVisible).OrderBy(Grid.GetRow).ToList();
            for (var i = 1; i < rows.Count; i++)
                Assert.True(rows[i].Bounds.Top >= rows[i - 1].Bounds.Bottom - 0.5, $"row {Grid.GetRow(rows[i])} starts at {rows[i].Bounds.Top:0}, row above ends at {rows[i - 1].Bounds.Bottom:0}");
            Assert.True(rows[^1].Bounds.Bottom <= grid.Bounds.Height + 0.5, $"response box ends at {rows[^1].Bounds.Bottom:0} in {grid.Bounds.Height:0} px");
            w.Close();
        }
        finally { MainViewModel.DetectLeftoverProxy = () => (false, ""); }
    }

    [AvaloniaFact]
    public async Task NarrowInspectorLeavesRoomForValues()
    {
        var (w, vm) = await Open(980, 600);
        vm.SelectedFlow = vm.Flows[0];
        var tabs = w.FindControl<TabControl>("Inspector")!;
        tabs.SelectedIndex = 1;
        await Settle();
        var rows = tabs.GetVisualDescendants().OfType<Grid>().Where(g => g.ColumnDefinitions.Count == 2 && g.Children.Count == 2 && g.Children[0] is SelectableTextBlock && g.Children[1] is StackPanel).ToList();
        Assert.NotEmpty(rows);
        foreach (var g in rows)
            Assert.True(g.Children[1].Bounds.Width >= g.Bounds.Width * 0.55, $"value {g.Children[1].Bounds.Width:0} of {g.Bounds.Width:0} px px");
        w.Close();
    }

    [AvaloniaFact]
    public async Task RulesWindowControlsAreStyledAndAligned()
    {
        var main = new MainWindow();
        main.ViewModel.Settings.Theme = "Light"; main.ViewModel.ApplyTheme();
        var rvm = new RulesVm(new AppSettings(), 0);
        var rw = new RulesWindow(rvm) { Width = 1200, Height = 800 };
        rw.Show(); await Settle();
        var delete = rw.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, "Delete"));
        var presenter = delete.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First();
        Assert.False(delete.IsEffectivelyEnabled);
        Assert.Equal(Brush("SurfaceSunken"), ((ISolidColorBrush?)presenter.Background)?.Color);
        var cardLeft = In(rw.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("card")), rw).Left;
        rvm.SelectedTab = 2; await Settle();
        var settingsLeft = In(rw.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("card")), rw).Left;
        Assert.Equal(cardLeft, settingsLeft, 1.0);
        var combo = rw.GetVisualDescendants().OfType<ComboBox>().First(c => c.IsEffectivelyVisible);
        Assert.Equal(Brush("TextControlBorderBrush"), ((ISolidColorBrush?)combo.BorderBrush)?.Color);
        var key = rw.GetVisualDescendants().OfType<TextBox>().First(t => t.Watermark == "PMAK-…");
        Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, key.VerticalContentAlignment);
        rw.Close(); main.Close();

        static Color Brush(string key)
        {
            Assert.True(Application.Current!.TryGetResource(key, Application.Current.ActualThemeVariant, out var v), key);
            return ((ISolidColorBrush)v!).Color;
        }
    }

    [AvaloniaFact]
    public async Task ReviewShotsAtEverySize()
    {
        var dir = Environment.GetEnvironmentVariable("TS_SHOT_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        foreach (var theme in new[] { "Light", "Dark" })
            foreach (var (width, height) in Sizes)
                foreach (var state in new[] { "live", "tab1", "leftover", "runner" })
                {
                    MainViewModel.DetectLeftoverProxy = () => (state is "leftover" or "runner", state is "leftover" or "runner" ? "Wi-Fi: 127.0.0.1:59309" : "");
                    try
                    {
                        var (w, vm) = await Open(width, height, fill: false);
                        vm.Settings.Theme = theme; vm.ApplyTheme();
                        Samples.Fill(vm);
                        vm.Favorites.Clear(); vm.Others.Clear();
                        foreach (var name in new[] { "Google Chrome", "Postman", "Safari" })
                            vm.Others.Add(new AppItemVm(name, "demo." + name, true, false, false, _ => { }, _ => { }));
                        await vm.CheckLeftoverProxyAsync();
                        if (state == "runner") vm.ShowPageCommand.Execute("Runner");
                        else vm.SelectedFlow = vm.Flows[0];
                        for (var i = 0; i < 400 && vm.InspectorLoading; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
                        if (state == "tab1") w.FindControl<TabControl>("Inspector")!.SelectedIndex = 1;
                        await Settle();
                        w.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"x-{state}-{width}-{theme.ToLowerInvariant()}.png"));
                        w.Close();
                    }
                    finally { MainViewModel.DetectLeftoverProxy = () => (false, ""); }
                }
    }
}
