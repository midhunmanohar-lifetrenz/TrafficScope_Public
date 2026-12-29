using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrafficScope.Core;
using TrafficScope.ViewModels;

namespace TrafficScope.Tests.Ui;

/// <summary>Design review screenshots (light and dark) of every redesigned surface at 1360x860.
/// PNGs are written only when TS_SHOT_DIR is set; otherwise these just check that each surface renders.</summary>
public class UiDesignShots
{
    static readonly string[] Themes = { "Light", "Dark" };

    static void Shot(Window w, string name, bool demoApps = true)
    {
        if (demoApps && w is MainWindow m) DemoApps(m.ViewModel);
        for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Dispatcher.UIThread.RunJobs();
        var frame = w.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var dir = Environment.GetEnvironmentVariable("TS_SHOT_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }

    static async Task Settle(int rounds = 8) { for (var i = 0; i < rounds; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); } }

    /// <summary>Neutral demo apps instead of whatever is running on this machine, so shots are repeatable and private.</summary>
    static void DemoApps(MainViewModel vm)
    {
        vm.Favorites.Clear();
        vm.Others.Clear();
        foreach (var (name, key) in new[] { ("Google Chrome", "demo.chrome"), ("Postman", "demo.postman"), ("Safari", "demo.safari") })
            vm.Others.Add(new AppItemVm(name, key, true, false, false, _ => { }, _ => { }));
        Dispatcher.UIThread.RunJobs();
    }

    static async Task<(MainWindow W, MainViewModel Vm)> OpenMain(string theme, double width = 1360, double height = 860, bool fill = true)
    {
        var w = new MainWindow { Width = width, Height = height };
        var vm = w.ViewModel;
        vm.Ui = new FakeUi();
        if (fill) Samples.Fill(vm);
        vm.Settings.Theme = theme; vm.ApplyTheme();
        w.Show();
        await Settle(4);
        DemoApps(vm);
        return (w, vm);
    }

    [AvaloniaFact]
    public async Task CapturePageWithInspectorFilled()
    {
        foreach (var theme in Themes)
        {
            var (w, vm) = await OpenMain(theme);
            vm.SelectedFlow = vm.Flows[0];
            for (var i = 0; i < 400 && vm.InspectorLoading; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
            await Settle();
            Assert.True(w.FindControl<Control>("CapturePage")!.IsEffectivelyVisible);
            Shot(w, $"design-capture-{theme.ToLowerInvariant()}");
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task PlaceholderPages()
    {
        foreach (var theme in Themes)
        {
            var (w, vm) = await OpenMain(theme);
            foreach (var (page, ctl, name) in new[] { ("Collections", "CollectionsPage", "collections"), ("Runner", "RunnerPage", "runner"), ("RunHistory", "RunHistoryPage", "run-history") })
            {
                vm.ShowPageCommand.Execute(page);
                await Settle(2);
                Assert.True(w.FindControl<Control>(ctl)!.IsEffectivelyVisible);
                Shot(w, $"design-{name}-{theme.ToLowerInvariant()}");
            }
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task NoticeBannerVisible()
    {
        foreach (var theme in Themes)
        {
            var (w, vm) = await OpenMain(theme);
            vm.SelectedFlow = vm.Flows[1];
            vm.Status = "Could not set the system proxy. The operation was cancelled.";
            for (var i = 0; i < 400 && vm.InspectorLoading; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
            await Settle();
            Assert.True(w.FindControl<Border>("Notice")!.IsVisible);
            Shot(w, $"design-notice-{theme.ToLowerInvariant()}");
            w.Close();
        }
    }

    [AvaloniaFact]
    public async Task ToolsWindow()
    {
        foreach (var theme in Themes)
        {
            var main = new MainWindow();
            main.ViewModel.Settings.Theme = theme; main.ViewModel.ApplyTheme();
            var s = new AppSettings { Theme = theme };
            s.Mocks.Add(new MockRule { Name = "Order fails", Method = "PUT", UrlContains = "/v2/orders", Status = 500, Body = "{\"error\":\"internal\"}" });
            s.Breakpoints.Add(new BreakpointRule { UrlContains = "/v2/login", OnRequest = true, OnResponse = true });
            var rvm = new RulesVm(s, 0);
            var rw = new RulesWindow(rvm);
            rw.Show(); await Settle(2);
            Shot(rw, $"design-tools-rules-{theme.ToLowerInvariant()}");
            rvm.SelectedTab = 2; await Settle(2);
            Shot(rw, $"design-tools-settings-{theme.ToLowerInvariant()}");
            rw.Close();
            main.Close();
        }
    }

    [AvaloniaFact]
    public async Task CsvExportWindow()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(CsvExportTests.Report(25, 6));
        foreach (var theme in Themes)
        {
            var main = new MainWindow();
            main.ViewModel.Settings.Theme = theme; main.ViewModel.ApplyTheme();
            var m = new CsvExportVm("item_master_report.php · response body", bytes, CsvExport.FindSources(bytes), null,
                src => CsvExport.FileName("https://x.test/item_master_report.php", src, false));
            var win = new CsvExportWindow(m);
            win.Show();
            await m.PreviewReady; await Settle(4);
            Shot(win, $"design-csv-export-{theme.ToLowerInvariant()}");
            win.Close();
            main.Close();
        }
    }

    static async Task SelectAndLoad(MainViewModel vm, FlowVm f)
    {
        vm.SelectedFlow = f;
        for (var i = 0; i < 400 && vm.InspectorLoading; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
        await Settle();
    }

    /// <summary>No requests yet; no apps running; a request without a body.</summary>
    [AvaloniaFact]
    public async Task EmptyStates()
    {
        foreach (var theme in Themes)
        {
            var (w, vm) = await OpenMain(theme, fill: false);
            await Settle();
            Assert.True(vm.ShowStartHint);
            Shot(w, $"design-empty-{theme.ToLowerInvariant()}");
            vm.Favorites.Clear(); vm.Others.Clear();
            await Settle(2);
            Shot(w, $"design-empty-no-apps-{theme.ToLowerInvariant()}", demoApps: false);
            w.Close();
        }
        var (w2, vm2) = await OpenMain("Light");
        await SelectAndLoad(vm2, vm2.Flows[3]);
        Shot(w2, "design-no-body-light");
        w2.Close();
    }

    /// <summary>The main window at its minimum size and at 1920x1080.</summary>
    [AvaloniaFact]
    public async Task MinimumAndLargeWindow()
    {
        foreach (var theme in Themes)
        {
            var probe = new MainWindow();
            var (w, vm) = await OpenMain(theme, probe.MinWidth, probe.MinHeight);
            await SelectAndLoad(vm, vm.Flows[0]);
            Shot(w, $"design-min-size-{theme.ToLowerInvariant()}");
            w.Close();
        }
        var (big, bvm) = await OpenMain("Light", 1920, 1080);
        await SelectAndLoad(bvm, bvm.Flows[0]);
        Shot(big, "design-large-1920-light");
        big.Close();
    }

    /// <summary>A very long URL and a very long header value.</summary>
    [AvaloniaFact]
    public async Task LongUrlAndHeaderValue()
    {
        var (w, vm) = await OpenMain("Light");
        var longUrl = "https://very-long-subdomain-name.region-eu-west-1.internal.example-clinic.test/services/v3/reports/item_master_report.php?site=12&period_id=42&from=2026-01-01&to=2026-12-31&include_inactive=true&sort=item_name&page=1&size=500";
        var f = Samples.Make(9, "SampleClinic", "GET", longUrl, 200, "application/json", "", "application/json", "{\"ok\":true}", 77);
        f.RequestHeaders.Add(new("X-Trace-Context", string.Join(";", Enumerable.Range(1, 40).Select(i => $"span{i}=a1b2c3d4e5f6{i:000}"))));
        vm.AddFlow(f);
        await Settle();
        await SelectAndLoad(vm, vm.Flows[^1]);
        Shot(w, "design-long-url-light");
        w.FindControl<TabControl>("Inspector")!.SelectedIndex = 1;
        await Settle();
        Shot(w, "design-long-header-light");
        w.Close();
    }

    /// <summary>20,000 requests arrive (the list keeps the latest ones).</summary>
    [AvaloniaFact]
    public async Task TwentyThousandRequests()
    {
        foreach (var theme in Themes)
        {
            var (w, vm) = await OpenMain(theme, fill: false);
            var methods = new[] { "GET", "POST", "PUT", "DELETE", "PATCH" };
            var codes = new int?[] { 200, 200, 201, 304, 404, 500, null };
            var flows = new List<Flow>(20_000);
            for (var i = 1; i <= 20_000; i++)
            {
                var host = i % 3 == 0 ? "api.example.com" : i % 3 == 1 ? "prod.example-clinic.test" : "cdn.example.net";
                var path = $"/v2/items/{i}?page={i % 40}&size=20";
                flows.Add(new Flow { Id = i, AppName = "SampleClinic", Method = methods[i % methods.Length], Url = "https://" + host + path, Host = host,
                    Path = path, StatusCode = codes[i % codes.Length], Duration = TimeSpan.FromMilliseconds(i % 1500) });
            }
            vm.AddFlows(flows);
            await Settle();
            Shot(w, $"design-20k-{theme.ToLowerInvariant()}");
            w.Close();
        }
    }

    /// <summary>Edit and Compare windows (light and dark) and every tool window at its minimum size.</summary>
    [AvaloniaFact]
    public async Task EditCompareAndMinimumToolWindows()
    {
        foreach (var theme in Themes)
        {
            var main = new MainWindow();
            main.ViewModel.Settings.Theme = theme; main.ViewModel.ApplyTheme();
            var t = theme.ToLowerInvariant();
            var em = new EditModel { Mode = EditMode.BreakResponse, Title = "Breakpoint: edit response before the app gets it", Method = "POST",
                Url = "https://api.example.com/v2/login", Status = 200, Headers = "Content-Type: application/json", Body = "{\"token\":\"abc\"}" };
            var ew = new EditWindow(em); ew.Show(); await Settle(2);
            Shot(ew, $"design-edit-{t}");
            ew.Width = ew.MinWidth; ew.Height = ew.MinHeight; await Settle(2);
            Shot(ew, $"design-edit-min-{t}");
            ew.Close();

            var a = Samples.Make(1, "x", "GET", "https://a.test/v1?x=1", 200, "application/json", "", "application/json", "{\"a\":1,\"b\":2}", 5);
            var b = Samples.Make(2, "x", "GET", "https://a.test/v1?x=2", 500, "application/json", "", "application/json", "{\"a\":1,\"b\":3}", 5);
            var cw = new CompareWindow(a, b); cw.Show(); await Settle(2);
            Shot(cw, $"design-compare-{t}");
            cw.Close();

            var s = new AppSettings { Theme = theme };
            s.Mocks.Add(new MockRule { Name = "Order fails", Method = "PUT", UrlContains = "/v2/orders", Status = 500, Body = "{\"error\":\"internal\"}" });
            var rw = new RulesWindow(new RulesVm(s, 0)); rw.Show();
            rw.Width = rw.MinWidth; rw.Height = rw.MinHeight; await Settle(2);
            Shot(rw, $"design-tools-min-{t}");
            rw.Close();

            var bytes = System.Text.Encoding.UTF8.GetBytes(CsvExportTests.Report(25, 6));
            var m = new CsvExportVm("item_master_report.php · response body", bytes, CsvExport.FindSources(bytes), null,
                src => CsvExport.FileName("https://x.test/item_master_report.php", src, false));
            var cv = new CsvExportWindow(m); cv.Show();
            cv.Width = cv.MinWidth; cv.Height = cv.MinHeight;
            await m.PreviewReady; await Settle(4);
            Shot(cv, $"design-csv-min-{t}");
            cv.Close();
            main.Close();
        }
    }
}
