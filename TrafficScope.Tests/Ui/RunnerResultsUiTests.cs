using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using TrafficScope.ViewModels;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

/// <summary>Results of a run and the Run history page, driven through the real controls.</summary>
public partial class RunnerRunUiTests
{
    static SendResult Answers(string body)
    {
        var code = CodeOf(body);
        if (code == "B2" && !body.Contains("fixed")) return FakeSender.Ok(400, """{"status":400,"message":"Unit is missing"}""");
        if (code == "C3") return FakeSender.Ok(409, """{"status":409,"message":"C3 already exists"}""");
        if (code == "D4" && !body.Contains("again")) return new SendResult { Transport = TransportOutcome.Unknown, Error = "No answer in 60 s.", FailedAt = SendPhase.AwaitingResponse, Duration = TimeSpan.FromSeconds(60) };
        return FakeSender.Ok();
    }

    static async Task OpenRow(Bench b, int row)
    {
        var grid = b.Find<DataGrid>("RowGrid");
        var vm = grid.ItemsSource!.Cast<RunRowVm>().Single(r => r.Row == row);
        grid.ScrollIntoView(vm, null); await Idle();
        Click(grid.GetVisualDescendants().OfType<DataGridRow>().Single(r => ReferenceEquals(r.DataContext, vm) && r.IsEffectivelyVisible));
        await Until(() => b.Shown("DetailTitle") && b.Text("DetailTitle") == $"Row {row:N0}" && b.Shown("ResponseText"), "row " + row);
        await Idle();
    }
    static void SetText(TextBox box, string text) => Type(box, text);
    static bool Enabled(Bench b, string button) => b.Find<Button>(button).IsEffectivelyEnabled;

    /// <summary>Five rows: success, failed, already exists, unknown, success.</summary>
    static async Task<FakeSender> RunMixed(Bench b, FakeSender sender, bool production = false)
    {
        sender.Answer = Answers;
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        if (production) SetText(b.Find<TextBox>("ConfirmationBox"), b.Text("ExpectedText"));
        await b.Start(stopAfter: "9");
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("ContinueButton"));
        await b.WaitFor(RunStatus.Paused); await Idle();      // row 4 has no clear answer
        Click(b.Find<Button>("ResumeButton"));
        await b.End();
        Assert.Equal(5, sender.Bodies.Count);
        return sender;
    }

    [AvaloniaFact]
    public async Task AFailedRowIsEditedAndSentAgainAndTheStatusChangesAtOnce()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await RunMixed(b, sender, production: true);
        Click(b.ChipButton(RowGroup.Failed)); await Idle();
        b.Shot("h01-failed-filter");
        await OpenRow(b, 2);
        Assert.Equal("Failed", b.Text("DetailStatus"));
        Assert.StartsWith("Unit is missing", b.Find<SelectableTextBlock>("DetailReason").Text);
        Assert.Contains("Unit is missing", b.Find<SelectableTextBlock>("ResponseText").Text);
        Assert.Equal("Attempt 1", b.Text("DetailAttempts"));
        var box = b.Find<TextBox>("BodyBox");
        Assert.Equal(sender.Bodies.ElementAt(1), box.Text);                       // exactly what was sent
        Assert.DoesNotContain(Token, b.Find<SelectableTextBlock>("RequestHead").Text);
        Assert.Contains("POST https://api.example.com/items", b.Find<SelectableTextBlock>("RequestHead").Text);
        Assert.True(b.Shown("DetailProductionMark"));
        Assert.False(b.Shown("ReasonBox"));
        b.Shot("h02-failed-row");

        // broken JSON is refused by the engine; nothing goes out
        SetText(box, "{ \"code\": \"B2\", ");
        Click(b.Find<Button>("ResendButton"));
        await Until(() => b.Shown("ResendError"));
        Assert.Contains("not valid JSON", b.Text("ResendError"));
        Assert.Equal(5, sender.Bodies.Count);
        Assert.Equal(1, b.Chip(RowGroup.Failed));
        b.Shot("h03-broken-json");
        Click(b.Find<Button>("ResetBodyButton"));
        Assert.Equal(sender.Bodies.ElementAt(1), box.Text);

        const string edited = "{\"code\":\"B2\",\"name\":\"Gauze fixed\",\"rate\":2.50}";
        SetText(box, edited);
        Assert.Equal("Resend edited row", b.Find<Button>("ResendButton").Content);
        var hold = sender.Hold = new TaskCompletionSource();
        Click(b.Find<Button>("ResendButton"));
        await Until(() => b.Row(2).IsSending, "sending");
        Assert.False(Enabled(b, "ResendButton"));                                 // no second send while one is going on
        Assert.Equal(1, b.Chip(RowGroup.Failed));
        sender.Hold = null; hold.SetResult();
        await Until(() => b.Row(2).IsSuccess && !b.Session.Results.IsResending); await Idle();
        Assert.Equal(edited, sender.Bodies.Last());                               // sent as typed
        Assert.Equal(6, sender.Bodies.Count);
        Assert.Equal((3, 0), (b.Chip(RowGroup.Success), b.Chip(RowGroup.Failed)));
        Assert.Empty(b.Session.Rows.Shown);                                       // it left the failed list
        Assert.Equal("Success", b.Text("DetailStatus"));                          // but it stays open
        Assert.Equal("Row 2", b.Text("DetailTitle"));
        Assert.Equal("Attempt 2", b.Text("DetailAttempts"));
        Assert.Equal(edited, b.Find<TextBox>("BodyBox").Text);
        Assert.True(b.Shown("ReasonBox"));                                        // accepted now: again only with a reason
        Assert.False(Enabled(b, "ResendButton"));
        b.Shot("h04-resent");
        Assert.DoesNotContain(Token, string.Concat(Directory.GetFiles(b.Dir, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
    }

    [AvaloniaFact]
    public async Task RowsThatMayExistNeedATypedReason()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        await RunMixed(b, sender);
        foreach (var (row, words) in new[] { (1, "already accepted"), (3, "already accepted"), (4, "may already be saved") })
        {
            await OpenRow(b, row);
            Assert.Contains(words, b.Text("ResendGuard"));
            Assert.Equal("", b.Find<TextBox>("ReasonBox").Text ?? "");
            Assert.False(Enabled(b, "ResendButton"));
            SetText(b.Find<TextBox>("ReasonBox"), "   ");
            Assert.False(Enabled(b, "ResendButton"));
        }
        b.Shot("h05-unknown-row");
        Assert.Equal(5, sender.Bodies.Count);
        SetText(b.Find<TextBox>("ReasonBox"), "not in the system");
        Assert.True(Enabled(b, "ResendButton"));
        Click(b.Find<Button>("ResendButton"));
        await Until(() => sender.Bodies.Count == 6 && !b.Session.Results.IsResending); await Idle();
        Assert.True(b.Row(4).IsUnknown);                                          // no answer again
        Assert.Equal("", b.Find<TextBox>("ReasonBox").Text ?? "");                // every try needs its own reason
        var body = b.Find<TextBox>("BodyBox");
        SetText(body, body.Text!.Replace("Mask", "Mask again"));
        // what was typed stays with the row while another one is opened
        await OpenRow(b, 1); Assert.DoesNotContain("again", b.Find<TextBox>("BodyBox").Text);
        await OpenRow(b, 4); Assert.Contains("Mask again", b.Find<TextBox>("BodyBox").Text);
        SetText(b.Find<TextBox>("ReasonBox"), "checked twice");
        Click(b.Find<Button>("ResendButton"));
        await Until(() => b.Row(4).IsSuccess && !b.Session.Results.IsResending); await Idle();
        Assert.Equal(0, b.Chip(RowGroup.Unknown));
        Assert.Equal(3, b.Find<ItemsControl>("AttemptList").ItemCount);
        b.Shot("h06-attempts");
        var record = File.ReadAllText(b.Host.Runs.JournalPath(b.Session.RunId!));
        Assert.Contains("not in the system", record); Assert.Contains("checked twice", record);
    }

    [AvaloniaFact]
    public async Task FailedSuccessfulAndShownRowsAreDownloadedAndCopied()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        await RunMixed(b, sender);
        async Task<DataFile> Download(Action press)
        {
            b.Ui.SavePath = Path.Combine(b.Dir, Guid.NewGuid().ToString("N") + ".csv");
            press();
            await Until(() => File.Exists(b.Ui.SavePath)); await Idle();
            return DataFileReader.Read(b.Ui.SavePath);
        }
        static string Codes(DataFile f) => string.Join(",", f.Rows.Select(r => r.Get("code")));
        var failed = await Download(() => Click(b.Find<Button>("DownloadFailedButton")));
        Assert.StartsWith("Add_item_failed_", b.Ui.SuggestedName);
        Assert.Equal("B2", Codes(failed));
        Assert.StartsWith("Unit is missing", failed.Rows[0].Get("_reason"));
        Assert.Equal(["code", "name", "rate", "_row", "_status", "_http", "_reason", "_ms", "_attempts", "_created_id"], failed.Columns);
        Assert.Contains("Saved 1 row", b.Vm.NoticeText);
        b.Shot("h07-downloaded");
        var ok = await Download(() => Click(b.Find<Button>("DownloadSuccessButton")));
        Assert.Equal("007731,E5", Codes(ok));                                     // 007731 keeps its zeros
        Assert.Equal("N1", ok.Rows[0].Get("_created_id"));

        // search looks in every column, and "shown" means what is on the screen
        SetText(b.Find<TextBox>("RowSearch"), "gl"); await Idle();
        Assert.Equal([5], b.Session.Rows.Shown.Select(r => r.Row));
        b.Shot("h08-search");
        foreach (var t in b.Find<DataGrid>("RowGrid").GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Parent is Border { Classes: var k } && k.Contains("statusChip")))
            Assert.True(t.Bounds.Width >= t.TextLayout.WidthIncludingTrailingWhitespace, $"the status \"{t.Text}\" is cut off");
        var more = (MenuFlyout)b.Find<Button>("MoreResultsButton").Flyout!;
        MenuItem Item(string name) => more.Items.OfType<MenuItem>().Single(i => i.Name == name);
        Click(b.Find<Button>("MoreResultsButton")); await Idle();
        Assert.Equal("Download the 1 row shown", Item("DownloadShownItem").Header);
        b.Shot("h09-more-menu");
        more.Hide(); await Idle();
        async Task Pick(string item)
        {
            Click(b.Find<Button>("MoreResultsButton")); await Idle();
            Assert.True(Item(item).IsEffectivelyEnabled);
            Item(item).Command!.Execute(null); more.Hide(); await Idle();
        }
        Assert.Equal("E5", Codes(await Download(() => _ = Pick("DownloadShownItem"))));
        Assert.StartsWith("Add_item_search_", b.Ui.SuggestedName);
        SetText(b.Find<TextBox>("RowSearch"), "zzz"); await Idle();
        Assert.Contains("No rows with \"zzz\"", b.Text("NoRowsText"));
        b.Find<TextBox>("RowSearch").Text = ""; await Idle();
        Assert.Equal(5, b.Session.Rows.Shown.Count);
        Click(b.ChipButton(RowGroup.Unknown)); await Idle();
        await Pick("CopyShownItem");
        await Until(() => b.Ui.Clipboard.Contains("D4"));
        Assert.DoesNotContain("B2", b.Ui.Clipboard);
        await Pick("CopyFailedItem");
        await Until(() => b.Ui.Clipboard.Contains("B2"));
        Assert.DoesNotContain("D4", b.Ui.Clipboard);
        Assert.Equal(5, sender.Bodies.Count);
    }

    [AvaloniaFact]
    public async Task FailedRowsAreRunAgainWithANewCheckAndConfirmation()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await b.Open(b.Csv("code,name,rate\nA1,One,1\nB2,Two,2\nB3,Three,3\nD4,Four,4\nE5,Five,5\n"));
        sender.Answer = x => CodeOf(x)[0] == 'B' && !x.Contains("fixed") ? FakeSender.Ok(400, """{"status":400,"message":"Unit is missing"}""") : CodeOf(x) == "D4" ? Answers(x) : FakeSender.Ok();
        b.Key("code");
        await b.Check();
        SetText(b.Find<TextBox>("ConfirmationBox"), b.Text("ExpectedText"));
        await b.Start(stopAfter: "9"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Assert.False(b.Shown("RerunFailedButton"));
        Click(b.Find<Button>("ContinueButton")); await b.WaitFor(RunStatus.Paused); await Idle();
        Click(b.Find<Button>("ResumeButton")); await b.End();
        var first = b.Session.RunId;
        // an edit that failed again goes into the re-run
        await OpenRow(b, 2);
        SetText(b.Find<TextBox>("BodyBox"), "{\"code\":\"B2\",\"edit\":1}");
        Click(b.Find<Button>("ResendButton")); await Until(() => sender.Bodies.Count == 6 && !b.Session.Results.IsResending); await Idle();
        Assert.True(b.Row(2).IsFailed);

        Click(b.Find<Button>("RerunFailedButton"));
        await Until(() => b.Setup.IsRerun); await Idle();
        Assert.Contains("Only the 2 rows that failed", b.Text("RerunText"));
        Assert.Contains("1 row is sent with the body you edited", b.Text("RerunText"));
        Assert.Equal(0, b.Find<ScrollViewer>("SetupScroll").Offset.Y);
        Assert.False(b.Find<ComboBox>("RunEnvironmentBox").IsEffectivelyEnabled);
        Assert.False(b.Shown("ChooseFileButton"));
        Assert.True(b.Cell<CheckBox>("code", "KeyBox").IsChecked);
        Assert.Equal("Number", b.Cell<ComboBox>("rate", "TypeBox").SelectedItem!.ToString());
        Assert.False(b.CanStart);
        b.Shot("h10-rerun-setup");
        await b.Check();
        Assert.Equal(("2", "0"), (b.Text("ReadyCount"), b.Text("SentBeforeCount")));
        Assert.Empty(b.Setup.LeftOut);
        Assert.Equal("2 rows to api.example.com", b.Text("ExpectedText"));
        Assert.Equal("", b.Find<TextBox>("ConfirmationBox").Text ?? "");
        Assert.False(b.CanStart);
        Assert.Equal(6, sender.Bodies.Count);
        SetText(b.Find<TextBox>("ConfirmationBox"), "2 rows to api.example.com");
        sender.Answer = _ => FakeSender.Ok();
        await b.Start(stopAfter: "9"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("ContinueButton")); await b.End();
        Assert.Equal(["B2", "B3"], sender.Bodies.Skip(6).Select(CodeOf));
        Assert.Contains("\"edit\":1", sender.Bodies.ElementAt(6));
        Assert.Equal((2, 3), (b.Chip(RowGroup.Success), b.Chip(RowGroup.Skipped)));
        Assert.Equal(first, b.Host.Runs.LoadRunInfo(b.Session.RunId!).Value!.Plan.ParentRunId);
        b.Shot("h11-rerun-done");
        Click(b.Find<Button>("NewRunButton")); await Idle();
        Assert.False(b.Setup.IsRerun);
        Assert.Null(b.Setup.File);                                               // the other rows of the file are never one click away
    }

    [AvaloniaFact]
    public async Task ARerunWithABlockedRowNeverPicksUpRowsThatWereNotPartOfIt()
    {
        var sender = new FakeSender { Answer = _ => FakeSender.Ok(400, """{"status":400,"message":"No"}""") };
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv(FiveRows));
        await b.Check(); await b.Start(test: "0", stopAfter: "2"); await b.End();  // rows 1 and 2 failed, 3 to 5 were never sent
        Assert.Equal(2, sender.Bodies.Count);
        Click(b.Find<Button>("RerunFailedButton")); await Until(() => b.Setup.IsRerun); await Idle();
        b.SetType("rate", "Text");                                              // blocks both rows
        await b.Check();
        Assert.Equal(("0", "2"), (b.Text("ReadyCount"), b.Text("BlockedCount")));
        Assert.Equal([1, 2], b.Setup.LeftOut.Select(r => r.Row));
        Assert.False(b.CanStart);
        Click(b.Find<Button>("CancelRerunButton")); await Idle();
        Assert.False(b.Setup.HasFile);
        Assert.False(b.Shown("CheckButton"));
        Assert.Equal(2, sender.Bodies.Count);
    }

    [AvaloniaFact]
    public async Task RowsCanOnlyBeSentAgainWhileTheRunWaits()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv(FiveRows));
        await b.Check();
        await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        await OpenRow(b, 3);
        Assert.Contains("The run sends it", b.Text("ResendBlocked"));
        Assert.True(b.Find<TextBox>("BodyBox").IsReadOnly);
        Assert.False(b.Shown("ResendButton"));
        await OpenRow(b, 1);
        Assert.True(b.Shown("ReasonBox"));
        var hold = sender.Hold = new TaskCompletionSource();
        Click(b.Find<Button>("ContinueButton")); await Until(() => sender.Bodies.Count == 2); await Idle();
        Assert.Contains("Pause the run", b.Text("ResendBlocked"));
        b.Shot("h12-running-row-open");
        Click(b.Find<Button>("PauseButton")); sender.Hold = null; hold.SetResult();
        await b.WaitFor(RunStatus.Paused); await Idle();
        Assert.True(b.Shown("ReasonBox"));
        SetText(b.Find<TextBox>("ReasonBox"), "deleted there"); Click(b.Find<Button>("ResendButton"));
        await Until(() => sender.Bodies.Count == 3 && !b.Session.Results.IsResending); await Idle();
        Click(b.Find<Button>("ResumeButton")); await b.End();
        Assert.Equal(["007731", "B2", "007731", "C3", "D4", "E5"], sender.Bodies.Select(CodeOf));

        // the app does not close while a row is on its way
        SetText(b.Find<TextBox>("ReasonBox"), "once more");
        hold = sender.Hold = new TaskCompletionSource();
        Click(b.Find<Button>("ResendButton")); await Until(() => sender.Bodies.Count == 7);
        b.W.Close();
        var ask = await b.NextDialog();
        Assert.True(b.W.IsVisible);
        Click(b.DialogButton(ask, "Stop and quit")); await Idle();
        Assert.True(b.W.IsVisible);
        sender.Hold = null; hold.SetResult();
        await Until(() => !b.W.IsVisible, "window closed");
        Assert.Equal(Outcome.Success, b.Host.Runs.LoadRunState(b.Session.RunId!).Value!.Get(1)!.State);
    }

    // ───────── Run history ─────────

    static async Task<HistoryVm> OpenHistory(Bench b)
    {
        Click(b.W.FindControl<Button>("NavRunHistory")!);
        var h = b.Vm.Runner.History;
        await Until(() => h.Loaded && !h.IsLoading); await Idle();
        return h;
    }
    static async Task OpenRun(Bench b, int index)
    {
        var h = b.Vm.Runner.History;
        var list = b.Find<ListBox>("RunList");
        Click(list.ContainerFromIndex(index)!.GetVisualDescendants().OfType<Button>().First());
        await Until(() => h.Open is not null, "run opened: " + b.Vm.NoticeText); await Idle();
    }

    [AvaloniaFact]
    public async Task HistoryShowsRunsOpensThemAndSendsARowAgain()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await RunMixed(b, sender, production: true);
        var h = await OpenHistory(b);
        var item = Assert.Single(h.Items);
        Assert.Equal(("Add item", "Finished", true), (item.Title, item.StateText, item.IsProduction));
        Assert.Equal("Live · api.example.com", item.Where);
        Assert.Equal(["2 success", "1 failed", "1 already exists", "1 unknown"], item.Counts.Select(c => c.Text));
        b.Shot("h20-history");
        await OpenRun(b, 0);
        Assert.Equal("Add item", b.Text("HistoryTitle"));
        Assert.True(b.Shown("HistoryProductionMark"));
        Assert.Contains("1 row got no clear answer", b.Text("HistoryStateText"));
        Assert.False(b.Shown("ContinueRunButton"));
        b.Shot("h21-history-run");
        await OpenRow(b, 2);
        Assert.False(b.Shown("DetailNote"));                                     // the same request as the one that was sent
        SetText(b.Find<TextBox>("BodyBox"), b.Find<TextBox>("BodyBox").Text!.Replace("Gauze", "Gauze fixed"));
        Click(b.Find<Button>("ResendButton"));
        await Until(() => sender.Bodies.Count == 6 && !h.Open!.Results.IsResending); await Idle();
        Assert.Equal("Success", b.Text("DetailStatus"));
        Assert.Contains("Gauze fixed", sender.Bodies.Last());
        await OpenRow(b, 4);
        Assert.False(Enabled(b, "ResendButton"));
        SetText(b.Find<TextBox>("ReasonBox"), "not found there");
        SetText(b.Find<TextBox>("BodyBox"), b.Find<TextBox>("BodyBox").Text!.Replace("Mask", "Mask again"));
        Click(b.Find<Button>("ResendButton"));
        await Until(() => sender.Bodies.Count == 7 && !h.Open!.Results.IsResending); await Idle();
        Assert.False(b.Shown("HistoryBanner"));
        b.Shot("h22-history-resent");
        b.Ui.SavePath = Path.Combine(b.Dir, "ok.csv");
        Click(b.Find<Button>("DownloadSuccessButton")); await Until(() => File.Exists(b.Ui.SavePath)); await Idle();
        Assert.Equal(4, DataFileReader.Read(b.Ui.SavePath).Rows.Count);
        Click(b.Find<Button>("BackButton")); await Until(() => h.ShowList && !h.IsLoading); await Idle();
        Assert.Equal(["4 success", "1 already exists"], h.Items[0].Counts.Select(c => c.Text));
        Assert.Equal("Finished", h.Items[0].StateText);

        // changed on the Collections page since: the user is told before anything is sent
        Assert.True((await b.Vm.Runner.Library.ChangeCollectionAsync(b.Collection.Id, c => { c.AllRequests().First().Body.Raw = "{\"code\":\"{{code}}\",\"unit\":1}"; return null; })).Ok);
        await OpenRun(b, 0);
        Assert.Contains("Changed on the Collections page since this run: body", b.Text("HistoryStateText"));
        await OpenRow(b, 1);
        Assert.Contains("not the same as the one that was sent", b.Text("DetailNote"));
        b.Shot("h23-history-changed");
        Click(b.Find<Button>("BackButton")); await Until(() => h.ShowList && !h.IsLoading); await Idle();

        // the request is gone: results stay readable, nothing can be sent
        Assert.True((await b.Vm.Runner.Library.DeleteCollectionAsync(b.Collection.Id)).Ok);
        await OpenRun(b, 0);
        Assert.Contains("no longer in a collection", b.Text("HistoryStateText"));
        await OpenRow(b, 1);
        Assert.False(b.Shown("ResendButton"));
        Assert.False(Enabled(b, "RerunFailedButton"));
        Assert.True(Enabled(b, "DownloadSuccessButton"));
        b.Shot("h24-history-read-only");
        Assert.Equal(7, sender.Bodies.Count);
    }

    /// <summary>What is left on the disk when the app dies while a row is on its way.</summary>
    static void Crash(Bench b, string runId)
    {
        var path = b.Host.Runs.JournalPath(runId);
        var lines = File.ReadAllLines(path).ToList();
        lines.RemoveRange(lines.FindLastIndex(l => l.Contains("\"type\":\"done\"")), lines.Count - lines.FindLastIndex(l => l.Contains("\"type\":\"done\"")));
        File.WriteAllLines(path, lines);
        var info = b.Host.Runs.LoadRunInfo(runId).Value!; info.Status = RunStatus.Running; info.Counts = new(); info.EndedAt = null;
        Assert.True(b.Host.Runs.SaveRunInfo(info).Ok);
    }

    [AvaloniaFact]
    public async Task AnInterruptedRunIsShownAndContinuedOnlyAfterANewConfirmation()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await b.Open(b.Csv(FiveRows)); await b.Check();
        SetText(b.Find<TextBox>("ConfirmationBox"), b.Text("ExpectedText"));
        await b.Start(test: "2"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("StopButton")); await b.End();
        var id = b.Session.RunId!;
        Crash(b, id);
        var h = await OpenHistory(b);
        Assert.Equal("Interrupted", h.Items[0].StateText);
        Assert.Equal(["1 success", "1 unknown", "3 not sent"], h.Items[0].Counts.Select(c => c.Text));
        Assert.Contains("One run was interrupted", b.Text("UnfinishedText"));
        Assert.Equal(2, sender.Bodies.Count);                                    // looking at it sends nothing
        b.Shot("h25-history-interrupted");
        await OpenRun(b, 0);
        Assert.StartsWith("Interrupted", b.Text("HistoryState"));
        Assert.Contains("Row 2 was on its way", b.Text("HistoryStateText"));
        Assert.Contains("3 rows were not sent", b.Text("HistoryStateText"));
        await OpenRow(b, 3);
        Assert.Contains("Continue the run", b.Text("ResendBlocked"));
        Click(b.Find<Button>("CloseDetailButton"));
        Click(b.Find<Button>("ContinueRunButton")); await Idle();
        Assert.Contains("the run sends 2 rows and waits", b.Text("ContinueInfo"));
        Assert.Equal("3 rows to api.example.com", b.Text("ContinueExpected"));
        Assert.Equal("", b.Find<TextBox>("ContinueConfirmation").Text ?? "");
        Assert.False(Enabled(b, "StartContinueButton"));
        SetText(b.Find<TextBox>("ContinueConfirmation"), "5 rows to api.example.com");
        Assert.False(Enabled(b, "StartContinueButton"));
        b.Shot("h26-continue-card");
        SetText(b.Find<TextBox>("ContinueConfirmation"), "3 rows to api.example.com");
        Click(b.Find<Button>("StartContinueButton"));
        await Until(() => b.Vm.Page == ShellPage.Runner && b.Run.IsActive, "continued: " + h.Open?.ContinueError);
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Assert.Equal(["007731", "B2", "C3", "D4"], sender.Bodies.Select(CodeOf)); // two test rows, as in the run; the unknown row is not sent again
        Assert.Equal("2 of 3 rows", b.Text("ProgressText"));
        Assert.Contains("2 rows sent: 2 went well", b.Text("StateText"));
        Assert.Equal((3, 1, 1), (b.Chip(RowGroup.Success), b.Chip(RowGroup.Unknown), b.Chip(RowGroup.Waiting)));
        b.Shot("h27-continued");
        Assert.Equal("Running", (await OpenHistory(b)).Items[0].StateText);
        Click(b.Find<ListBox>("RunList").ContainerFromIndex(0)!.GetVisualDescendants().OfType<Button>().First()); await Idle();
        Assert.Equal(ShellPage.Runner, b.Vm.Page);                               // the live run, not a second copy of it
        Click(b.Find<Button>("ContinueButton")); await b.End();
        Assert.Equal(["007731", "B2", "C3", "D4", "E5"], sender.Bodies.Select(CodeOf));
        Assert.Equal(id, b.Session.RunId);
        h = await OpenHistory(b);
        Assert.Equal("Check a row", Assert.Single(h.Items).StateText);            // row 2 still has no clear result
        Assert.Contains("One run has a row that was on its way", b.Text("UnfinishedText"));
    }

    [AvaloniaFact]
    public async Task AnUnfinishedRunWithAChangedRequestIsNotContinued()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv(FiveRows)); await b.Check(); await b.Start();
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("StopButton")); await b.End();
        Assert.True((await b.Vm.Runner.Library.ChangeCollectionAsync(b.Collection.Id, c => { c.AllRequests().First().Body.Raw = "{\"code\":\"{{code}}\"}"; return null; })).Ok);
        var h = await OpenHistory(b);
        Assert.Equal("Stopped", h.Items[0].StateText);
        await OpenRun(b, 0);
        Click(b.Find<Button>("ContinueRunButton")); await Idle();
        Assert.Contains("were changed since this run started", b.Text("ContinueBlockText"));
        Assert.False(b.Shown("StartContinueButton"));
        b.Shot("h28-continue-blocked");
        Assert.Single(sender.Bodies);
    }

    [AvaloniaFact]
    public async Task ResultsWithTenThousandRowsSearchAndOpenQuickly()
    {
        var sender = new FakeSender { Answer = x => x.Contains("7\"") ? FakeSender.Ok(400, """{"status":400,"message":"Ends with seven"}""") : FakeSender.Ok() };
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(b.Csv("code,name,rate\n" + string.Concat(Enumerable.Range(1, 10_000).Select(i => $"C{i},Item {i},1\n"))));
        await b.Check(); await b.Start(test: "0", stopAfter: "9");
        await Until(() => sender.Bodies.Count >= 30);
        Click(b.Find<Button>("StopButton")); await b.End();                       // a full run of 10,000 rows has its own test
        var failed = b.Chip(RowGroup.Failed); var ok = b.Chip(RowGroup.Success);
        Assert.Equal(10_000 - failed - ok, b.Chip(RowGroup.NotSent));
        Assert.True(failed >= 3);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        b.Find<TextBox>("RowSearch").Text = "Item 999"; Dispatcher.UIThread.RunJobs();
        Assert.Equal(11, b.Session.Rows.Shown.Count);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"search took {clock.ElapsedMilliseconds} ms");
        b.Find<TextBox>("RowSearch").Text = "";
        clock.Restart();
        Click(b.ChipButton(RowGroup.NotSent)); await Idle();
        Assert.Equal(10_000 - failed - ok, b.Session.Rows.Shown.Count);
        Click(b.ChipButton(RowGroup.Failed)); await Idle();
        Assert.True(clock.ElapsedMilliseconds < 2500, $"two filters took {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        await OpenRow(b, 27);
        Assert.True(clock.ElapsedMilliseconds < 2500, $"opening a row took {clock.ElapsedMilliseconds} ms");
        SetText(b.Find<TextBox>("BodyBox"), "{\"code\":\"fixed\"}");
        clock.Restart();
        Click(b.Find<Button>("ResendButton"));
        await Until(() => b.Row(27).IsSuccess && !b.Session.Results.IsResending); await Idle();
        Assert.Equal((ok + 1, failed - 1), (b.Chip(RowGroup.Success), b.Chip(RowGroup.Failed)));
        Output($"resend with 10,000 rows: {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        var h = await OpenHistory(b);
        await OpenRun(b, 0);
        Assert.Equal(failed - 1, h.Open!.Results.Rows.Count(RowGroup.Failed));
        Output($"history with 10,000 rows: {clock.ElapsedMilliseconds} ms");
    }
    static void Output(string s) => Console.WriteLine(s);

    [AvaloniaTheory]
    [InlineData("Light", 1440, 900)]
    [InlineData("Dark", 1440, 900)]
    [InlineData("Light", 980, 600)]
    [InlineData("Dark", 980, 600)]
    public async Task ResultPagesFitTheWindow(string theme, int width, int height)
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        sender.Answer = Answers;
        var pre = $"h3-{theme.ToLowerInvariant()}-{width}-";
        await b.Open(b.Csv(FiveRows), width, height);
        b.Theme(theme);
        await b.Check(); SetText(b.Find<TextBox>("ConfirmationBox"), b.Text("ExpectedText"));
        await b.Start(stopAfter: "9"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        b.Shot(pre + "1-test-row");
        Click(b.Find<Button>("ContinueButton")); await b.WaitFor(RunStatus.Paused); await Idle();
        Click(b.Find<Button>("StopButton")); await b.End();
        b.Shot(pre + "2-results");
        void Inside(params string[] names)
        {
            foreach (var n in names)
            {
                var c = b.Find<Control>(n);
                var p = c.TranslatePoint(new Avalonia.Point(c.Bounds.Width, c.Bounds.Height), b.W)!.Value;
                Assert.True(p.X <= width && p.Y <= height && c.Bounds.Width > 20, $"{n} is outside the window: {p}");
            }
        }
        Inside("RowSearch", "DownloadFailedButton", "DownloadSuccessButton", "MoreResultsButton", "RerunFailedButton");
        Assert.True(b.Find<DataGrid>("RowGrid").Bounds.Height > 120, "the list is too small: " + b.Find<DataGrid>("RowGrid").Bounds.Height);
        await OpenRow(b, 2);
        Inside("BodyBox", "ResendButton", "CloseDetailButton");
        b.Shot(pre + "3-failed-row");
        Click(b.Find<Button>("CloseDetailButton"));
        await OpenRow(b, 4);
        Inside("ReasonBox", "ResendButton");
        b.Shot(pre + "4-unknown-row");
        Click(b.Find<Button>("CloseDetailButton"));
        await OpenHistory(b);
        b.Shot(pre + "5-history");
        await OpenRun(b, 0);
        b.Shot(pre + "6-history-run");
        var title = b.Find<TextBlock>("HistoryTitle");
        Assert.True(title.Bounds.Width + 0.5 >= FullWidth(title), $"the title is cut: {title.Text}");
        Click(b.Find<Button>("ContinueRunButton")); await Idle();
        b.Shot(pre + "7-continue");
        Click(b.Find<Button>("HideContinueButton"));
        await OpenRow(b, 2);
        b.Shot(pre + "8-history-row");
        Click(b.Find<Button>("CloseDetailButton"));
        Click(b.Find<Button>("RerunFailedButton")); await Until(() => b.Setup.IsRerun); await Idle();
        b.Shot(pre + "9-rerun");
        Assert.Equal(4, sender.Bodies.Count);
    }

    [AvaloniaFact]
    public async Task AnEmptyHistorySaysSo()
    {
        using var b = new Bench("https://uat.example.com", false, new NoSender());
        await b.Open(null);
        await OpenHistory(b);
        Assert.True(b.Shown("NoRunsText"));
        b.Shot("h29-history-empty");
    }

    /// <summary>The Runner step of the published app's self-test, with a real sender to a server on this computer.</summary>
    [AvaloniaFact]
    public async Task TheSelfTestStepOfTheRunnerPagesWorks()
    {
        using var server = new SelfTest.LocalHttp();
        using var b = new Bench("https://unused.example.com", false, null);
        Assert.True(b.Host.Collections.DeleteCollection(b.Collection.Id).Ok);
        Assert.True(b.Host.Collections.DeleteEnvironment(b.Env.Id).Ok);
        var before = RunnerHost.Create;
        RunnerHost.Create = () => b.Host;
        try { b.W = new MainWindow { Width = 1200, Height = 800 }; } finally { RunnerHost.Create = before; }
        b.W.Show(); await Idle();
        b.Vm.AddFlow(Samples.Make(1, "Shop", "POST", $"http://127.0.0.1:{server.Port}/api/orders?x=1", 200, "application/json", "{\"order\":42,\"items\":[1,2]}", "application/json", "{\"ok\":true}", 20));
        await Until(() => b.Vm.Flows.Count == 1);
        await SelfTest.RunnerPagesAsync(b.W, server, b.Dir);
        Assert.Equal(5, server.Hits);
    }
}
