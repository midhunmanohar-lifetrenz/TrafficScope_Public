using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using TrafficScope.ViewModels;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TrafficScope.Tests")]

namespace TrafficScope;

/// <summary>
/// Hidden release check: <c>TrafficScope --self-test &lt;outdir&gt;</c> (not shown in the UI or in --help).
///
/// Runs inside the real published binary, so it proves that a trimmed or otherwise size-optimised build still works:
/// Avalonia starts with the real platform; the main window and the other windows (rules, edit, compare, CSV) are
/// created and shown off-screen; settings, favourites and proxy-backup JSON are saved and loaded; a ProxyEngine on
/// a random loopback port captures an HTTP and an HTTPS request (leaf certificate from the Tapline root) sent by a
/// second copy of this binary (<c>--self-test-fetch</c>) through the explicit proxy; the flows reach the main view
/// model, the list sorts, and the inspector shows the JSON as a tree and as indented text; HAR export/import and a
/// Postman item round-trip; an app icon loads; a tiny Runner job runs end to end against a local listener (Postman
/// import, collection store, CSV, preflight, dry run, send, journal, export, ledger); and the Collections, Runner and Run
/// history pages open, take a captured request into a collection, run it with a data file, resend an edited row and show
/// the run in the history, all through the view models the buttons use.
///
/// Everything lives in a fresh data folder under &lt;outdir&gt; (TS_DATA_DIR): the system proxy, the Keychain and the
/// trusted certificates are never changed, and the root certificate it makes is never installed. Writes
/// &lt;outdir&gt;/selftest-result.json and exits 0 when every check passed, 1 when one failed, 2 when it timed out.
/// </summary>
static class SelfTest
{
    public const string Flag = "--self-test";
    public const string FetchFlag = "--self-test-fetch";
    static readonly List<(string Name, bool Ok, string Detail, long Ms)> Results = new();
    static string _outDir = "";

    public static int Run(string[] args)
    {
        _outDir = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "tapline-selftest"));
        Directory.CreateDirectory(_outDir);
        var dataDir = Path.Combine(_outDir, "data-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dataDir);
        // Must be set before anything reads FavoritesStore.DataDir: isolated folder, fixed key password, no Keychain.
        Environment.SetEnvironmentVariable("TS_DATA_DIR", dataDir);
        IsolateFromTheSystem();

        // A hang must not block a release job forever.
        var watchdog = new Thread(() => { Thread.Sleep(TimeSpan.FromMinutes(3)); Record("finished in time", false, "timed out after 3 minutes"); WriteResult(); Environment.Exit(2); })
            { IsBackground = true };
        watchdog.Start();

        int exit = 1;
        try
        {
            Program.BuildAvaloniaApp().Start((_, _) =>
            {
                var cts = new CancellationTokenSource();
                Dispatcher.UIThread.Post(async () =>
                {
                    try { await RunAllAsync(dataDir); }
                    catch (Exception ex) { Record("self-test", false, ex.ToString()); }
                    finally { cts.Cancel(); }
                });
                Dispatcher.UIThread.MainLoop(cts.Token);
            }, args);
        }
        catch (Exception ex) { Record("avalonia start", false, ex.ToString()); }
        exit = Results.Count > 0 && Results.All(r => r.Ok) ? 0 : 1;
        WriteResult();
        try { Directory.Delete(dataDir, true); } catch { }
        Console.WriteLine(exit == 0 ? $"SELF-TEST PASSED ({Results.Count} checks)" : "SELF-TEST FAILED");
        foreach (var r in Results.Where(r => !r.Ok)) Console.WriteLine($"  FAILED {r.Name}: {r.Detail}");
        return exit;
    }

    /// <summary>The same fakes the UI tests use: nothing outside the data folder is changed and no prompt is shown.</summary>
    static void IsolateFromTheSystem()
    {
        MainViewModel.DetectLeftoverProxy = () => (false, "");
        MainViewModel.RestoreProxy = () => (false, "not in the self-test");
        MainViewModel.CanRestoreSilently = () => false;
        MainViewModel.RestoreProxySilently = () => (false, "not in the self-test");
        MainViewModel.ProxyPointsHere = _ => false;
        MainViewModel.HasEarlierProxy = () => false;
        MainViewModel.ForgetEarlierProxy = () => { };
        RulesVm.CheckPermission = () => false;
        RunnerHost.Create = () => new RunnerHost(FavoritesStore.DataDir, new InMemorySecretStore());   // no Keychain
        string? key = null;
        PostmanSetup.GetKey = () => key;
        PostmanSetup.SetKey = k => { key = k; return true; };
        PostmanSetup.DeleteKey = () => key = null;
    }

    static void Record(string name, bool ok, string detail = "", long ms = 0)
    {
        lock (Results) Results.Add((name, ok, detail, ms));
    }

    static async Task Check(string name, Func<Task> body)
    {
        var sw = Stopwatch.StartNew();
        try { await body(); Record(name, true, "", sw.ElapsedMilliseconds); }
        catch (Exception ex) { Record(name, false, ex.GetType().Name + ": " + ex.Message, sw.ElapsedMilliseconds); }
    }

    static void Ensure(bool condition, string what) { if (!condition) throw new InvalidOperationException(what); }

    static void WriteResult()
    {
        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                List<(string Name, bool Ok, string Detail, long Ms)> copy;
                lock (Results) copy = Results.ToList();
                w.WriteBoolean("passed", copy.Count > 0 && copy.All(r => r.Ok));
                w.WriteString("version", AppInfo.Version);
                w.WriteString("os", System.Runtime.InteropServices.RuntimeInformation.OSDescription);
                w.WriteString("arch", System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString());
                w.WriteString("binary", Environment.ProcessPath);
                w.WriteBoolean("runtimeCodeIsDynamic", System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported);
                w.WriteStartArray("checks");
                foreach (var r in copy)
                {
                    w.WriteStartObject();
                    w.WriteString("name", r.Name); w.WriteBoolean("ok", r.Ok); w.WriteNumber("ms", r.Ms);
                    if (r.Detail.Length > 0) w.WriteString("detail", r.Detail);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            File.WriteAllBytes(Path.Combine(_outDir, "selftest-result.json"), ms.ToArray());
        }
        catch (Exception ex) { Console.Error.WriteLine("Could not write the result file: " + ex.Message); }
    }

    static async Task RunAllAsync(string dataDir)
    {
        await Check("settings JSON round-trip", () =>
        {
            var store = new SettingsStore(dataDir);
            var s = new AppSettings { Theme = "Dark", DelayMs = 25, DecryptOnlyHosts = { "*.example.com" }, AutoStopWhenIdle = true, AutoStopMinutes = 7 };
            s.Mocks.Add(new MockRule { Name = "mock", UrlContains = "/m", Body = "{\"a\":1}" });
            s.Breakpoints.Add(new BreakpointRule());
            s.Maps.Add(new MapRule());
            Ensure(store.Save(s) is null, "settings.json could not be written");
            var back = store.Load();
            Ensure(back.Theme == "Dark" && back.DelayMs == 25 && back.AutoStopWhenIdle && back.AutoStopMinutes == 7, "scalar settings lost");
            Ensure(back.DecryptOnlyHosts.SequenceEqual(s.DecryptOnlyHosts), "host list lost");
            Ensure(back.Mocks.Count == 1 && back.Mocks[0].Body == "{\"a\":1}" && back.Mocks[0].Id == s.Mocks[0].Id, "mock rule lost");
            Ensure(back.Breakpoints.Count == 1 && back.Maps.Count == 1, "breakpoint or map lost");
            Ensure(File.ReadAllText(Path.Combine(dataDir, "settings.json")).Contains("\n  \"Theme\": \"Dark\""), "settings.json is not the expected indented PascalCase JSON");
            return Task.CompletedTask;
        });

        await Check("favourites JSON round-trip", () =>
        {
            var fav = new FavoritesStore();
            Ensure(fav.Save(new[] { new AppEntry("Curl", "/usr/bin/curl"), new AppEntry("Chrome", "/Applications/Google Chrome.app") }) is null, "favorites.json could not be written");
            var back = fav.Load();
            Ensure(back.Count == 2 && back[1].Name == "Chrome" && back[1].Key == "/Applications/Google Chrome.app", "favourites lost");
            return Task.CompletedTask;
        });

        await Check("proxy backup JSON round-trip", () =>
        {
            var list = new List<SystemProxy.MacProxy> { new("Wi-Fi", false, "proxy.corp", "8080"), new("Wi-Fi", true, "proxy.corp", "8443") };
            var back = SystemProxy.ParseMacBackupJson(SystemProxy.MacBackupJson(list));
            Ensure(back.SequenceEqual(list), "mac proxy backup changed");
            var (e, srv) = SystemProxy.ParseWindowsBackupJson(SystemProxy.WindowsBackupJson(1, "corp:3128"));
            Ensure(e is int n && n == 1 && (string?)srv == "corp:3128", "windows proxy backup changed");
            return Task.CompletedTask;
        });

        // ---------- the real window, the real proxy engine, the inspector ----------
        MainWindow? window = null;
        await Check("main window loads and shows", async () =>
        {
            window = new MainWindow
            {
                ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
                WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.Manual, Position = new PixelPoint(-30000, -30000),
            };
            window.Show();
            await Task.Delay(300);
            Ensure(window.FindControl<DataGrid>("FlowGrid") != null, "flow grid not found");
            Ensure(window.ViewModel.Flows.Count == 0, "unexpected flows");
        });
        if (window == null) return;
        var vm = window.ViewModel;
        await Check("text is shown in the Inter typeface that comes with the app", () => { InterIsShown(window); return Task.CompletedTask; });

        using var engine = new ProxyEngine(dataDir);
        using var http = new LocalHttp();
        await Check("proxy captures an HTTP request (explicit proxy)", async () =>
        {
            engine.FlowStarted += f => vm.QueueFromEngine(f, started: true);
            engine.FlowUpdated += f => vm.QueueFromEngine(f, started: false);
            engine.Start();
            Ensure(engine.Port > 0, "engine did not start");
            // The proxy records only the selected apps and never this process (it holds both ends of the connection),
            // so the request comes from a second copy of this binary.
            engine.BeginCapture(new[] { Environment.ProcessPath! });
            var (code, _, text) = await FetchViaChildAsync(engine.Port, "POST", $"http://127.0.0.1:{http.Port}/api/orders?x=1", "{\"order\":42,\"items\":[1,2]}");
            Ensure(code == 200 && text.Contains("\"ok\":true"), $"request through the proxy failed: {code} {text}");
            await WaitFor(() => vm.Flows.Any(f => f.Flow.Path.StartsWith("/api/orders") && f.Flow.ResponseBody != null), "flow in the list");
        });

        await Check("inspector formats JSON", async () =>
        {
            var row = vm.Flows.First(f => f.Flow.Path.StartsWith("/api/orders"));
            Ensure(row.Flow.Method == "POST" && row.Flow.StatusCode == 200, "wrong method or status");
            vm.SelectedFlow = row;
            await WaitFor(() => !vm.InspectorLoading && vm.ResponseIsJson, "inspector JSON tree");
            Ensure(vm.ResponseTree.Count > 0, "empty JSON tree");
            vm.ToggleTreeCommand.Execute(null);
            await WaitFor(() => vm.ResponseBodyText.Contains("\n  \"ok\": true"), "indented response text");
            vm.ToggleTreeCommand.Execute(null);
            Ensure(Formatting.BodyText("application/json", Encoding.UTF8.GetBytes("{\"a\":[1]}")) == "{\n  \"a\": [\n    1\n  ]\n}", "Formatting.BodyText changed");
            var jwt = JwtDecoder.TryDecode("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ1c2VyLTEiLCJleHAiOjQxMDI0NDQ4MDB9.c2ln");
            Ensure(jwt != null && jwt.PayloadJson.Contains("\"sub\": \"user-1\""), "JWT not decoded");
        });

        await Check("proxy intercepts HTTPS with a Tapline leaf certificate", async () =>
        {
            using var tls = new LocalTls();
            var (_, issuer, _) = await FetchViaChildAsync(engine.Port, "GET", $"https://localhost:{tls.Port}/secure", null);
            Ensure(issuer.Contains(CertificateService.RootName), "client did not get a leaf certificate from the Tapline root (got: " + (issuer.Length > 0 ? issuer : "none") + ")");
            await WaitFor(() => vm.Flows.Any(f => f.Flow.Url.StartsWith("https://localhost:" + tls.Port)), "HTTPS flow in the list");
        });

        await Check("HAR export and import round-trip", () =>
        {
            var flows = vm.Flows.Select(f => f.Flow).Where(f => !f.IsTunnel).ToList();
            long id = 1000;
            var har = HarExporter.Build(flows, mask: false);
            var back = HarImporter.Parse(har, () => ++id);
            Ensure(back.Count == flows.Count, $"HAR has {back.Count} flows, expected {flows.Count}");
            var a = flows.First(f => f.Path.StartsWith("/api/orders"));
            var b = back.First(f => f.Url == a.Url);
            Ensure(b.Method == a.Method && b.StatusCode == a.StatusCode, "method or status lost");
            Ensure(b.RequestBody != null && b.RequestBody.AsSpan().SequenceEqual(a.RequestBody), "request body lost");
            Ensure(b.ResponseBody != null && b.ResponseBody.AsSpan().SequenceEqual(a.ResponseBody), "response body lost");
            var masked = HarExporter.Build(new[] { a }, mask: true);
            Ensure(JsonDocument.Parse(masked).RootElement.GetProperty("log").GetProperty("entries").GetArrayLength() == 1, "masked HAR broken");
            var item = PostmanClient.BuildItem(a, mask: false).ToJsonString();
            Ensure(item.Contains("/api/orders") && item.Contains("\"POST\""), "Postman item broken");
            return Task.CompletedTask;
        });
        engine.EndCapture();
        engine.Stop();

        await Check("flow list sorts by a column", async () =>
        {
            var grid = window.FindControl<DataGrid>("FlowGrid")!;
            var col = grid.Columns[0];   // "#": sorting goes through the DataGrid's property-path reflection on FlowVm
            col.Sort(System.ComponentModel.ListSortDirection.Descending);
            await Task.Delay(100);
            Ensure(grid.CollectionView != null && grid.CollectionView.SortDescriptions.Count == 1, "column did not sort");
            var first = grid.CollectionView!.Cast<FlowVm>().First();
            Ensure(first.Flow.Id == vm.Flows.Max(f => f.Flow.Id), "rows are not in descending # order");
            col.ClearSort();
        });

        await Check("other windows load (rules, edit, compare, CSV)", async () =>
        {
            var flows = vm.Flows.Select(f => f.Flow).ToList();
            var json = flows.First(f => f.Path.StartsWith("/api/orders"));
            var sources = CsvExport.FindSources(Encoding.UTF8.GetBytes("{\"items\":[{\"a\":1,\"b\":\"x\"},{\"a\":2,\"b\":\"y\"}]}"));
            Ensure(sources.Count > 0, "no CSV source found");
            var windows = new Window[]
            {
                new RulesWindow(new RulesVm(new AppSettings(), 0)),
                new EditWindow(new EditModel { Mode = EditMode.Compose, Title = "Compose", Url = json.Url, Body = "{}" }),
                new CompareWindow(json, flows.Last()),
                new CsvExportWindow(new CsvExportVm("self-test", Encoding.UTF8.GetBytes("{\"items\":[{\"a\":1}]}"), sources, null, s => "items.csv")),
            };
            foreach (var w in windows)
            {
                w.ShowActivated = false; w.ShowInTaskbar = false; w.Opacity = 0;
                w.WindowStartupLocation = WindowStartupLocation.Manual; w.Position = new PixelPoint(-30000, -30000);
                w.Show();
            }
            await Task.Delay(400);
            foreach (var w in windows) w.Close();
            await Task.Delay(100);
        });

        await Check("app icon loads", async () =>
        {
            string? key = OperatingSystem.IsWindows() ? Environment.ProcessPath
                : new[] { "/System/Applications/Calculator.app", "/Applications/Safari.app" }.FirstOrDefault(Directory.Exists);
            if (key == null) return;   // nothing known to read on this machine
            Ensure(await AppIcons.GetAsync(key) is { PixelSize.Width: > 0 }, "no icon for " + key);
        });

        await Check("runner job end to end", () => RunnerJobAsync(dataDir));
        await Check("runner pages: collection, run, resend, history", () => RunnerPagesAsync(window, http, dataDir));

        await Check("main window closes", async () =>
        {
            window.Close();
            await Task.Delay(100);
        });
    }

    /// <summary>Runs <c>TrafficScope --self-test-fetch</c> and returns its status code, server certificate issuer and body.</summary>
    static async Task<(int Code, string Issuer, string Body)> FetchViaChildAsync(int proxyPort, string method, string url, string? body)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { FetchFlag, $"http://127.0.0.1:{proxyPort}", method, url, body ?? "-" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start the client process");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new TimeoutException("client process did not finish"); }
        var lines = (await outTask).Split('\n', 3);
        if (p.ExitCode != 0 || lines.Length < 3) throw new InvalidOperationException($"client process failed ({p.ExitCode}): {await errTask}");
        return (int.Parse(lines[0].Trim()), lines[1].Trim(), lines[2]);
    }

    /// <summary>
    /// Child side of the proxy checks: <c>--self-test-fetch &lt;proxy&gt; &lt;method&gt; &lt;url&gt; &lt;body|-&gt;</c>. Sends one request
    /// through the given explicit proxy and prints the status code (0 = no answer), the server certificate's issuer
    /// (empty for http) and the response body, one per line. Any server certificate is accepted: the parent checks it.
    /// </summary>
    public static int Fetch(string[] args)
    {
        if (args.Length < 5) { Console.Error.WriteLine("usage: --self-test-fetch <proxy> <method> <url> <body|->"); return 64; }
        string issuer = "";
        using var client = new HttpClient(new HttpClientHandler
        {
            Proxy = new WebProxy(args[1]) { BypassProxyOnLocal = false }, UseProxy = true,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => { issuer = cert?.Issuer ?? ""; return true; },
        }) { Timeout = TimeSpan.FromSeconds(30) };
        var req = new HttpRequestMessage(new HttpMethod(args[2]), args[3]);
        if (args[4] != "-") req.Content = new StringContent(args[4], Encoding.UTF8, "application/json");
        int code = 0; string text = "";
        try
        {
            using var resp = client.Send(req);
            code = (int)resp.StatusCode;
            text = new StreamReader(resp.Content.ReadAsStream()).ReadToEnd();
        }
        catch (Exception ex) { text = ex.GetType().Name + ": " + ex.Message; }
        Console.Out.Write($"{code}\n{issuer}\n{text}");
        return 0;
    }

    static async Task WaitFor(Func<bool> condition, string what, int ms = 20000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("timed out waiting for: " + what);
            await Task.Delay(25);
        }
    }

    /// <summary>What the visible labels are really drawn with: when the typeface is missing in a trimmed build, another one is used without an error.</summary>
    internal static void InterIsShown(Window window)
    {
        var fonts = Avalonia.Media.FontManager.Current;
        var labels = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text is { Length: > 0 } && t.FontFamily.Name != "Menlo").ToList();
        Ensure(labels.Count > 5, $"only {labels.Count} labels");
        foreach (var t in labels) Inter(new Avalonia.Media.Typeface(t.FontFamily, t.FontStyle, t.FontWeight), t.Text!);
        foreach (var w in new[] { Avalonia.Media.FontWeight.Normal, Avalonia.Media.FontWeight.SemiBold })
            Inter(new Avalonia.Media.Typeface(window.FontFamily, Avalonia.Media.FontStyle.Normal, w), "sample");

        // the heavier cuts call themselves "Inter Medium" and "Inter SemiBold"
        void Inter(Avalonia.Media.Typeface asked, string text)
        {
            var found = fonts.TryGetGlyphTypeface(asked, out var used);
            Ensure(found && (used!.FamilyName == "Inter" || used.FamilyName.StartsWith("Inter ", StringComparison.Ordinal)) && used.Weight == asked.Weight,
                $"\"{text}\" asks for Inter {asked.Weight} and is drawn with {(found ? $"{used!.FamilyName} {used.Weight}" : "no typeface")}");
        }
    }

    // ---------- Runner ----------
    const string Collection = """
    { "info": { "_postman_id": "1b6f0a52-0000-4000-8000-0000000000aa", "name": "Self-test items",
                "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
      "item": [ { "name": "Create item", "request": { "method": "POST",
          "header": [ { "key": "Content-Type", "value": "application/json" } ],
          "body": { "mode": "raw", "raw": "{\"itemCode\":\"{{code}}\",\"itemName\":\"{{name}}\",\"qty\":{{qty}}}", "options": { "raw": { "language": "json" } } },
          "url": { "raw": "{{baseUrl}}/api/items", "host": ["{{baseUrl}}"], "path": ["api", "items"] } } } ] }
    """;

    static async Task RunnerJobAsync(string dataDir)
    {
        using var server = new LocalHttp(body => body.Contains("\"B2\"")
            ? (400, """{"head":{"StatusValue":400,"StatusMessage":"bad item"}}""")
            : (200, """{"head":{"StatusValue":200,"StatusMessage":"OK"},"data":{"id":"srv-1"}}"""));
        var dir = Path.Combine(dataDir, "runner");
        Directory.CreateDirectory(dir);
        var secrets = new InMemorySecretStore();
        var svc = new RunnerServices
        {
            Sender = new HttpSender(), Secrets = secrets, Clock = SystemClock.Instance,
            Store = new RunStore(dir), Ledger = RunLedger.ForDataDir(dir), AppVersion = AppInfo.Version, Machine = "self-test",
        };

        var imp = PostmanCollectionFormat.Import(Collection);
        Ensure(imp.Ok, "Postman import: " + imp.Error);
        var env = PostmanCollectionFormat.ImportEnvironment($$"""
            { "id": "5c1d9f00-0000-4000-8000-0000000000bb", "name": "Local", "_postman_variable_scope": "environment",
              "values": [ { "key": "baseUrl", "value": "http://127.0.0.1:{{server.Port}}", "enabled": true } ] }
            """);
        Ensure(env.Ok, "Postman environment import: " + env.Error);

        // collection store: save and load (JSON files with schema checks)
        var store = new CollectionStore(dir, secrets);
        Ensure(store.SaveCollection(imp.Collection!).Ok, "collection not saved");
        Ensure(store.SaveEnvironment(env.Environment!).Ok, "environment not saved");
        var loaded = store.LoadCollection(imp.Collection!.Id);
        Ensure(loaded.Ok && RunJson.Serialize(loaded.Value!) == RunJson.Serialize(imp.Collection), "collection changed on save/load");
        Ensure(store.LoadEnvironment(env.Environment!.Id).Ok, "environment not loaded");
        var exported = PostmanCollectionFormat.Export(imp.Collection);
        Ensure(PostmanCollectionFormat.Import(exported).Ok, "Postman export does not import again");

        var csv = Path.Combine(dir, "items.csv");
        File.WriteAllText(csv, "code,name,qty\r\nA1,\"Widget, large\",1.50\r\nB2,Bolt,2\r\nC3,Nut,3\r\n", new UTF8Encoding(true));
        var data = DataFileReader.Read(csv);
        Ensure(data.Errors.Count == 0 && data.Rows.Count == 3 && data.Row(1)!.Get("name") == "Widget, large", "CSV not read");

        var req = imp.Collection.AllRequests().Single();
        var plan = new RunPlan
        {
            Collection = imp.Collection, RequestId = req.Id, Environment = env.Environment, DataFile = data,
            Mapping = { new ColumnMapping { Column = "qty", Variable = "qty", Type = VarType.Number, Required = true } },
            BusinessKeyColumns = ["code"],
            SuccessRule = new SuccessRule
            {
                All = { Condition.JsonEquals("$.head.StatusValue", "200") },
                ErrorMessagePath = "$.head.StatusMessage", CreatedIdPath = "$.data.id",
            },
            TestFirstRows = 0, TestFirstRowsAcknowledged = true,
            SendOptions = new SendOptions { Timeout = TimeSpan.FromSeconds(10), ConnectTimeout = TimeSpan.FromSeconds(10) },
        };
        var pre = new Preflight(new RequestPreparer(svc.Secrets, svc.Clock), svc.Ledger).Check(plan);
        Ensure(pre.PlanErrors.Count == 0 && pre.ReadyCount == 3, $"preflight: {pre.ReadyCount} ready; {string.Join("; ", pre.PlanErrors)}");
        Ensure(server.Hits == 0, "preflight sent something");

        var dry = DryRun.Write(plan, Path.Combine(dir, "dry.jsonl"), svc.Secrets, svc.Clock, svc.Ledger);
        Ensure(File.Exists(Path.Combine(dir, "dry.jsonl")), "dry run file not written");
        _ = dry;

        plan.ConfirmationText = pre.ExpectedConfirmation;
        var engine = new RunEngine(plan, svc);
        var st = await engine.StartAsync();
        Ensure(st.Status == RunStatus.Finished, $"run {st.Status}: {string.Join("; ", st.Errors)}");
        Ensure(st.Get(1)!.State == Outcome.Success && st.Get(2)!.State == Outcome.Failed && st.Get(3)!.State == Outcome.Success, "wrong outcomes");
        Ensure(server.Hits == 3, $"server got {server.Hits} requests, expected 3");
        Ensure(server.Bodies.Contains("{\"itemCode\":\"A1\",\"itemName\":\"Widget, large\",\"qty\":1.50}"), "request body not rendered as expected");

        var journal = RunJournal.Read(svc.Store.JournalPath(engine.RunId!));
        Ensure(journal.Errors.Count == 0 && !journal.TornTail && journal.Records.Count > 0, "journal unreadable");
        var replay = RunJournal.Replay(journal.Records);
        Ensure(replay.Get(2)!.State == Outcome.Failed && replay.Get(1)!.State == Outcome.Success, "journal replay differs");
        Ensure(svc.Store.LoadRunInfo(engine.RunId!).Ok, "run.json unreadable");
        Ensure(svc.Store.LoadRunState(engine.RunId!).Ok, "run state unreadable");

        var outCsv = Path.Combine(dir, "success.csv");
        var wf = RunResultExporter.WriteFile(plan.DataFile, engine.Snapshot(), ExportFilter.Success, outCsv);
        Ensure(wf.Ok, "export: " + wf.Error);
        var back = DataFileReader.Read(outCsv);
        Ensure(back.Errors.Count == 0 && back.Rows.Select(r => r.Get("code")).SequenceEqual(["A1", "C3"]) && back.Rows[0].Get("_created_id") == "srv-1", "export content wrong");

        // a second preflight of the same file skips what was already sent (ledger)
        var pre2 = new Preflight(new RequestPreparer(svc.Secrets, svc.Clock), svc.Ledger).Check(plan);
        Ensure(pre2.Row(1)!.Status == RowCheckStatus.Skipped && pre2.Row(3)!.Status == RowCheckStatus.Skipped, "ledger did not skip sent rows");
    }

    /// <summary>Answers the windows of the Runner pages without a user. The real windows are created and shown off-screen.</summary>
    sealed class AutoUi(string dataFile, string saveFile) : IRunnerUi
    {
        static Window Show(Window w)
        {
            w.ShowActivated = false; w.ShowInTaskbar = false; w.Opacity = 0;
            w.WindowStartupLocation = WindowStartupLocation.Manual; w.Position = new PixelPoint(-30000, -30000);
            w.Show();
            return w;
        }
        public Task<string?> AskTextAsync(string title, string label, string initial, string confirmText, Func<string, string?> check) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmAsync(string title, string message, string confirmText) => Task.FromResult(false);
        public Task<SaveChoice> AskUnsavedAsync(string what) => Task.FromResult(SaveChoice.Cancel);
        public Task SetClipboardAsync(string text) => Task.CompletedTask;
        public Task<string?> PickImportFileAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickExportFileAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> PickDataFileAsync() => Task.FromResult<string?>(dataFile);
        public Task<string?> PickSaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(saveFile);
        public Task<bool> ShowImportAsync(ImportVm model) => Task.FromResult(false);
        public async Task ShowEnvironmentsAsync(EnvironmentsVm model) { var w = Show(new EnvironmentsWindow(model)); await Task.Delay(150); w.Close(); }
        public async Task<bool> ShowAddToCollectionAsync(AddToCollectionVm model)
        {
            var w = Show(new AddToCollectionWindow(model));
            model.NewName = "Self-test"; model.RequestName = "Send order"; model.UseFields = true;
            await Task.Delay(150);
            await model.PreviewReady;
            var added = await model.AddAsync();
            w.Close();
            return added;
        }
    }

    /// <summary>Also run by the UI tests, under the headless platform.</summary>
    internal static async Task RunnerPagesAsync(MainWindow window, LocalHttp server, string dataDir)
    {
        var vm = window.ViewModel;
        var data = Path.Combine(dataDir, "orders.csv");
        File.WriteAllText(data, "order\r\n101\r\n102\r\n103\r\n");
        var saved = Path.Combine(dataDir, "orders-success.csv");
        var runner = vm.Runner;
        runner.Ui = new AutoUi(data, saved);
        T View<T>(string name) where T : Control => window.FindControl<T>(name) ?? throw new InvalidOperationException(name + " not found");
        async Task Shown(Control page) { await Task.Delay(100); window.UpdateLayout(); Ensure(page.IsEffectivelyVisible && page.Bounds.Width > 0 && page.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Bounds.Width > 0), page.GetType().Name + " is empty"); }

        // a captured request goes into a new collection
        vm.SelectedFlow = vm.Flows.First(f => f.Flow.Path.StartsWith("/api/orders"));
        await WaitFor(() => runner.CanAdd, "captured request can be added: " + runner.AddTip);
        await runner.AddToCollectionCommand.ExecuteAsync(null);
        vm.Page = ShellPage.Collections;
        await WaitFor(() => runner.Library.Collections.Count == 1 && runner.Collections.Editor is not null, "the new collection on the Collections page");
        await Shown(View<CollectionsPage>("CollectionsView"));
        await runner.Ui.ShowEnvironmentsAsync(new EnvironmentsVm(runner.Library, runner.Ui, null));
        var collection = runner.Library.Collections[0];
        var request = collection.AllRequests().Single();

        // run it with a data file: check, test row, continue
        int before = server.Hits;
        runner.OpenRunner(new RunTarget(collection.Id, request.Id, null));
        await Shown(View<RunnerPage>("RunnerView"));
        var setup = runner.Run.Setup;
        await setup.ChooseFileCommand.ExecuteAsync(null);
        await setup.CheckRowsCommand.ExecuteAsync(null);
        Ensure(setup.Check is { Ready: 3 }, $"check: {setup.ReadyText} ready; {setup.CheckHint} {setup.ErrorText} {string.Join("; ", setup.LeftOut.Select(r => r.Reason))}");
        Ensure(server.Hits == before, "the check sent something");
        setup.DelayText = "0";
        await setup.StartCommand.ExecuteAsync(null);
        await WaitFor(() => runner.Run.Session is { CanContinue: true }, "the pause after the test row; " + setup.StartError);
        var session = runner.Run.Session!;
        Ensure(server.Hits == before + 1, "not exactly one test row was sent");
        await session.ContinueCommand.ExecuteAsync(null);
        await WaitFor(() => session.IsEnded, "the end of the run");
        Ensure(session.Rows.Count(RowGroup.Success) == 3 && server.Hits == before + 3, $"run: {session.CardCounts}, {server.Hits - before} requests");

        // open a row, edit its body, send it again with a reason
        async Task Resend(RunResultsVm results, int row, string body)
        {
            results.Rows.Selected = results.Rows.Find(row);
            await WaitFor(() => results.Detail is { IsReady: true }, "the opened row");
            var d = results.Detail!;
            await Shown(vm.Page == ShellPage.Runner ? View<RunnerPage>("RunnerView") : View<HistoryPage>("HistoryView"));
            Ensure(d.HasRequest && d.Body.Contains("\"order\":10" + row), "body of the row: " + d.Body);
            Ensure(!d.CanResend, "a row that was accepted can be sent again without a reason");
            d.Body = body; d.Why = "self-test";
            await d.ResendCommand.ExecuteAsync(null);
            lock (server.Bodies) Ensure(!d.HasError && server.Bodies[^1] == body, "resend: " + d.Error);
            Ensure(d.Row.Attempts == 2 && d.Row.IsSuccess, "the row did not change after the resend");
        }
        await Resend(session.Results, 2, "{\"order\":102,\"edited\":true}");
        await session.Results.DownloadSuccessCommand.ExecuteAsync(null);
        Ensure(DataFileReader.Read(saved).Rows.Count == 3, "the download is not complete");

        // the same run from the history
        vm.Page = ShellPage.RunHistory;
        await WaitFor(() => runner.History is { Loaded: true, IsLoading: false }, "the list of runs");
        await Shown(View<HistoryPage>("HistoryView"));
        Ensure(runner.History.Items.Count == 1 && runner.History.Items[0].StateText == "Finished", "the run is not in the history: " + runner.History.ErrorText);
        await runner.History.OpenRunCommand.ExecuteAsync(runner.History.Items[0]);
        Ensure(runner.History.Open is { Results.Engine: not null }, "the run could not be opened: " + runner.History.Open?.StateText);
        await Resend(runner.History.Open!.Results, 3, "{\"order\":103,\"edited\":true}");
        Ensure(server.Hits == before + 5, $"{server.Hits - before} requests, expected 5");
        vm.Page = ShellPage.Capture;
    }

    // ---------- local servers ----------
    /// <summary>
    /// A minimal HTTP/1.1 server on loopback (raw sockets, so it needs no URL reservation on Windows): reads one request
    /// with a Content-Length body per connection and answers with JSON.
    /// </summary>
    internal sealed class LocalHttp : IDisposable
    {
        readonly TcpListener _l = new(IPAddress.Loopback, 0);
        readonly Func<string, (int Status, string Body)> _answer;
        public int Port => ((IPEndPoint)_l.LocalEndpoint).Port;
        public int Hits;
        public List<string> Bodies { get; } = new();

        public LocalHttp(Func<string, (int, string)>? answer = null)
        {
            _answer = answer ?? (b => (200, "{\"ok\":true,\"echo\":" + (b.StartsWith('{') ? b : "null") + "}"));
            _l.Start();
            _ = Loop();
        }

        async Task Loop()
        {
            while (true)
            {
                TcpClient c;
                try { c = await _l.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() => Handle(c));
            }
        }

        async Task Handle(TcpClient c)
        {
            using (c)
            {
                try
                {
                    var s = c.GetStream();
                    var buf = new List<byte>();
                    var chunk = new byte[8192];
                    int headEnd;
                    while ((headEnd = IndexOfHeadEnd(buf)) < 0)
                    {
                        int n = await s.ReadAsync(chunk);
                        if (n == 0) return;
                        buf.AddRange(chunk.AsSpan(0, n).ToArray());
                    }
                    var head = Encoding.ASCII.GetString(buf.GetRange(0, headEnd).ToArray());
                    var lenLine = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    int len = lenLine is null ? 0 : int.Parse(lenLine.Split(':', 2)[1].Trim());
                    while (buf.Count < headEnd + 4 + len)
                    {
                        int n = await s.ReadAsync(chunk);
                        if (n == 0) break;
                        buf.AddRange(chunk.AsSpan(0, n).ToArray());
                    }
                    var body = Encoding.UTF8.GetString(buf.Skip(headEnd + 4).Take(len).ToArray());
                    lock (Bodies) Bodies.Add(body);
                    Interlocked.Increment(ref Hits);
                    var (status, text) = _answer(body);
                    var bytes = Encoding.UTF8.GetBytes(text);
                    var reason = status == 200 ? "OK" : "Error";
                    await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                    await s.WriteAsync(bytes);
                    await s.FlushAsync();
                }
                catch { }
            }
        }

        static int IndexOfHeadEnd(List<byte> b)
        {
            for (int i = 0; i + 3 < b.Count; i++)
                if (b[i] == '\r' && b[i + 1] == '\n' && b[i + 2] == '\r' && b[i + 3] == '\n') return i;
            return -1;
        }

        public void Dispose() { try { _l.Stop(); } catch { } }
    }

    /// <summary>A TLS listener with a throw-away self-signed certificate (the proxy refuses it upstream; the check is the client side).</summary>
    sealed class LocalTls : IDisposable
    {
        readonly TcpListener _l = new(IPAddress.Loopback, 0);
        readonly X509Certificate2 _cert;
        public int Port => ((IPEndPoint)_l.LocalEndpoint).Port;

        public LocalTls()
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var tmp = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _cert = X509CertificateLoader.LoadPkcs12(tmp.Export(X509ContentType.Pkcs12), null);
            _l.Start();
            _ = Loop();
        }

        async Task Loop()
        {
            while (true)
            {
                TcpClient c;
                try { c = await _l.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        try
                        {
                            using var ssl = new SslStream(c.GetStream());
                            await ssl.AuthenticateAsServerAsync(_cert);
                            var buf = new byte[4096];
                            await ssl.ReadAtLeastAsync(buf, 1, throwOnEndOfStream: false);   // the request head; its content does not matter
                            await ssl.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
                        }
                        catch { }
                    }
                });
            }
        }

        public void Dispose() { try { _l.Stop(); } catch { } _cert.Dispose(); }
    }
}
