using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using TrafficScope.ViewModels;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

/// <summary>
/// The Runner page, driven through the real controls: preparing, checking, confirming and following a run. Own temp
/// folder, secrets in memory. Requests go to a fake sender, or with the real sender to a server on 127.0.0.1.
/// </summary>
public partial class RunnerRunUiTests
{
    const string Token = "eyJ-run-secret-token-987654";

    /// <summary>A tiny server: answers by the request body and counts what really arrived.</summary>
    sealed class RowServer : IDisposable
    {
        readonly TcpListener _l = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        public ConcurrentQueue<(string Head, string Body)> Requests { get; } = new();
        public Func<string, (int Status, string Body, bool Hang)> Answer = _ => (200, """{"status":200,"id":"N1"}""", false);
        public string Url { get; }
        public RowServer() { _l.Start(); Url = $"http://127.0.0.1:{((IPEndPoint)_l.LocalEndpoint).Port}"; _ = Accept(); }
        async Task Accept() { try { while (true) { var c = await _l.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => Serve(c)); } } catch { } }
        async Task Serve(TcpClient c)
        {
            using var _ = c;
            try
            {
                var s = c.GetStream();
                var all = new List<byte>(); var buf = new byte[4096]; var split = -1; var length = 0; string head = "";
                while (split < 0 || all.Count < split + 4 + length)
                {
                    var n = await s.ReadAsync(buf, _stop.Token);
                    if (n == 0) return;
                    all.AddRange(buf.AsSpan(0, n));
                    if (split < 0 && (split = Encoding.Latin1.GetString(all.ToArray()).IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                    {
                        head = Encoding.Latin1.GetString(all.ToArray(), 0, split);
                        length = head.Split("\r\n").Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(l => int.Parse(l[15..])).FirstOrDefault();
                    }
                }
                var body = Encoding.UTF8.GetString(all.ToArray(), split + 4, length);
                Requests.Enqueue((head, body));
                var a = Answer(body);
                if (a.Hang) { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
                var bytes = Encoding.UTF8.GetBytes(a.Body);
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {a.Status} X\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                await s.WriteAsync(bytes);
            }
            catch { }
        }
        public void Dispose() { _stop.Cancel(); _l.Stop(); }
    }

    /// <summary>Answers in memory; a row can be held until the test lets it go.</summary>
    sealed class FakeSender : IRequestSender
    {
        public ConcurrentQueue<string> Bodies { get; } = new();
        public Func<string, SendResult> Answer = _ => Ok();
        public volatile TaskCompletionSource? Hold;
        public static SendResult Ok(int status = 200, string body = """{"status":200,"id":"N1"}""", params KeyValuePair<string, string>[] headers) => new()
        { Transport = TransportOutcome.Responded, Status = status, Body = Encoding.UTF8.GetBytes(body), BodyLength = body.Length, ContentType = "application/json", Headers = [new("Content-Type", "application/json"), .. headers], Duration = TimeSpan.FromMilliseconds(42) };
        public async Task<SendResult> SendAsync(PreparedRequest r, SendOptions o, CancellationToken ct)
        {
            var body = Encoding.UTF8.GetString(r.Body ?? []);
            Bodies.Enqueue(body);
            if (Hold is { } h)
                try { await h.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { return new() { Transport = TransportOutcome.Unknown, Error = "The connection was cut.", FailedAt = SendPhase.AwaitingResponse }; }
            return Answer(body);
        }
    }

    sealed class RunUi(MainWindow w) : IRunnerUi
    {
        IRunnerUi Real => w;
        public string? DataPath, SavePath, SuggestedName;
        public Task<string?> AskTextAsync(string a, string b, string c, string d, Func<string, string?> e) => Real.AskTextAsync(a, b, c, d, e);
        public string Clipboard = "";
        public Task SetClipboardAsync(string text) { Clipboard = text; return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string a, string b, string c) => Real.ConfirmAsync(a, b, c);
        public Task<SaveChoice> AskUnsavedAsync(string what) => Real.AskUnsavedAsync(what);
        public Task<string?> PickImportFileAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickExportFileAsync(string name) => Task.FromResult<string?>(null);
        public Task<string?> PickDataFileAsync() => Task.FromResult(DataPath);
        public Task<string?> PickSaveFileAsync(string title, string name) { SuggestedName = name; return Task.FromResult(SavePath); }
        public Task<bool> ShowImportAsync(ImportVm m) => Real.ShowImportAsync(m);
        public Task ShowEnvironmentsAsync(EnvironmentsVm m) => Real.ShowEnvironmentsAsync(m);
        public Task<bool> ShowAddToCollectionAsync(AddToCollectionVm m) => Real.ShowAddToCollectionAsync(m);
    }

    sealed class Bench : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "ts-run-" + Guid.NewGuid().ToString("N")[..8]);
        public readonly InMemorySecretStore Secrets = new();
        public readonly RunnerHost Host;
        public readonly RunCollection Collection;
        public readonly RunEnvironment Env;
        public MainWindow W = null!;
        public RunUi Ui = null!;
        public MainViewModel Vm => W.ViewModel;
        public RunnerVm Run => Vm.Runner.Run;
        public RunSetupVm Setup => Run.Setup;
        public RunSessionVm Session => Run.Session!;

        public Bench(string baseUrl, bool production, IRequestSender? sender)
        {
            Directory.CreateDirectory(Dir);
            Host = new RunnerHost(Dir, Secrets, sender ?? new HttpSender());
            Collection = new RunCollection
            {
                Name = "Item master", Variables = [new("token", Token) { Secret = true }],
                Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "{{token}}" } },
                Items = [new RequestItem { Name = "Add item", Method = "POST", Url = "{{baseUrl}}/items", Headers = [new("Content-Type", "application/json")],
                    Body = new RequestBody { Mode = BodyMode.Raw, Language = "json", Raw = "{\n  \"code\": \"{{code}}\",\n  \"name\": \"{{name}}\",\n  \"rate\": {{rate}}\n}" },
                    SuccessRule = new SuccessRule { All = [Condition.JsonEquals("$.status", "200")], ErrorMessagePath = "$.message", CreatedIdPath = "$.id", AlreadyExists = Condition.JsonContains("$.message", "already exists") } }],
            };
            Env = new RunEnvironment { Name = production ? "Live" : "Test", IsProduction = production, Variables = [new("baseUrl", baseUrl)] };
            Assert.True(Host.Collections.SaveCollection(Collection).Ok);
            Assert.True(Host.Collections.SaveEnvironment(Env).Ok);
        }

        public string Csv(string text, string name = "items.csv") { var p = Path.Combine(Dir, name); File.WriteAllText(p, text); return p; }

        public async Task<Bench> Open(string? data, int width = 1440, int height = 900, bool typeIsNumber = true)
        {
            var before = RunnerHost.Create;
            RunnerHost.Create = () => Host;
            try { W = new MainWindow { Width = width, Height = height }; } finally { RunnerHost.Create = before; }
            Vm.Ui = new FakeUi();
            Vm.Runner.Ui = Ui = new RunUi(W);
            W.Show();
            await Idle();
            Click(W.FindControl<Button>("NavRunner")!);
            await Until(() => Setup.Collections.Count > 0, "collections");
            await Idle();
            Pick("RunEnvironmentBox", Env.Name);
            if (data is not null) await Load(data);
            if (typeIsNumber && Setup.HasColumns) { SetType("rate", "Number"); await Idle(); }
            return this;
        }

        public async Task Load(string path) { Ui.DataPath = path; Click(Find<Button>("ChooseFileButton")); await Until(() => !Setup.IsReading && Setup.HasFile); await Idle(); }
        public T Find<T>(string name, Visual? root = null) where T : Control =>
            (root ?? W).GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name && c.IsEffectivelyVisible) ?? throw new Xunit.Sdk.XunitException($"{name} is not on the screen");
        public bool Shown(string name) => W.GetVisualDescendants().OfType<Control>().Any(c => c.Name == name && c.IsEffectivelyVisible);
        public string Text(string name) => Find<TextBlock>(name).Text ?? "";
        public void Pick(string box, string item) { var c = Find<ComboBox>(box); c.SelectedItem = c.Items.Single(i => i!.ToString() == item); Dispatcher.UIThread.RunJobs(); }
        public T Cell<T>(string column, string name) where T : Control
        {
            var list = Find<ListBox>("ColumnList");
            var vm = Setup.Columns.Single(c => c.Column == column);
            list.ScrollIntoView(vm); Dispatcher.UIThread.RunJobs();
            return Find<T>(name, list.ContainerFromItem(vm)!);
        }
        public void SetType(string column, string type) { var c = Cell<ComboBox>(column, "TypeBox"); c.SelectedItem = c.Items.Single(i => i!.ToString() == type); Dispatcher.UIThread.RunJobs(); }
        public void Key(string column) => Click(Cell<CheckBox>(column, "KeyBox"));
        public async Task Check() { Click(Find<Button>("CheckButton")); await Until(() => Setup.HasCheck && !Setup.IsChecking, "check: " + Setup.CheckHint); await Idle(); }
        public bool CanStart => Find<Button>("StartButton").IsEffectivelyEnabled;
        public async Task Start(string? delay = "0", string? test = null, string? timeout = null, string? stopAfter = null)
        {
            if (delay is not null) Type(Find<TextBox>("DelayBox"), delay);
            if (test is not null) Type(Find<TextBox>("TestRowsBox"), test);
            if (timeout is not null) Type(Find<TextBox>("TimeoutBox"), timeout);
            if (stopAfter is not null) Type(Find<TextBox>("StopAfterBox"), stopAfter);
            Click(Find<Button>("StartButton"));
            await Until(() => !Setup.IsStarting, "start");
            await Idle();
        }
        public Task WaitFor(RunStatus s) => Until(() => Run.Session is { } r && r.Status == s, $"status {s}, now {Run.Session?.Status} {Run.Session?.StateTitle}");
        public async Task End() { await Until(() => Run.Session is { IsEnded: true }, "end of the run"); await Idle(); }
        public RunRowVm Row(int n) => Session.Rows.Find(n)!;
        public int Chip(RowGroup g) => Session.Rows.Chips.Single(c => c.Group == g).Count;
        public Button ChipButton(RowGroup g) => Find<ItemsControl>("StatusChips").GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is RowChipVm c && c.Group == g);
        public async Task<Window> NextDialog() { await Until(() => W.OwnedWindows.Count > 0, "dialog"); await Idle(); return W.OwnedWindows.Last(); }
        public Button DialogButton(Window d, string text) => d.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == text);
        public void Theme(string t) { Vm.Settings.Theme = t; Vm.ApplyTheme(); }

        public void Shot(string name)
        {
            for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
            var frame = W.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("TS_SHOT_DIR") is not { Length: > 0 } dir) return;
            Directory.CreateDirectory(dir);
            frame!.Save(Path.Combine(dir, name + ".png"));
        }
        public void ScrollTo(double y) { Find<ScrollViewer>("SetupScroll").Offset = new Vector(0, y); Dispatcher.UIThread.RunJobs(); }

        public void Dispose()
        {
            foreach (var o in W.OwnedWindows.ToList()) o.Close();
            if (Run.Session is { IsEnded: false } s) { s.Engine.Abort(); for (var i = 0; i < 500 && !s.IsEnded; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); } }
            Theme("Light");
            W.Close();
            try { Directory.Delete(Dir, true); } catch { }
        }
    }

    const string FiveRows = "code,name,rate\n007731,Paracetamol,1.50\nB2,Gauze,2\nC3,Syringe,3\nD4,Mask,4\nE5,Glove,5\n";
    static (int, string, bool) Reply(int status, string message) => (status, $$"""{"status":{{status}},"message":"{{message}}"}""", false);
    static string CodeOf(string body) => System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("code").GetString()!;

    // ───────── preparing ─────────

    [AvaloniaFact]
    public async Task ChecksEveryRowShowsReasonsAndPreviewsWithoutSending()
    {
        var before = NoSender.Calls;
        using var b = new Bench("https://uat.example.com", false, new NoSender());
        await b.Open(null, typeIsNumber: false);
        b.Shot("r01-empty");
        Assert.False(b.Shown("CheckButton"));
        Assert.False(b.CanStart);
        await b.Load(b.Csv("code,Name,rate,remark\n007731,Paracetamol,1.50,x\n,Gauze,2,\nC3,Syringe,abc,\n007731,Other,4,\nE5, Glove ,5,\n"));
        Assert.Contains("5 rows · 4 columns · UTF-8 · comma separated", b.Text("FileSummaryText"));
        Assert.Equal("Item master", b.Find<ComboBox>("RunCollectionBox").SelectedItem!.ToString());
        Assert.Equal(["007731", "Paracetamol", "1.50", "x"], b.Setup.Columns.Select(c => c.Sample));
        Assert.Equal("Not used", b.Cell<ComboBox>("Name", "VariableBox").SelectedItem!.ToString());   // another spelling is never matched silently
        Assert.Contains("Did you mean name", b.Setup.Columns[1].Note);
        await b.Setup.VariablesReady;
        Assert.DoesNotContain(b.Setup.OtherVariables, v => (v.Value ?? "").Contains(Token));

        await b.Check();                                                        // name has no value, rate is text without quotes
        Assert.Equal("0", b.Text("ReadyCount"));
        Assert.False(b.CanStart);
        Assert.Contains("Number", b.Setup.Columns.Single(c => c.Column == "rate").Note);

        var pick = b.Cell<ComboBox>("Name", "VariableBox");
        pick.SelectedItem = pick.Items.Single(i => i!.ToString() == "name");
        await Idle();
        Assert.False(b.Setup.HasCheck);                                         // a changed plan needs a new check
        Assert.Contains("Check the rows again", b.Text("CheckHintText"));
        b.SetType("rate", "Number");
        b.Key("code");
        await b.Check();
        Assert.Equal(("2", "2", "1", "0"), (b.Text("ReadyCount"), b.Text("BlockedCount"), b.Text("DuplicateCount"), b.Text("SentBeforeCount")));
        Assert.Equal([2, 3, 4], b.Setup.LeftOut.Select(r => r.Row));
        Assert.Contains("code", b.Setup.LeftOut[0].Reason);
        Click(b.Find<Button>("DuplicateTile"));
        Assert.Equal(4, Assert.Single(b.Setup.LeftOut).Row);
        Click(b.Find<Button>("DuplicateTile"));
        Assert.Equal(3, b.Setup.LeftOut.Count);

        // the preview is what the sender would get, with the secret masked
        Assert.Contains("POST https://uat.example.com/items", b.Text("RowPreview"));
        Assert.Contains("\"code\": \"007731\"", b.Text("RowPreview"));
        Assert.Contains("\"rate\": 1.50", b.Text("RowPreview"));
        Assert.DoesNotContain(Token, b.Text("RowPreview"));
        Click(b.Find<Button>("NextRowButton")); await Until(() => b.Setup.Preview.Contains("Gauze"));
        Assert.True(b.Setup.HasPreviewProblems);
        Assert.Equal("2 rows will be sent, 3 rows will not.", b.Text("SendText"));
        Assert.Equal("uat.example.com", b.Text("TargetHost"));
        Assert.True(b.Shown("ProductionOffBanner"));
        Assert.False(b.Shown("ConfirmationBox"));
        Assert.True(b.CanStart);
        b.Shot("r02-setup-top"); b.ScrollTo(520); b.Shot("r03-setup-check");

        // dry run: a file with every request, no secret in it, nothing sent
        b.Ui.SavePath = Path.Combine(b.Dir, "dry.jsonl");
        Click(b.Find<Button>("DryRunButton"));
        await Until(() => File.Exists(b.Ui.SavePath) && b.Setup.CanDryRun);
        Assert.StartsWith("Add_item_dry-run_", b.Ui.SuggestedName!.Replace(' ', '_'));
        var dry = File.ReadAllText(b.Ui.SavePath);
        Assert.Contains("007731", dry); Assert.DoesNotContain(Token, dry);
        Assert.Equal(before, NoSender.Calls);
        Assert.Empty(Directory.Exists(Path.Combine(b.Dir, "runs")) ? Directory.GetDirectories(Path.Combine(b.Dir, "runs")) : []);
    }

    [AvaloniaFact]
    public async Task AFileThatCannotBeUsedOrChangedOnDiskStopsTheStart()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv("not a table", "items.xlsx"));
        Assert.Contains("CSV UTF-8", b.Text("FileErrorText"));
        Assert.DoesNotContain("Excel", b.Text("FileErrorText"));
        Assert.False(b.Shown("CheckButton"));
        b.Shot("r04-bad-file");
        await b.Load(b.Csv("code,name,rate\nA1,One,1\nA2,Two\n"));
        Assert.Contains("different number of values", b.Text("FileWarningText"));
        var path = b.Csv(FiveRows);
        await b.Load(path);
        b.SetType("rate", "Number");
        await b.Check();
        Assert.True(b.CanStart);
        File.WriteAllText(path, FiveRows.Replace("Gauze", "Bandage"));            // changed after the check
        await b.Start();
        Assert.Null(b.Run.Session);
        Assert.Empty(sender.Bodies);
        Assert.True(b.Shown("FileChangedText"));
        Assert.False(b.CanStart);
        Click(b.Find<Button>("ReloadFileButton")); await Until(() => !b.Setup.FileChangedOnDisk && !b.Setup.IsReading); await Idle();
        Assert.Equal("Number", b.Cell<ComboBox>("rate", "TypeBox").SelectedItem!.ToString());   // the choices stay
        Assert.False(b.CanStart);                                                 // but the rows have to be checked again
        await b.Check();
        Assert.True(b.CanStart);
        Type(b.Find<TextBox>("DelayBox"), "abc");
        Assert.False(b.CanStart); Assert.Contains("Wait between rows", b.Text("OptionErrorText"));
        Assert.Empty(sender.Bodies);
    }

    [AvaloniaFact]
    public async Task AChangedRequestOrEnvironmentNeedsANewCheckAndANewConfirmation()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        Type(b.Find<TextBox>("ConfirmationBox"), "5 rows to api.example.com");
        Assert.True(b.CanStart);

        // the request is saved with another body on the Collections page
        Assert.True((await b.Vm.Runner.Library.ChangeCollectionAsync(b.Collection.Id, c => { c.AllRequests().First().Body.Raw = "{\"code\":\"{{code}}\",\"x\":1}"; return null; })).Ok);
        await Idle();
        Assert.False(b.Setup.HasCheck);
        Assert.False(b.CanStart);
        Assert.Contains("was changed", b.Text("CheckHintText"));
        await b.Check();
        Assert.Equal("", b.Find<TextBox>("ConfirmationBox").Text ?? "");           // typed for the old plan: gone
        Assert.False(b.CanStart);
        Assert.Contains("\"x\":1", b.Text("RowPreview"));

        Type(b.Find<TextBox>("ConfirmationBox"), "5 rows to api.example.com");
        b.Pick("RunEnvironmentBox", CollectionsVm.NoEnvironment.ToString()!);
        Assert.False(b.CanStart); Assert.False(b.Setup.HasCheck);
        Assert.Empty(sender.Bodies);
    }

    [AvaloniaFact]
    public async Task AProductionHostWithoutItsEnvironmentCannotStart()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        Assert.True(b.Host.Collections.SaveEnvironment(new RunEnvironment { Name = "Production", IsProduction = true, ProductionHosts = ["UAT.example.com"] }).Ok);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        Assert.Contains("is a production host of the environment \"Production\"", b.Text("CheckErrors"));
        Assert.False(b.CanStart);
        Assert.Empty(sender.Bodies);
    }

    [AvaloniaFact]
    public async Task AProductionRunNeedsASuccessRuleThatReadsTheAnswer()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        b.Collection.AllRequests().First().SuccessRule = new SuccessRule();
        Assert.True(b.Host.Collections.SaveCollection(b.Collection).Ok);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        Assert.Contains("body condition", b.Text("CheckErrors"));
        Type(b.Find<TextBox>("ConfirmationBox"), "5 rows to api.example.com");
        Assert.False(b.CanStart);
        Assert.Empty(sender.Bodies);
    }

    [AvaloniaFact]
    public async Task TheConfirmationCannotBePastedAndAnyOtherTextIsRefused()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await b.Open(b.Csv(FiveRows));
        Assert.True(b.Shown("SetupProductionMark"));
        await b.Check();
        Assert.True(b.Shown("ConfirmProductionMark"));
        Assert.Equal("5 rows to api.example.com", b.Text("ExpectedText"));
        var box = b.Find<TextBox>("ConfirmationBox");
        Assert.DoesNotContain("api.example.com", box.Watermark ?? "");
        await b.W.Clipboard!.SetTextAsync("5 rows to api.example.com");
        Click(box); box.Paste(); await Idle();
        Assert.Equal("", box.Text ?? "");
        foreach (var wrong in new[] { "5 rows to API.example.com", "4 rows to api.example.com", "5 rows to api.example.com ", "yes" })
        {
            Type(box, wrong);
            Assert.False(b.CanStart, wrong);
            Assert.True(b.Shown("ConfirmationHint"));
        }
        b.Shot("r05-production-wrong-text");
        Type(b.Find<TextBox>("TestRowsBox"), "0");                                // no way around the test row on production
        Type(box, "5 rows to api.example.com");
        Assert.False(b.CanStart); Assert.True(b.Shown("OptionErrorText"));
        Type(b.Find<TextBox>("TestRowsBox"), "1");
        Assert.True(b.CanStart);
        b.Shot("r06-production-ready");
        Assert.Empty(sender.Bodies);
    }

    sealed class CountingSecrets : ISecretStore
    {
        public readonly InMemorySecretStore Inner = new();
        public int Reads; public Action? WhileReading;
        public string? Get(string name) { Reads++; var v = Inner.Get(name); WhileReading?.Invoke(); return v; }
        public bool Set(string name, string value) => Inner.Set(name, value);
        public void Delete(string name) => Inner.Delete(name);
    }

    [Fact]
    public void RememberedSecretsNeverHideANewValue()
    {
        var store = new CountingSecrets();
        var cache = new SecretCache(store);
        cache.Set("t", "one");
        Assert.Equal(("one", "one", 1), (cache.Get("t"), cache.Get("t"), store.Reads));
        cache.Set("t", "two");
        Assert.Equal("two", cache.Get("t"));
        cache.Delete("t");
        Assert.Null(cache.Get("t"));
        cache.Set("t", "three");
        store.WhileReading = () => { store.WhileReading = null; cache.Set("t", "four"); };   // changed while an old value was being read
        cache.Get("t");
        Assert.Equal("four", cache.Get("t"));
    }

    // ───────── running, with a fake sender ─────────

    [AvaloniaFact]
    public async Task TheRunCardAndEveryPageButtonStayInSightInTheSmallestWindow()
    {
        MainViewModel.DetectLeftoverProxy = () => (true, "Wi-Fi: 127.0.0.1:59309");
        try
        {
            using var b = new Bench("https://uat.example.com", false, new FakeSender());
            await b.Open(b.Csv(FiveRows), 980, 600);
            await b.Check();
            await b.Start();                                                          // waits for the user after the test row
            await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
            foreach (var leftover in new[] { true, false })
            {
                MainViewModel.DetectLeftoverProxy = () => (leftover, leftover ? "Wi-Fi: 127.0.0.1:59309" : "");
                await b.Vm.CheckLeftoverProxyAsync();
                foreach (var page in new[] { "NavCapture", "NavCollections" })
                {
                    Click(b.W.FindControl<Button>(page)!); await Idle();
                    var at = $"{page}, proxy {(leftover ? "still on" : "off")}";
                    b.Shot($"r50-min-{page}-{(leftover ? "on" : "off")}");
                    var card = Box("RunCard"); var scroll = Box("SidebarScroll");
                    Assert.True(card.Height > 60 && card.Top >= scroll.Bottom - 0.5 && card.Bottom <= 600, $"{at}: run card {card}, menu {scroll}");
                    foreach (var name in new[] { "NavCapture", "NavCollections", "NavRunner", "NavRunHistory", "NavRules", "SettingsButton" })
                        Assert.True(Box(name).Bottom <= scroll.Bottom + 0.5, $"{at}: {name} {Box(name)} below {scroll.Bottom}");
                }
            }
            Rect Box(string name) { var c = b.W.FindControl<Control>(name)!; return new Rect(c.TranslatePoint(new Point(0, 0), b.W)!.Value, c.Bounds.Size); }
        }
        finally { MainViewModel.DetectLeftoverProxy = () => (false, ""); }
    }

    [AvaloniaFact]
    public async Task ARunGoesOnOnOtherPagesPausesResumesAndAsksBeforeTheAppCloses()
    {
        var sender = new FakeSender { Hold = new() };
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        await b.Start(test: "0");
        await Until(() => b.Run.Session?.CurrentRow == 1);
        Assert.Equal("Sending", b.Row(1).StatusText);
        Assert.Equal("Sending row 1", b.Text("CurrentText"));
        Assert.Equal("0 of 5 rows", b.Text("ProgressText"));
        b.Shot("r07-running");

        Click(b.Find<Button>("PauseButton"));                                     // takes effect after the row on its way
        await Until(() => b.Session.PauseAsked);
        Assert.Contains("finished first", b.Text("StateText"));
        Click(b.W.FindControl<Button>("NavCapture")!); await Idle();
        Assert.Equal("Run in progress", b.Text("RunCardTitle"));
        sender.Hold!.SetResult(); sender.Hold = null;
        await b.WaitFor(RunStatus.Paused); await Idle();
        Assert.Single(sender.Bodies);
        Assert.Equal("Run waits for you", b.Text("RunCardTitle"));
        Assert.StartsWith("1 of 5 rows", b.Text("RunCardText"));
        b.Shot("r08-sidebar-card");
        Click(b.Find<Button>("RunCardButton")); await Idle();
        Assert.Equal("Paused", b.Text("StateTitle"));
        Assert.False(b.Shown("RunCardButton"));

        sender.Hold = new();
        Click(b.Find<Button>("ResumeButton"));
        await Until(() => b.Session.CurrentRow == 2);

        // closing asks; staying keeps the run
        b.W.Close();
        var d = await b.NextDialog();
        Click(b.DialogButton(d, "Cancel")); await Idle();
        Assert.True(b.W.IsVisible); Assert.True(b.Session.IsActive);
        // a second run cannot be prepared meanwhile
        b.Vm.Runner.OpenRunner(new RunTarget(b.Collection.Id, b.Collection.AllRequests().First().Id, null)); await Idle();
        Assert.True(b.Session.IsActive);
        // stop and quit: the row on its way is finished first
        b.W.Close();
        d = await b.NextDialog();
        Click(b.DialogButton(d, "Stop and quit"));
        await Until(() => b.Session.IsStopping);
        Assert.True(b.W.IsVisible);
        sender.Hold!.SetResult(); sender.Hold = null;
        await Until(() => !b.W.IsVisible, "the window closes");
        Assert.True(b.Session.IsEnded);
        Assert.Equal(2, sender.Bodies.Count);
        Assert.Equal(["Success", "Success", "Not sent", "Not sent", "Not sent"], b.Session.Rows.All.Select(r => r.StatusText));
        Assert.Empty(b.Host.Runs.LoadUnfinished().Items.SelectMany(r => r.State.Rows).Where(r => r.State == Outcome.Unknown));
    }

    [AvaloniaFact]
    public async Task AbortAsksFirstAndTheRowBecomesUnknown()
    {
        var sender = new FakeSender { Hold = new() };
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        await b.Start(test: "0");
        await Until(() => b.Run.Session?.CurrentRow == 1);
        Click(b.Find<Button>("AbortButton"));
        var d = await b.NextDialog();
        Assert.Contains(d.GetVisualDescendants().OfType<TextBlock>(), t => (t.Text ?? "").Contains("becomes Unknown"));
        Click(b.DialogButton(d, "Cancel")); await Idle();
        Assert.True(b.Session.IsRunning);
        Click(b.Find<Button>("AbortButton"));
        Click(b.DialogButton(await b.NextDialog(), "Abort"));
        await b.End();
        Assert.Equal("Aborted", b.Text("StateTitle"));
        Assert.Contains("look in the target system", b.Text("StateText"));
        Assert.True(b.Row(1).IsUnknown);
        Assert.Equal((1, 4), (b.Chip(RowGroup.Unknown), b.Chip(RowGroup.NotSent)));
        Assert.Single(sender.Bodies);
        b.Shot("r09-aborted");
    }

    [AvaloniaFact]
    public async Task ExplainsWhenTheServerAsksToWaitAndWhenRowsKeepFailing()
    {
        var sender = new FakeSender { Answer = x => CodeOf(x) == "B2" ? FakeSender.Ok(429, """{"status":429,"message":"Too many requests"}""", new KeyValuePair<string, string>("Retry-After", "120")) : CodeOf(x) is "C3" or "D4" ? FakeSender.Ok(200, """{"status":400,"message":"Unit is missing"}""") : FakeSender.Ok() };
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        await b.Start(test: "0");
        await b.WaitFor(RunStatus.Paused); await Idle();
        Assert.Equal("Paused: the server asked to wait", b.Text("StateTitle"));
        Assert.StartsWith("Wait until", b.Text("WaitText"));
        Assert.True(b.Row(2).IsFailed);
        b.Shot("r10-retry-after");
        Click(b.Find<Button>("ResumeButton"));
        await b.End();
        Assert.Equal("Stopped: 3 rows in a row did not succeed", b.Text("StateTitle"));
        Assert.Equal(["007731", "B2", "C3", "D4"], sender.Bodies.Select(CodeOf));       // nothing twice, nothing after the stop
        Assert.StartsWith("Unit is missing", b.Row(4).Reason);
        Assert.Contains("1 row was not sent", b.Text("StateText"));
        b.Shot("r11-stopped-itself");
    }

    [AvaloniaFact]
    public async Task ARunRefusedByTheEngineSaysSoAndSendsNothing()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        using (b.Host.Runs.AcquireActiveLock("other").Value)                       // another run holds the lock
        {
            await b.Start();
            Assert.Null(b.Run.Session);
            Assert.StartsWith("Nothing was sent.", b.Text("StartErrorText"));
            Assert.Empty(sender.Bodies);
        }
        Assert.False(b.Run.IsActive);
        await b.Check();
        await b.Start(test: "0");
        await b.End();
        Assert.Equal(5, sender.Bodies.Count);
    }

    [AvaloniaFact]
    public async Task TenThousandRowsStaySmoothAndCountRight()
    {
        var sender = new FakeSender { Answer = x => CodeOf(x).EndsWith('7') ? FakeSender.Ok(200, """{"status":400,"message":"No"}""") : FakeSender.Ok() };
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv("code,name,rate\n" + string.Concat(Enumerable.Range(1, 10_000).Select(i => $"K{i:00000},Item {i},{i}\n"))));
        await b.Check();
        Assert.Equal(10_000, b.Setup.Check!.Ready);
        await b.Start(test: "0");
        // the UI thread must never be busy for long while rows come in
        var longest = TimeSpan.Zero; var watch = new System.Diagnostics.Stopwatch(); var filtered = false;
        // every row is flushed to disk before and after it is sent, so the time depends on the disk: only a run that stands still fails
        var sent = 0; var still = System.Diagnostics.Stopwatch.StartNew();
        while (!b.Session.IsEnded)
        {
            if (sender.Bodies.Count != sent) { sent = sender.Bodies.Count; still.Restart(); }
            Assert.True(still.Elapsed < TimeSpan.FromMinutes(1), $"no row sent for a minute, after {sent}");
            await Task.Delay(5);
            watch.Restart(); Dispatcher.UIThread.RunJobs(); watch.Stop();
            if (watch.Elapsed > longest) longest = watch.Elapsed;
            if (!filtered && b.Chip(RowGroup.Success) > 50) { filtered = true; Click(b.ChipButton(RowGroup.Failed)); }
            Assert.InRange(b.Find<DataGrid>("RowGrid").GetVisualDescendants().OfType<DataGridRow>().Count(), 0, 80);   // virtualised
        }
        await b.End();
        Assert.Equal((9000, 1000, 10_000), (b.Chip(RowGroup.Success), b.Chip(RowGroup.Failed), sender.Bodies.Count));
        Assert.Equal(1000, b.Session.Rows.Shown.Count);
        Assert.Equal(b.Session.Rows.Shown.Select(r => r.Row).Order(), b.Session.Rows.Shown.Select(r => r.Row));
        Click(b.ChipButton(RowGroup.All)); await Idle();
        Assert.Equal(10_000, b.Session.Rows.Shown.Count);
        Assert.True(longest < TimeSpan.FromMilliseconds(700), $"longest UI pause {longest.TotalMilliseconds:0} ms");
        Console.WriteLine($"longest UI pause {longest.TotalMilliseconds:0} ms");
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task FitsTheSmallestWindow(string theme)
    {
        var sender = new FakeSender { Answer = x => CodeOf(x) switch { "B2" => FakeSender.Ok(200, """{"status":400,"message":"Unit \"TBL\" is not known for this item group"}"""), "C3" => FakeSender.Ok(200, """{"status":409,"message":"C3 already exists"}"""), "D4" => new() { Transport = TransportOutcome.Unknown, Error = "No answer within 60 s.", FailedAt = SendPhase.AwaitingResponse }, _ => FakeSender.Ok() } };
        using var b = new Bench("https://api.example.com", true, sender);
        await b.Open(b.Csv(FiveRows), 980, 600);
        b.Theme(theme);
        var n = "r2" + (theme == "Dark" ? "d" : "l");
        await b.Check();
        b.Shot(n + "-setup1"); b.ScrollTo(420); b.Shot(n + "-setup2"); b.ScrollTo(900); b.Shot(n + "-setup3"); b.ScrollTo(5000);
        foreach (var name in new[] { "StartButton", "DryRunButton", "ConfirmationBox", "TargetHost" }) Inside(b, b.Find<Control>(name));
        Type(b.Find<TextBox>("ConfirmationBox"), "5 rows to api.example.com");
        b.Shot(n + "-setup4");
        await b.Start();
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        foreach (var name in new[] { "ContinueButton", "StopButton", "RowGrid", "StatusChips" }) Inside(b, b.Find<Control>(name));
        Assert.True(b.Find<DataGrid>("RowGrid").Bounds.Height > 100, "room for rows");
        b.Shot(n + "-test-row");
        Click(b.Find<Button>("ContinueButton"));
        await b.WaitFor(RunStatus.Paused); await Idle();
        Assert.True(b.Find<DataGrid>("RowGrid").Bounds.Height > 100, "room for rows");
        b.Shot(n + "-unknown");
        Click(b.Find<Button>("ResumeButton")); await b.End();
        b.Shot(n + "-end");
        b.W.Width = 1440; b.W.Height = 900; await Idle();
        b.Shot(n + "-end-wide");
        Click(b.Find<Button>("NewRunButton")); await Idle(); await b.Check();
        b.Shot(n + "-second-check-wide");
    }
    static void Inside(Bench b, Control c)
    {
        var p = c.TranslatePoint(default, b.W)!.Value;
        Assert.True(p.X >= 0 && p.X + c.Bounds.Width <= b.W.Bounds.Width + 0.5, $"{c.Name} is cut off at the side");
    }

    // ───────── running, with the real sender and a server on 127.0.0.1 ─────────

    [AvaloniaFact]
    public async Task FullProductionRunAgainstALocalServer()
    {
        using var server = new RowServer { Answer = x => CodeOf(x) switch { "B2" => Reply(400, "Unit is missing"), "C3" => Reply(409, "C3 already exists"), _ => (200, """{"status":200,"id":"N-17"}""", false) } };
        using var b = new Bench(server.Url, true, null);
        await b.Open(b.Csv("code,name,rate\n007731,Paracetamol,1.50\nB2,Gauze,2\nC3,Syringe,3\n,Blank,4\nE5,Glove,5\n"));
        b.Key("code");
        await b.Check();
        Assert.Empty(server.Requests);                                            // checking and previewing send nothing
        var expected = b.Text("ExpectedText");
        Assert.StartsWith("4 rows to http://127.0.0.1:", expected);
        Type(b.Find<TextBox>("ConfirmationBox"), "3" + expected[1..]);
        Assert.False(b.CanStart);
        Type(b.Find<TextBox>("ConfirmationBox"), expected);
        await b.Start();
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();

        Assert.Single(server.Requests);                                           // only the test row
        Assert.Contains("Authorization: Bearer " + Token, server.Requests.First().Head);
        Assert.Contains("\"rate\": 1.50", server.Requests.First().Body);
        Assert.Contains("Row 1: Success (HTTP 200)", b.Text("StateText"));
        Assert.True(b.Shown("LiveProductionMark"));
        await Task.Delay(300); Dispatcher.UIThread.RunJobs();
        Assert.Single(server.Requests);                                           // and it really waits
        b.Shot("r30-test-row");
        Click(b.Find<Button>("ContinueButton"));
        await b.End();

        Assert.Equal(["007731", "B2", "C3", "E5"], server.Requests.Select(r => CodeOf(r.Body)));   // each once, in order
        Assert.Equal(["Success", "Failed", "Already exists", "Skipped", "Success"], b.Session.Rows.All.Select(r => r.StatusText));
        Assert.Equal((5, 2, 1, 1, 0, 0, 1), (b.Chip(RowGroup.All), b.Chip(RowGroup.Success), b.Chip(RowGroup.Failed), b.Chip(RowGroup.AlreadyExists), b.Chip(RowGroup.Unknown), b.Chip(RowGroup.NotSent), b.Chip(RowGroup.Skipped)));
        Assert.StartsWith("Unit is missing", b.Row(2).Reason);
        Assert.StartsWith("Blocked: ", b.Row(4).Reason);
        Assert.Equal("Finished", b.Text("StateTitle"));
        Assert.Equal("4 of 4 rows", b.Text("ProgressText"));
        b.Shot("r31-finished");
        Click(b.ChipButton(RowGroup.Failed));
        Assert.Equal(2, Assert.Single(b.Session.Rows.Shown).Row);
        Click(b.ChipButton(RowGroup.Unknown));
        Assert.True(b.Shown("NoRowsText"));

        // the same file again: what was sent OK is left out, and starting needs a new confirmation
        Click(b.Find<Button>("NewRunButton")); await Idle();
        Assert.False(b.CanStart);
        await b.Check();
        Assert.Equal(("1", "3"), (b.Text("ReadyCount"), b.Text("SentBeforeCount")));
        Assert.Equal("", b.Find<TextBox>("ConfirmationBox").Text ?? "");
        Assert.False(b.CanStart);
        b.Shot("r32-second-check");
        Assert.Equal(4, server.Requests.Count);
        Assert.DoesNotContain(Token, string.Concat(Directory.GetFiles(b.Dir, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
    }

    [AvaloniaFact]
    public async Task ARefusedSignInStopsTheRunAndTheSidebarSaysSo()
    {
        using var server = new RowServer { Answer = x => CodeOf(x) == "B2" ? Reply(401, "Token expired") : (200, """{"status":200}""", false) };
        using var b = new Bench(server.Url, false, null);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        await b.Start(delay: "400");
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("ContinueButton"));                                  // the next row goes out after the wait
        Click(b.W.FindControl<Button>("NavCapture")!);
        await b.End();
        Assert.Equal(2, server.Requests.Count);                                   // no row after the refused one
        Assert.Equal("Run stopped", b.Text("RunCardTitle"));
        Assert.Contains("1 success", b.Text("RunCardCounts"));
        b.Shot("r33-sidebar-stopped");
        Click(b.Find<Button>("RunCardButton")); await Idle();
        Assert.Equal("Stopped: the server refused the sign-in", b.Text("StateTitle"));
        Assert.Contains("Row 2 got HTTP 401", b.Text("StateText"));
        Assert.Contains("3 rows were not sent", b.Text("StateText"));
        Assert.Equal((1, 1, 3), (b.Chip(RowGroup.Success), b.Chip(RowGroup.Failed), b.Chip(RowGroup.NotSent)));
        b.Shot("r34-auth-stop");
        Click(b.W.FindControl<Button>("NavCapture")!); await Idle();
        Assert.False(b.Shown("RunCardButton"));                                   // seen, so the card is gone
    }

    [AvaloniaFact]
    public async Task ATimeoutIsUnknownPausesAndIsNotSentAgain()
    {
        using var server = new RowServer { Answer = x => CodeOf(x) == "B2" ? (0, "", true) : (200, """{"status":200}""", false) };
        using var b = new Bench(server.Url, false, null);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        await b.Start(test: "0", timeout: "1");
        await b.WaitFor(RunStatus.Paused); await Idle();
        Assert.True(b.Row(2).IsUnknown);
        Assert.Equal("Paused: a row has no clear result", b.Text("StateTitle"));
        Assert.Contains("may have saved it", b.Text("StateText"));
        Assert.Equal(2, server.Requests.Count);
        b.Shot("r35-unknown");
        Click(b.Find<Button>("ResumeButton"));
        await b.End();
        Assert.Equal(["007731", "B2", "C3", "D4", "E5"], server.Requests.Select(r => CodeOf(r.Body)));
        Assert.Equal((4, 1), (b.Chip(RowGroup.Success), b.Chip(RowGroup.Unknown)));
        Assert.Contains("look in the target system", b.Text("StateText"));
        Click(b.Find<Button>("NewRunButton")); await Idle(); await b.Check();
        Assert.Equal(("0", "5"), (b.Text("ReadyCount"), b.Text("SentBeforeCount")));
        Assert.Equal(2, Assert.Single(b.Setup.LeftOut, r => r.IsUnclear).Row);     // never sent again by itself, and easy to find
        Assert.Contains("1 row of an earlier run never got a clear answer", b.Text("CheckWarnings"));
        Assert.False(b.CanStart);
        b.ScrollTo(520); b.Shot("r36-after-unknown");
    }
}
