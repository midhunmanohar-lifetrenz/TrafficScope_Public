using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using TrafficScope.ViewModels;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

// Pictures of the other pages, windows and dialogs with made-up data, in both themes and at the usual and the smallest
// size. PNGs are written only when TS_SHOT_DIR is set.
public partial class RunnerCollectionsUiTests
{
    static readonly (string Name, int W, int H)[] PictureSizes = [("1440", 1440, 900), ("980", 980, 600)];
    static bool NoPictures => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TS_SHOT_DIR"));

    static void PictureSeed(CollectionStore s)
    {
        Seed(s);
        RequestItem R(string name, string method = "GET") => new() { Name = name, Method = method, Url = "{{baseUrl}}/" + name.ToLowerInvariant().Replace(' ', '-') };
        Assert.True(s.SaveCollection(new RunCollection
        {
            Name = "Order desk", Variables = [new("baseUrl", "https://uat.example.com"), new("site", "12"), new("password", "made-up-value") { Secret = true }],
            Items =
            [
                new CollectionFolder { Name = "Orders", Items = [R("Create order", "POST"), R("List orders"), R("Change order", "PUT"), R("Cancel order", "DELETE")] },
                new CollectionFolder { Name = "Stock levels by site and store", Items = [R("Stock level"), R("Correct a stock level after counting", "PATCH")] },
                R("Sign in", "POST"),
            ],
        }).Ok);
        Assert.True(s.SaveEnvironment(new() { Name = "Test", Variables = [new("baseUrl", "https://test.example.com"), new("rate", "10") { Type = VarType.Number }] }).Ok);
    }

    static async Task Both(Window w, string name)
    {
        foreach (var small in new[] { false, true })
        {
            var (ww, hh) = (w.Width, w.Height);
            if (small) (w.Width, w.Height) = (w.MinWidth, w.MinHeight);
            await Idle(); Bench.ShotOf(w, name + (small ? "-min" : ""));
            if (small) (w.Width, w.Height) = (ww, hh);
        }
    }

    [AvaloniaFact]
    public async Task PicturesOfCollections()
    {
        if (NoPictures) return;
        foreach (var theme in new[] { "Dark", "Light" })
        {
            using (var empty = await new Bench().Open()) { empty.Vm.Settings.Theme = theme; empty.Vm.ApplyTheme(); await Idle(); empty.Shot($"q-coll-empty-{theme}"); }
            using var b = await new Bench(PictureSeed).Open();
            b.Vm.Settings.Theme = theme; b.Vm.ApplyTheme();
            async Task Page(string name)
            {
                foreach (var (n, w, h) in PictureSizes) { (b.W.Width, b.W.Height) = (w, h); await Idle(); b.Shot($"q-coll-{name}-{theme}-{n}"); }
                (b.W.Width, b.W.Height) = (1440, 900); await Idle();
            }
            await b.Select("Order desk"); await Page("collection");
            await b.Select("Items"); await Page("folder");
            await b.Select("Add item"); await b.Preview();
            foreach (var tab in new[] { "ParamsTab", "HeadersTab", "BodyTab", "AuthTab", "RuleTab", "PreviewTab", "NotesTab", "VariablesTab" })
            {
                if (tab == "VariablesTab" && !b.Shown(tab)) { b.W.Width = 980; b.W.Height = 600; await Idle(); if (b.Shown(tab)) { Click(b.Find<TabItem>(tab)); b.Shot($"q-coll-{tab}-{theme}-980"); } continue; }
                Click(b.Find<TabItem>(tab)); await Page(tab);
            }
            b.Page.Environment = b.Page.EnvironmentChoices.First(c => c.IsProduction);
            (b.W.Width, b.W.Height) = (1440, 900); await b.Preview(); Click(b.Find<TabItem>("BodyTab")); b.Page.Request!.Name = "Add item to master"; await Idle();
            await Page("production");
            b.Page.DiscardCommand.Execute(null); await Idle();

            _ = b.Page.EditEnvironmentsCommand.ExecuteAsync(null);
            var d = await b.NextDialog();
            var vm = (EnvironmentsVm)d.DataContext!;
            vm.Selected = vm.Items.First(i => i.IsProduction); await Both(d, $"q-env-{theme}");
            vm.Selected!.Name = "Live"; Click(b.Find<Button>("CloseButton", d));
            var ask = await b.NextDialog(d); Bench.ShotOf(ask, $"q-ask-unsaved-{theme}");
            Click(b.Find<Button>("DiscardChoice", ask)); await Until(() => !d.IsVisible);

            b.Ui.ImportPath = Path.Combine(b.Dir, "in.json"); File.WriteAllText(b.Ui.ImportPath, PostmanFile);
            Click(b.Find<Button>("ImportButton")); d = await b.NextDialog(); await Both(d, $"q-import-{theme}");
            Click(b.Find<Button>("CancelButton", d)); await Idle();
            Click(b.Find<Button>("NewCollectionButton")); d = await b.NextDialog(); Bench.ShotOf(d, $"q-ask-text-{theme}"); d.Close(); await Idle();
            _ = RunnerDialogs.ConfirmAsync(b.W, "Delete \"Order desk\"?", "The collection, its 7 requests and its saved secrets are deleted from this computer. This cannot be undone.", "Delete");
            d = await b.NextDialog(); Bench.ShotOf(d, $"q-confirm-delete-{theme}"); d.Close(); await Idle();
            _ = b.W.ConfirmAsync("Install the Tapline certificate?", "Tapline reads HTTPS with its own certificate, made on this computer. The system asks for your password. You can remove it in Settings at any time.", "Install");
            d = await b.NextDialog(); Bench.ShotOf(d, $"q-confirm-cert-{theme}"); d.Close(); await Idle();
            var old = new OldAppWindow(); old.StillOpen.IsVisible = true; old.Show(); await Idle(); Bench.ShotOf(old, $"q-old-app-{theme}"); old.Close();

            Samples.Fill(b.Vm); b.Vm.SelectedFlow = b.Vm.Flows.Single(f => f.Flow.Id == 3);
            await Until(() => b.Vm.Runner.CanAdd);
            _ = b.Vm.Runner.AddToCollectionCommand.ExecuteAsync(null);
            d = await b.NextDialog(); await ((AddToCollectionVm)d.DataContext!).PreviewReady; await Both(d, $"q-add-{theme}"); d.Close(); await Idle();

            foreach (var kind in new[] { NoticeKind.Success, NoticeKind.Warning, NoticeKind.Error })
            {
                b.Vm.Notify(kind switch { NoticeKind.Success => "Saved 12 failed rows.", NoticeKind.Warning => "The collection was saved without its secrets.", _ => "The file could not be saved: the folder is read-only." }, kind, kind == NoticeKind.Success ? Path.Combine(b.Dir, "rows.csv") : null);
                await Idle(); b.Shot($"q-notice-{kind}-{theme}");
            }
            b.Vm.DismissNoticeCommand.Execute(null);
        }
    }

    [AvaloniaFact]
    public async Task PicturesOfToolWindows()
    {
        if (NoPictures) return;
        foreach (var theme in new[] { "Dark", "Light" })
        {
            var main = new MainWindow(); main.ViewModel.Settings.Theme = theme; main.ViewModel.ApplyTheme();
            foreach (var filled in new[] { true, false })
            {
                var s = new AppSettings { Theme = theme };
                if (filled)
                {
                    s.Mocks.Add(new MockRule { Name = "Order fails", Method = "PUT", UrlContains = "/v2/orders", Status = 500, Body = "{\"error\":\"internal\"}" });
                    s.Mocks.Add(new MockRule { Name = "No stock", Method = "GET", UrlContains = "/v2/stock/levels", Status = 200, Body = "{\"data\":[]}", Enabled = false });
                    s.Breakpoints.Add(new BreakpointRule { UrlContains = "/v2/login", OnRequest = true, OnResponse = true });
                    s.Breakpoints.Add(new BreakpointRule { Method = "POST", UrlContains = "/v2/orders", OnRequest = true });
                }
                var vm = new RulesVm(s, 0);
                if (filled) { vm.AddMapLocalCommand.Execute(null); vm.AddMapRemoteCommand.Execute(null); }
                var w = new RulesWindow(vm); w.Show(); await Idle();
                foreach (var (tab, name) in new[] { (0, "mocks"), (1, "breaks"), (2, "settings"), (3, "maps") })
                {
                    if (!filled && tab == 2) continue;
                    vm.SelectedTab = tab; await Idle();
                    if (filled && tab == 3) { vm.SelectedMap = vm.Maps[0]; await Both(w, $"q-rules-maplocal-{theme}"); vm.SelectedMap = vm.Maps[1]; await Idle(); }
                    await Both(w, $"q-rules-{name}{(filled ? "" : "-empty")}-{theme}");
                    if (tab == 2) { w.Height = 1500; await Idle(); Bench.ShotOf(w, $"q-rules-settings-all-{theme}"); w.Height = 680; await Idle(); }
                }
                w.Close();
            }
            var em = new EditModel { Mode = EditMode.BreakResponse, Title = "Breakpoint: edit response before the app gets it", Method = "POST", Url = "https://api.example.com/v2/orders", Status = 200, Headers = "Content-Type: application/json", Body = "{\n  \"order\": 8841,\n  \"state\": \"accepted\"\n}" };
            var ew = new EditWindow(em); ew.Show(); await Both(ew, $"q-edit-break-{theme}"); ew.Close();
            em = new EditModel { Title = "Edit and resend", Method = "POST", Url = "https://api.example.com/v2/orders", Headers = "Content-Type: application/json\nAccept: application/json", Body = "{\n  \"order\": 8841,\n  \"site\": 12\n}" };
            ew = new EditWindow(em); ew.Show(); await Both(ew, $"q-edit-{theme}"); ew.Close();
            var a = Samples.Make(1, "x", "GET", "https://api.example.com/v2/orders?page=1", 200, "application/json", "", "application/json", "{\"total\":1,\"data\":[{\"id\":101,\"qty\":4}]}", 5);
            var z = Samples.Make(2, "x", "GET", "https://api.example.com/v2/orders?page=2", 500, "application/json", "", "application/json", "{\"total\":1,\"data\":[{\"id\":101,\"qty\":9}]}", 5);
            var cw = new CompareWindow(a, z); cw.Show(); await Both(cw, $"q-compare-{theme}"); cw.Close();
            var bytes = System.Text.Encoding.UTF8.GetBytes(CsvExportTests.Report(25, 6));
            var m = new CsvExportVm("item_report · response body", bytes, CsvExport.FindSources(bytes), null, src => CsvExport.FileName("https://x.test/item_report", src, false));
            var cv = new CsvExportWindow(m); cv.Show(); await m.PreviewReady; await Idle(10); await Both(cv, $"q-csv-{theme}"); cv.Close();
            bytes = System.Text.Encoding.UTF8.GetBytes("""{"items":[{"code":"ITM-1001","name":"Gauze roll 10 cm","qty":4},{"code":"ITM-1002","name":"Syringe 5 ml","qty":10}],"stores":[{"id":1,"name":"Main store"},{"id":2,"name":"Ward 3"}]}""");
            m = new CsvExportVm("stock · response body", bytes, CsvExport.FindSources(bytes), null, src => CsvExport.FileName("https://x.test/stock", src, false));
            cv = new CsvExportWindow(m); cv.Show(); await m.PreviewReady; await Idle(10); await Both(cv, $"q-csv-lists-{theme}"); cv.Close();
            main.Close();
        }
    }
}

public partial class RunnerRunUiTests
{
    [AvaloniaFact]
    public async Task PicturesOfRunHistory()
    {
        if (NoPictures) return;
        var sender = new FakeSender { Answer = b => CodeOf(b) switch
        {
            "ITM-1009" => FakeSender.Ok(200, """{"status":409,"message":"Item already exists"}"""),
            "ITM-1012" or "ITM-1021" => FakeSender.Ok(422, """{"status":422,"message":"Rate is above the allowed limit"}"""),
            "ITM-1006" => new SendResult { Transport = TransportOutcome.Unknown, Error = "No answer in 60 s.", FailedAt = SendPhase.AwaitingResponse, Duration = TimeSpan.FromSeconds(60) },
            _ => FakeSender.Ok(),
        } };
        using var b = new Bench("https://api.example.com", true, sender);
        await b.Open(null, typeIsNumber: false);
        async Task Shots(string name)
        {
            foreach (var theme in new[] { "Dark", "Light" })
            {
                b.Theme(theme);
                foreach (var (n, w, h) in PictureSizes) { (b.W.Width, b.W.Height) = (w, h); await Idle(); b.Shot($"q-hist-{name}-{theme}-{n}"); }
            }
            (b.W.Width, b.W.Height) = (1440, 900); await Idle();
        }
        async Task Run(int rows, string file, bool finish)
        {
            await b.Load(b.Csv(string.Join("\n", FortyRows().Split('\n').Take(rows + 1)).Replace("ITM-1", rows == 8 ? "ITM-5" : "ITM-1") + "\n", file));
            b.SetType("rate", "Number"); b.Key("code"); await Idle();
            await b.Check(); SetText(b.Find<TextBox>("ConfirmationBox"), b.Text("ExpectedText"));
            await b.Start(stopAfter: "9", test: "1"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
            if (!finish) { Click(b.Find<Button>("StopButton")); await b.End(); return; }
            Click(b.Find<Button>("ContinueButton"));
        }
        await Run(2, "items-first.csv", true); await b.End();
        Click(b.Find<Button>("NewRunButton")); await Idle();
        await Run(40, "item-master-december.csv", true);
        await b.WaitFor(RunStatus.Paused); await Idle();
        await Shots("live-paused");
        Click(b.Find<Button>("ResumeButton")); await b.End();
        await Shots("live-ended");
        Click(b.Find<Button>("NewRunButton")); await Idle();
        await Run(8, "extra-items.csv", false);
        await OpenHistory(b); await Shots("list");
        await OpenRun(b, 0); await Shots("stopped");
        if (b.Shown("ContinueRunButton")) { Click(b.Find<Button>("ContinueRunButton")); await Idle(); await Shots("continue"); }
        Click(b.Find<Button>("BackButton")); await Until(() => b.Vm.Runner.History.ShowList); await Idle();
        await OpenRun(b, 1); await Shots("result");
        await OpenRow(b, 12); await Shots("row-failed");
        await OpenRow(b, 6); await Shots("row-unknown");
        b.Theme("Light");
    }

    /// <summary>The line under the app list counts the switches that are on.</summary>
    [AvaloniaFact]
    public async Task TheAppListFooterCountsTheSwitchesThatAreOn()
    {
        using var b = new Bench("https://api.example.com", false, new NoSender());
        await b.Open(null, typeIsNumber: false);
        Click(b.W.FindControl<Button>("NavCapture")!); await Idle();
        await Until(() => b.Vm.Favorites.Concat(b.Vm.Others).Any(), "no apps are running");
        var apps = b.Vm.Favorites.Concat(b.Vm.Others).DistinctBy(a => a.Key).ToList();
        foreach (var a in apps.Where(a => a.IsSelected)) a.IsSelected = false;
        Assert.Equal("No apps selected", b.Vm.SelectedSummary);
        apps[0].IsSelected = true;
        Assert.Equal("1 app selected", b.Vm.SelectedSummary);
        apps[0].IsSelected = false;
        Assert.Equal("No apps selected", b.Vm.SelectedSummary);
    }
}
