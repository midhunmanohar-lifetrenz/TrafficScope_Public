using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrafficScope.ViewModels;

namespace TrafficScope.Tests.Ui;

/// <summary>Pop-up messages, body boxes that can be dragged or shown in full size, and full addresses in the list; with real clicks and drags.</summary>
public class CaptureViewUiTests
{
    const string LongUrl = "https://prod.example-clinic.test/services/web/app.php/user/management/user/details/add?site=12&department=pharmacy-main-building&from=2026-12-01&to=2026-12-28&include=address,contacts,roles&last=END";

    static async Task Settle(int rounds = 8)
    {
        for (var i = 0; i < rounds; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Dispatcher.UIThread.RunJobs();
    }

    static async Task<(MainWindow W, MainViewModel Vm)> Open(double width = 1440, double height = 900)
    {
        var w = new MainWindow { Width = width, Height = height };
        var vm = w.ViewModel;
        vm.Ui = new FakeUi(); vm.FullUrls = false;
        Samples.Fill(vm);
        vm.AddFlow(Samples.Make(50, "SampleClinic", "POST", LongUrl, 200, "application/json", "{\"a\":{\"b\":1,\"c\":[1,2,3]}}", "application/json", "{\"ok\":true,\"rows\":[{\"id\":1},{\"id\":2}]}", 1100));
        w.Show();
        await Settle(4);
        vm.SelectedFlow = vm.Flows.First(f => f.Flow.Id == 50);
        for (var i = 0; i < 200 && vm.InspectorLoading; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
        await Settle();
        return (w, vm);
    }

    static Rect In(Visual c, Visual root) => new(c.TranslatePoint(new Point(0, 0), root)!.Value, c.Bounds.Size);
    static T Get<T>(MainWindow w, string name) where T : Control => w.FindControl<T>(name)!;

    static async Task Click(MainWindow w, Control c)
    {
        var p = In(c, w).Center;
        w.MouseMove(p); w.MouseDown(p, MouseButton.Left); w.MouseUp(p, MouseButton.Left);
        await Settle(4);
    }

    static async Task Drag(MainWindow w, Control c, double dx, double dy)
    {
        var p = In(c, w).Center;
        w.MouseMove(p); w.MouseDown(p, MouseButton.Left);
        for (var i = 1; i <= 4; i++) w.MouseMove(p + new Point(dx * i / 4, dy * i / 4));
        w.MouseUp(p + new Point(dx, dy), MouseButton.Left);
        await Settle(4);
    }

    static void Shot(MainWindow w, string name)
    {
        if (Environment.GetEnvironmentVariable("TS_SHOT_DIR") is { Length: > 0 } dir) { Directory.CreateDirectory(dir); w.CaptureRenderedFrame()!.Save(Path.Combine(dir, name + ".png")); }
    }

    [AvaloniaFact]
    public async Task AMessageIsASmallPopUpAtTheTopRightThatDoesNotMoveThePage()
    {
        foreach (var (width, height) in new[] { (1440.0, 900.0), (980.0, 600.0) })
        {
            var (w, vm) = await Open(width, height);
            vm.DismissNoticeCommand.Execute(null); await Settle(2);
            var cards = new[] { "RequestsCard", "InspectorCard" }.Select(n => In(Get<Control>(w, n), w)).ToArray();
            foreach (var (text, kind) in new[] { ("cURL copied", NoticeKind.Success), ("Could not set the system proxy. " + new string('x', 60) + " The operation was cancelled by the user, and nothing was changed on this Mac.", NoticeKind.Error) })
            {
                vm.Notify(text, kind); await Settle(4);
                var n = In(Get<Border>(w, "Notice"), w);
                Assert.True(Get<Border>(w, "Notice").IsEffectivelyVisible);
                Assert.True(n.Right <= w.Bounds.Width - 10 && n.Right >= w.Bounds.Width - 30 && n.Top < 110 && n.Bottom < height / 2, $"{width}: {n}");
                Assert.True(n.Width <= 380 && (kind != NoticeKind.Success || n is { Width: < 200, Height: <= 40 }), $"{width}: {n.Size} is not small");
                Assert.False(n.Intersects(In(Get<Button>(w, "RecordButton"), w)), "it covers Stop");
                Assert.False(n.Intersects(In(Get<Control>(w, "ProxyPill"), w)), "it covers the proxy state");
                Assert.Equal(cards, new[] { "RequestsCard", "InspectorCard" }.Select(x => In(Get<Control>(w, x), w)).ToArray());
                Shot(w, $"n-message-{kind}-{width}");
            }
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task EveryMessageDisappearsByItself()
    {
        var keep = (MainViewModel.NoticeTime, MainViewModel.OldFolder);
        var (w, vm) = await Open();
        try
        {
            MainViewModel.NoticeTime = 0.01;
            foreach (var (text, kind, file) in new[] { ("Copied", NoticeKind.Success, null), ("Select one", NoticeKind.Warning, null), ("Could not save", NoticeKind.Error, null), ("Starting proxy…", NoticeKind.Info, null), ("Saved", NoticeKind.Success, "/tmp/x.csv") })
            {
                vm.Notify(text, kind, file);
                Assert.True(vm.HasNotice);
                await Gone(text);
            }
            MainViewModel.OldFolder = () => "/Users/someone/old";
            vm.TellAboutOldFolder();
            Assert.Contains("Do not send anything from the old app", vm.NoticeText);
            await Gone("the note about the old folder");
            vm.Notify("Copied", NoticeKind.Success); await Gone("a message after the note");   // the note was up for its time: it does not come back
        }
        finally { (MainViewModel.NoticeTime, MainViewModel.OldFolder) = keep; }
        w.Close();

        async Task Gone(string what)
        {
            for (var i = 0; i < 100 && vm.HasNotice; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
            Assert.False(vm.HasNotice, what + " is still there: " + vm.NoticeText);
        }
    }

    [AvaloniaFact]
    public async Task TheBodyBoxesCanBeDragged()
    {
        foreach (var (width, height) in new[] { (1440.0, 900.0), (980.0, 600.0) })
        {
            var (w, _) = await Open(width, height);
            Control req = Get<Control>(w, "RequestPane"), res = Get<Control>(w, "ResponsePane"), split = Get<Control>(w, "BodySplitter");
            var (a, b) = (req.Bounds.Height, res.Bounds.Height);
            await Drag(w, split, 0, 40);
            Assert.InRange(req.Bounds.Height, a + 30, a + 50);
            Assert.InRange(res.Bounds.Height, b - 50, b - 30);
            await Drag(w, split, 0, 2000);
            Assert.True(res.Bounds.Height >= 79 && req.Bounds.Height > a + 40, $"response {res.Bounds.Height}");
            Shot(w, $"n-dragged-down-{width}");
            await Drag(w, split, 0, -2000);
            Assert.True(req.Bounds.Height >= 59 && req.Bounds.Height < 70, $"request {req.Bounds.Height}");
            var p = In(split, w).Center;
            for (var i = 0; i < 2; i++) { w.MouseDown(p, MouseButton.Left); w.MouseUp(p, MouseButton.Left); }
            await Settle(4);
            Assert.InRange(req.Bounds.Height, a - 1, a + 1);
            // the other tabs with two boxes can be dragged too
            var tabs = Get<TabControl>(w, "Inspector");
            foreach (var tab in new[] { "Headers", "Cookies", "Raw", "Hex" })
            {
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, tab)); await Settle(4);
                var s = tabs.GetVisualDescendants().OfType<GridSplitter>().Single(x => x.IsEffectivelyVisible);
                var grid = (Grid)s.Parent!; var before = grid.RowDefinitions[1].ActualHeight;
                await Drag(w, s, 0, 20);
                Assert.True(grid.RowDefinitions[1].ActualHeight > before + 10, tab);
            }
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task OneBodyBoxCanFillThePageAndComesBack()
    {
        var (w, vm) = await Open();
        Control list = Get<Control>(w, "RequestsCard"), req = Get<Control>(w, "RequestPane"), res = Get<Control>(w, "ResponsePane");
        await Drag(w, Get<Control>(w, "BodySplitter"), 0, 50);
        await Drag(w, Get<Control>(w, "CardsSplitter"), -60, 0);
        var before = new[] { list, req, res }.Select(c => In(c, w)).ToArray();
        async Task Back(string how)
        {
            await Settle(4);
            var now = new[] { list, req, res }.Select(c => In(c, w)).ToArray();
            for (var i = 0; i < 3; i++) Assert.True(Math.Abs(now[i].Width - before[i].Width) < 1.5 && Math.Abs(now[i].Height - before[i].Height) < 1.5 && Math.Abs(now[i].Y - before[i].Y) < 1.5, $"{how}: {before[i]} became {now[i]}");
        }
        foreach (var (button, pane, other) in new[] { ("RequestFullButton", req, res), ("ResponseFullButton", res, req) })
        {
            await Click(w, Get<Button>(w, button));
            Assert.False(list.IsEffectivelyVisible); Assert.False(other.IsEffectivelyVisible);
            Assert.True(pane.Bounds.Width > 1100 && pane.Bounds.Height >= 590, $"{button}: {pane.Bounds.Size}");
            Assert.True(Get<Button>(w, "RecordButton").IsEffectivelyVisible);
            Shot(w, "n-full-" + button);
            await Click(w, Get<Button>(w, button)); await Back(button + " again");
            await Click(w, Get<Button>(w, button));
            w.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); await Back(button + " Esc");
        }
        await Click(w, Get<Button>(w, "ResponseFullButton"));
        Get<TabControl>(w, "Inspector").SelectedIndex = 1; await Settle(4);
        Assert.True(list.IsEffectivelyVisible);
        Get<TabControl>(w, "Inspector").SelectedIndex = 0; await Back("another tab");
        await Click(w, Get<Button>(w, "RequestFullButton"));
        vm.ClearCommand.Execute(null); await Settle(4);
        Assert.True(list.IsEffectivelyVisible, "without a request the list is back");
        w.Close();
    }

    [AvaloniaFact]
    public async Task TheListCanShowFullAddresses()
    {
        foreach (var (width, height) in new[] { (1440.0, 900.0), (980.0, 600.0) })
        {
            var (w, vm) = await Open(width, height);
            var grid = Get<DataGrid>(w, "FlowGrid");
            double Row(long id) => grid.GetVisualDescendants().OfType<DataGridRow>().Single(r => r.IsEffectivelyVisible && (r.DataContext as FlowVm)?.Flow.Id == id).Bounds.Height;
            Assert.Equal(Row(1), Row(50));
            var one = Row(50);
            await Click(w, grid.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "FullUrlsButton"));
            Assert.True(vm.FullUrls);
            await Settle(6);
            Assert.True(Row(50) > one * 1.5, $"{width}: the row is {Row(50)} px high");
            var text = grid.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("url") && (t.DataContext as FlowVm)?.Flow.Id == 50);
            Assert.True(text.TextLayout.TextLines.Count > 1 && !text.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed), "a part of the address is cut");
            Assert.True(text.Bounds.Height >= text.TextLayout.Height - 0.5);
            Shot(w, $"n-urls-{width}");
            Assert.True(new TrafficScope.Core.SettingsStore().Load().ShowFullUrls, "kept for the next start");
            await Click(w, grid.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "FullUrlsButton")); await Settle(6);
            Assert.Equal(one, Row(50));
            Assert.False(new TrafficScope.Core.SettingsStore().Load().ShowFullUrls);
            w.Close();
        }
    }
}
