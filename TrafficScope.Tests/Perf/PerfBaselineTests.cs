using System.Diagnostics;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.Tests.Ui;
using TrafficScope.ViewModels;
using Xunit.Abstractions;

namespace TrafficScope.Tests.Perf;

/// <summary>Runs on its own (no other test in parallel) so timings and GC.GetTotalMemory are not skewed.</summary>
[CollectionDefinition("Perf", DisableParallelization = true)]
public sealed class PerfCollection { }

/// <summary>
/// Performance baseline. Each measurement is printed (test output, and appended to the file named by TS_PERF_OUT
/// when set). Upper bounds are deliberately generous (about 10x the measured baseline on an Apple Silicon Mac,
/// Debug build) so the tests catch large regressions without being flaky.
/// </summary>
[Collection("Perf")]
[Trait("Category", "Perf")]
public class PerfBaselineTests
{
    const int FlowCount = 20_000;
    readonly ITestOutputHelper _out;
    public PerfBaselineTests(ITestOutputHelper output) => _out = output;

    void Report(string name, double value, string unit)
    {
        var line = $"PERF {name} = {value:0.###} {unit}";
        _out.WriteLine(line);
        var file = Environment.GetEnvironmentVariable("TS_PERF_OUT");
        if (!string.IsNullOrEmpty(file)) File.AppendAllText(file, line + Environment.NewLine);
    }

    static readonly string[] Apps = { "SampleClinic", "Google Chrome", "Slack", "Postman", "Lab Portal" };
    static readonly string[] Methods = { "GET", "GET", "GET", "POST", "PUT", "DELETE", "PATCH" };

    /// <summary>Synthetic but realistic flows: headers, a small JSON request and a ~1.5 KB JSON response.</summary>
    static Flow MakeFlow(int i)
    {
        var method = Methods[i % Methods.Length];
        var kind = (i % 5) switch { 0 => "orders", 1 => "patients", 2 => "invoices", 3 => "labs", _ => "items" };
        var host = i % 3 == 0 ? "api.example.com" : "prod.example-clinic.test";
        var url = $"https://{host}/v2/{kind}/{i}?page={i % 50}&size=20";
        int status = i % 50 == 7 ? 404 : i % 50 == 13 ? 500 : i % 10 == 3 ? 201 : 200;
        var f = new Flow
        {
            Id = i, AppName = Apps[i % Apps.Length], Method = method, Url = url, Host = host, Path = $"/v2/{kind}/{i}?page={i % 50}&size=20",
            StatusCode = status, StatusDescription = status == 200 ? "OK" : "", Duration = TimeSpan.FromMilliseconds(20 + i % 1500),
        };
        f.RequestHeaders.Add(new("Host", host));
        f.RequestHeaders.Add(new("Content-Type", "application/json"));
        f.RequestHeaders.Add(new("Authorization", "Bearer " + Samples.Jwt));
        f.RequestHeaders.Add(new("Cookie", "sid=a81f3c; theme=dark"));
        f.RequestHeaders.Add(new("User-Agent", "SampleClinic/1.25"));
        f.ResponseHeaders.Add(new("Content-Type", "application/json; charset=utf-8"));
        f.ResponseHeaders.Add(new("Set-Cookie", "sid=a81f3c; Path=/; HttpOnly; Secure"));
        f.ResponseHeaders.Add(new("Cache-Control", "no-store"));
        if (method != "GET")
            f.RequestBody = Encoding.UTF8.GetBytes($"{{\"id\":{i},\"code\":\"C{i:00000}\",\"qty\":{i % 9 + 1},\"note\":\"synthetic request body for perf baseline\"}}");
        var sb = new StringBuilder("{\"items\":[");
        for (var k = 0; k < 12; k++)
        {
            if (k > 0) sb.Append(',');
            sb.Append($"{{\"id\":{i * 100 + k},\"name\":\"Item {k} of flow {i}\",\"price\":{k * 3.25:0.00},\"active\":true}}");
        }
        sb.Append("],\"total\":12");
        if (i % 100 == 42) sb.Append(",\"marker\":\"needle-zq7\"");   // body search hits 1 % of flows
        sb.Append('}');
        f.ResponseBody = Encoding.UTF8.GetBytes(sb.ToString());
        return f;
    }

    static (MainWindow W, MainViewModel Vm) OpenWindow()
    {
        var w = new MainWindow();
        var vm = w.ViewModel;
        vm.Ui = new FakeUi();
        w.Show();
        Dispatcher.UIThread.RunJobs();
        return (w, vm);
    }

    /// <summary>Same path as the proxy: ProxyEngine.FlowStarted posts AddFlow to the UI thread.</summary>
    static void PostAll(MainViewModel vm, IEnumerable<Flow> flows)
    {
        foreach (var f in flows) Dispatcher.UIThread.Post(() => vm.AddFlow(f));
        Dispatcher.UIThread.RunJobs();
    }

    double Time(string name, Action a, double maxMs)
    {
        var sw = Stopwatch.StartNew();
        a();
        Dispatcher.UIThread.RunJobs();
        sw.Stop();
        Report(name, sw.Elapsed.TotalMilliseconds, "ms");
        Assert.True(sw.Elapsed.TotalMilliseconds < maxMs, $"{name} took {sw.Elapsed.TotalMilliseconds:0} ms (limit {maxMs} ms)");
        return sw.Elapsed.TotalMilliseconds;
    }

    [AvaloniaFact]
    public void MainViewModel_add_filter_select()
    {
        var flows = Enumerable.Range(1, FlowCount).Select(MakeFlow).ToList();
        var (w, vm) = OpenWindow();
        try
        {
            // 1) Up to the cap (MaxFlows = 5000). The first flow is auto-selected, exactly as in the app.
            var cap = MainViewModel.MaxFlows;
            var fill = Stopwatch.StartNew();
            for (var chunk = 0; chunk < cap / 1000; chunk++)
            {
                var sw = Stopwatch.StartNew();
                PostAll(vm, flows.Skip(chunk * 1000).Take(1000));
                Report($"  add flows {chunk * 1000 + 1}-{chunk * 1000 + 1000}", sw.Elapsed.TotalMilliseconds, "ms");
            }
            fill.Stop();
            Report($"add first {cap} flows (posted like the proxy, window shown)", fill.Elapsed.TotalMilliseconds, "ms");
            Assert.True(fill.Elapsed.TotalMilliseconds < 15_000, $"adding {cap} flows took {fill.Elapsed.TotalMilliseconds:0} ms");

            // 2) Beyond the cap while the OLDEST row is selected (the default: nobody clicked a row). Each new flow drops the
            //    selected row, the grid moves the selection to the next-oldest row, and the inspector reloads.
            var selChanges = 0;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SelectedFlow)) selChanges++; };
            const int overflowOld = 20;
            var o1 = Stopwatch.StartNew();
            PostAll(vm, flows.Skip(cap).Take(overflowOld));
            o1.Stop();
            Report($"add {overflowOld} flows beyond the cap, oldest row selected", o1.Elapsed.TotalMilliseconds, "ms");
            Report("  per flow", o1.Elapsed.TotalMilliseconds / overflowOld, "ms");
            Report("  SelectedFlow changes", selChanges, "times");

            // 3) Beyond the cap with the NEWEST row selected: the rest of the 20,000. The newest row is selected again before
            //    every chunk of 1000 so the selected row is never the one dropped (that is case 2, measured above).
            var addChanges = 0;
            var rest = flows.Skip(cap + overflowOld).ToList();
            double o2 = 0;
            for (var chunk = 0; chunk * 1000 < rest.Count; chunk++)
            {
                vm.SelectedFlow = vm.Flows[^1];
                Dispatcher.UIThread.RunJobs();
                selChanges = 0;
                var sw = Stopwatch.StartNew();
                PostAll(vm, rest.Skip(chunk * 1000).Take(1000));
                o2 += sw.Elapsed.TotalMilliseconds;
                addChanges += selChanges;
                Report($"  add flows +{chunk * 1000 + 1}-{chunk * 1000 + 1000} beyond cap, newest selected", sw.Elapsed.TotalMilliseconds, "ms");
            }
            Report($"add {rest.Count} flows beyond the cap, newest row selected", o2, "ms");
            Report("  per flow", o2 * 1000 / rest.Count, "us");
            Report("  SelectedFlow changes caused by adding", addChanges, "times");
            Report($"add {FlowCount} flows in total (sum of the three cases)", fill.Elapsed.TotalMilliseconds + o1.Elapsed.TotalMilliseconds + o2, "ms");
            Assert.True(o1.Elapsed.TotalMilliseconds < 45_000, $"overflow with oldest selected took {o1.Elapsed.TotalMilliseconds:0} ms");
            Assert.True(o2 < 70_000, $"adding {rest.Count} flows beyond the cap took {o2:0} ms");
            Assert.Equal(MainViewModel.MaxFlows, vm.Flows.Count);   // cap keeps the latest 5000
            Report("flows kept (MaxFlows cap)", vm.Flows.Count, "rows");

            Time("search URL substring '/orders/'", () => vm.FilterText = "/orders/", 2_500);
            Report("  rows matching", vm.Flows.Count, "rows");
            Time("search clear", () => vm.FilterText = "", 2_500);
            Time("search body substring 'needle-zq7'", () => vm.FilterText = "needle-zq7", 2_500);
            Report("  rows matching", vm.Flows.Count, "rows");
            Assert.Equal(MainViewModel.MaxFlows / 100, vm.Flows.Count);
            Time("search clear", () => vm.FilterText = "", 2_500);
            Time("search body miss 'nomatch-xyzzy' (scans every body)", () => vm.FilterText = "nomatch-xyzzy", 2_500);
            Report("  rows matching", vm.Flows.Count, "rows");
            Time("search status '404'", () => vm.FilterText = "404", 2_500);
            Report("  rows matching", vm.Flows.Count, "rows");
            Time("search app name 'Slack'", () => vm.FilterText = "Slack", 2_500);
            Report("  rows matching", vm.Flows.Count, "rows");
            Time("search clear", () => vm.FilterText = "", 2_500);

            Time("app filter (Search apps box) 'Chrome'", () => vm.AppSearch = "Chrome", 2_500);
            Report("  apps listed", vm.Favorites.Count + vm.Others.Count, "apps");
            Time("app filter clear", () => vm.AppSearch = "", 2_500);

            Time("Errors chip", () => vm.SetFilterCommand.Execute("Errors"), 2_500);
            Report("  rows matching", vm.Flows.Count, "rows");
            Time("All chip", () => vm.SetFilterCommand.Execute("All"), 2_500);

            var times = new List<double>();
            for (var k = 0; k < 20; k++)
            {
                var row = vm.Flows[(k * 251 + 17) % vm.Flows.Count];
                var sw = Stopwatch.StartNew();
                vm.SelectedFlow = row;
                Dispatcher.UIThread.RunJobs();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            Report("select a row (first)", times[0], "ms");
            Report("select a row (avg of next 19)", times.Skip(1).Average(), "ms");
            Report("select a row (max)", times.Max(), "ms");
            Assert.True(times.Max() < 2_000, $"selecting a row took {times.Max():0} ms");
        }
        finally { w.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    /// <summary>
    /// The proxy's real path (requests queued from proxy threads, handled in one job per burst) and opening a large
    /// file (one batch), both with the oldest row selected, which is the default when nobody clicked a row.
    /// </summary>
    [AvaloniaFact]
    public void MainViewModel_proxy_queue_and_large_batches()
    {
        var flows = Enumerable.Range(1, 32_000).Select(MakeFlow).ToList();
        var (w, vm) = OpenWindow();
        try
        {
            var cap = MainViewModel.MaxFlows;
            var sw = Stopwatch.StartNew();
            vm.AddFlows(flows.Take(cap).ToList());
            Dispatcher.UIThread.RunJobs();
            Report($"AddFlows {cap} at once into an empty list", sw.Elapsed.TotalMilliseconds, "ms");
            Assert.Equal(cap, vm.Flows.Count);

            var selChanges = 0;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SelectedFlow)) selChanges++; };
            vm.SelectedFlow = vm.Flows[0];
            Dispatcher.UIThread.RunJobs();
            selChanges = 0;
            sw.Restart();
            for (var burst = 0; burst < 20; burst++)
            {
                foreach (var f in flows.Skip(cap + burst * 50).Take(50)) vm.QueueFromEngine(f, started: true);
                Dispatcher.UIThread.RunJobs();
            }
            sw.Stop();
            Report("proxy queue: 1000 flows beyond the cap in bursts of 50, oldest row selected", sw.Elapsed.TotalMilliseconds, "ms");
            Report("  per flow", sw.Elapsed.TotalMilliseconds * 1000 / 1000, "us");
            Report("  SelectedFlow changes", selChanges, "times");
            Assert.Equal(vm.Flows[0], vm.SelectedFlow);     // the selection still follows the oldest row
            Assert.True(sw.Elapsed.TotalMilliseconds < 20_000, $"1000 queued flows took {sw.Elapsed.TotalMilliseconds:0} ms");

            vm.SelectedFlow = vm.Flows[^1];
            Dispatcher.UIThread.RunJobs();
            sw.Restart();
            foreach (var f in flows.Skip(cap + 1000).Take(1000)) vm.QueueFromEngine(f, started: true);
            Dispatcher.UIThread.RunJobs();
            Report("proxy queue: 1000 flows beyond the cap in one burst, newest row selected", sw.Elapsed.TotalMilliseconds, "ms");

            vm.SelectedFlow = vm.Flows[0];
            Dispatcher.UIThread.RunJobs();
            selChanges = 0;
            var big = flows.Skip(cap + 2000).Take(20_000).ToList();
            sw.Restart();
            vm.AddFlows(big);
            Dispatcher.UIThread.RunJobs();
            sw.Stop();
            Report("AddFlows 20,000 at once into a full list (opening a large file), oldest row selected", sw.Elapsed.TotalMilliseconds, "ms");
            Report("  SelectedFlow changes", selChanges, "times");
            Assert.Equal(cap, vm.Flows.Count);
            Assert.Equal(big[^cap].Id, vm.Flows[0].Id);
            Assert.True(sw.Elapsed.TotalMilliseconds < 20_000, $"20,000 at once took {sw.Elapsed.TotalMilliseconds:0} ms");

            // Re-selecting the same few requests (arrow keys up and down).
            var times = new List<double>();
            for (var k = 0; k < 20; k++)
            {
                sw.Restart();
                vm.SelectedFlow = vm.Flows[100 + k % 2];
                Dispatcher.UIThread.RunJobs();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            Report("select between two neighbouring rows (avg of 20)", times.Average(), "ms");
            Assert.True(times.Max() < 2_000, $"selecting took {times.Max():0} ms");
        }
        finally { w.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    [AvaloniaFact]
    public void MainViewModel_memory_per_1000_flows()
    {
        var (w, vm) = OpenWindow();
        try
        {
            // Warm-up: the first 1000 flows also pay one-time costs (row templates, JIT, caches).
            var warmStart = GC.GetTotalMemory(true);
            PostAll(vm, Enumerable.Range(1, 1000).Select(MakeFlow).ToList());
            var warmEnd = GC.GetTotalMemory(true);
            Report("memory: first 1000 flows incl. one-time costs", (warmEnd - warmStart) / 1024.0, "KB");

            // What the view model and the list add on top of Flow objects that already exist.
            var prebuilt = Enumerable.Range(1001, 2000).Select(MakeFlow).ToList();
            var bodyBytesPerK = prebuilt.Sum(f => (long)(f.RequestBody?.Length ?? 0) + (f.ResponseBody?.Length ?? 0)) / 2.0;
            var b1 = GC.GetTotalMemory(true);
            PostAll(vm, prebuilt);
            var b2 = GC.GetTotalMemory(true);
            var vmPerK = (b2 - b1) / 2.0;
            Report("memory: view model + list per 1000 flows (Flow objects excluded)", vmPerK / 1024, "KB");

            // Everything per 1000 flows: Flow objects, headers, bodies, view model, list. Stays within the 5000 cap.
            prebuilt = null!;
            var b3 = GC.GetTotalMemory(true);
            PostAll(vm, Enumerable.Range(3001, 2000).Select(MakeFlow).ToList());
            var b4 = GC.GetTotalMemory(true);
            var allPerK = (b4 - b3) / 2.0;
            Report("memory: per 1000 flows incl. Flow objects, headers and bodies", allPerK / 1024, "KB");
            Report("  of which raw body bytes", bodyBytesPerK / 1024, "KB");
            Assert.Equal(MainViewModel.MaxFlows, vm.Flows.Count);
            Assert.True(vmPerK < 15L * 1024 * 1024, $"{vmPerK / 1024:0} KB per 1000 flows (view model + list)");
            Assert.True(allPerK < 65L * 1024 * 1024, $"{allPerK / 1024:0} KB per 1000 flows (all)");
        }
        finally { w.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    // ───────────── Runner ─────────────

    sealed class FixedClock : IClock
    {
        public DateTime UtcNow { get; set; } = new(2026, 12, 1, 10, 20, 30, DateTimeKind.Utc);
        public Task Delay(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;
    }

    static RequestItem ItemRequest() => new()
    {
        Name = "Create item",
        Method = "POST",
        Url = "{{baseUrl}}/items/{{code}}",
        Headers = { new KeyValueItem("X-Site", "{{site}}") },
        Body = new RequestBody { Mode = BodyMode.Raw, Raw = """{"code":"{{code}}","qty":{{qty}},"name":"{{name}}","email":"{{email}}"}""", Language = "json" },
    };

    static byte[] Csv(int rows, int padTo = 0)
    {
        var sb = new StringBuilder("code,qty,name,email,site,description\n");
        for (var i = 1; i <= rows; i++)
        {
            var line = $"C{i:000000},{i % 9 + 1}.50,\"Name {i}, Jr\",user{i}@example.test,{i % 12 + 1},";
            var desc = $"row {i} description";
            if (padTo > line.Length + desc.Length + 1) desc = desc.PadRight(padTo - line.Length - 1, 'x');
            sb.Append(line).Append(desc).Append('\n');
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    [Fact]
    public void Runner_preflight_10000_rows()
    {
        var r = ItemRequest();
        var coll = new RunCollection { Name = "C", Items = { r } };
        var data = DataFileReader.Read(Csv(10_000), "rows.csv");
        Assert.Empty(data.Errors);
        var plan = new RunPlan
        {
            Collection = coll,
            RequestId = r.Id,
            Environment = new RunEnvironment { Name = "Test", Variables = { new Variable("baseUrl", "https://api.shop.test", VarType.Text) } },
            DataFile = data,
        };
        plan.Mapping.Add(new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number });
        var preflight = new Preflight(new RequestPreparer(new InMemorySecretStore(), new FixedClock()), null);
        preflight.Check(plan);   // warm-up (JIT)

        var sw = Stopwatch.StartNew();
        var rep = preflight.Check(plan);
        sw.Stop();
        Report("Runner Preflight.Check 10,000 rows", sw.Elapsed.TotalMilliseconds, "ms");
        Report("  ready rows", rep.ReadyCount, "rows");
        Assert.Empty(rep.PlanErrors);
        Assert.Equal(10_000, rep.ReadyCount);
        Assert.True(sw.Elapsed.TotalMilliseconds < 15_000, $"preflight took {sw.Elapsed.TotalMilliseconds:0} ms");
    }

    [Fact]
    public void Runner_DataFileReader_20MB_csv()
    {
        const int rows = 90_000;   // under DataFileReader.MaxRows (100,000)
        var bytes = Csv(rows, padTo: (int)(20L * 1024 * 1024 / rows) + 1);
        Assert.True(bytes.Length >= 20L * 1024 * 1024);
        var path = Path.Combine(Path.GetTempPath(), "ts-perf-" + Guid.NewGuid().ToString("N")[..8] + ".csv");
        File.WriteAllBytes(path, bytes);
        try
        {
            DataFileReader.Read(Csv(100), "warm.csv");   // warm-up (JIT)
            var sw = Stopwatch.StartNew();
            var file = DataFileReader.Read(path);
            sw.Stop();
            Report($"Runner DataFileReader.Read {bytes.Length / (1024.0 * 1024):0.0} MB CSV ({rows} rows) from disk", sw.Elapsed.TotalMilliseconds, "ms");
            Assert.Empty(file.Errors);
            Assert.Equal(rows, file.Rows.Count);
            Assert.True(sw.Elapsed.TotalMilliseconds < 15_000, $"reading took {sw.Elapsed.TotalMilliseconds:0} ms");
        }
        finally { File.Delete(path); }
    }
}
