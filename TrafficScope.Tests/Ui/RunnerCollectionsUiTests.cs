using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using TrafficScope.ViewModels;

namespace TrafficScope.Tests.Ui;

/// <summary>The Collections page and its dialogs, driven through the real controls. Own temp folder, secrets in memory, nothing can be sent.</summary>
public partial class RunnerCollectionsUiTests
{
    /// <summary>File pickers answer from here; every other question is the real dialog of the real window.</summary>
    sealed class PickerUi(MainWindow w) : IRunnerUi
    {
        IRunnerUi Real => w;
        public string? ImportPath, ExportPath, SuggestedName;
        public Task<string?> AskTextAsync(string a, string b, string c, string d, Func<string, string?> e) => Real.AskTextAsync(a, b, c, d, e);
        public string Clipboard = "";
        public Task SetClipboardAsync(string text) { Clipboard = text; return Task.CompletedTask; }
        public Task<bool> ConfirmAsync(string a, string b, string c) => Real.ConfirmAsync(a, b, c);
        public Task<SaveChoice> AskUnsavedAsync(string what) => Real.AskUnsavedAsync(what);
        public Task<string?> PickImportFileAsync() => Task.FromResult(ImportPath);
        public Task<string?> PickExportFileAsync(string name) { SuggestedName = name; return Task.FromResult(ExportPath); }
        public Task<string?> PickDataFileAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string title, string name) => Task.FromResult<string?>(null);
        public Task<bool> ShowImportAsync(ImportVm m) => Real.ShowImportAsync(m);
        public Task ShowEnvironmentsAsync(EnvironmentsVm m) => Real.ShowEnvironmentsAsync(m);
        public Task<bool> ShowAddToCollectionAsync(AddToCollectionVm m) => Real.ShowAddToCollectionAsync(m);
    }

    sealed class Bench : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "ts-coll-" + Guid.NewGuid().ToString("N")[..8]);
        public readonly InMemorySecretStore Secrets = new();
        public readonly RunnerHost Host;
        public MainWindow W = null!;
        public PickerUi Ui = null!;
        public MainViewModel Vm => W.ViewModel;
        public CollectionsVm Page => Vm.Runner.Collections;
        public RunnerLibrary Lib => Vm.Runner.Library;
        readonly int _callsBefore = NoSender.Calls;

        public Bench(Action<CollectionStore>? seed = null)
        {
            Directory.CreateDirectory(Dir);
            Host = new RunnerHost(Dir, Secrets, new NoSender());
            seed?.Invoke(Host.Collections);
            RequestEditorVm.RefreshDelay = TimeSpan.FromMilliseconds(1);
        }

        public async Task<Bench> Open(int width = 1440, int height = 900, bool goToPage = true)
        {
            var before = RunnerHost.Create;
            RunnerHost.Create = () => Host;
            try { W = new MainWindow { Width = width, Height = height }; } finally { RunnerHost.Create = before; }
            Vm.Ui = new FakeUi();
            Vm.Runner.Ui = Ui = new PickerUi(W);
            W.Show();
            await Idle();
            if (goToPage) { Click(W.FindControl<Button>("NavCollections")!); await Until(() => Lib.Loaded); }
            return this;
        }

        public T Find<T>(string name, Visual? root = null) where T : Control =>
            (root ?? W).GetVisualDescendants().OfType<T>().First(c => c.Name == name && c.IsEffectivelyVisible);
        public bool Shown(string name, Visual? root = null) => (root ?? W).GetVisualDescendants().OfType<Control>().Any(c => c.Name == name && c.IsEffectivelyVisible);
        public Window Dialog(Window? owner = null) => (owner ?? W).OwnedWindows.Last();
        public async Task<Window> NextDialog(Window? owner = null) { await Until(() => (owner ?? W).OwnedWindows.Count > 0); await Idle(); return Dialog(owner); }
        public TreeRowVm Row(string name) => Page.Rows.First(r => r.Name == name);
        public async Task Select(string name)
        {
            var tree = Find<ListBox>("Tree");
            tree.ScrollIntoView(Row(name)); await Idle(3);
            Click(tree.ContainerFromItem(Row(name))!);
            await Idle();
        }
        public MenuItem Menu(string name, string header)
        {
            var tree = Find<ListBox>("Tree");
            tree.ScrollIntoView(Row(name)); Dispatcher.UIThread.RunJobs();
            Click(tree.ContainerFromItem(Row(name))!.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("treeMore")));
            Dispatcher.UIThread.RunJobs();
            return W.FindControl<CollectionsPage>("CollectionsView")!.LastMenu!.Items.OfType<MenuItem>().First(m => (string)m.Header! == header);
        }
        public async Task PickMenu(string name, string header) { var m = Menu(name, header); m.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)); await Idle(3); }
        public async Task Answer(string text)
        {
            var d = await NextDialog();
            d.GetVisualDescendants().OfType<TextBox>().First().Text = text;
            Click(Find<Button>("OkButton", d)); await Idle();
        }
        public async Task Save() { Click(Find<Button>("SaveButton")); await Until(() => !Page.IsSaving); await Idle(); }
        public async Task Preview() { await Idle(3); await Page.Request!.PreviewReady; Dispatcher.UIThread.RunJobs(); }
        public string FileText(Guid id) => File.ReadAllText(Directory.GetFiles(Dir, "*", SearchOption.AllDirectories).First(f => f.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase) || f.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)));
        public RunCollection Stored(string name) => Host.Collections.LoadCollections().Items.Single(c => c.Name == name);
        public void Shot(string name)
        {
            for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
            ShotOf(W, name);
        }
        public static void ShotOf(Window w, string name)
        {
            for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
            var frame = w.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("TS_SHOT_DIR") is not { Length: > 0 } dir) return;
            Directory.CreateDirectory(dir);
            frame!.Save(Path.Combine(dir, name + ".png"));
        }

        public void Dispose()
        {
            Assert.Equal(_callsBefore, NoSender.Calls);   // no test of this page may send anything
            foreach (var o in W.OwnedWindows.ToList()) o.Close();
            if (Page.Editor is { } e) Page.DiscardCommand.Execute(null);
            W.Close();
            try { Directory.Delete(Dir, true); } catch { }
        }
    }

    internal static async Task Idle(int rounds = 6) { for (var i = 0; i < rounds; i++) { await Task.Delay(8); Dispatcher.UIThread.RunJobs(); } }
    internal static async Task Until(Func<bool> done, string what = "")
    {
        for (var i = 0; i < 600; i++) { Dispatcher.UIThread.RunJobs(); if (done()) return; await Task.Delay(10); }
        Assert.Fail("Timed out. " + what);
    }
    internal static void Click(Control c)
    {
        Assert.True(c.IsEffectivelyVisible && c.IsEffectivelyEnabled, $"{c.Name ?? c.GetType().Name} cannot be clicked");
        for (var i = 0; i < 2; i++) { c.BringIntoView(); Dispatcher.UIThread.RunJobs(); }   // the first pass may still be laying out new text
        var top = TopLevel.GetTopLevel(c)!;
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), top)!.Value;
        top.MouseMove(p); top.MouseDown(p, MouseButton.Left); top.MouseUp(p, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
    internal static void Type(TextBox box, string text) { Click(box); box.SelectAll(); TopLevel.GetTopLevel(box)!.KeyTextInput(text); Dispatcher.UIThread.RunJobs(); }

    const string Token = "eyJ-very-secret-token-123456";

    internal static RunCollection Demo() => new()
    {
        Name = "Inventory", Variables = [new("baseUrl", "https://uat.example.com"), new("token", Token) { Secret = true }],
        Auth = new AuthSpec { Type = AuthType.Bearer, Values = { [AuthSpec.Token] = "{{token}}" } },
        Items =
        [
            new CollectionFolder { Name = "Items", Items =
            [
                new RequestItem { Name = "Add item", Method = "POST", Url = "{{baseUrl}}/items?site=12&debug", Headers = [new("Content-Type", "application/json"), new("X-Off", "1", false)],
                    DisabledQuery = [new("old", "yes", false)], Body = new RequestBody { Mode = BodyMode.Raw, Language = "json", Raw = "{\n  \"code\": \"{{code}}\",\n  \"name\": \"{{name}}\",\n  \"rate\": {{rate}},\n  \"ref\": \"{{$guid}}\"\n}" },
                    SuccessRule = new SuccessRule { All = [Condition.JsonEquals("$.status", "200")], ErrorMessagePath = "$.message", AlreadyExists = Condition.JsonContains("$.message", "already exists") } },
                new RequestItem { Name = "List items", Url = "{{baseUrl}}/items" },
            ] },
            new RequestItem { Name = "Delete item", Method = "DELETE", Url = "{{baseUrl}}/items/{{id}}" },
        ],
    };
    internal static RunEnvironment Prod() => new() { Name = "Production", IsProduction = true, ProductionHosts = ["api.example.com"], Variables = [new("baseUrl", "https://api.example.com")] };
    static void Seed(CollectionStore s) { Assert.True(s.SaveCollection(Demo()).Ok); Assert.True(s.SaveEnvironment(Prod()).Ok); }

    [AvaloniaFact]
    public async Task MakesACollectionAndARequestAndStoresThemOnlyOnSave()
    {
        using var b = await new Bench().Open();
        Assert.True(b.Shown("EmptyCard"));
        b.Shot("c01-empty");
        Click(b.Find<Button>("NewCollectionButton"));
        var d = await b.NextDialog();
        Click(b.Find<Button>("OkButton", d));                          // a blank name is refused and the dialog stays
        Assert.Contains(d, b.W.OwnedWindows);
        Bench.ShotOf(d, "c02-ask-name");
        await b.Answer("My API");
        await Until(() => b.Page.CollectionEditor is not null);
        await b.PickMenu("My API", "New request…");
        await b.Answer("Create thing");
        await Until(() => b.Page.Request is not null);

        Type(b.Find<TextBox>("UrlBox"), "https://api.example.com/things?a=1&b=two#frag");
        Assert.Equal(["a", "b"], b.Page.Request!.Params.Rows.Select(r => r.Key));
        Click(b.Find<Button>("AddRowButton", b.Find<KeyValueEditor>("ParamsEditor")));
        var boxes = b.Find<KeyValueEditor>("ParamsEditor").GetVisualDescendants().OfType<TextBox>().ToList();
        Type(boxes[^2], "q"); Type(boxes[^1], "x&y {{term}}");
        Assert.Equal("https://api.example.com/things?a=1&b=two&q=x%26y%20{{term}}#frag", b.Page.Request.Url);
        Click(b.Find<KeyValueEditor>("ParamsEditor").GetVisualDescendants().OfType<CheckBox>().First());   // switched off: out of the URL, kept in the list
        Assert.StartsWith("https://api.example.com/things?b=two&q=", b.Page.Request.Url);

        Assert.Equal("https://", b.Stored("My API").AllRequests().Single().Url);   // not stored yet
        Assert.Equal("Not saved", b.Find<TextBlock>("StateText").Text);
        await b.Save();
        Assert.Equal("Saved", b.Find<TextBlock>("StateText").Text);
        var r = b.Stored("My API").AllRequests().Single();
        Assert.Equal("https://api.example.com/things?b=two&q=x%26y%20{{term}}#frag", r.Url);
        Assert.Equal("a", Assert.Single(r.DisabledQuery).Key);
        Assert.False(b.Find<Button>("SaveButton").IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public async Task OpeningChangesNothingAndSavingKeepsEverythingNotEdited()
    {
        using var b = await new Bench(Seed).Open();
        var before = RunJson.Serialize(b.Stored("Inventory").AllRequests().First(r => r.Name == "Add item"));
        await b.Select("Add item");
        foreach (var tab in new[] { "HeadersTab", "BodyTab", "AuthTab", "RuleTab", "PreviewTab", "NotesTab", "ParamsTab" }) { Click(b.Find<TabItem>(tab)); await Idle(2); }
        Assert.False(b.Page.Request!.IsDirty);
        Assert.Equal(before, RunJson.Serialize(b.Page.Request.Build()));
        Type(b.Find<TextBox>("NameBox"), "Add items");
        await b.Save();
        var after = b.Stored("Inventory").AllRequests().First(r => r.Name == "Add items");
        after.Name = "Add item";
        Assert.Equal(before, RunJson.Serialize(after));
        Assert.Contains(b.Page.Rows, r => r.Name == "Add items");
    }

    [AvaloniaFact]
    public async Task UnsavedChangesAreAskedAboutBeforeLeaving()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("List items");
        Type(b.Find<TextBox>("NameBox"), "Changed");
        await b.Select("Delete item");
        var d = await b.NextDialog();
        Bench.ShotOf(d, "c03-unsaved");
        Click(b.Find<Button>("CancelChoice", d)); await Idle();
        Assert.Equal("Changed", b.Page.Request!.Name);                 // still there, still selected
        Assert.Equal("List items", b.Page.SelectedRow!.Name);
        await b.Select("Delete item");
        Click(b.Find<Button>("DiscardChoice", await b.NextDialog())); await Idle();
        Assert.Equal("Delete item", b.Page.Request!.Name);
        Assert.Contains(b.Stored("Inventory").AllRequests(), r => r.Name == "List items");
        Type(b.Find<TextBox>("NameBox"), "Remove item");
        await b.Select("List items");
        Click(b.Find<Button>("SaveChoice", await b.NextDialog()));
        await Until(() => b.Page.Request?.Name == "List items");
        Assert.Contains(b.Stored("Inventory").AllRequests(), r => r.Name == "Remove item");
        // typing and undoing by hand is not a change
        Type(b.Find<TextBox>("NameBox"), "x"); Type(b.Find<TextBox>("NameBox"), "List items");
        await b.Select("Remove item");
        Assert.Empty(b.W.OwnedWindows);
        Assert.Equal("Remove item", b.Page.Request!.Name);
    }

    [AvaloniaFact]
    public async Task ClosingTheWindowAsksWhenSomethingIsNotSaved()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("List items");
        Type(b.Find<TextBox>("NameBox"), "Changed");
        b.W.Close();
        var d = await b.NextDialog();
        Assert.True(b.W.IsVisible);
        Click(b.Find<Button>("CancelChoice", d)); await Idle();
        Assert.True(b.W.IsVisible);
        // staying must not shut the capture down behind the open window
        var clock = (DispatcherTimer)typeof(MainViewModel).GetField("_clock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(b.Vm)!;
        clock.Start();
        b.W.Close();
        Click(b.Find<Button>("CancelChoice", await b.NextDialog())); await Idle();
        Assert.True(clock.IsEnabled);
        b.W.Close();
        Click(b.Find<Button>("DiscardChoice", await b.NextDialog()));
        await Until(() => !b.W.IsVisible);
        Assert.False(clock.IsEnabled);
    }

    [AvaloniaFact]
    public async Task ATokenTypedAsTextIsMaskedAndStoredAsASecret()
    {
        const string typed = "my-plain-token-987654321";
        using var b = await new Bench(Seed).Open();
        await b.Select("List items");
        Click(b.Find<TabItem>("AuthTab"));
        b.Find<ComboBox>("AuthTypeBox").SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        Type(b.Find<TextBox>("TokenBox"), typed);
        Assert.Equal('•', b.Find<TextBox>("TokenBox").PasswordChar);
        await b.Preview();
        Assert.Contains("Authorization: ", b.Page.Request!.Preview);
        Assert.DoesNotContain(typed, b.Page.Request.Preview);
        b.Shot("c04-auth");
        await b.Save();
        var c = b.Stored("Inventory");
        var v = c.Variables.Single(x => x.Key == "token_2");            // "token" is taken by another value
        Assert.True(v.IsSecretRef);
        Assert.Equal(typed, b.Host.Collections.ReadSecret(v));
        Assert.Equal("{{token_2}}", c.AllRequests().First(r => r.Name == "List items").Auth!.Get(AuthSpec.Token));
        Assert.DoesNotContain(Directory.GetFiles(b.Dir, "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains(typed));
        Assert.Equal("{{token_2}}", b.Find<TextBox>("TokenBox").Text);
    }

    [AvaloniaFact]
    public async Task RenamedAndSwappedSecretsKeepTheirValues()
    {
        using var b = await new Bench(s => { var c = Demo(); c.Variables.Add(new("other", "second-secret-value") { Secret = true }); Assert.True(s.SaveCollection(c).Ok); }).Open();
        await b.Select("Inventory");
        var rows = b.Page.CollectionEditor!.Variables.Rows;
        Assert.All(rows.Where(r => r.Secret), r => Assert.Equal("", r.Value));   // a stored secret is never put back on screen
        rows.First(r => r.Key == "token").Key = "tmp"; rows.First(r => r.Key == "other").Key = "token"; rows.First(r => r.Key == "tmp").Key = "other";
        await b.Save();
        var saved = b.Stored("Inventory");
        Assert.Equal(Token, b.Host.Collections.ReadSecret(saved.Variables.Single(v => v.Key == "other")));
        Assert.Equal("second-secret-value", b.Host.Collections.ReadSecret(saved.Variables.Single(v => v.Key == "token")));
        // the old name of a renamed secret is given to a new one: neither value may overwrite the other
        rows = b.Page.CollectionEditor!.Variables.Rows;
        rows.First(r => r.Key == "other").Key = "renamed";
        b.Page.CollectionEditor.Variables.AddCommand.Execute(null);
        (rows[^1].Key, rows[^1].Value, rows[^1].Secret) = ("other", "third-secret-value", true);
        await b.Save();
        saved = b.Stored("Inventory");
        Assert.Equal(Token, b.Host.Collections.ReadSecret(saved.Variables.Single(v => v.Key == "renamed")));
        Assert.Equal("third-secret-value", b.Host.Collections.ReadSecret(saved.Variables.Single(v => v.Key == "other")));
        Assert.Equal("second-secret-value", b.Host.Collections.ReadSecret(saved.Variables.Single(v => v.Key == "token")));
        // duplicate names are refused, and nothing is stored
        b.Page.CollectionEditor!.Variables.Rows.First(r => r.Key == "other").Key = "token";
        await b.Save();
        Assert.Contains("more than once", b.Find<SelectableTextBlock>("SaveErrorText").Text);
        Assert.Contains(b.Stored("Inventory").Variables, v => v.Key == "other");
    }

    [AvaloniaFact]
    public async Task SuccessRuleIsCheckedBeforeItIsSaved()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("List items");
        Click(b.Find<TabItem>("RuleTab"));
        Assert.True(b.Page.Request!.Rule.NeedsBodyCheck);
        Click(b.Find<Button>("AddConditionButton"));
        await b.Save();
        Assert.Contains("Success rule", b.Find<SelectableTextBlock>("SaveErrorText").Text);
        Assert.Null(b.Stored("Inventory").AllRequests().First(r => r.Name == "List items").SuccessRule);
        var boxes = b.Find<ItemsControl>("ConditionList").GetVisualDescendants().OfType<TextBox>().Where(t => t.IsEffectivelyVisible).ToList();
        Type(boxes[0], "$.status"); Type(boxes[1], "200");
        Type(b.Find<TextBox>("StatusToBox"), "abc");
        await b.Save();
        Assert.True(b.Page.Request.HasSaveError);
        Type(b.Find<TextBox>("StatusToBox"), "201");
        Click(b.Find<CheckBox>("ExistsBox")); await Idle(2);
        b.Page.Request.Rule.Exists!.Path = "$.message"; b.Page.Request.Rule.Exists.Value = "already";
        b.Shot("c05-rule");
        await b.Save();
        var rule = b.Stored("Inventory").AllRequests().First(r => r.Name == "List items").SuccessRule!;
        Assert.Equal((200, 201), (rule.StatusMin, rule.StatusMax));
        Assert.Equal(ConditionKind.JsonEquals, Assert.Single(rule.All).Kind);
        Assert.Equal("200", rule.All[0].Value);
        Assert.Equal(ConditionKind.JsonContains, rule.AlreadyExists!.Kind);
        Assert.False(b.Page.Request.Rule.NeedsBodyCheck);
    }

    [AvaloniaFact]
    public async Task VariablesShowWhereTheyComeFromAndTheEnvironmentWins()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("Add item"); await b.Preview();
        string Source(string n) => b.Page.Request!.Variables.Single(v => v.Name == n).Source;
        Assert.Equal("Collection", Source("baseUrl"));
        Assert.Equal("Secret, collection", Source("token"));
        Assert.Equal("Data file", Source("code"));
        Assert.Equal("New for each row", Source("$guid"));
        Assert.StartsWith("POST https://uat.example.com/items", b.Page.Request!.Preview);
        Assert.DoesNotContain(Token, b.Page.Request.Preview + string.Concat(b.Page.Request.Variables.Select(v => v.FullText)));
        Assert.Empty(b.Page.Request.Problems);
        Assert.True(b.Shown("NoEnvironmentHint"));                       // no environment: the production checks are off, and the page says so
        b.Shot("c06-request-light");
        b.Find<ComboBox>("EnvironmentBox").SelectedItem = b.Page.EnvironmentChoices.Single(e => e.Name == "Production");
        await b.Preview();
        Assert.Equal("Environment", Source("baseUrl"));
        Assert.StartsWith("POST https://api.example.com/items", b.Page.Request.Preview);
        Assert.Contains("production", b.Find<Border>("EnvironmentPill").Classes);
        Assert.False(b.Shown("NoEnvironmentHint"));
        b.Shot("c07-request-production");
        b.Vm.Settings.Theme = "Dark"; b.Vm.ApplyTheme();
        Click(b.Find<TabItem>("BodyTab")); b.Shot("c08-body-dark");
        Click(b.Find<TabItem>("PreviewTab")); b.Shot("c09-preview-dark");
        await b.Select("Inventory"); b.Shot("c10-collection-dark");
        b.Vm.Settings.Theme = "Light"; b.Vm.ApplyTheme();
        b.Shot("c11-collection-light");
    }

    [AvaloniaFact]
    public async Task TheSmallestWindowStaysUsable()
    {
        using var b = await new Bench(Seed).Open(980, 600);
        b.Page.Environment = b.Page.EnvironmentChoices.Single(e => e.Name == "Production");
        await b.Select("Add item"); await b.Preview();
        Assert.False(b.Shown("Aside"));
        foreach (var n in new[] { "ParamsTab", "HeadersTab", "BodyTab", "AuthTab", "RuleTab", "PreviewTab", "NotesTab", "VariablesTab" })
        {
            Click(b.Find<TabItem>(n)); await Idle(2);
            b.Shot("c20-min-" + n);
        }
        foreach (var n in new[] { "SaveButton", "RunButton", "ImportButton", "ExportButton", "EnvironmentsButton", "NewCollectionButton" })
        {
            var c = b.Find<Button>(n);
            var p = c.TranslatePoint(new Point(c.Bounds.Width, c.Bounds.Height), b.W)!.Value;
            Assert.True(p.X <= 980 && p.Y <= 600 && c.Bounds.Width >= c.DesiredSize.Width - c.Margin.Left - c.Margin.Right - 1, $"{n} is cut off");
        }
        foreach (var n in new[] { "ParamsTab", "HeadersTab", "BodyTab", "AuthTab", "RuleTab", "PreviewTab", "NotesTab", "VariablesTab" })   // all in sight at once
        {
            var t = b.Find<TabItem>(n);
            Assert.InRange(t.TranslatePoint(new Point(0, 0), b.W)!.Value.X, 448, 940);   // 448: the editor starts there next to the slimmer sidebar
            Assert.True(t.TranslatePoint(new Point(t.Bounds.Width, 0), b.W)!.Value.X <= 940, n);
        }
        b.Vm.Settings.Theme = "Dark"; b.Vm.ApplyTheme(); b.Shot("c21-min-dark");
        b.Vm.Settings.Theme = "Light"; b.Vm.ApplyTheme();
    }

    [AvaloniaFact]
    public async Task RenameDuplicateFolderAndDelete()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("Add item");
        await b.PickMenu("Add item", "Duplicate");
        await Until(() => b.Page.Rows.Any(r => r.Name == "Add item copy"));
        var names = b.Stored("Inventory").AllRequests().ToList();
        Assert.Equal(["Add item", "Add item copy", "List items", "Delete item"], names.Select(n => n.Name));
        Assert.NotEqual(names[0].Id, names[1].Id);
        await b.PickMenu("Add item copy", "Rename…"); await b.Answer("Add item v2");
        await Until(() => b.Page.Rows.Any(r => r.Name == "Add item v2"));
        await b.PickMenu("Items", "New folder…"); await b.Answer("Inner");
        await Until(() => b.Page.FolderEditor is not null);
        b.Shot("c12-folder");
        Assert.Equal(2, b.Row("Inner").Depth);

        await b.PickMenu("Items", "Delete…");
        var d = await b.NextDialog();
        Assert.Contains(d.GetVisualDescendants().OfType<TextBlock>(), t => t.Text!.Contains("3 requests"));
        Click(d.GetVisualDescendants().OfType<Button>().First(x => (string?)x.Content == "Cancel")); await Idle();
        Assert.Contains(b.Page.Rows, r => r.Name == "Items");
        await b.PickMenu("Items", "Delete…");
        d = await b.NextDialog();
        Click(d.GetVisualDescendants().OfType<Button>().First(x => (string?)x.Content == "Delete"));
        await Until(() => b.Page.Rows.All(r => r.Name != "Items"));
        Assert.Equal("Delete item", Assert.Single(b.Stored("Inventory").AllRequests()).Name);
        Assert.Null(b.Page.Editor);                                       // the open folder went with it
        await b.PickMenu("Inventory", "Delete…");
        d = await b.NextDialog();
        Click(d.GetVisualDescendants().OfType<Button>().First(x => (string?)x.Content == "Delete"));
        await Until(() => b.Page.Rows.Count == 0);
        Assert.Empty(b.Host.Collections.LoadCollections().Items);
        Assert.True(b.Page.ShowEmpty);
    }

    [AvaloniaFact]
    public async Task FoldersCloseAndOpenWithTheArrowKeysAndRightClickOpensTheMenu()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("Items");
        Assert.Equal(5, b.Page.Rows.Count);
        b.W.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null); await Idle();
        Assert.Equal(3, b.Page.Rows.Count);
        b.W.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null); await Idle();
        Assert.Equal(5, b.Page.Rows.Count);
        var row = b.Find<ListBox>("Tree").ContainerFromItem(b.Row("Delete item"))!;
        var p = row.TranslatePoint(new Point(80, row.Bounds.Height / 2), b.W)!.Value;
        b.W.MouseDown(p, MouseButton.Right); b.W.MouseUp(p, MouseButton.Right); await Idle(2);
        Assert.Contains(b.W.FindControl<CollectionsPage>("CollectionsView")!.LastMenu!.Items.OfType<MenuItem>(), m => (string)m.Header! == "Run with data file");
    }

    const string PostmanFile = """
        {"info":{"name":"Imported","schema":"https://schema.getpostman.com/json/collection/v2.1.0/collection.json"},
         "variable":[{"key":"baseUrl","value":"https://x.example.com"}],
         "item":[{"name":"Create","event":[{"listen":"test","script":{"exec":["pm.test('ok', function () { pm.response.to.have.status(201); });"]}},{"listen":"prerequest","script":{"exec":["console.log(1)"]}}],
           "request":{"method":"POST","header":[{"key":"Authorization","value":"Bearer plain-token-abcdef123"}],"url":{"raw":"{{baseUrl}}/things"},"body":{"mode":"raw","raw":"{\"a\":1}","options":{"raw":{"language":"json"}}}}}]}
        """;

    [AvaloniaFact]
    public async Task ImportShowsWarningsStoresOnlyWhenConfirmedAndExportLeavesSecretsOut()
    {
        using var b = await new Bench(Seed).Open();
        b.Ui.ImportPath = Path.Combine(b.Dir, "in.json"); File.WriteAllText(b.Ui.ImportPath, PostmanFile);
        Click(b.Find<Button>("ImportButton"));
        var d = await b.NextDialog();
        Assert.NotEmpty(((ImportVm)d.DataContext!).Warnings);
        Bench.ShotOf(d, "c13-import");
        Click(b.Find<Button>("CancelButton", d)); await Idle();
        Assert.Single(b.Host.Collections.LoadCollections().Items);
        Click(b.Find<Button>("ImportButton"));
        d = await b.NextDialog();
        var suggestion = Assert.Single(((ImportVm)d.DataContext!).Suggestions);
        Assert.False(suggestion.Use);                                      // never used without the user's tick
        Click(b.Find<ItemsControl>("SuggestionList", d).GetVisualDescendants().OfType<CheckBox>().Single());
        Click(b.Find<Button>("ImportNowButton", d));
        await Until(() => b.Page.CollectionEditor?.Name == "Imported");
        var c = b.Stored("Imported");
        var r = c.AllRequests().Single();
        Assert.Equal((201, 201), (r.SuccessRule!.StatusMin, r.SuccessRule.StatusMax));
        Assert.Equal("Bearer {{token}}", r.Headers.Single().Value);
        Assert.Equal("plain-token-abcdef123", b.Host.Collections.ReadSecret(c.Variables.Single(v => v.Key == "token")));
        await b.Select("Create");
        Click(b.Find<TabItem>("NotesTab")); b.Shot("c14-scripts");
        Assert.True(b.Page.Request!.HasScripts);

        b.Ui.ExportPath = Path.Combine(b.Dir, "out.json");
        Click(b.Find<Button>("ExportButton"));
        await Until(() => File.Exists(b.Ui.ExportPath));
        var text = File.ReadAllText(b.Ui.ExportPath);
        Assert.DoesNotContain("plain-token-abcdef123", text);
        Assert.Equal("Imported", PostmanCollectionFormat.Import(text).Collection!.Name);
        Assert.Equal("Imported.postman_collection.json", b.Ui.SuggestedName);

        File.WriteAllText(b.Ui.ImportPath, "not json");
        Click(b.Find<Button>("ImportButton")); await Until(() => b.Vm.HasNotice);
        await Idle();
        Assert.Empty(b.W.OwnedWindows);
        Assert.Equal(2, b.Host.Collections.LoadCollections().Items.Count);
    }

    [AvaloniaFact]
    public async Task EnvironmentsAreMadeCheckedAndGuarded()
    {
        using var b = await new Bench().Open();
        Click(b.Find<Button>("EnvironmentsButton"));
        var d = await b.NextDialog();
        Click(b.Find<Button>("NewButton", d)); await Idle();
        Type(b.Find<TextBox>("NameBox", d), "Live system");
        Assert.True(b.Shown("LooksLikeProduction", d));
        Click(b.Find<CheckBox>("ProductionBox", d));
        Assert.False(b.Shown("LooksLikeProduction", d));
        var vm = (EnvironmentsVm)d.DataContext!;
        vm.Selected!.HostsText = "not a host";
        Click(b.Find<Button>("SaveButton", d)); await Idle();
        Assert.Contains("not a host name", vm.Selected.Error);
        Assert.Empty(b.Host.Collections.LoadEnvironments().Items);
        vm.Selected.HostsText = "https://api.example.com/v1/items\nAPI.example.com";
        Click(b.Find<Button>("AddVariableButton", d)); await Idle();
        vm.Selected.Variables.Rows[0].Key = "password"; vm.Selected.Variables.Rows[0].Value = "hunter2-long-value"; vm.Selected.Variables.Rows[0].Secret = true;
        Bench.ShotOf(d, "c15-environments");
        Click(b.Find<Button>("SaveButton", d)); await Until(() => vm.Message == "Saved.");
        var e = Assert.Single(b.Host.Collections.LoadEnvironments().Items);
        Assert.True(e.IsProduction);
        Assert.Equal("api.example.com", Assert.Single(e.ProductionHosts));
        Assert.True(e.IsProductionHost("api.example.com"));
        Assert.True(Assert.Single(e.Variables).IsSecretRef);
        Assert.Equal("", vm.Selected.Variables.Rows[0].Value);            // the typed secret is gone from the window

        vm.Selected.Name = "Changed";
        Click(b.Find<Button>("CloseButton", d));
        var ask = await b.NextDialog(d);
        Click(b.Find<Button>("CancelChoice", ask)); await Idle();
        Assert.True(d.IsVisible);
        Click(b.Find<Button>("CloseButton", d));
        Click(b.Find<Button>("DiscardChoice", await b.NextDialog(d)));
        await Until(() => !d.IsVisible);
        Assert.Equal("Live system", Assert.Single(b.Host.Collections.LoadEnvironments().Items).Name);
        Assert.Contains(b.Page.EnvironmentChoices, x => x.Name == "Live system" && x.IsProduction);
        Assert.Null(b.Lib.SelectedEnvironmentId);                          // production is never picked for the user
    }

    [AvaloniaFact]
    public async Task ACapturedRequestIsAddedFromTheInspectorAndNothingIsSent()
    {
        using var b = await new Bench(Seed).Open(goToPage: false);
        Samples.Fill(b.Vm);
        var tunnels = b.Vm.ShowTunnels; b.Vm.ShowTunnels = true; await Idle();
        var add = b.W.FindControl<Button>("AddToCollectionButton")!;
        b.Vm.SelectedFlow = b.Vm.Flows.Single(f => f.Flow.IsTunnel);
        await Until(() => !b.Vm.Runner.AddTip.StartsWith("Checking"));
        Assert.False(add.IsEffectivelyEnabled);                            // a tunnel cannot be repeated, and the tooltip says why
        Assert.NotEqual("", ToolTip.GetTip(add));
        b.Vm.ShowTunnels = tunnels;                                         // a saved setting: do not leave it to other tests
        b.Vm.SelectedFlow = b.Vm.Flows.Single(f => f.Flow.Id == 3);
        await Until(() => add.IsEffectivelyEnabled);
        b.Shot("c16-capture");
        Click(add);
        var d = await b.NextDialog();
        var vm = (AddToCollectionVm)d.DataContext!;
        await vm.PreviewReady; await Idle();
        Assert.DoesNotContain(Samples.Jwt, vm.Preview);
        Assert.DoesNotContain("a81f3c", vm.Preview);
        Assert.Contains("PUT https://api.example.com/v2/orders/88", vm.Preview);
        // the collection already has baseUrl and token with other values: they are not reused silently
        Assert.True(vm.HasConflict);
        Assert.Contains(vm.Variables, v => v.Name == "baseUrl_2");
        Assert.DoesNotContain(vm.Warnings, w => w.Contains("set both"));     // the collection's own sign-in is not added on top
        Assert.Equal("PUT orders/88", vm.RequestName);
        Bench.ShotOf(d, "c17-add");
        Assert.True(b.Find<CheckBox>("FieldsBox", d).IsChecked);            // on by default: the data file has to change the body
        Assert.Contains("{{status}}", vm.Preview);
        Assert.Contains(vm.Variables, v => v.Name == "status" && v.IsOpen);  // the captured value is not kept as a silent default
        Click(b.Find<CheckBox>("FieldsBox", d)); await Idle(); await vm.PreviewReady; await Idle(2);
        Assert.DoesNotContain("{{status}}", vm.Preview);                     // the user can switch it off
        Assert.True(b.Find<TextBlock>("FixedBodyHint", d).IsEffectivelyVisible);
        Click(b.Find<CheckBox>("FieldsBox", d)); await Idle(); await vm.PreviewReady; await Idle(2);
        Bench.ShotOf(d, "c18-add-fields");
        Type(b.Find<TextBox>("RequestNameBox", d), "Update order"); await Idle(); await vm.PreviewReady; await Idle(2);
        Click(b.Find<Button>("AddButton", d));
        await Until(() => vm.Added is not null && !d.IsVisible);
        var c = b.Stored("Inventory");
        var r = c.AllRequests().Single(x => x.Name == "Update order");
        Assert.StartsWith("{{baseUrl_2}}/v2/orders/88", r.Url);
        Assert.Equal(AuthType.None, r.Auth!.Type);
        Assert.Equal("https://uat.example.com", c.Variables.Single(v => v.Key == "baseUrl").Value);
        Assert.DoesNotContain(Directory.GetFiles(b.Dir, "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains(Samples.Jwt));
        Assert.Contains(b.W.FindControl<DataGrid>("FlowGrid")!.ContextMenu!.Items.OfType<MenuItem>(), m => (string?)m.Header == "Add to collection…");
    }

    [AvaloniaFact]
    public async Task ACapturedRequestGoesIntoANewCollection()
    {
        using var b = await new Bench().Open(goToPage: false);
        Samples.Fill(b.Vm);
        b.Vm.SelectedFlow = b.Vm.Flows.Single(f => f.Flow.Id == 2);
        var add = b.W.FindControl<Button>("AddToCollectionButton")!;
        await Until(() => add.IsEffectivelyEnabled);
        Click(add);
        var d = await b.NextDialog();
        var vm = (AddToCollectionVm)d.DataContext!;
        await vm.PreviewReady; await Idle();
        Type(b.Find<TextBox>("NewNameBox", d), "Clinic"); await Idle(); await vm.PreviewReady; await Idle(2);
        Click(b.Find<Button>("AddButton", d));
        await Until(() => !d.IsVisible);
        var c = b.Stored("Clinic");
        Assert.Equal("https://api.example.com", c.Variables.Single(v => v.Key == "baseUrl").Value);
        Assert.All(c.Variables.Where(v => v.Key is "token" or "cookie"), v => Assert.True(v.IsSecretRef));
        Assert.Equal(2, c.AllRequests().Single().SourceFlowId);
        Click(b.W.FindControl<Button>("NavCollections")!); await Idle();
        Assert.Equal("GET patients", b.Page.Request!.Name);                // it is open, ready to run
    }

    [AvaloniaFact]
    public async Task RunWithDataFileSavesFirstAndOpensTheRunnerPage()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("Add item");
        Type(b.Find<TextBox>("NameBox"), "Add item now");
        Click(b.Find<Button>("RunButton"));
        Click(b.Find<Button>("SaveChoice", await b.NextDialog()));
        await Until(() => b.Vm.Page == ShellPage.Runner);
        await Idle();
        Assert.Equal(b.Stored("Inventory").AllRequests().First().Id, b.Vm.Runner.Target!.RequestId);
        Assert.Equal("Add item now, from Inventory", b.Vm.Runner.TargetText);
        Assert.Equal("Items / Add item now  (POST)", b.Find<ComboBox>("RunRequestBox").SelectedItem!.ToString());
        Assert.False(b.Find<Button>("StartButton").IsEffectivelyEnabled);
        b.Shot("c19-runner-target");
    }

    [AvaloniaFact]
    public async Task AChangeMadeByAnotherWindowIsNotOverwritten()
    {
        using var b = await new Bench(Seed).Open();
        await b.Select("List items");
        Type(b.Find<TextBox>("NameBox"), "Mine");
        var other = b.Stored("Inventory"); other.Name = "Theirs"; await Task.Delay(20);
        Assert.True(b.Host.Collections.SaveCollection(other).Ok);
        await b.Save();
        Assert.Contains("another Tapline window", b.Find<SelectableTextBlock>("SaveErrorText").Text);
        Assert.Equal("Theirs", Assert.Single(b.Host.Collections.LoadCollections().Items).Name);
        Assert.DoesNotContain(b.Host.Collections.LoadCollections().Items.Single().AllRequests(), r => r.Name == "Mine");
    }

    [AvaloniaFact]
    public async Task AVeryLongTreeOnlyMakesTheRowsOnScreen()
    {
        using var b = await new Bench(s => Assert.True(s.SaveCollection(new RunCollection { Name = "Big",
            Items = Enumerable.Range(1, 3000).Select(i => (CollectionNode)new RequestItem { Name = "R" + i, Url = "https://x.example.com/" + i }).ToList() }).Ok)).Open();
        await Idle();
        Assert.Equal(3001, b.Page.Rows.Count);
        Assert.InRange(b.Find<ListBox>("Tree").GetVisualDescendants().OfType<ListBoxItem>().Count(), 5, 80);
        await b.Select("R2500");
        Assert.Equal("R2500", b.Page.Request!.Name);
    }

    [AvaloniaFact]
    public async Task AnUnreadableFileIsReportedAndLeftAlone()
    {
        var bench = new Bench(Seed);
        var broken = new RunCollection { Name = "Broken" };
        Assert.True(bench.Host.Collections.SaveCollection(broken).Ok);
        var bad = Directory.GetFiles(bench.Dir, "*", SearchOption.AllDirectories).Single(f => File.ReadAllText(f).Contains("Broken"));
        File.WriteAllText(bad, "{ damaged");
        using var b = await bench.Open();
        Assert.True(b.Shown("LoadErrors"));
        Assert.Contains(b.Page.Rows, r => r.Name == "Inventory");         // the good one still opens
        Assert.Equal("{ damaged", File.ReadAllText(bad));
    }

    [AvaloniaFact]
    public async Task BodyFieldsNeverReuseAnotherVariableSilently()
    {
        using var b = await new Bench(s => { var c = Demo(); c.Variables.Add(new("status", "open")); Assert.True(s.SaveCollection(c).Ok); }).Open(goToPage: false);
        await b.Lib.EnsureLoadedAsync();
        var flow = Samples.Make(9, "App", "PUT", "https://api.example.com/v2/orders/88", 200, "application/json", "{\"status\":\"done\"}", "application/json", "{}", 5);
        var vm = new AddToCollectionVm(b.Lib, flow, null) { UseFields = true };
        await vm.PreviewReady;
        Assert.False(vm.CanAdd);
        Assert.Contains("{{status}}", vm.Error);
        Assert.False(await vm.AddAsync());
        Assert.DoesNotContain(b.Stored("Inventory").AllRequests(), r => r.Method == "PUT");
        vm.UseSaved = true; await vm.PreviewReady;
        Assert.True(vm.CanAdd);
        Assert.Contains("\"status\":\"open\"", vm.Preview);                // the preview shows the value that would be used
        Assert.StartsWith("PUT https://uat.example.com/", vm.Preview);
        // a new collection keeps the captured value only when asked to
        vm.Collection = vm.Collections[^1]; vm.UseSaved = false; await vm.PreviewReady;
        Assert.Contains("{{status}}", vm.Preview);
        vm.KeepFieldValues = true; await vm.PreviewReady;
        Assert.Contains("\"done\"", vm.Preview);
    }

    [AvaloniaFact]
    public async Task DialogsFitTheirSmallestSizeInTheDark()
    {
        using var b = await new Bench(Seed).Open();
        b.Vm.Settings.Theme = "Dark"; b.Vm.ApplyTheme();
        Click(b.Find<Button>("EnvironmentsButton"));
        var d = await b.NextDialog();
        (d.Width, d.Height) = (d.MinWidth, d.MinHeight); await Idle();
        Bench.ShotOf(d, "c22-env-min-dark");
        InView(d, "SaveButton"); InView(d, "CloseButton");
        Click(b.Find<Button>("CloseButton", d)); await Until(() => !d.IsVisible);
        Samples.Fill(b.Vm); b.Vm.SelectedFlow = b.Vm.Flows.Single(f => f.Flow.Id == 3);
        await Until(() => b.Vm.Runner.CanAdd);
        _ = b.Vm.Runner.AddToCollectionCommand.ExecuteAsync(null);
        d = await b.NextDialog();
        var vm = (AddToCollectionVm)d.DataContext!;
        vm.UseFields = true; await vm.PreviewReady;
        (d.Width, d.Height) = (d.MinWidth, d.MinHeight); await Idle();
        Bench.ShotOf(d, "c23-add-min-dark");
        InView(d, "AddButton"); InView(d, "CancelButton");
        b.Vm.Settings.Theme = "Light"; b.Vm.ApplyTheme();

        void InView(Window w, string name)
        {
            var c = b.Find<Button>(name, w);
            var p = c.TranslatePoint(new Point(c.Bounds.Width, c.Bounds.Height), w)!.Value;
            Assert.True(p.X <= w.Width && p.Y <= w.Height, name);
        }
    }
}
