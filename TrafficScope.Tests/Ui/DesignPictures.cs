using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using TrafficScope.ViewModels;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

/// <summary>Pictures of the Runner and Capture pages with a normal day's worth of made-up data, in both themes and at the usual and the
/// smallest window size. PNGs are written only when TS_SHOT_DIR is set.</summary>
public partial class RunnerRunUiTests
{
    static readonly (string Name, int W, int H)[] PictureSizes = [("1440", 1440, 900), ("980", 980, 600)];
    static bool NoPictures => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TS_SHOT_DIR"));

    static string FortyRows()
    {
        string[] names = ["Gauze roll 10 cm", "Syringe 5 ml", "Face mask", "Glove, medium", "Saline 0.9% 500 ml", "Cotton wool 200 g", "Bandage 7.5 cm", "Thermometer"];
        return "code,name,rate,unit\n" + string.Concat(Enumerable.Range(1, 40).Select(i => $"ITM-{1000 + i},{(names[i % 8].Contains(',') ? $"\"{names[i % 8]}\"" : names[i % 8])},{(i == 17 ? "" : (12.5 + i * 3.25).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))},{(i % 3 == 0 ? "Box" : "Each")}\n"));
    }

    void DemoApps(MainViewModel vm)
    {
        vm.Favorites.Clear(); vm.Others.Clear();
        AppItemVm App(string name, bool on, bool fav, int count) => new(name, "demo." + name, true, on, fav, _ => { }, _ => { }) { Count = count };
        vm.Favorites.Add(App("Sample Clinic", true, true, 38));
        foreach (var (n, c) in new[] { ("Google Chrome", 0), ("Firefox", 0), ("Postman", 6), ("Safari", 0), ("Order Desk Helper Service", 0), ("Terminal", 0), ("Visual Studio Code", 0) }) vm.Others.Add(App(n, n == "Postman", false, c));
        vm.SelectedSummary = "2 apps selected";   // these made-up rows are not connected to the real app list, which counts for itself
        Dispatcher.UIThread.RunJobs();
    }

    static void DemoFlows(MainViewModel vm)
    {
        (string M, string Path, int Code, int Ms, string Type)[] kinds =
        [
            ("GET", "/v2/patients?page=1&size=50", 200, 96, "application/json"), ("POST", "/v2/orders", 201, 214, "application/json"), ("GET", "/v2/orders/8841/items", 200, 71, "application/json"),
            ("PUT", "/v2/orders/8841", 500, 1310, "application/json"), ("GET", "/assets/app.4f1c.js", 304, 12, "text/javascript"), ("GET", "/v2/stock/levels?site=12&store=main", 200, 143, "application/json"),
            ("DELETE", "/v2/drafts/77", 204, 58, "application/json"), ("GET", "/v2/labels/logo.png", 200, 33, "image/png"), ("POST", "/v2/session/refresh", 401, 47, "application/json"), ("PATCH", "/v2/patients/101", 200, 118, "application/json"),
        ];
        for (var i = 1; i <= 44; i++)
        {
            var k = kinds[(i * 7) % kinds.Length];
            var host = k.Path.StartsWith("/assets") ? "cdn.example.net" : i % 6 == 0 ? "reports.example.com" : "api.example.com";
            vm.AddFlow(Samples.Make(i, i % 7 == 0 ? "Postman" : "Sample Clinic", k.M, "https://" + host + k.Path, k.Code, "application/json", k.M is "GET" or "DELETE" ? "" : "{\"order\":8841,\"site\":12,\"priority\":\"normal\",\"lines\":[{\"code\":\"ITM-1001\",\"qty\":4},{\"code\":\"ITM-1002\",\"qty\":10}]}",
                k.Type, k.Code == 500 ? "{\"error\":\"internal\",\"trace\":\"c41f\"}" : "{\"data\":[{\"id\":101,\"code\":\"ITM-1001\",\"name\":\"Gauze roll 10 cm\",\"qty\":4,\"active\":true},{\"id\":102,\"code\":\"ITM-1002\",\"name\":\"Syringe 5 ml\",\"qty\":10,\"active\":true}],\"total\":2,\"next\":null}", k.Ms + i));
        }
    }

    [AvaloniaFact]
    public async Task PicturesOfTheRunner()
    {
        if (NoPictures) return;
        foreach (var theme in new[] { "Dark", "Light" })
        {
            var sender = new FakeSender { Answer = b => CodeOf(b) switch { "ITM-1009" => FakeSender.Ok(200, """{"status":409,"message":"Item already exists"}"""), "ITM-1012" or "ITM-1021" => FakeSender.Ok(422, """{"status":422,"message":"Rate is above the allowed limit"}"""), _ => FakeSender.Ok() } };
            using var b = new Bench("https://api.example.com", false, sender);
            await b.Open(null, typeIsNumber: false);
            b.Theme(theme); await Idle();
            b.Shot($"p-runner-start-{theme}-1440");
            await b.Load(b.Csv(FortyRows(), "item-master-december.csv"));
            b.SetType("rate", "Number"); b.Key("code"); await Idle();
            async Task Both(string name, double scroll = 0)
            {
                foreach (var (n, w, h) in PictureSizes) { b.W.Width = w; b.W.Height = h; await Idle(); if (b.Shown("SetupScroll")) b.ScrollTo(scroll); await Idle(); b.Shot($"p-runner-{name}-{theme}-{n}"); }
                (b.W.Width, b.W.Height) = (1440, 900); await Idle();
            }
            await Both("loaded");
            await b.Check();
            await Both("checked"); await Both("checked-end", 5000);
            await b.Start(stopAfter: "9", test: "1"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
            await Both("test-row");
            Click(b.Find<Button>("ContinueButton")); await b.End();
            await Both("results");
            await OpenRow(b, 12); await Both("row");
        }
    }

    [AvaloniaFact]
    public async Task PicturesOfCapture()
    {
        if (NoPictures) return;
        foreach (var theme in new[] { "Dark", "Light" })
        {
            using var b = new Bench("https://api.example.com", false, new NoSender());
            await b.Open(null, typeIsNumber: false);
            b.Theme(theme);
            Click(b.W.FindControl<Button>("NavCapture")!); await Idle();
            foreach (var (n, w, h) in PictureSizes)
            {
                (b.W.Width, b.W.Height) = (w, h);
                b.Vm.ClearCommand.Execute(null); DemoApps(b.Vm); await Idle();
                b.Shot($"p-capture-empty-{theme}-{n}");
                DemoFlows(b.Vm); await Idle(10); DemoApps(b.Vm); await Idle();
                b.Shot($"p-capture-list-{theme}-{n}");
                b.Vm.SelectedFlow = b.Vm.Flows[2];
                for (var i = 0; i < 400 && b.Vm.InspectorLoading; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
                await Idle(10); DemoApps(b.Vm); await Idle();
                b.Shot($"p-capture-{theme}-{n}");
                b.W.FindControl<TabControl>("Inspector")!.SelectedIndex = 1; await Idle(); DemoApps(b.Vm); b.Shot($"p-capture-headers-{theme}-{n}");
                b.W.FindControl<TabControl>("Inspector")!.SelectedIndex = 0;
            }
        }
    }
}
