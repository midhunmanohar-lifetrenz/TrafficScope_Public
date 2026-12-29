using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrafficScope.Core;
using TrafficScope.ViewModels;

[assembly: AvaloniaTestApplication(typeof(TrafficScope.Tests.Ui.TestAppBuilder))]

namespace TrafficScope.Tests.Ui;

public class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
    {
        PostmanStore.Reset();
        RulesVm.CheckPermission = () => false;
        MainViewModel.DetectLeftoverProxy = () => (false, "");
        // Never touch the real system proxy or show real prompts from tests.
        MainViewModel.CanRestoreSilently = () => false;
        MainViewModel.RestoreProxy = () => (false, "not in tests");
        MainViewModel.ForgetEarlierProxy = () => { };
        MainViewModel.RestoreProxySilently = () => (false, "not in tests");
        MainViewModel.ProxyPointsHere = _ => true;
        MainViewModel.HasEarlierProxy = () => false;
        MainViewModel.CertIsTrusted = _ => true;
        MainViewModel.EnableSystemProxy = _ => (false, "not in tests");
        MainViewModel.IsMac = () => false;
        MainViewModel.RetryDelay = TimeSpan.FromMilliseconds(5);
        MainViewModel.WatchInterval = TimeSpan.FromHours(1);
        MainViewModel.LocalNow = () => new DateTime(2026, 12, 23, 17, 22, 10);
        Environment.SetEnvironmentVariable("TS_DATA_DIR", Path.Combine(Path.GetTempPath(), "ts-ui-" + Guid.NewGuid().ToString("N")[..6]));
        // Collections: the temp folder above, secrets in memory (never the real Keychain), and a sender that refuses to send.
        TrafficScope.Runner.RunnerHost.Create = () => new(FavoritesStore.DataDir, new Core.Runner.InMemorySecretStore(), new NoSender());
        return AppBuilder.Configure<TrafficScope.App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }
}

/// <summary>Editing, importing and previewing must never send anything.</summary>
public sealed class NoSender : Core.Runner.IRequestSender
{
    public static int Calls;
    public Task<Core.Runner.SendResult> SendAsync(Core.Runner.PreparedRequest request, Core.Runner.SendOptions options, CancellationToken ct)
    { Interlocked.Increment(ref Calls); throw new InvalidOperationException("nothing may be sent here"); }
}

/// <summary>In-memory key so UI tests never touch the real Keychain.</summary>
public static class PostmanStore
{
    public static string? Key;
    public static void Reset()
    {
        Key = null;
        PostmanSetup.GetKey = () => Key;
        PostmanSetup.SetKey = k => { Key = k; return true; };
        PostmanSetup.DeleteKey = () => Key = null;
    }
}

public sealed class FakeUi : IUiServices
{
    public string Clipboard = "";
    public string? SavePath;
    public Action<EditModel>? OnEdit;
    public int RulesOpened;
    public (Flow, Flow)? Compared;
    public Task SetClipboardAsync(string text) { Clipboard = text; return Task.CompletedTask; }
    public string? LastSaveName;
    public CsvExportVm? LastCsv;
    public Func<CsvExportVm, CsvAction>? OnCsv;
    public async Task<bool> ChooseCsvAsync(CsvExportVm model)
    {
        LastCsv = model; await model.PreviewReady;
        model.Choice = OnCsv?.Invoke(model) ?? CsvAction.Download;
        return model.Choice != CsvAction.None;
    }
    public Task<string?> PickSaveFileAsync(string suggestedName) { LastSaveName = suggestedName; return Task.FromResult(SavePath); }
    public string? OpenPath;
    public Task<string?> PickOpenFileAsync() => Task.FromResult(OpenPath);
    public Task EditAsync(EditModel model) { OnEdit?.Invoke(model); return Task.CompletedTask; }
    public Task<bool> OpenRulesAsync(AppSettings settings, int tab) { RulesOpened++; return Task.FromResult(true); }
    public void ShowCompare(Flow a, Flow b) => Compared = (a, b);
    public bool ConfirmAnswer = true;
    public string? ConfirmTitle;
    public Task<bool> ConfirmAsync(string title, string message, string confirmText) { ConfirmTitle = title; return Task.FromResult(ConfirmAnswer); }
}

public static class Samples
{
    static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static readonly string Jwt = B64("{\"alg\":\"HS256\",\"typ\":\"JWT\"}") + "." + B64("{\"sub\":\"demo-user\",\"role\":\"admin\",\"exp\":1893456000}") + ".sig";

    public static Flow Make(long id, string app, string m, string url, int? code, string reqCt, string req, string resCt, string res, int ms)
    {
        var u = new Uri(url);
        var f = new Flow { Id = id, AppName = app, Method = m, Url = url, Host = u.Host, Path = u.PathAndQuery, StatusCode = code,
            StatusDescription = code switch { 200 => "OK", 500 => "Internal Server Error", _ => "" }, Duration = TimeSpan.FromMilliseconds(ms) };
        f.RequestHeaders.Add(new("Host", u.Host));
        f.RequestHeaders.Add(new("Content-Type", reqCt));
        f.RequestHeaders.Add(new("Authorization", "Bearer " + Jwt));
        f.RequestHeaders.Add(new("Cookie", "sid=a81f3c; theme=dark"));
        f.RequestHeaders.Add(new("User-Agent", "SampleClinic/1.25"));
        f.ResponseHeaders.Add(new("Content-Type", resCt));
        f.ResponseHeaders.Add(new("Set-Cookie", "sid=a81f3c; Path=/; HttpOnly; Secure"));
        f.RequestBody = req.Length > 0 ? Encoding.UTF8.GetBytes(req) : null;
        f.ResponseBody = Encoding.UTF8.GetBytes(res);
        return f;
    }

    public static void Fill(MainViewModel vm)
    {
        vm.AddFlow(Make(1, "SampleClinic", "POST", "https://prod.example-clinic.test/services/get_invoice_numbers.php?site=12", 200,
            "application/x-www-form-urlencoded", "start%5Fdate=04%2F01%2F2026&appVersion=3%2E5%2E90&period%5Fid=42&site=12",
            "application/json", "{\"data\":[{\"invoice_prefix\":\"INV/A/2026/\",\"current_number\":\"INV/A/2026/0001\",\"period_id\":42,\"has_alias\":1},{\"invoice_prefix\":\"INV/B/2026/\",\"period_id\":42}]}", 182));
        vm.AddFlow(Make(2, "SampleClinic", "GET", "https://api.example.com/v2/patients?page=1&size=20", 200, "application/json", "", "application/json", "{\"items\":[{\"id\":101,\"name\":\"Demo\"}],\"total\":1}", 96));
        vm.AddFlow(Make(3, "SampleClinic", "PUT", "https://api.example.com/v2/orders/88", 500, "application/json", "{\"status\":\"done\"}", "application/json", "{\"error\":\"internal\"}", 1310));
        vm.AddFlow(Make(4, "Google Chrome", "GET", "https://fonts.gstatic.com/s/inter.woff2", 200, "application/json", "", "font/woff2", "binary", 41));
        vm.AddFlow(new Flow { Id = 5, AppName = "SampleClinic", Method = "CONNECT", Url = "https://telemetry.example.com:443", Host = "telemetry.example.com", IsTunnel = true, StatusCode = 200, StatusDescription = "Tunnel (not decrypted)" });
    }
}

public class UiTests
{
    static (MainWindow W, MainViewModel Vm, FakeUi Ui) Open(bool show = true)
    {
        var w = new MainWindow();
        var vm = w.ViewModel;
        var ui = new FakeUi();
        vm.Ui = ui;
        Samples.Fill(vm);
        if (show) { w.Show(); Dispatcher.UIThread.RunJobs(); }
        return (w, vm, ui);
    }

    /// <summary>Scrolls a card of the Settings tab into view, so the state a shot is about is in the picture.</summary>
    static void ShowCard(Window w, string card)
    {
        for (var i = 0; i < 2; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        var c = w.FindControl<Control>(card);
        Assert.NotNull(c);
        if (!c!.IsEffectivelyVisible) return;   // e.g. the proxy permission card exists only on a Mac
        c.BringIntoView();
        for (var i = 0; i < 2; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    static void Shot(Window w, string name)
    {
        // Let queued (background-priority) updates and a full layout/render pass run, so the PNG shows the current state
        // rather than the previous frame.
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
        var frame = w.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var dir = Environment.GetEnvironmentVariable("TS_SHOT_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, name + ".png"));
    }

    [AvaloniaFact]
    public void MainWindowRendersLightAndDark()
    {
        var (w, vm, _) = Open();
        vm.SelectedFlow = vm.Flows[0];
        vm.Settings.Theme = "Light"; vm.ApplyTheme();   // not the theme an earlier test left
        Shot(w, "1-main-light-body");
        vm.Settings.Theme = "Dark"; vm.ApplyTheme();
        Shot(w, "2-main-dark-body");
        vm.Settings.Theme = "Light"; vm.ApplyTheme();
        w.FindControl<TabControl>("Inspector")!.SelectedIndex = 2;
        Shot(w, "3-params-form-decoded");
        w.FindControl<TabControl>("Inspector")!.SelectedIndex = 1;
        Shot(w, "4-headers-jwt");
        w.Close();
    }

    [AvaloniaFact]
    public void InspectorShowsTreeFormJwtCookiesAndTiming()
    {
        var (_, vm, _) = Open(false);
        vm.SelectedFlow = vm.Flows[0];
        Assert.True(vm.ResponseIsJson);
        Assert.Equal("data", vm.ResponseTree[0].Children[0].Name);
        Assert.False(vm.RequestIsJson);   // form body shows as text
        Assert.True(vm.HasForm);
        Assert.Contains(vm.FormFields, f => f.Name == "start_date" && f.Value == "04/01/2026");
        Assert.True(vm.HasQuery);
        Assert.True(vm.HasJwt);
        Assert.Contains("demo-user", vm.JwtText);
        Assert.Contains(vm.RequestCookies, c => c.Name == "sid");
        Assert.Contains(vm.ResponseCookies, c => c.Note.Contains("HttpOnly"));
        Assert.Contains(vm.TimingRows, r => r.Name == "Total time" && r.Value == "182 ms");
        vm.ToggleTreeCommand.Execute(null);
        Assert.False(vm.ResponseIsJson);
        Assert.Contains("invoice_prefix", vm.ResponseBodyText);
        vm.ToggleTreeCommand.Execute(null);
        vm.CollapseAllCommand.Execute(null);
        Assert.False(vm.ResponseTree[0].Children[0].IsExpanded);
        vm.ExpandAllCommand.Execute(null);
        Assert.True(vm.ResponseTree[0].Children[0].Children[0].IsExpanded);
    }

    [AvaloniaFact]
    public void FilterChipsSearchAndTunnels()
    {
        var (_, vm, _) = Open(false);
        Assert.Equal(4, vm.Flows.Count);               // tunnel hidden by default
        Assert.Equal("All 4", vm.AllChip);
        Assert.Equal("Errors 1", vm.ErrorsChip);
        vm.SetFilterCommand.Execute("Errors");
        Assert.Single(vm.Flows); Assert.Equal(3, vm.Flows[0].Id);
        vm.SetFilterCommand.Execute("Slow");
        Assert.Single(vm.Flows);
        vm.SetFilterCommand.Execute("Json");
        Assert.Equal(3, vm.Flows.Count);
        vm.SetFilterCommand.Execute("All");
        vm.FilterText = "invoice_prefix";                // body search
        Assert.Single(vm.Flows);
        vm.FilterText = "";
        vm.ShowTunnels = true;
        Assert.Equal(5, vm.Flows.Count);
        Assert.Equal("Tunnel", vm.Flows[4].Tag);
        vm.ShowTunnels = false;
        vm.ClearCommand.Execute(null);
        Assert.Empty(vm.Flows);
    }

    [AvaloniaFact]
    public async Task CopyActionsRespectMasking()
    {
        var (_, vm, ui) = Open(false);
        vm.SelectedFlow = vm.Flows[1];
        await vm.CopyRequestCommand.ExecuteAsync(null);
        Assert.StartsWith("GET /v2/patients", ui.Clipboard);
        Assert.Contains(Samples.Jwt, ui.Clipboard);
        await vm.CopyResponseBodyCommand.ExecuteAsync(null);
        Assert.Contains("\"total\": 1", ui.Clipboard);
        await vm.CopyResponseCommand.ExecuteAsync(null);
        Assert.StartsWith("HTTP/1.1 200", ui.Clipboard);
        await vm.CopyUrlCommand.ExecuteAsync(null);
        Assert.Equal("https://api.example.com/v2/patients?page=1&size=20", ui.Clipboard);
        await vm.CopyCurlCommand.ExecuteAsync(null);
        Assert.StartsWith("curl 'https://api.example.com", ui.Clipboard);
        vm.MaskSecrets = true;
        await vm.CopyRequestHeadersCommand.ExecuteAsync(null);
        Assert.DoesNotContain(Samples.Jwt, ui.Clipboard);
        Assert.Contains("Bearer " + Redactor.Mask, ui.Clipboard);
        await vm.CopyCurlCommand.ExecuteAsync(null);
        Assert.DoesNotContain(Samples.Jwt, ui.Clipboard);
        vm.MaskSecrets = false;
    }

    [AvaloniaFact]
    public async Task SaveHarCompareAndRuleShortcuts()
    {
        var (_, vm, ui) = Open(false);
        ui.SavePath = Path.Combine(Path.GetTempPath(), "ts-" + Guid.NewGuid().ToString("N")[..6] + ".har");
        await vm.SaveHarCommand.ExecuteAsync(null);
        using (var d = JsonDocument.Parse(File.ReadAllText(ui.SavePath)))
            Assert.Equal(4, d.RootElement.GetProperty("log").GetProperty("entries").GetArrayLength());

        Assert.False(vm.CanCompare);
        vm.SetMultiSelection(new[] { vm.Flows[1], vm.Flows[2] });
        Assert.True(vm.CanCompare);
        vm.CompareCommand.Execute(null);
        Assert.Equal(2, ui.Compared!.Value.Item1.Id);

        vm.SelectedFlow = vm.Flows[2];
        var before = vm.Settings.Mocks.Count;
        await vm.MockFromSelectedCommand.ExecuteAsync(null);
        Assert.Equal(before + 1, vm.Settings.Mocks.Count);
        var mock = vm.Settings.Mocks.Last();
        Assert.Equal("/v2/orders/88", mock.UrlContains); Assert.Equal(500, mock.Status); Assert.Contains("internal", mock.Body);
        await vm.BreakpointFromSelectedCommand.ExecuteAsync(null);
        Assert.Equal("/v2/orders/88", vm.Settings.Breakpoints.Last().UrlContains);
        Assert.Contains("mock", vm.RulesSummary);
        Assert.Equal(2, ui.RulesOpened);
    }

    [AvaloniaFact]
    public async Task EditAndResendAndReplayHitTheServer()
    {
        using var srv = new LocalServer();
        var (_, vm, ui) = Open(false);
        var src = Samples.Make(50, "SampleClinic", "POST", $"http://127.0.0.1:{srv.Port}/v2/login", 200, "application/json", "{\"user\":\"demo\"}", "application/json", "{}", 10);
        vm.AddFlow(src);
        vm.SelectedFlow = vm.Flows.Last();
        await vm.ReplayCommand.ExecuteAsync(null);
        Assert.Equal("{\"user\":\"demo\"}", srv.LastBody);
        Assert.Equal("Replay", vm.SelectedFlow!.Tag);
        Assert.Equal("200", vm.SelectedFlow.Status);

        vm.SelectedFlow = vm.Flows.First(f => f.Id == 50);
        ui.OnEdit = m => { Assert.Equal(EditMode.Compose, m.Mode); m.Body = "{\"user\":\"edited\"}"; m.Method = "PUT"; m.Accepted = true; };
        await vm.EditAndResendCommand.ExecuteAsync(null);
        Assert.Equal("PUT", srv.LastMethod);
        Assert.Equal("{\"user\":\"edited\"}", srv.LastBody);
        Assert.Equal("Resent", vm.SelectedFlow!.Tag);

        ui.OnEdit = m => { m.Accepted = false; };
        var count = vm.Flows.Count;
        await vm.EditAndResendCommand.ExecuteAsync(null);
        Assert.Equal(count, vm.Flows.Count);   // cancel sends nothing
    }

    [AvaloniaFact]
    public void ToolWindowsRender()
    {
        var s = new AppSettings();
        s.Mocks.Add(new MockRule { Name = "Order fails", Method = "PUT", UrlContains = "/v2/orders", Status = 500, Body = "{\"error\":\"internal\"}" });
        s.Breakpoints.Add(new BreakpointRule { UrlContains = "/v2/login", OnRequest = true, OnResponse = true });
        s.DecryptOnlyHosts.Add("*.example.com");
        var rvm = new RulesVm(s, 0);
        var rw = new RulesWindow(rvm); rw.Show(); Shot(rw, "5-tools-mocks");
        rvm.SelectedTab = 1; Shot(rw, "6-tools-breakpoints");
        rvm.SelectedTab = 2; Shot(rw, "7-tools-settings");
        rvm.DelayText = "300"; rvm.DecryptOnlyText = "*.example.com\nexample-clinic.test"; rvm.MaskSecrets = true; rvm.Theme = "Dark";
        rw.Close();
        Assert.Equal(300, s.DelayMs); Assert.Equal(2, s.DecryptOnlyHosts.Count); Assert.True(s.MaskSecrets); Assert.Equal("Dark", s.Theme);

        var em = new EditModel { Mode = EditMode.BreakResponse, Title = "Breakpoint: edit response before the app gets it", Method = "POST", Url = "https://api.example.com/v2/login", Status = 200, Headers = "Content-Type: application/json", Body = "{\"token\":\"abc\"}" };
        var ew = new EditWindow(em); ew.Show(); Shot(ew, "8-breakpoint-editor"); ew.Close();

        var a = Samples.Make(1, "x", "GET", "https://a.test/v1?x=1", 200, "application/json", "", "application/json", "{\"a\":1,\"b\":2}", 5);
        var b = Samples.Make(2, "x", "GET", "https://a.test/v1?x=2", 500, "application/json", "", "application/json", "{\"a\":1,\"b\":3}", 5);
        var cw = new CompareWindow(a, b); cw.Show(); Shot(cw, "9-compare"); cw.Close();
    }

    [AvaloniaFact]
    public async Task PostmanConnectAndSendSavesIntoWorkspace()
    {
        using var fake = new FakePostman();
        PostmanStore.Reset();
        PostmanSetup.ClientFactory = k => new PostmanClient(k, fake.BaseUrl);
        try
        {
            var s = new AppSettings();
            var rvm = new RulesVm(s, 2);
            Assert.False(rvm.IsPostmanConnected);
            var rw = new RulesWindow(rvm); rw.Show();
            rvm.PostmanKeyInput = "PMAK-wrong";
            await rvm.ConnectPostmanCommand.ExecuteAsync(null);
            Assert.False(rvm.IsPostmanConnected);
            Assert.Contains("API key", rvm.PostmanStatus);
            Assert.Null(PostmanStore.Key);              // bad key is not stored
            ShowCard(rw, "PostmanCard"); Shot(rw, "10-postman-not-connected");
            rvm.PostmanKeyInput = "PMAK-test";
            await rvm.ConnectPostmanCommand.ExecuteAsync(null);
            Assert.True(rvm.IsPostmanConnected);
            Assert.Equal("PMAK-test", PostmanStore.Key);
            Assert.Equal("", rvm.PostmanKeyInput);       // key not kept on screen
            Assert.Equal("My Workspace", rvm.SelectedWorkspace!.Name);   // personal by default
            rvm.SelectedWorkspace = rvm.Workspaces.First(w => w.Name == "QA Team");
            rvm.PostmanCollection = "LTZ debugging";
            ShowCard(rw, "PostmanCard"); Shot(rw, "11-postman-connected");
            rw.Close();
            Assert.Equal("ws2", s.PostmanWorkspaceId);
            Assert.Equal("LTZ debugging", s.PostmanCollection);
            Assert.Equal("Demo User", s.PostmanUser);

            var (_, vm, ui) = Open(false);
            vm.Settings.PostmanWorkspaceId = s.PostmanWorkspaceId; vm.Settings.PostmanWorkspaceName = s.PostmanWorkspaceName;
            vm.Settings.PostmanCollection = s.PostmanCollection;
            var opened = 0; vm.OpenPostmanApp = () => opened++;
            vm.SelectedFlow = vm.Flows[0];
            await vm.SendToPostmanCommand.ExecuteAsync(null);
            Assert.Equal(1, opened);
            var col = Assert.Single(fake.Collections).Value;
            Assert.Equal("LTZ debugging", col["info"]!["name"]!.GetValue<string>());
            var item = col["item"]![0]!;
            Assert.Equal("urlencoded", item["request"]!["body"]!["mode"]!.GetValue<string>());
            Assert.Contains("Saved to Postman", vm.Status);

            rvm = new RulesVm(s, 2);
            rvm.DisconnectPostmanCommand.Execute(null);
            Assert.Null(PostmanStore.Key);
            Assert.Equal("", s.PostmanWorkspaceId);
        }
        finally { PostmanStore.Reset(); PostmanSetup.ClientFactory = k => new PostmanClient(k); }
    }

    [AvaloniaFact]
    public async Task SendToPostmanWithoutConnectionOpensSettings()
    {
        PostmanStore.Reset();
        var (_, vm, ui) = Open(false);
        var opened = 0; vm.OpenPostmanApp = () => opened++;
        vm.SelectedFlow = vm.Flows[0];
        await vm.SendToPostmanCommand.ExecuteAsync(null);
        Assert.Equal(1, ui.RulesOpened);
        Assert.Equal(0, opened);
    }

    [AvaloniaFact]
    public async Task ProxyPermissionCanBeTurnedOnAndOff()
    {
        var installed = false;
        RulesVm.CheckPermission = () => installed;
        RulesVm.InstallPermission = () => { installed = true; return (true, "Done."); };
        RulesVm.RemovePermission = () => { installed = false; return (true, "Removed."); };
        try
        {
            var rvm = new RulesVm(new AppSettings(), 2);
            Assert.Equal(OperatingSystem.IsMacOS(), rvm.IsMac);
            Assert.False(rvm.PermissionInstalled);
            Assert.StartsWith("Off", rvm.PermissionStatus);
            var rw = new RulesWindow(rvm); rw.Show(); ShowCard(rw, "PermissionCard"); Shot(rw, "12-proxy-permission-off");
            await rvm.InstallProxyPermissionCommand.ExecuteAsync(null);
            Assert.Equal(OperatingSystem.IsMacOS(), rvm.PermissionInstalled);
            ShowCard(rw, "PermissionCard"); Shot(rw, "13-proxy-permission-on");
            await rvm.RemoveProxyPermissionCommand.ExecuteAsync(null);
            Assert.False(rvm.PermissionInstalled);
            RulesVm.InstallPermission = () => (false, "Cancelled.");
            await rvm.InstallProxyPermissionCommand.ExecuteAsync(null);
            Assert.False(rvm.PermissionInstalled);
            Assert.Contains("Cancelled", rvm.PermissionStatus);
            rw.Close();
        }
        finally
        {
            RulesVm.CheckPermission = () => false;
            RulesVm.InstallPermission = ProxyPermission.Install;
            RulesVm.RemovePermission = ProxyPermission.Remove;
        }
    }

    [AvaloniaFact]
    public async Task LeftoverProxyBannerFixesProxy()
    {
        var left = true; var restored = 0;
        MainViewModel.DetectLeftoverProxy = () => left ? (true, "Wi-Fi: 127.0.0.1:59309") : (false, "");
        MainViewModel.RestoreProxy = () => { restored++; left = false; return (true, "Done."); };
        try
        {
            var (w, vm, _) = Open();
            await vm.CheckLeftoverProxyAsync();
            Assert.True(vm.HasLeftoverProxy);
            Shot(w, "14-leftover-proxy-banner");
            await vm.FixLeftoverProxyCommand.ExecuteAsync(null);
            Assert.Equal(1, restored);
            Assert.False(vm.HasLeftoverProxy);
            Assert.Contains("connect directly", vm.Status);
            w.Close();
        }
        finally { MainViewModel.DetectLeftoverProxy = () => (false, ""); MainViewModel.RestoreProxy = () => (false, "not in tests"); }
    }

    [AvaloniaFact]
    public async Task EmptyListExplainsTunnelsOutsideDecryptList()
    {
        var w = new MainWindow(); var vm = w.ViewModel; vm.Ui = new FakeUi();
        vm.ShowTunnels = false;
        vm.Settings.DecryptOnlyHosts = new() { "example.com" };
        Assert.True(vm.ShowStartHint);
        for (var i = 0; i < 3; i++)
            vm.AddFlow(new Flow { Id = 100 + i, AppName = "SampleClinic", Method = "CONNECT", Url = "https://prod-eu.example-clinic.test:443",
                Host = i == 2 ? "files.example-clinic.test" : "prod-eu.example-clinic.test", IsTunnel = true, StatusCode = 200 });
        Assert.Empty(vm.Flows);
        Assert.True(vm.ShowTunnelHint); Assert.False(vm.ShowStartHint);
        Assert.Equal("3 connections were recorded but not decrypted", vm.TunnelHintTitle);
        Assert.Contains("prod-eu.example-clinic.test, files.example-clinic.test", vm.TunnelHintDetail);
        Assert.Contains("(example.com)", vm.TunnelHintDetail);
        Assert.Equal("Decrypt example-clinic.test", vm.DecryptSuggestedText);
        w.Show(); Dispatcher.UIThread.RunJobs();
        Assert.True(w.FindControl<Border>("TunnelHint")!.IsVisible);
        vm.Settings.Theme = "Dark"; vm.ApplyTheme();
        Shot(w, "20-tunnel-hint-dark");

        await vm.DecryptSuggestedCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "example.com", "example-clinic.test" }, vm.Settings.DecryptOnlyHosts);
        Assert.False(vm.ShowTunnelHint);
        Assert.True(vm.ShowStartHint);
        Assert.Equal(new[] { "example.com", "example-clinic.test" }, new SettingsStore().Load().DecryptOnlyHosts);

        vm.Settings.DecryptOnlyHosts = new() { "example.com" }; vm.SaveSettings();
        Assert.True(vm.ShowTunnelHint);
        await vm.DecryptAllHostsCommand.ExecuteAsync(null);
        Assert.Empty(vm.Settings.DecryptOnlyHosts);
        Assert.False(vm.ShowTunnelHint);
        vm.Settings.Theme = "Light"; vm.ApplyTheme();
        w.Close();
    }

    [AvaloniaFact]
    public void EmptyListExplainsActiveFilter()
    {
        var (_, vm, _) = Open(false);
        vm.FilterText = "no-such-request-anywhere";
        Assert.Empty(vm.Flows);
        Assert.True(vm.ShowFilterHint); Assert.False(vm.ShowStartHint); Assert.False(vm.ShowTunnelHint);
        vm.ClearFiltersCommand.Execute(null);
        Assert.NotEmpty(vm.Flows);
        Assert.False(vm.ShowFilterHint);
    }

    [Theory]
    [InlineData("Could not set the system proxy. denied", NoticeKind.Error)]
    [InlineData("Not started: the Tapline certificate is not trusted yet", NoticeKind.Error)]
    [InlineData("Select at least one app on the left first.", NoticeKind.Warning)]
    [InlineData("Starting proxy…", NoticeKind.Info)]
    [InlineData("Stopped. System proxy restored.", NoticeKind.Success)]
    public void NoticesAreClassified(string text, NoticeKind kind) => Assert.Equal(kind, MainViewModel.Classify(text));

    [AvaloniaFact]
    public void StatusShowsAsDismissableBanner()
    {
        var (w, vm, _) = Open();
        Assert.False(w.FindControl<Border>("Notice")!.IsVisible);
        vm.Status = "Could not set the system proxy. The operation was cancelled.";
        Dispatcher.UIThread.RunJobs();
        Assert.True(w.FindControl<Border>("Notice")!.IsVisible);
        Assert.True(vm.NoticeIsError);
        vm.Settings.Theme = "Light"; vm.ApplyTheme();
        w.InvalidateVisual(); Dispatcher.UIThread.RunJobs();
        Shot(w, "21-notice-error-light");
        vm.DismissNoticeCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(w.FindControl<Border>("Notice")!.IsVisible);
        w.Close();
    }

    [AvaloniaFact]
    public void ToolbarHasIconButtonsAndCertificateState()
    {
        var (w, vm, _) = Open();
        vm.Settings.Theme = "Light"; vm.ApplyTheme();   // not the theme an earlier test left
        foreach (var n in new[] { "MocksButton", "BreakpointsButton", "SettingsButton", "ResetButton", "CertButton" })
            Assert.True(w.FindControl<Button>(n)!.IsVisible, n);
        vm.CertTrusted = false;
        Assert.Equal("Install certificate", vm.CertButtonText);
        Assert.Contains("Install certificate", vm.StartHintText);
        vm.CertTrusted = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Verified", vm.CertButtonText);
        Assert.Contains("verified", w.FindControl<Button>("CertButton")!.Classes);
        vm.Status = "Certificate verified: installed and trusted on this computer.";
        Shot(w, "22-toolbar-verified-light");
        vm.Settings.Theme = "Dark"; vm.ApplyTheme();
        Shot(w, "23-toolbar-verified-dark");
        vm.Settings.Theme = "Light"; vm.ApplyTheme();
        w.Close();
    }

    [AvaloniaFact]
    public async Task ResetAllKeepsFavouritesAndSelection()
    {
        PostmanStore.Reset(); PostmanStore.Key = "PMAK-test";
        var (_, vm, ui) = Open(false);
        await vm.RefreshAppsAsync();
        var app = vm.Favorites.Concat(vm.Others).First();
        app.IsSelected = true;
        if (!vm.Favorites.Contains(app)) app.ToggleFavoriteCommand.Execute(null);
        var favCount = vm.Favorites.Count;
        vm.Settings.Mocks.Add(new MockRule { UrlContains = "/x" });
        vm.Settings.Breakpoints.Add(new BreakpointRule { UrlContains = "/y" });
        vm.Settings.DecryptOnlyHosts.Add("example.com");
        vm.Settings.DelayMs = 500; vm.Settings.Theme = "Dark"; vm.Settings.PostmanWorkspaceId = "ws1";
        vm.FilterText = "orders";
        vm.SaveSettings();

        ui.ConfirmAnswer = false;
        await vm.ResetAllCommand.ExecuteAsync(null);
        Assert.Single(vm.Settings.Mocks);

        ui.ConfirmAnswer = true;
        await vm.ResetAllCommand.ExecuteAsync(null);
        Assert.Equal("Reset Tapline?", ui.ConfirmTitle);
        Assert.Empty(vm.Flows);
        Assert.Empty(vm.Settings.Mocks); Assert.Empty(vm.Settings.Breakpoints); Assert.Empty(vm.Settings.DecryptOnlyHosts);
        Assert.Equal(0, vm.Settings.DelayMs); Assert.Equal("System", vm.Settings.Theme); Assert.Equal("", vm.Settings.PostmanWorkspaceId);
        Assert.Equal("", vm.FilterText);
        Assert.Null(PostmanStore.Key);
        var saved = new SettingsStore().Load();
        Assert.Empty(saved.Mocks); Assert.Empty(saved.DecryptOnlyHosts);
        Assert.True(app.IsSelected);
        Assert.Equal(favCount, vm.Favorites.Count);
        Assert.Contains("kept", vm.Status);
    }

    [AvaloniaFact]
    public async Task FailedStopKeepsShowingTurnProxyOff()
    {
        var (w, vm, _) = Open();
        try
        {
            MainViewModel.RestoreProxy = () => (false, "The administrator prompt was cancelled.");
            await vm.StopAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.ProxyStillOn);
            Assert.True(vm.HasLeftoverProxy);
            Assert.Equal("Turn proxy off", vm.LeftoverButtonText);
            Assert.StartsWith("Could not turn the system proxy off", vm.Status);
            Assert.True(vm.NoticeIsError);
            Shot(w, "24-proxy-still-on");

            MainViewModel.RestoreProxy = () => (true, "Done.");
            await vm.FixLeftoverProxyCommand.ExecuteAsync(null);
            Assert.False(vm.ProxyStillOn);
            Assert.False(vm.HasLeftoverProxy);
            Assert.Contains("connect directly", vm.Status);
            w.Close();
        }
        finally { MainViewModel.RestoreProxy = () => (false, "not in tests"); }
    }

    [AvaloniaFact]
    public void OldestRequestsAreDroppedBeyondTheLimit()
    {
        var w = new MainWindow(); var vm = w.ViewModel; vm.Ui = new FakeUi();
        for (var i = 1; i <= MainViewModel.MaxFlows + 25; i++)
            vm.AddFlow(new Flow { Id = i, AppName = "SampleClinic", Method = "GET", Url = "https://api.example.com/v2/items/" + i, Host = "api.example.com", Path = "/v2/items/" + i, StatusCode = 200 });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(MainViewModel.MaxFlows, vm.Flows.Count);
        Assert.Equal(25, vm.DroppedFlows);
        Assert.Equal(26, vm.Flows[0].Id);
        Assert.Equal($"All {MainViewModel.MaxFlows}", vm.AllChip);
        Assert.Contains("oldest 25 removed", vm.FooterText);
        vm.ClearCommand.Execute(null);
        Assert.Equal(0, vm.DroppedFlows);
    }

    [AvaloniaFact]
    public void InspectorExplainsBodiesThatWereNotCaptured()
    {
        var w = new MainWindow(); var vm = w.ViewModel; vm.Ui = new FakeUi();
        var f = Samples.Make(1, "SampleClinic", "GET", "https://cdn.example.com/video.mp4", 200, "application/json", "", "video/mp4", "", 900);
        f.ResponseBody = null; f.ResponseBodyNote = "Body not captured: 2048 MB is over the 8 MB limit. It was passed through unchanged.";
        vm.AddFlow(f);
        vm.SelectedFlow = vm.Flows[0];
        Assert.StartsWith("Body not captured", vm.ResponseBodyText);

        var failed = new Flow { Id = 2, AppName = "SampleClinic", Method = "GET", Url = "https://down.example.com/x", Host = "down.example.com", Path = "/x", Error = "Connection refused" };
        vm.AddFlow(failed);
        vm.SelectedFlow = vm.Flows[1];
        Assert.Equal("ERR", vm.Flows[1].Status);
        Assert.Equal("Connection refused", vm.ResponseBodyText);
    }

    [AvaloniaFact]
    public async Task CertificateCanBeRemovedFromSettings()
    {
        var keep = RulesVm.RemoveCertificate;
        try
        {
            var calls = 0;
            RulesVm.RemoveCertificate = () => { calls++; return (true, "Certificate removed."); };
            var rvm = new RulesVm(new AppSettings(), 2);
            await rvm.RemoveCertificateCommand.ExecuteAsync(null);
            Assert.Equal(1, calls);
            Assert.Equal("Certificate removed.", rvm.CertificateStatus);
            Assert.False(rvm.CertificateBusy);
            var win = new RulesWindow(rvm); win.Show(); Dispatcher.UIThread.RunJobs();
            ShowCard(win, "CertificateCard"); Shot(win, "25-settings-certificate");
            win.Close();
        }
        finally { RulesVm.RemoveCertificate = keep; }
    }

    [AvaloniaFact]
    public async Task NoticeColourDoesNotDependOnWording()
    {
        var (_, vm, _) = Open(false);
        MainViewModel.RestoreProxy = () => (false, "denied");
        try
        {
            await vm.StopAsync();
            Assert.True(vm.NoticeIsError);
            MainViewModel.RestoreProxy = () => (true, "Done.");
            await vm.StopAsync();
            Assert.True(vm.NoticeIsSuccess);
        }
        finally { MainViewModel.RestoreProxy = () => (false, "not in tests"); }
    }

    [AvaloniaFact]
    public async Task SessionCanBeSavedAndOpenedAgain()
    {
        var (w, vm, ui) = Open();
        var path = Path.Combine(Path.GetTempPath(), "ts-session-" + Guid.NewGuid().ToString("N")[..6] + ".har");
        ui.SavePath = path;
        await vm.SaveHarCommand.ExecuteAsync(null);
        Assert.True(File.Exists(path));

        vm.ClearCommand.Execute(null);
        Assert.Empty(vm.Flows);
        vm.FilterText = "nothing-matches";
        ui.OpenPath = path;
        await vm.OpenSessionCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(4, vm.Flows.Count);                                       // the tunnel is not part of a HAR
        Assert.Equal("", vm.FilterText);                                       // a leftover filter would hide what was opened
        Assert.All(vm.Flows, f => Assert.Equal("Imported", f.Tag));
        Assert.Equal("SampleClinic", vm.Flows[0].App);
        Assert.Contains("Opened 4 requests", vm.Status);
        Assert.True(vm.NoticeIsSuccess);
        vm.SelectedFlow = vm.Flows[0];
        Assert.NotEmpty(vm.ResponseTree);                                      // bodies came back
        w.FindControl<TabControl>("Inspector")!.SelectedIndex = 6;
        Assert.StartsWith("00000000  7b 22 64 61 74 61", vm.ResponseHexText);
        Shot(w, "26-opened-session-hex");

        ui.OpenPath = Path.Combine(Path.GetTempPath(), "ts-bad-" + Guid.NewGuid().ToString("N")[..6] + ".har");
        File.WriteAllText(ui.OpenPath, "this is not json");
        await vm.OpenSessionCommand.ExecuteAsync(null);
        Assert.True(vm.NoticeIsError);
        Assert.Equal(4, vm.Flows.Count);
        ui.OpenPath = null;
        await vm.OpenSessionCommand.ExecuteAsync(null);                        // cancelled picker: nothing happens
        Assert.Equal(4, vm.Flows.Count);
        w.Close();
    }

    [AvaloniaFact]
    public async Task MapRulesCanBeMadeFromARequestAndEdited()
    {
        var (_, vm, ui) = Open(false);
        vm.SelectedFlow = vm.Flows[2];
        await vm.MapLocalFromSelectedCommand.ExecuteAsync(null);
        await vm.MapRemoteFromSelectedCommand.ExecuteAsync(null);
        Assert.Equal(2, ui.RulesOpened);
        Assert.Equal(2, vm.Settings.Maps.Count);
        Assert.False(vm.Settings.Maps[0].IsRemote); Assert.Equal("/v2/orders/88", vm.Settings.Maps[0].UrlContains); Assert.Equal(500, vm.Settings.Maps[0].Status);
        Assert.True(vm.Settings.Maps[1].IsRemote); Assert.Equal("api.example.com", vm.Settings.Maps[1].UrlContains);

        var rvm = new RulesVm(vm.Settings, 3);
        Assert.Equal(2, rvm.Maps.Count);
        rvm.SelectedMap = rvm.Maps[1];
        Assert.Contains("Enter the server", rvm.SelectedMap.Check);
        rvm.SelectedMap.RemoteUrl = "http://localhost:3000";
        Assert.Contains("http://localhost:3000/v2/orders?id=1", rvm.SelectedMap.Check);
        rvm.Maps[0].LocalPath = "/no/such/file.json";
        Assert.Contains("does not exist", rvm.Maps[0].Check);
        rvm.AddMapLocalCommand.Execute(null);
        rvm.DeleteMapCommand.Execute(null);
        var win = new RulesWindow(rvm); win.Show(); Dispatcher.UIThread.RunJobs();
        Shot(win, "27-map-rules");
        win.Close();                                                           // closing commits
        Assert.Equal("http://localhost:3000", vm.Settings.Maps[1].RemoteUrl);
        vm.SaveSettings();
        Assert.Contains("2 maps", vm.RulesSummary);
        Assert.Equal(2, new SettingsStore().Load().Maps.Count);
    }

    [AvaloniaFact]
    public async Task CodeCanBeCopiedInEachLanguage()
    {
        var (w, vm, ui) = Open();
        Assert.True(w.FindControl<Button>("CodeButton")!.IsVisible);
        Assert.True(w.FindControl<Button>("OpenButton")!.IsVisible);
        Assert.True(w.FindControl<Button>("MapsButton")!.IsVisible);
        vm.SelectedFlow = vm.Flows[0];
        foreach (var lang in vm.CodeLanguages)
        {
            await vm.CopyCodeCommand.ExecuteAsync(lang);
            Assert.Contains("prod.example-clinic.test/services/get_invoice_numbers.php", ui.Clipboard);
            Assert.Contains(lang + " code copied", vm.NoticeText);
        }
        vm.MaskSecrets = true;
        await vm.CopyCodeCommand.ExecuteAsync("Python");
        Assert.DoesNotContain(Samples.Jwt, ui.Clipboard);
        vm.MaskSecrets = false;
        w.Close();
    }

    /// <summary>A response like a report screen returns: many rows, each with many fields.</summary>
    static Flow BigJson(int rows, int fields = 70)
    {
        var sb = new StringBuilder("{\"head\":{\"StatusValue\":200},\"body\":{\"Data\":[");
        for (var r = 0; r < rows; r++)
        {
            sb.Append(r == 0 ? "{" : ",{");
            for (var c = 0; c < fields; c++) sb.Append(c == 0 ? "" : ",").Append("\"field_").Append(c).Append("\":\"value ").Append(r).Append('-').Append(c).Append('"');
            sb.Append('}');
        }
        sb.Append("],\"RecordCount\":").Append(rows).Append("}}");
        return Samples.Make(50, "SampleClinic", "POST", "https://prod.example-clinic.test/services/item_master_report.php", 200,
            "application/x-www-form-urlencoded", "no_of_rec=50", "text/html", sb.ToString(), 2300);
    }

    static async Task WaitLoaded(MainViewModel vm)
    {
        for (var i = 0; i < 400 && vm.InspectorLoading; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
        Assert.False(vm.InspectorLoading);
    }

    [AvaloniaFact]
    public async Task ThousandRowResponseLoadsInBackgroundAndShowsAHundredRowsAtATime()
    {
        var (w, vm, ui) = Open();
        var flow = BigJson(1000);
        Assert.True(flow.ResponseBody!.Length > 1024 * 1024);
        vm.AddFlow(flow);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        vm.SelectedFlow = vm.Flows.Last();
        Assert.True(sw.ElapsedMilliseconds < 500, $"selecting took {sw.ElapsedMilliseconds} ms on the screen thread");
        Assert.True(vm.InspectorLoading);
        Assert.StartsWith("Loading", vm.ResponseBodyText);
        await WaitLoaded(vm);

        var root = Assert.Single(vm.ResponseTree);
        Assert.True(root.IsExpanded);
        var body = root.Children.Single(c => c.Name == "body");
        Assert.False(body.IsExpanded);                                         // large responses open one level only
        body.IsExpanded = true;
        var data = body.Children.Single(c => c.Name == "Data");
        Assert.Equal("[ 1000 ]", data.Value);                                  // the real total is still shown
        data.IsExpanded = true;
        Assert.Equal(JsonNodeVm.PageSize + 1, data.Children.Count);            // 100 rows + the "show more" row
        var more = data.Children[^1];
        Assert.True(more.IsMore);
        Assert.Equal("Show next 100  (100 of 1,000 shown)", more.Name);
        Assert.False(data.Children[0].IsExpanded);                             // row fields are not built until opened
        more.ShowMoreCommand.Execute(null);
        Assert.Equal(201, data.Children.Count);
        Assert.Equal("[199]", data.Children[199].Name);
        Assert.Equal("Show next 100  (200 of 1,000 shown)", data.Children[^1].Name);
        data.Children[0].IsExpanded = true;
        Assert.Equal(70, data.Children[0].Children.Count);
        Assert.Equal("\"value 0-0\"", data.Children[0].Children[0].Value);

        sw.Restart();
        vm.ExpandAllCommand.Execute(null);                                      // must not try to open 70,000 rows
        Assert.StartsWith("Opened the first 1,000 rows", vm.Toast);             // read now: it clears itself after 2.5 s, and the layout below can take longer on a busy machine
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"expand all: {sw.ElapsedMilliseconds} ms");
        // What keeps the window responsive is the row budget, so that is what is checked: a wall-clock limit failed
        // on a busy machine. The time limit left is only a guard against a hang.
        static int Shown(IEnumerable<JsonNodeVm> nodes) => nodes.Sum(n => 1 + (n.IsExpanded ? Shown(n.Children) : 0));
        var shown = Shown(vm.ResponseTree);
        Assert.True(shown <= MainViewModel.ExpandAllBudget + 2 * (JsonNodeVm.PageSize + 1) + 100, $"expand all showed {shown} rows");
        Assert.True(shown > MainViewModel.ExpandAllBudget / 2, $"expand all showed only {shown} rows");
        Assert.True(sw.ElapsedMilliseconds < 30_000, $"expand all took {sw.ElapsedMilliseconds} ms");
        vm.CollapseAllCommand.Execute(null);

        Assert.True(vm.ResponseText.Length < Formatting.PreviewChars + 2000);   // text views are previews
        Assert.Contains("Preview only", vm.ResponseText);
        Dispatcher.UIThread.RunJobs();
        Shot(w, "28-large-response");

        // copy turns into save for a body this large, and the file is the complete original
        var path = Path.Combine(Path.GetTempPath(), "ts-body-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        ui.SavePath = path; ui.Clipboard = "";
        await vm.CopyResponseBodyCommand.ExecuteAsync(null);
        Assert.Equal("", ui.Clipboard);
        Assert.Equal(flow.ResponseBody, File.ReadAllBytes(path));
        Assert.Contains("Saved", vm.Status);
        Assert.True(vm.CanSaveResponseBody);
        Assert.True(w.FindControl<Button>("SaveResponseBodyButton")!.IsVisible);

        vm.FilterText = "value 999-69";                                         // search still covers the whole body
        Assert.Contains(vm.Flows, f => f.Id == 50);
        vm.FilterText = "";
        w.Close();
    }

    [AvaloniaFact]
    public async Task SwitchingAwayWhileALargeBodyLoadsShowsTheNewRequest()
    {
        var (_, vm, ui) = Open(false);
        vm.AddFlow(BigJson(600));
        vm.SelectedFlow = vm.Flows.Last();
        vm.SelectedFlow = vm.Flows[1];                                          // small one, loads at once
        Assert.False(vm.InspectorLoading);
        var expected = vm.ResponseBodyText;
        await Task.Delay(1500); Dispatcher.UIThread.RunJobs();                  // the big one finishes late and must be ignored
        Assert.Equal(expected, vm.ResponseBodyText);
        Assert.Equal("items", vm.ResponseTree[0].Children[0].Name);

        // small bodies still copy, and can be saved too
        await vm.CopyResponseBodyCommand.ExecuteAsync(null);
        Assert.Contains("\"total\"", ui.Clipboard);
        ui.SavePath = Path.Combine(Path.GetTempPath(), "ts-body-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        await vm.SaveResponseBodyCommand.ExecuteAsync(null);
        Assert.Equal(vm.SelectedFlow!.Flow.ResponseBody, File.ReadAllBytes(ui.SavePath));
        ui.SavePath = null;
        await vm.SaveResponseBodyCommand.ExecuteAsync(null);                    // cancelled: nothing happens
    }

    static Flow ReportFlow(int rows) => Samples.Make(60, "SampleClinic", "POST", "https://prod.example-clinic.test/services/item_master_report.php", 200,
        "application/x-www-form-urlencoded", "no_of_rec=50", "text/html", CsvExportTests.Report(rows, 70), 900);

    [AvaloniaFact]
    public async Task AutoStopEndsAnIdleRecordingOnlyWhenTurnedOn()
    {
        var clock = new DateTime(2026, 12, 17, 10, 0, 0);
        MainViewModel.Now = () => clock;
        var restored = 0;
        MainViewModel.RestoreProxy = () => { restored++; return (true, "Done."); };
        MainViewModel.CanRestoreSilently = () => true;                              // the no-password permission is set up
        MainViewModel.RestoreProxySilently = () => { restored++; return (true, "Done."); };
        try
        {
            var (w, vm, _) = Open();
            Assert.False(vm.AutoStop);                                           // off by default: recording runs until Stop
            Assert.True(w.FindControl<ToggleSwitch>("AutoStopSwitch")!.IsVisible);
            vm.IsCapturing = true;
            clock = clock.AddHours(2);
            vm.ClearCommand.Execute(null);                                       // any tick
            await Task.Delay(50); Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsCapturing);
            Assert.Equal(0, restored);

            vm.AutoStop = true;                                                  // the 15 minutes start now
            Assert.True(new SettingsStore().Load().AutoStopWhenIdle);
            Assert.Contains("auto-stop in 15 min if idle", vm.FooterText);
            clock = clock.AddMinutes(10);
            vm.AddFlow(new Flow { Id = 900, AppName = "SampleClinic", Method = "GET", Url = "https://api.example.com/a", Host = "api.example.com", Path = "/a", StatusCode = 200 });
            clock = clock.AddMinutes(14);                                         // 14 idle minutes since that request
            vm.ClearCommand.Execute(null);
            await Task.Delay(50); Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsCapturing);
            Assert.Contains("auto-stop in 1 min if idle", vm.FooterText);

            vm.AddFlow(new Flow { Id = 901, AppName = "Replay", Source = "Replay", Method = "GET", Url = "https://api.example.com/b", Host = "api.example.com", Path = "/b" });
            clock = clock.AddMinutes(1);                                          // a replay is not app activity: 15 idle minutes reached
            vm.ClearCommand.Execute(null);
            for (var i = 0; i < 40 && vm.IsCapturing; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
            Assert.False(vm.IsCapturing);
            Assert.Equal(1, restored);
            Assert.StartsWith("Recording stopped automatically", vm.Status);
            Assert.True(vm.NoticeIsInfo);
            Shot(w, "30-auto-stop");
            vm.AutoStop = false;
            w.Close();
        }
        finally
        {
            MainViewModel.Now = () => DateTime.UtcNow; MainViewModel.RestoreProxy = () => (false, "not in tests");
            MainViewModel.CanRestoreSilently = () => false; MainViewModel.RestoreProxySilently = () => (false, "not in tests");
        }
    }


    /// <summary>A real mouse click (press and release at the centre), so a button's own wiring is tested, not just its command.</summary>
    static void RealClick(Control c)
    {
        var top = TopLevel.GetTopLevel(c)!;
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), top)!.Value;
        top.MouseDown(p, Avalonia.Input.MouseButton.Left);
        top.MouseUp(p, Avalonia.Input.MouseButton.Left);
    }

    [AvaloniaFact]
    public void SidebarNavSwitchesPagesAndCaptureStillWorks()
    {
        var (w, vm, ui) = Open();
        Control Page(string n) => w.FindControl<Control>(n)!;
        void Only(string shown)
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var n in new[] { "CapturePage", "CollectionsPage", "RunnerPage", "RunHistoryPage" })
                Assert.Equal(n == shown, Page(n).IsEffectivelyVisible);
        }
        Assert.Equal(ShellPage.Capture, vm.Page);                                    // Capture is the default page
        Only("CapturePage");
        Assert.Contains("active", w.FindControl<Button>("NavCapture")!.Classes);

        foreach (var (nav, page, shot) in new[] { ("NavCollections", "CollectionsPage", "31-nav-collections"), ("NavRunner", "RunnerPage", "32-nav-runner"), ("NavRunHistory", "RunHistoryPage", "33-nav-history") })
        {
            RealClick(w.FindControl<Button>(nav)!);
            Only(page);
            Assert.Contains("active", w.FindControl<Button>(nav)!.Classes);
            Assert.DoesNotContain("active", w.FindControl<Button>("NavCapture")!.Classes);
            Assert.False(w.FindControl<Control>("AppsPanel")!.IsEffectivelyVisible);   // the app picker belongs to Capture
            Shot(w, shot);
        }
        vm.Settings.Theme = "Dark"; vm.ApplyTheme();
        Shot(w, "34-nav-history-dark");
        vm.Settings.Theme = "Light"; vm.ApplyTheme();

        // Rules and maps / Settings open the existing tools window and do not change the page
        RealClick(w.FindControl<Button>("NavRules")!);
        RealClick(w.FindControl<Button>("SettingsButton")!);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, ui.RulesOpened);
        Only("RunHistoryPage");

        // back to Capture: the list, the inspector and its real buttons still work
        RealClick(w.FindControl<Button>("NavCapture")!);
        Only("CapturePage");
        Assert.True(w.FindControl<Control>("AppsPanel")!.IsEffectivelyVisible);
        vm.SelectedFlow = vm.Flows[1];
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(4, vm.Flows.Count);                                             // the tunnel row is hidden by default
        var add = w.FindControl<Button>("AddToCollectionButton")!;
        for (var i = 0; i < 200 && !add.IsEffectivelyEnabled; i++) { Thread.Sleep(10); Dispatcher.UIThread.RunJobs(); }   // checked in the background
        Assert.True(add.IsEffectivelyEnabled);
        Assert.StartsWith("Save this request to a collection", (string)ToolTip.GetTip(add)!);
        var rec = w.FindControl<Button>("RecordButton")!;                            // not clicked: it would switch the real system proxy on
        Assert.True(rec.IsEffectivelyVisible && rec.IsEnabled);
        Assert.True(w.FindControl<DataGrid>("FlowGrid")!.IsEffectivelyVisible);
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(w.FindControl<Border>("InspectorCard")!).OfType<TextBlock>(),
            t => t.Text == "/v2/patients?page=1&size=20" && t.IsEffectivelyVisible);  // the inspector header follows the selection
        vm.FilterText = "orders";
        Dispatcher.UIThread.RunJobs();
        Assert.Single(vm.Flows);
        Shot(w, "35-capture-after-nav");
        w.Close();
    }

    static async Task Settle(int rounds = 20) { for (var i = 0; i < rounds; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); } }

    [AvaloniaFact]
    public async Task ClickingTheCsvIconOpensTheWindowAndSavesTheChosenList()
    {
        var (w, vm, ui) = Open();
        vm.AddFlow(ReportFlow(1000));
        vm.SelectedFlow = vm.Flows.Last();
        await WaitLoaded(vm);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.CanDownloadResponseCsv);
        Assert.False(vm.CanDownloadRequestCsv);                                    // the request is a form, not JSON
        Assert.False(w.FindControl<Button>("RequestCsvButton")!.IsVisible);

        var path = Path.Combine(Path.GetTempPath(), "ts-csv-" + Guid.NewGuid().ToString("N")[..6] + ".csv");
        ui.SavePath = path;
        RealClick(w.FindControl<Button>("ResponseCsvButton")!);                    // the bug: a real click used to save nothing
        await Settle(40);

        var m = ui.LastCsv;
        Assert.NotNull(m);
        Assert.Equal("prod.example-clinic.test · …/services/item_master_report.php · response body", m!.Subtitle);
        Assert.Equal(new[] { "body.Data" }, m.Lists.Select(l => l.Label));     // one list: just the preview, no choice to make
        Assert.False(m.ShowLists);
        Assert.Equal("body.Data", m.Selected!.Label);
        Assert.Equal(1000, m.Preview!.TotalRows);
        Assert.Equal(72, m.Preview.Columns.Count);
        Assert.Equal(CsvExportVm.PreviewRows, m.Preview.Rows.Count);
        Assert.Equal("value 0-0", m.Preview.Rows[0][0]);
        Assert.Equal("1,000 rows × 72 columns", m.SizeText);
        Assert.Equal("Showing the first 6 of 1,000 rows. The file has all of them.", m.MoreRowsText);
        Assert.Equal("item_master_report-Data_20261223_172210.csv", m.FileName);

        Assert.Equal("item_master_report-Data_20261223_172210.csv", ui.LastSaveName);       // date and time: a second save never replaces the first
        Assert.Equal(1001, CsvExportTests.ReadCsv(File.ReadAllBytes(path)).Count);
        Assert.Equal("Saved 1,000 rows and 72 columns to " + Path.GetFileName(path) + ".", vm.Status);
        Assert.False(File.Exists(path + ".part"));

        // the notice offers Open and Show in Finder for the saved file
        Assert.Equal(path, vm.NoticeFile);
        Assert.True(w.FindControl<Button>("NoticeRevealButton")!.IsVisible);
        string? opened = null, revealed = null;
        var keepOpen = MainViewModel.OpenFileAction; var keepReveal = MainViewModel.RevealFileAction;
        try
        {
            MainViewModel.OpenFileAction = f => opened = f; MainViewModel.RevealFileAction = f => revealed = f;
            RealClick(w.FindControl<Button>("NoticeRevealButton")!);
            RealClick(w.FindControl<Button>("NoticeOpenButton")!);
            await Settle(4);
            Assert.Equal(path, revealed); Assert.Equal(path, opened);
        }
        finally { MainViewModel.OpenFileAction = keepOpen; MainViewModel.RevealFileAction = keepReveal; }
        Shot(w, "31-csv-saved-notice");

        // Cancel in the window: no save dialog, no file
        ui.LastSaveName = null; ui.OnCsv = _ => CsvAction.None;
        await vm.DownloadResponseCsvCommand.ExecuteAsync(null);
        Assert.Null(ui.LastSaveName);
        ui.OnCsv = null;
        // Cancel in the save dialog: nothing happens
        ui.SavePath = null;
        await vm.DownloadResponseCsvCommand.ExecuteAsync(null);
        w.Close();
    }

    [AvaloniaFact]
    public async Task CsvWindowShowsAPreviewAndItsButtonsWork()
    {
        var single = System.Text.Encoding.UTF8.GetBytes(CsvExportTests.Report(25, 6));
        var two = System.Text.Encoding.UTF8.GetBytes(CsvExportTests.Report(25, 6).Replace("],\"RecordCount\"", "],\"Totals\":[{\"k\":1},{\"k\":2}],\"RecordCount\""));
        foreach (var theme in new[] { "Light", "Dark" })
        {
            var main = new MainWindow();
            main.ViewModel.Settings.Theme = theme; main.ViewModel.ApplyTheme();

            // the usual case: one list, so the window is just the preview and Download CSV
            var m = new CsvExportVm("item_master_report.php · response body", single, CsvExport.FindSources(single), null,
                s => CsvExport.FileName("https://x.test/item_master_report.php", s, false));
            var win = new CsvExportWindow(m);
            win.Show();
            await m.PreviewReady; await Settle(4);
            Assert.False(win.FindControl<ListBox>("Lists")!.IsEffectivelyVisible);
            Assert.True(win.FindControl<Button>("DownloadButton")!.IsEnabled);
            Assert.Equal("25 rows × 8 columns", m.SizeText);
            Shot(win, $"32-csv-window-{theme.ToLowerInvariant()}");
            RealClick(win.FindControl<Button>("DownloadButton")!);
            await Settle(4);
            Assert.True(m.Accepted);
            Assert.False(win.IsVisible);

            // two lists: choose on the left, the preview follows
            var m2 = new CsvExportVm("x", two, CsvExport.FindSources(two), null, s => CsvExport.FileName("https://x.test/item_master_report.php", s, false));
            var win2 = new CsvExportWindow(m2); win2.Show(); await m2.PreviewReady; await Settle(2);
            Assert.True(win2.FindControl<ListBox>("Lists")!.IsEffectivelyVisible);
            Assert.Equal(new[] { "body.Data", "body.Totals" }, m2.Lists.Select(l => l.Label));
            Shot(win2, $"32-csv-window-two-lists-{theme.ToLowerInvariant()}");
            m2.Selected = m2.Lists[1];
            await m2.PreviewReady; await Settle(2);
            Assert.Equal("2 rows × 1 column", m2.SizeText);
            Assert.Equal("item_master_report-Totals.csv", m2.FileName);
            Assert.Equal("", m2.MoreRowsText);
            RealClick(win2.FindControl<Button>("CancelButton")!);
            await Settle(4);
            Assert.False(m2.Accepted); Assert.False(win2.IsVisible);
            main.ViewModel.Settings.Theme = "Light"; main.ViewModel.ApplyTheme();
        }
    }

    [AvaloniaFact]
    public async Task ListsInTheTreeAndTheRequestListOpenTheCsvWindow()
    {
        var (w, vm, ui) = Open(false);
        vm.AddFlow(ReportFlow(10));
        vm.SelectedFlow = vm.Flows.Last();
        Dispatcher.UIThread.RunJobs();
        var path = Path.Combine(Path.GetTempPath(), "ts-csv-" + Guid.NewGuid().ToString("N")[..6] + ".csv");
        ui.SavePath = path;

        var body = vm.ResponseTree[0].Children.Single(c => c.Name == "body");
        body.IsExpanded = true;
        var data = body.Children.Single(c => c.Name == "Data");
        data.IsExpanded = true; data.Children[0].IsExpanded = true;
        var batches = data.Children[0].Children.Single(c => c.Name == "batches");
        Assert.True(batches.CanDownloadCsv);
        Assert.False(data.Children[0].Children[0].CanDownloadCsv);
        await batches.DownloadCsvCommand.ExecuteAsync(null);
        Assert.Equal("body.Data[0].batches", ui.LastCsv!.Selected!.Label);         // the list you right-clicked is chosen
        Assert.Equal(new[] { "body.Data[0].batches", "body.Data" }, ui.LastCsv.Lists.Select(l => l.Label));
        Assert.Equal("item_master_report-batches_20261223_172210.csv", ui.LastSaveName);
        Assert.Equal(3, CsvExportTests.ReadCsv(File.ReadAllBytes(path)).Count);

        await data.Children[0].Children[0].CopyValueCommand.ExecuteAsync(null);
        Assert.Equal("value 0-0", ui.Clipboard);

        await vm.DownloadResponseCsvFromListCommand.ExecuteAsync(null);
        Assert.Equal("body.Data", ui.LastCsv.Selected!.Label);
        Assert.Equal(11, CsvExportTests.ReadCsv(File.ReadAllBytes(path)).Count);

        var root = Samples.Make(70, "SampleClinic", "GET", "https://api.example.com/v2/rows", 200, "application/json", "", "application/json", "[{\"a\":1},{\"a\":2}]", 10);
        vm.AddFlow(root);
        vm.SelectedFlow = vm.Flows.Last();
        Dispatcher.UIThread.RunJobs();
        await vm.DownloadResponseCsvCommand.ExecuteAsync(null);
        Assert.False(ui.LastCsv.ShowLists);                                        // one list: no list column, just the preview
        Assert.Equal(new[] { "a", "1", "2" }, CsvExportTests.ReadCsv(File.ReadAllBytes(path)).Select(r => r[0]));

        vm.SelectedFlow = vm.Flows[3];                                            // a font: no CSV
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.CanDownloadResponseCsv);
        await vm.DownloadResponseCsvFromListCommand.ExecuteAsync(null);
        Assert.True(vm.NoticeIsWarning);
    }

    [AvaloniaFact]
    public async Task RightClickOnTheTextOfAListOpensTheCsvMenu()
    {
        var (w, vm, ui) = Open();
        vm.AddFlow(ReportFlow(10));
        vm.SelectedFlow = vm.Flows.Last();
        await Settle(4);
        vm.ResponseTree[0].Children.Single(c => c.Name == "body").IsExpanded = true;
        await Settle(4);
        // the text "Data" of the list row, as a user would right-click it
        var tree = w.FindControl<TreeView>("ResponseTreeView")!;
        var label = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tree).OfType<SelectableTextBlock>()
            .First(t => t.Text == "Data" && t.DataContext is JsonNodeVm { IsArray: true });
        var top = TopLevel.GetTopLevel(label)!;
        var pt = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), top)!.Value;
        top.MouseDown(pt, Avalonia.Input.MouseButton.Right);
        top.MouseUp(pt, Avalonia.Input.MouseButton.Right);
        await Settle(4);
        var menu = w.LastTreeMenu;
        Assert.NotNull(menu);
        var items = menu!.ItemsSource!.Cast<MenuItem>().ToList();
        Assert.Equal(new[] { "Download this list as CSV…", "Copy list as JSON" }, items.Select(i => (string)i.Header!));
        Shot(w, "33-tree-right-click");
        menu.Close();

        ui.Clipboard = "";
        await ((JsonNodeVm)label.DataContext!).CopyValueCommand.ExecuteAsync(null);
        Assert.StartsWith("[", ui.Clipboard);
        Assert.Contains("value 9-0", ui.Clipboard);
        w.Close();
    }

    [AvaloniaFact]
    public async Task ChangingTheSelectionWhileACsvIsPreparedDoesNotMixRequests()
    {
        var (_, vm, ui) = Open(false);
        vm.AddFlow(ReportFlow(1000));
        vm.SelectedFlow = vm.Flows.Last();                                         // large: its lists load in the background
        Assert.False(vm.CanDownloadResponseCsv);
        var pending = vm.DownloadResponseCsvFromListCommand.ExecuteAsync(null);    // starts looking for lists in this body
        vm.SelectedFlow = vm.Flows[3];                                             // a font, selected before that finishes
        await pending; await Settle(40);
        Assert.Null(ui.LastCsv);                                                    // nothing opened for the wrong request
        Assert.False(vm.CanDownloadResponseCsv);                                    // the font did not inherit the report's lists
    }

    [AvaloniaFact]
    public async Task AutoStopWaitsWhilePausedAndStopsOnlyOnce()
    {
        var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        MainViewModel.Now = () => clock;
        var restored = 0;
        var gate = new TaskCompletionSource();
        MainViewModel.RestoreProxy = () => { restored++; gate.Task.Wait(2000); return (true, "Done."); };
        MainViewModel.CanRestoreSilently = () => true;
        MainViewModel.RestoreProxySilently = MainViewModel.RestoreProxy;
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            vm.AutoStop = true;
            vm.IsPaused = true;
            clock = clock.AddHours(1);                                                 // an hour paused: no auto-stop
            vm.ClearCommand.Execute(null); await Settle(2);
            Assert.True(vm.IsCapturing);
            Assert.DoesNotContain("auto-stop in", vm.FooterText);
            vm.IsPaused = false;                                                        // resume: the 15 minutes start again
            clock = clock.AddMinutes(14);
            vm.ClearCommand.Execute(null); await Settle(2);
            Assert.True(vm.IsCapturing);
            clock = clock.AddMinutes(2);
            vm.ClearCommand.Execute(null);                                              // auto-stop starts and waits on the proxy
            await Settle(2);
            var manual = vm.ToggleCaptureCommand.ExecuteAsync(null);                    // the user presses Stop at the same moment
            gate.SetResult();
            await manual; await Settle(10);
            Assert.False(vm.IsCapturing);
            Assert.Equal(1, restored);                                                  // the proxy was restored once, not twice
            vm.AutoStop = false;
        }
        finally
        {
            MainViewModel.Now = () => DateTime.UtcNow; MainViewModel.RestoreProxy = () => (false, "not in tests");
            MainViewModel.CanRestoreSilently = () => false; MainViewModel.RestoreProxySilently = () => (false, "not in tests");
        }
    }

    // ---------- the proxy must end up off ----------
    sealed class ProxyFake
    {
        public int Prompted, Silent, Forgot; public bool On = true;
        public Func<int, (bool, string)> PromptResult = _ => (true, "Done.");
        public Func<int, (bool, string)> SilentResult = _ => (true, "Done.");
        public ProxyFake(bool silentAllowed)
        {
            MainViewModel.CanRestoreSilently = () => silentAllowed;
            MainViewModel.RestoreProxy = () => { var r = PromptResult(++Prompted); if (r.Item1) On = false; return r; };
            MainViewModel.RestoreProxySilently = () => { var r = SilentResult(++Silent); if (r.Item1) On = false; return r; };
            MainViewModel.ProxyPointsHere = _ => On;
            MainViewModel.ForgetEarlierProxy = () => Forgot++;
        }
        public static void Reset()
        {
            MainViewModel.CanRestoreSilently = () => false; MainViewModel.RestoreProxy = () => (false, "not in tests");
            MainViewModel.RestoreProxySilently = () => (false, "not in tests"); MainViewModel.ProxyPointsHere = _ => true;
            MainViewModel.HasEarlierProxy = () => false; MainViewModel.ForgetEarlierProxy = () => { };
            MainViewModel.Now = () => DateTime.UtcNow; MainViewModel.WatchInterval = TimeSpan.FromHours(1); MainViewModel.IsMac = () => false;
        }
    }

    static async Task IdleStop(MainViewModel vm, Action<TimeSpan> advance)
    {
        vm.IsCapturing = true;
        vm.AutoStop = true;
        advance(TimeSpan.FromMinutes(16));
        vm.ClearCommand.Execute(null);                                                  // a tick: auto-stop fires
        for (var i = 0; i < 40 && vm.IsCapturing; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
        await Settle(4);
    }

    [AvaloniaFact]
    public async Task AutoStopWithoutPermissionNeverPromptsWhileAwayAndAsksWhenBack()
    {
        var clock = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        MainViewModel.Now = () => clock;
        var fake = new ProxyFake(silentAllowed: false);
        try
        {
            var (w, vm, _) = Open();
            await IdleStop(vm, d => clock += d);
            Assert.False(vm.IsCapturing);
            Assert.Equal(0, fake.Prompted);                                            // no password prompt with nobody there
            Assert.True(vm.ProxyStillOn);
            Assert.Contains("while you were away", vm.LeftoverDetail);
            Shot(w, "34-auto-stopped-away");

            vm.UserIsBack(activated: false);                                            // the first click after coming back
            await Settle(6);
            Assert.Equal(1, fake.Prompted);
            Assert.False(vm.ProxyStillOn);
            Assert.False(vm.HasLeftoverProxy);
            Assert.Contains("connect directly", vm.Status);
            vm.AutoStop = false;
            w.Close();
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task WithPermissionTheProxyIsSwitchedOffSilentlyWithRetries()
    {
        var clock = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        MainViewModel.Now = () => clock;
        var fake = new ProxyFake(silentAllowed: true) { SilentResult = n => n < 3 ? (false, "networksetup busy") : (true, "Done.") };
        try
        {
            var (_, vm, _) = Open(false);
            await IdleStop(vm, d => clock += d);
            Assert.Equal(3, fake.Silent);                                              // failed twice, third try worked
            Assert.Equal(0, fake.Prompted);
            Assert.False(vm.ProxyStillOn);
            Assert.StartsWith("Recording stopped automatically", vm.Status);
            vm.AutoStop = false;
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task AnErrorIsIgnoredWhenTheProxyIsActuallyOff()
    {
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = _ => (false, "osascript: something odd") };
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            fake.PromptResult = _ => { fake.On = false; return (false, "osascript: something odd"); };   // reported an error, but the setting is off
            await vm.StopAsync();
            Assert.Equal(1, fake.Prompted);
            Assert.False(vm.ProxyStillOn);
            Assert.True(vm.NoticeIsSuccess);
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task WhileTheProxyIsLeftOnItKeepsCheckingAndRetrying()
    {
        MainViewModel.WatchInterval = TimeSpan.FromMilliseconds(30);
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = _ => (false, "User canceled. (-128)") };
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            await vm.StopAsync();                                                       // the user cancelled the password prompt
            Assert.True(vm.ProxyStillOn);
            fake.On = false;                                                            // someone switched it off in System Settings
            for (var i = 0; i < 60 && vm.ProxyStillOn; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
            Assert.False(vm.ProxyStillOn);                                              // the banner goes away by itself
            Assert.Equal("Your proxy is off now.", vm.Status);

            // with the permission, the background check also retries switching it off
            fake.On = true;
            MainViewModel.CanRestoreSilently = () => true;
            fake.SilentResult = n => n < 2 ? (false, "busy") : (true, "Done.");
            fake.PromptResult = _ => (false, "User canceled. (-128)");
            MainViewModel.RestoreProxySilently = () => { var r = fake.SilentResult(++fake.Silent); if (r.Item1) fake.On = false; return r; };
            vm.IsCapturing = true;
            MainViewModel.CanRestoreSilently = () => false;                             // Stop itself has to ask, and is cancelled
            await vm.StopAsync();
            Assert.True(vm.ProxyStillOn);
            MainViewModel.CanRestoreSilently = () => true;                              // then the permission is added
            for (var i = 0; i < 80 && vm.ProxyStillOn; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
            Assert.False(vm.ProxyStillOn);
            Assert.True(fake.Silent >= 2);
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task AfterACancelledPromptItAsksAgainOnlyWhenTheWindowIsActivated()
    {
        var clock = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        MainViewModel.Now = () => clock;
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = n => n == 1 ? (false, "User canceled. (-128)") : (true, "Done.") };
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            await vm.StopAsync();
            Assert.Equal(1, fake.Prompted);
            vm.UserIsBack(activated: false); await Settle(2);                          // clicks do not nag
            Assert.Equal(1, fake.Prompted);
            clock = clock.AddSeconds(10);
            vm.UserIsBack(activated: true); await Settle(2);                           // but not straight away either
            Assert.Equal(1, fake.Prompted);
            clock = clock.AddSeconds(40);
            vm.UserIsBack(activated: true); await Settle(6);                           // brought to the front later: ask once
            Assert.Equal(2, fake.Prompted);
            Assert.False(vm.ProxyStillOn);
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task TurningOnAutoStopOffersTheNoPasswordPermission()
    {
        var keepInstall = RulesVm.InstallPermission;
        MainViewModel.IsMac = () => true;
        var installs = 0;
        RulesVm.InstallPermission = () => { installs++; return (true, "Done."); };
        try
        {
            var (_, vm, ui) = Open(false);
            ui.ConfirmAnswer = true;
            vm.AutoStop = true;
            await Settle(6);
            Assert.Equal("Let Auto-stop switch the proxy off on its own?", ui.ConfirmTitle);
            Assert.Equal(1, installs);
            Assert.Contains("without asking for a password", vm.Status);
            vm.AutoStop = false;
            ui.ConfirmAnswer = false; ui.ConfirmTitle = null;
            vm.AutoStop = true;                                                         // declined: Auto-stop stays on, nothing installed
            await Settle(6);
            Assert.Equal(1, installs);
            Assert.True(vm.AutoStop);
            Assert.Contains("ask for your password when you are back", vm.Status);
            vm.AutoStop = false;
        }
        finally { RulesVm.InstallPermission = keepInstall; ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task CopyTablePutsTabSeparatedRowsOnTheClipboard()
    {
        var (_, vm, ui) = Open(false);
        vm.AddFlow(ReportFlow(10));
        vm.SelectedFlow = vm.Flows.Last();
        Dispatcher.UIThread.RunJobs();
        ui.OnCsv = _ => CsvAction.Copy;
        ui.LastSaveName = null;
        await vm.DownloadResponseCsvCommand.ExecuteAsync(null);
        Assert.Null(ui.LastSaveName);                                                  // copy does not save a file
        var lines = ui.Clipboard.TrimEnd('\n').Split('\n');
        Assert.Equal(11, lines.Length);
        Assert.StartsWith("field_0\tfield_1\t", lines[0]);
        Assert.Equal(72, lines[0].Split('\t').Length);
        Assert.StartsWith("value 0-0\t", lines[1]);
        Assert.Contains("Copied 10 rows and 72 columns", vm.NoticeText);
    }

    [AvaloniaFact]
    public async Task CopyTableWorksThroughTheRealWindow()
    {
        var w = new MainWindow(); var vm = w.ViewModel;                             // the real window as the UI, not the test stand-in
        Samples.Fill(vm);
        w.Show(); Dispatcher.UIThread.RunJobs();
        vm.AddFlow(ReportFlow(10));
        vm.SelectedFlow = vm.Flows.Last();
        await Settle(4);
        var pending = vm.DownloadResponseCsvCommand.ExecuteAsync(null);
        CsvExportWindow? dialog = null;
        for (var i = 0; i < 80 && dialog == null; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); dialog = w.OwnedWindows.OfType<CsvExportWindow>().FirstOrDefault(); }
        Assert.NotNull(dialog);
        var copy = dialog!.FindControl<Button>("CopyButton")!;
        for (var i = 0; i < 80 && !copy.IsEffectivelyEnabled; i++) { await Task.Delay(25); Dispatcher.UIThread.RunJobs(); }
        RealClick(copy);
        await pending; await Settle(4);
        Assert.Contains("Copied 10 rows and 72 columns", vm.NoticeText);
        w.Close();
    }

    [AvaloniaFact]
    public async Task WithPermissionAManualStopStillAsksWhenTheSilentSwitchCannotRestore()
    {
        // e.g. a company proxy was on before recording: the permission cannot put it back, a password can
        var fake = new ProxyFake(silentAllowed: true) { SilentResult = _ => (false, "sudo: a password is required") };
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            await vm.StopAsync();
            Assert.Equal(3, fake.Silent);                                              // silent tries first
            Assert.Equal(1, fake.Prompted);                                            // then the password, since you are here
            Assert.False(vm.ProxyStillOn);
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task ALateCheckDoesNotTouchTheProxyOfANewRecording()
    {
        MainViewModel.WatchInterval = TimeSpan.FromMilliseconds(30);
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = _ => (false, "User canceled. (-128)") };
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            await vm.StopAsync();
            Assert.True(vm.ProxyStillOn);
            vm.IsCapturing = true;                                                      // a new recording started
            MainViewModel.CanRestoreSilently = () => true;
            fake.On = false;
            await Settle(12);
            Assert.Equal(0, fake.Silent);                                              // no switch-off while recording
            Assert.NotEqual("Your proxy is off now.", vm.Status);
        }
        finally { ProxyFake.Reset(); }
    }

    // ---------- review round 1: proxy switch-off ----------

    [AvaloniaFact]
    public async Task WithAnEarlierProxyAManualStopAsksForThePasswordStraightAway()
    {
        // a company proxy was on before recording: the no-password permission cannot put it back, so no silent tries
        var fake = new ProxyFake(silentAllowed: true) { SilentResult = _ => (false, "sudo: a password is required") };
        MainViewModel.HasEarlierProxy = () => true;
        MainViewModel.RetryDelay = TimeSpan.FromSeconds(2);                        // the real delay: a silent retry would show
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await vm.StopAsync();
            Assert.Equal(0, fake.Silent);
            Assert.Equal(1, fake.Prompted);
            Assert.False(vm.ProxyStillOn);
            Assert.True(sw.ElapsedMilliseconds < 1500, $"the prompt came after {sw.ElapsedMilliseconds} ms");
        }
        finally { MainViewModel.RetryDelay = TimeSpan.FromMilliseconds(5); ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task WithAnEarlierProxyAutoStopWaitsForYouAndDoesNotRetrySilently()
    {
        var clock = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        MainViewModel.Now = () => clock;
        MainViewModel.WatchInterval = TimeSpan.FromMilliseconds(20);
        var fake = new ProxyFake(silentAllowed: true) { SilentResult = _ => (false, "sudo: a password is required") };
        MainViewModel.HasEarlierProxy = () => true;
        try
        {
            var (_, vm, _) = Open(false);
            await IdleStop(vm, d => clock += d);
            Assert.False(vm.IsCapturing);
            Assert.Equal(0, fake.Prompted);                                            // nobody is there to answer
            Assert.Equal(0, fake.Silent);                                              // and a silent try cannot work
            Assert.True(vm.ProxyStillOn);
            Assert.Contains("Putting back the proxy you had before recording", vm.LeftoverDetail);
            await Settle(12);                                                           // several watch rounds
            Assert.Equal(0, fake.Silent);
            Assert.True(vm.ProxyStillOn);

            vm.UserIsBack(activated: false);                                            // back: ask once
            await Settle(6);
            Assert.Equal(1, fake.Prompted);
            Assert.False(vm.ProxyStillOn);
            vm.AutoStop = false;
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task TheAutoStopOfferDoesNotPromiseASilentSwitchOffWhenAnEarlierProxyMustBePutBack()
    {
        var keepInstall = RulesVm.InstallPermission;
        MainViewModel.IsMac = () => true;
        MainViewModel.HasEarlierProxy = () => true;
        RulesVm.InstallPermission = () => (true, "Done.");
        try
        {
            var (_, vm, ui) = Open(false);
            ui.ConfirmAnswer = true;
            vm.AutoStop = true;
            await Settle(6);
            Assert.DoesNotContain("now switch the proxy off without asking for a password", vm.Status);
            Assert.Contains("still needs your password", vm.Status);
            vm.AutoStop = false;
        }
        finally { RulesVm.InstallPermission = keepInstall; ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task AFailedProxyCheckIsNotTakenAsOff()
    {
        MainViewModel.WatchInterval = TimeSpan.FromMilliseconds(20);
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = _ => (false, "User canceled. (-128)") };
        bool? check = null;                                                             // networksetup timed out, say
        MainViewModel.ProxyPointsHere = _ => check;
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            await vm.StopAsync();
            Assert.True(vm.ProxyStillOn);                                              // not "the proxy is off"
            await Settle(10);
            Assert.True(vm.ProxyStillOn);                                              // the watch keeps going
            check = false;                                                              // a real answer: it is off
            for (var i = 0; i < 60 && vm.ProxyStillOn; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
            Assert.False(vm.ProxyStillOn);
            Assert.Equal("Your proxy is off now.", vm.Status);
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task ARecordThatFailsToStartKeepsWatchingTheLeftoverProxy()
    {
        MainViewModel.WatchInterval = TimeSpan.FromMilliseconds(20);
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = _ => (false, "User canceled. (-128)") };
        var keepApps = MainViewModel.GetRunningApps;
        MainViewModel.GetRunningApps = () => Task.FromResult(new List<AppEntry> { new("Demo App", "demo.app") { IsRunning = true } });
        MainViewModel.CertIsTrusted = _ => true;
        MainViewModel.EnableSystemProxy = _ => (false, "denied in this test");
        try
        {
            var (_, vm, _) = Open(false);
            await vm.RefreshAppsAsync();
            vm.Others.Concat(vm.Favorites).First(a => a.Key == "demo.app").IsSelected = true;
            vm.IsCapturing = true;
            await vm.StopAsync();
            Assert.True(vm.ProxyStillOn);
            await vm.ToggleCaptureCommand.ExecuteAsync(null);                           // Record: the proxy cannot be set
            Assert.False(vm.IsCapturing);
            Assert.Contains("Could not set the system proxy", vm.Status);
            Assert.True(vm.ProxyStillOn);
            fake.On = false;                                                            // switched off in System Settings
            for (var i = 0; i < 60 && vm.ProxyStillOn; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
            Assert.False(vm.ProxyStillOn);                                              // still noticed
        }
        finally
        {
            MainViewModel.GetRunningApps = keepApps;
            MainViewModel.CertIsTrusted = _ => true; MainViewModel.EnableSystemProxy = _ => (false, "not in tests");
            ProxyFake.Reset();
        }
    }

    [AvaloniaFact]
    public async Task TheTopLineSaysTheProxyIsStillOnOnEveryPage()
    {
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = _ => (false, "User canceled. (-128)") };
        try
        {
            var (w, vm, _) = Open();
            Assert.Equal("Proxy off", vm.ProxyStateTitle);
            vm.IsCapturing = true;
            await vm.StopAsync();
            Assert.True(vm.ProxyStillOn);
            Assert.Equal("Proxy still on", vm.ProxyStateTitle);
            Assert.True(w.FindControl<Button>("FixProxyButton")!.IsEffectivelyVisible);
            Assert.True(w.FindControl<Avalonia.Controls.Shapes.Ellipse>("ProxyLeftOnDot")!.IsEffectivelyVisible);
            vm.ShowPageCommand.Execute("Runner");                                     
            Dispatcher.UIThread.RunJobs();
            Assert.True(w.FindControl<Button>("FixProxyButton")!.IsEffectivelyVisible);
            Shot(w, "36-proxy-still-on-other-page");
            vm.ShowPageCommand.Execute("Capture");
            Shot(w, "37-proxy-still-on-capture");

            fake.PromptResult = _ => (true, "Done.");
            await vm.FixLeftoverProxyCommand.ExecuteAsync(null);
            Assert.False(vm.ProxyStillOn);
            Assert.Equal("Proxy off", vm.ProxyStateTitle);
            Assert.False(w.FindControl<Button>("FixProxyButton")!.IsEffectivelyVisible);

            vm.LeftoverProxy = "Wi-Fi: 127.0.0.1:9999";                                 // a dead proxy from a crash
            Assert.Equal("Proxy still on", vm.ProxyStateTitle);
            Assert.Contains("dead proxy", vm.ProxyStateDetail);
            vm.LeftoverProxy = "";
            w.Close();
        }
        finally { ProxyFake.Reset(); }
    }

    // ---------- review round 2: quitting, crash leftovers and out-of-date settings ----------

    static async Task WaitUntil(Func<bool> done) { for (var i = 0; i < 100 && !done(); i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); } Assert.True(done()); }

    [AvaloniaTheory]
    [InlineData(true, 1)]    // the running switch-off works: a second one would switch off a restored company proxy
    [InlineData(false, 2)]   // it is cancelled: quitting must try again
    public async Task QuittingWhileStopIsStillSwitchingOffDoesNotLeaveTheProxyOn(bool firstWorks, int prompts)
    {
        using var gate = new ManualResetEventSlim();
        var fake = new ProxyFake(silentAllowed: false);
        fake.PromptResult = n => { if (n > 1) return (true, "Done."); gate.Wait(5000); return firstWorks ? (true, "Done.") : (false, "User canceled. (-128)"); };
        if (firstWorks) MainViewModel.ProxyPointsHere = _ => fake.On ? true : null;       // even when the check afterwards fails
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            var stop = vm.StopAsync();
            await WaitUntil(() => fake.Prompted == 1);
            Assert.Equal("Switching proxy off…", vm.ProxyStateTitle);                     // not "Proxy off" while it is still on
            Assert.False(vm.ProxyIsOffCard);
            _ = Task.Delay(100).ContinueWith(_ => gate.Set());
            vm.Dispose();
            Assert.False(fake.On);
            Assert.Equal(prompts, fake.Prompted);
            await stop; await Settle(4);
            Assert.Equal(prompts, fake.Prompted);                                         // nothing more runs after quitting
        }
        finally { gate.Set(); ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task QuittingBetweenSilentRetriesSwitchesTheProxyOff()
    {
        var fake = new ProxyFake(silentAllowed: true) { SilentResult = _ => (false, "busy") };
        MainViewModel.RetryDelay = TimeSpan.FromSeconds(2);
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            var stop = vm.StopAsync();
            await WaitUntil(() => fake.Silent == 1);
            await Settle(2);
            var tries = fake.Silent;
            vm.Dispose();
            Assert.False(fake.On);
            await stop;
            Assert.Equal((tries, 1), (fake.Silent, fake.Prompted));                       // no retry after quitting
        }
        finally { MainViewModel.RetryDelay = TimeSpan.FromMilliseconds(5); ProxyFake.Reset(); }
    }

    [AvaloniaTheory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]   // replaced in System Settings while recording: not ours to undo
    [InlineData(null, 1)]    // could not be checked: assume it is ours
    public void QuittingWhileRecordingOnlySwitchesOffOurOwnProxy(bool? pointsHere, int prompts)
    {
        var fake = new ProxyFake(silentAllowed: false);
        MainViewModel.ProxyPointsHere = _ => pointsHere;
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            vm.Dispose();
            Assert.Equal(prompts, fake.Prompted);
        }
        finally { ProxyFake.Reset(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]       // Stop
    [InlineData(false)]      // quit while Record is still switching on
    public async Task RecordAfterACrashLeftoverEndsWithoutAFalseWarning(bool stopFirst)
    {
        using var gate = new ManualResetEventSlim(stopFirst);
        var fake = new ProxyFake(silentAllowed: false) { On = false };
        var keepApps = MainViewModel.GetRunningApps;
        var enabled = 0;
        MainViewModel.GetRunningApps = () => Task.FromResult(new List<AppEntry> { new("Demo App", "demo.app") { IsRunning = true } });
        MainViewModel.EnableSystemProxy = _ => { enabled++; gate.Wait(5000); fake.On = true; return (true, "Done."); };
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = false;
            await vm.RefreshAppsAsync();
            vm.Others.Concat(vm.Favorites).First(a => a.Key == "demo.app").IsSelected = true;
            vm.LeftoverProxy = "Wi-Fi: 127.0.0.1:9999";
            var record = vm.ToggleCaptureCommand.ExecuteAsync(null);
            await WaitUntil(() => enabled == 1);
            if (!stopFirst)
            {
                _ = Task.Delay(100).ContinueWith(_ => gate.Set());
                vm.Dispose();
                Assert.False(fake.On);
                await record;
                Assert.False(vm.IsCapturing);
                Assert.Equal(1, fake.Prompted);
                return;
            }
            await record;
            Assert.True(vm.IsCapturing);
            Assert.False(vm.HasLeftoverProxy);
            await vm.StopAsync();
            Assert.False(vm.HasLeftoverProxy);
            Assert.Equal("Proxy off", vm.ProxyStateTitle);
            vm.Dispose();
            Assert.Equal(1, fake.Prompted);
        }
        finally
        {
            gate.Set();
            MainViewModel.GetRunningApps = keepApps; MainViewModel.EnableSystemProxy = _ => (false, "not in tests");
            ProxyFake.Reset();
        }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]   // fixed elsewhere meanwhile
    [InlineData(null, true)]     // could not be read: change nothing, keep the warning
    public async Task FixNowLooksAgainBeforeItChangesAnything(bool? found, bool stillWarned)
    {
        var fake = new ProxyFake(silentAllowed: false);
        MainViewModel.DetectLeftoverProxy = () => (found, "");
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = false;
            await Settle(4);
            vm.LeftoverProxy = "Wi-Fi: 127.0.0.1:9999";
            await vm.FixLeftoverProxyCommand.ExecuteAsync(null);
            Assert.Equal(0, fake.Prompted);
            Assert.Equal(stillWarned, vm.HasLeftoverProxy);
        }
        finally { MainViewModel.DetectLeftoverProxy = () => (false, ""); ProxyFake.Reset(); }
    }

    [AvaloniaFact]
    public async Task AProxyChangedElsewhereIsLeftAloneAndTheEarlierOneForgotten()
    {
        MainViewModel.WatchInterval = TimeSpan.FromMilliseconds(20);
        var fake = new ProxyFake(silentAllowed: false) { PromptResult = _ => (false, "User canceled. (-128)") };
        try
        {
            var (_, vm, _) = Open(false);
            vm.IsCapturing = true;
            await vm.StopAsync();                                                         // cancelled
            Assert.Equal(0, fake.Forgot);
            fake.On = false;                                                              // then changed in System Settings
            await WaitUntil(() => !vm.ProxyStillOn);
            Assert.True(fake.Forgot > 0);

            var before = fake.Forgot;
            vm.IsCapturing = true;                                                        // changed while recording
            await vm.StopAsync();
            Assert.False(vm.ProxyStillOn);
            Assert.Equal(1, fake.Prompted);                                               // only the first Stop asked
            Assert.True(fake.Forgot > before);
        }
        finally { ProxyFake.Reset(); }
    }

    // ---------- review round 1: layout ----------

    [AvaloniaFact]
    public async Task RequestListShowsStatusAndTimeAtTheMinimumSizeAndAppTypeSizeWhenWide()
    {
        var probe = new MainWindow();
        Assert.True(probe.MinWidth <= 980 && probe.MinHeight <= 600, $"minimum {probe.MinWidth}x{probe.MinHeight}");
        foreach (var (width, height) in new[] { (probe.MinWidth, probe.MinHeight), (1100.0, 640.0), (1360.0, 860.0), (1440.0, 900.0), (1920.0, 1080.0) })
        {
            var w = new MainWindow { Width = width, Height = height };
            w.ViewModel.Ui = new FakeUi();
            Samples.Fill(w.ViewModel);
            w.Show();
            await Settle(4);
            var grid = w.FindControl<DataGrid>("FlowGrid")!;
            DataGridColumn Col(string h) => grid.Columns.First(c => Equals(c.Header, h));
            Assert.True(Col("Status").IsVisible && Col("Time").IsVisible, $"{width}: Status and Time shown");
            var used = grid.Columns.Where(c => c.IsVisible).Sum(c => c.ActualWidth);
            Assert.True(used <= grid.Bounds.Width + 1, $"{width}: columns {used:0} px in a {grid.Bounds.Width:0} px list");
            Assert.True(Col("Host and path").ActualWidth >= 99, $"{width}: host column {Col("Host and path").ActualWidth:0} px");
            if (width >= 1900) Assert.True(Col("App").IsVisible && Col("Type").IsVisible && Col("Size").IsVisible, "all columns at 1920");
            if (width >= 1360) Assert.True(Col("App").IsVisible, $"App at {width} (list {grid.Bounds.Width:0} px)");
            if (width >= 1440) Assert.True(Col("#").IsVisible, $"# at {width} (list {grid.Bounds.Width:0} px)");
            var search = w.FindControl<TextBox>("SearchBox")!;
            var x1 = search.TranslatePoint(new Point(0, 0), w)!.Value.X;
            w.ViewModel.AddFlow(Samples.Make(99, "SampleClinic", "GET", "https://api.example.com/x", 200, "application/json", "", "application/json", "{}", 5));
            w.ViewModel.FooterText = "A much longer subtitle with many more requests and megabytes than before · oldest dropped";
            await Settle(2);
            var x2 = search.TranslatePoint(new Point(0, 0), w)!.Value.X;
            if (width >= 1440) Assert.Equal(x1, x2);                                    // the search box does not move
            w.Close();
        }
    }

    [AvaloniaFact]
    public void JsonTreeButtonsAreHiddenForBinaryOrEmptyBodies()
    {
        var (w, vm, _) = Open();
        var toggle = w.FindControl<Button>("TreeToggleButton")!;
        vm.SelectedFlow = vm.Flows.First(f => f.Id == 1);                              // JSON
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.HasJsonTree);
        Assert.True(toggle.IsVisible);
        vm.ShowTree = false;                                                            // text mode: still there to switch back
        Assert.True(vm.HasJsonTree);
        vm.ShowTree = true;
        vm.SelectedFlow = vm.Flows.First(f => f.Id == 4);                              // a font: binary, no request body
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.HasJsonTree);
        Assert.False(toggle.IsVisible);
        Assert.False(w.FindControl<Button>("ExpandAllButton")!.IsVisible);
        Assert.False(w.FindControl<Button>("CollapseAllButton")!.IsVisible);
        w.Close();
    }

    [AvaloniaFact]
    public void SlowNetworkPresetShowsWhichOneIsOn()
    {
        var rvm = new RulesVm(new AppSettings { DelayMs = 0 }, 2);
        Assert.True(rvm.IsDelayOff);
        rvm.SetDelayCommand.Execute("1000");
        Assert.False(rvm.IsDelayOff);
        Assert.True(rvm.IsDelay1000);
        rvm.DelayText = "250";                                                          // a custom value: no preset is on
        Assert.False(rvm.IsDelayOff || rvm.IsDelay300 || rvm.IsDelay1000 || rvm.IsDelay3000);
        rvm.DelayText = "3000";
        var rw = new RulesWindow(rvm); rw.Show();
        ShowCard(rw, "SlowNetworkCard");
        var on = rw.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("chip") && b.Classes.Contains("on")).ToList();
        Assert.Equal("3 s", Assert.Single(on).Content);
        Shot(rw, "38-slow-network-preset-on");
        rw.Close();
    }

    // ---------- review round 1: saving and timers ----------

    [AvaloniaFact]
    public async Task SavingAHarIntoAFolderThatDoesNotExistShowsAnErrorInsteadOfCrashing()
    {
        var (_, vm, ui) = Open(false);
        ui.SavePath = Path.Combine(Path.GetTempPath(), "ts-missing-" + Guid.NewGuid().ToString("N")[..6], "x.har");
        await vm.SaveHarCommand.ExecuteAsync(null);
        Assert.True(vm.NoticeIsError);
        Assert.StartsWith("Could not save the HAR file.", vm.Status);
        ui.SavePath = Path.Combine(Path.GetTempPath(), "ts-ok-" + Guid.NewGuid().ToString("N")[..6] + ".har");
        await vm.SaveHarCommand.ExecuteAsync(null);
        Assert.True(vm.NoticeIsSuccess);
        Assert.Contains("Saved 4 requests", vm.Status);
        Assert.False(File.Exists(ui.SavePath + ".part"));
    }

    [AvaloniaFact]
    public async Task AFailureListingRunningAppsDoesNotEndTheApp()
    {
        var keep = MainViewModel.GetRunningApps;
        try
        {
            var (_, vm, _) = Open(false);
            MainViewModel.GetRunningApps = () => throw new InvalidOperationException("access denied");
            await vm.RefreshAppsAsync();                                                // no exception: the next tick tries again
            MainViewModel.GetRunningApps = () => Task.FromException<List<AppEntry>>(new IOException("busy"));
            await vm.RefreshAppsAsync();
            MainViewModel.GetRunningApps = () => Task.FromResult(new List<AppEntry> { new("Demo App", "demo.app") { IsRunning = true } });
            await vm.RefreshAppsAsync();
            Assert.Contains(vm.Others.Concat(vm.Favorites), a => a.Key == "demo.app");
        }
        finally { MainViewModel.GetRunningApps = keep; }
    }
}
