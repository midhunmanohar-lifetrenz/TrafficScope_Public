using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using TrafficScope.ViewModels;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

/// <summary>What is sent is what the user last saw; every page shows the same result; closing never lets a run go on.</summary>
public partial class RunnerRunUiTests
{
    static async Task<Bench> StoppedAfterTestRow(FakeSender s, bool stop = true)
    {
        var b = new Bench("https://uat.example.com", false, s);
        b.Collection.AllRequests().First().Body.Raw = "{\"code\":\"{{code}}\",\"name\":\"{{name}}\",\"rate\":{{rate}},\"org\":\"{{org}}\"}";
        Assert.True(b.Host.Collections.SaveCollection(b.Collection).Ok);
        b.Env.Variables.Add(new("org", "WRONG"));
        Assert.True(b.Host.Collections.SaveEnvironment(b.Env).Ok);
        await b.Open(b.Csv(FiveRows)); await b.Check(); await b.Start();
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        if (stop) { Click(b.Find<Button>("StopButton")); await b.End(); }
        return b;
    }

    static async Task CorrectEnvironment(Bench b, bool production)
    {
        var lib = b.Vm.Runner.Library;
        var e = RunJson.Clone(lib.Environments.Single());
        var known = e.Updated;
        e.Variables.Single(v => v.Key == "org").Value = "RIGHT"; e.IsProduction = production;
        var r = await lib.SaveEnvironmentAsync(e, known);
        Assert.True(r.Ok, r.Error);
        await Idle();
    }

    /// <summary>Row 2 is edited and sent again, and fails again.</summary>
    static async Task FailEditedRow2(Bench b, FakeSender s, Func<string, SendResult> answer)
    {
        s.Answer = answer;
        var n = s.Bodies.Count;
        await OpenRow(b, 2);
        SetText(b.Find<TextBox>("BodyBox"), "{\"code\":\"B2\",\"name\":\"CORRECTED\",\"rate\":2}");
        Click(b.Find<Button>("ResendButton"));
        await Until(() => s.Bodies.Count == n + 1 && !b.Session.Results.IsResending); await Idle();
        Assert.Contains("CORRECTED", s.Bodies.Last());
        Assert.True(b.Row(2).IsFailed);
    }

    static SendResult Busy() => FakeSender.Ok(500, """{"status":500,"message":"busy"}""");

    [AvaloniaFact]
    public async Task ARunLeftOpenInHistoryFollowsAChangedEnvironmentAndAsksForTheConfirmation()
    {
        var s = new FakeSender();
        using var b = await StoppedAfterTestRow(s);
        var h = await OpenHistory(b); await OpenRun(b, 0);
        Click(b.Find<Button>("ContinueRunButton")); await Idle();                 // the card is open, without a confirmation
        Assert.False(b.Shown("ContinueConfirmation"));
        Click(b.W.FindControl<Button>("NavCollections")!); await Idle();
        await CorrectEnvironment(b, production: true);
        await OpenHistory(b);
        await Until(() => b.Shown("HistoryProductionMark"), "production mark");
        await Until(() => b.Shown("HistoryStateText") && b.Text("HistoryStateText").Contains("environment variables"), "changed notice");
        if (b.Shown("ContinueRunButton")) { Click(b.Find<Button>("ContinueRunButton")); await Idle(); }
        Assert.Equal("", b.Find<TextBox>("ContinueConfirmation").Text ?? "");
        Assert.False(Enabled(b, "StartContinueButton"));
        SetText(b.Find<TextBox>("ContinueConfirmation"), b.Text("ContinueExpected"));
        Click(b.Find<Button>("StartContinueButton"));
        await Until(() => s.Bodies.Count == 2, "continued " + h.Open?.ContinueError); await Idle();
        Assert.Contains("RIGHT", s.Bodies.Last());
    }

    [AvaloniaFact]
    public async Task ARunOnTheRunnerPageDoesNotGoOnWithOldValues()
    {
        var s = new FakeSender();
        using var b = await StoppedAfterTestRow(s, stop: false);
        await CorrectEnvironment(b, production: true);
        Assert.Contains("changed since this run started", b.Text("StateText"));
        Assert.False(b.Shown("ContinueButton") && Enabled(b, "ContinueButton"));
        await OpenRow(b, 1);
        Assert.Contains("changed since this run started", b.Text("ResendBlocked"));
        Click(b.Find<Button>("StopButton")); await b.End();
        Assert.Contains("Run history", b.Text("ResendBlocked"));
        Assert.False(b.Shown("ResendButton"));
        Assert.Single(s.Bodies);
        // another request added to the same collection changes nothing for a run
        await OpenHistory(b); await OpenRun(b, 0);
        var open = b.Vm.Runner.History.Open;
        Assert.True((await b.Vm.Runner.Library.ChangeCollectionAsync(b.Collection.Id, c => { c.Items.Add(new RequestItem { Name = "Other", Url = "https://x.example.com" }); return null; })).Ok);
        await Idle();
        Assert.Same(open, b.Vm.Runner.History.Open);
    }

    [AvaloniaFact]
    public async Task TheShrunkBannerFollowsTheTextAndKeepsTheReasonOfAnOutdatedRun()
    {
        var s = new FakeSender();
        using var b = await StoppedAfterTestRow(s, stop: false);
        b.W.Width = 980; b.W.Height = 600; await Idle();
        await OpenRow(b, 1);
        string? Tip(string banner) => ToolTip.GetTip(b.Find<Border>(banner)) as string;
        Assert.False(b.Shown("StateText"));
        Assert.Contains("press Continue", Tip("StateBanner"));
        await CorrectEnvironment(b, production: false);
        Assert.Contains("changed since this run started", Tip("StateBanner"));
        Assert.True(b.Shown("StateText"));
        Assert.Contains("changed since this run started", b.Text("StateText"));
        Click(b.Find<Button>("StopButton")); await b.End();
        Assert.False(b.Shown("StateText"));                                       // over: the short window is for the row again
        Assert.Equal(b.Session.Explanation, Tip("StateBanner"));

        // history: the values are not the ones of the run any more
        await OpenHistory(b); await OpenRun(b, 0);
        await OpenRow(b, 1);
        Assert.True(b.Shown("HistoryStateText"));                                 // it already differs from the run
        Assert.Contains("environment variables", b.Text("HistoryStateText"));
        Assert.Equal(b.Vm.Runner.History.Open!.StateText, Tip("HistoryBanner"));
    }

    [AvaloniaFact]
    public async Task TheShrunkHistoryBannerFollowsTheText()
    {
        var s = new FakeSender();
        using var b = await StoppedAfterTestRow(s);
        b.W.Width = 980; b.W.Height = 600; await Idle();
        await OpenHistory(b); await OpenRun(b, 0);
        await OpenRow(b, 1);
        Assert.False(b.Shown("HistoryStateText"));
        string? Tip() => ToolTip.GetTip(b.Find<Border>("HistoryBanner")) as string;
        Assert.Equal(b.Vm.Runner.History.Open!.StateText, Tip());
        b.Vm.Runner.History.Open.Results.RecordErrors = "The ledger could not be written.";
        await Idle();
        Assert.Contains("The ledger could not be written.", Tip());
        await CorrectEnvironment(b, production: false);
        await Until(() => b.Vm.Runner.History.Open is { IsOutdated: false }); await Idle();
        if (!b.Shown("DetailTitle")) await OpenRow(b, 1);
        Assert.True(b.Shown("HistoryStateText"));
        Assert.Contains("environment variables", b.Text("HistoryStateText"));
        Assert.Contains("environment variables", Tip());
    }

    [AvaloniaFact]
    public async Task TheLastRowIsNamedInTheSingular()
    {
        var s = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, s);
        await b.Open(b.Csv("code,name,rate\nA1,One,1\nB2,Gauze,2\n")); await b.Check();
        await b.Start(stopAfter: "1"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Assert.Contains("press Continue to send the last row.", b.Text("StateText"));
        Assert.Equal("Success, 1 row", b.Session.Rows.Chips.Single(c => c.Group == RowGroup.Success).FullText);
        s.Answer = _ => Busy();
        Click(b.Find<Button>("ContinueButton")); await b.End();
        Assert.Equal("Stopped: a row did not succeed", b.Text("StateTitle"));
    }

    [AvaloniaFact]
    public async Task ARerunFromHistoryNeverSendsAnEditedRowWithoutItsEdit()
    {
        var s = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, s);
        SendResult Answer(string x) => CodeOf(x) is "B2" or "E5" ? Busy() : Answers(x);
        s.Answer = Answer;
        await b.Open(b.Csv("code,name,rate\nA1,One,1\nB2,Gauze,2\nE5,Glove,5\n")); await b.Check();
        await b.Start(stopAfter: "9"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("ContinueButton")); await b.End();
        await FailEditedRow2(b, s, Answer);
        await OpenHistory(b); await OpenRun(b, 0);
        Click(b.Find<Button>("RerunFailedButton"));
        await Until(() => b.Setup.IsRerun && b.Run.ShowSetup, "rerun " + b.Vm.NoticeText); await Idle();
        Assert.Contains("Only the 1 row that failed", b.Text("RerunText"));
        Assert.Contains("Row 2 is not included", b.Text("RerunText"));
        await b.Check();
        Assert.Equal("1", b.Text("ReadyCount"));
        var n = s.Bodies.Count;
        await b.Start(); await b.End();
        Assert.Equal(["E5"], s.Bodies.Skip(n).Select(CodeOf));

        // only the edited row is left: nothing to re-run, and the reason is said
        s.Answer = _ => FakeSender.Ok();
        await OpenHistory(b); await Until(() => b.Vm.Runner.History.ShowList || b.Vm.Runner.History.ShowOpen);
        await OpenRow(b, 3);
        if (b.Shown("ReasonBox")) SetText(b.Find<TextBox>("ReasonBox"), "checked");
        Click(b.Find<Button>("ResendButton"));
        await Until(() => s.Bodies.Count == n + 2 && !b.Vm.Runner.History.Open!.Results.IsResending); await Idle();
        Click(b.Find<Button>("RerunFailedButton"));
        await Until(() => b.Vm.NoticeText.Contains("Row 2"), b.Vm.NoticeText);
        Assert.Equal(ShellPage.RunHistory, b.Vm.Page);
        Assert.True(b.Run.ShowSession);                                           // no new run was prepared
    }

    [AvaloniaFact]
    public async Task ARowOfARerunShowsTheBodyThatWouldBeSent()
    {
        var s = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, s);
        await RunMixed(b, s);
        await FailEditedRow2(b, s, x => CodeOf(x) == "B2" ? Busy() : Answers(x));
        Click(b.Find<Button>("RerunFailedButton"));
        await Until(() => b.Setup.IsRerun && b.Run.ShowSetup); await Idle();
        await b.Check(); await b.Start(); await b.End();
        var n = s.Bodies.Count;
        await OpenRow(b, 2);
        var shown = b.Find<TextBox>("BodyBox").Text;
        Click(b.Find<Button>("ResendButton"));
        await Until(() => s.Bodies.Count == n + 1 && !b.Session.Results.IsResending); await Idle();
        Assert.Contains("CORRECTED", shown);
        Assert.Equal(shown, s.Bodies.Last());
    }

    [AvaloniaTheory, InlineData(false), InlineData(true)]
    public async Task BothPagesShowTheSameResultOfARow(bool resendOnRunnerPage)
    {
        var s = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, s);
        await RunMixed(b, s);
        var h = await OpenHistory(b); await OpenRun(b, 0);
        if (resendOnRunnerPage) { Click(b.W.FindControl<Button>("NavRunner")!); await Idle(); }
        await OpenRow(b, 2);
        SetText(b.Find<TextBox>("BodyBox"), b.Find<TextBox>("BodyBox").Text!.Replace("Gauze", "Gauze fixed"));
        Click(b.Find<Button>("ResendButton"));
        await Until(() => s.Bodies.Count == 6 && !h.Open!.Results.IsResending && !b.Session.Results.IsResending); await Idle();
        Click(b.W.FindControl<Button>(resendOnRunnerPage ? "NavRunHistory" : "NavRunner")!); await Idle();
        var other = resendOnRunnerPage ? h.Open!.Results : b.Session.Results;
        await Until(() => other.Rows.Find(2)!.IsSuccess, "the other page shows " + other.Rows.Find(2)!.StatusText); await Idle();
        Assert.Equal(0, other.Rows.Count(TrafficScope.Runner.RowGroup.Failed));
        Assert.False(Enabled(b, "DownloadFailedButton"));
        b.Ui.SavePath = Path.Combine(b.Dir, "f.csv");
        Click(b.Find<Button>("DownloadSuccessButton")); await Until(() => File.Exists(b.Ui.SavePath)); await Idle();
        Assert.Equal(3, DataFileReader.Read(b.Ui.SavePath).Rows.Count);
    }

    [AvaloniaTheory, InlineData(false), InlineData(true)]
    public async Task ClosingWhileARunIsStartingAsksAndNothingMoreIsSent(bool continued)
    {
        var s = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, s);
        var sb = new StringBuilder("code,name,rate\n");
        for (var i = 0; i < 6000; i++) sb.Append($"C{i},N{i},1\n");
        await b.Open(b.Csv(sb.ToString())); await b.Check();
        if (continued)
        {
            await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
            Click(b.Find<Button>("StopButton")); await b.End();
            await OpenHistory(b); await OpenRun(b, 0);
            Click(b.Find<Button>("ContinueRunButton")); await Idle();
        }
        else { Type(b.Find<TextBox>("DelayBox"), "0"); Type(b.Find<TextBox>("TestRowsBox"), "0"); }
        var before = s.Bodies.Count;
        Click(b.Find<Button>(continued ? "StartContinueButton" : "StartButton")); Dispatcher.UIThread.RunJobs();
        Assert.True(b.Vm.HasActiveRun);
        b.W.Close();
        var ask = await b.NextDialog();
        Assert.True(b.W.IsVisible);
        Click(b.DialogButton(ask, "Stop and quit"));
        await Until(() => !b.W.IsVisible, "window closed");
        var sent = s.Bodies.Count;
        await Task.Delay(400);
        Assert.Equal(sent, s.Bodies.Count);
        Assert.InRange(sent - before, 0, continued ? 1 : 5999);
        Assert.Null(b.Host.Runs.ReadActiveLock());
        foreach (var r in b.Host.Runs.ListRuns().Items) Assert.Equal(0, b.Host.Runs.LoadRunState(r.RunId).Value!.Counts().Unknown);
    }

    [AvaloniaTheory, InlineData(false), InlineData(true)]
    public async Task AResultThatCouldNotBeRecordedStaysOnTheScreen(bool typedSecret)
    {
        var s = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, s);
        await RunMixed(b, s);
        var ledger = Path.Combine(b.Dir, "ledger.jsonl");
        s.Answer = _ => { File.SetAttributes(ledger, FileAttributes.ReadOnly); return FakeSender.Ok(); };
        await OpenRow(b, 2);
        SetText(b.Find<TextBox>("BodyBox"), "{\"code\":\"B2\",\"name\":\"" + (typedSecret ? Token : "x") + "\",\"rate\":2}");
        Click(b.Find<Button>("ResendButton"));
        await Until(() => s.Bodies.Count == 6 && !b.Session.Results.IsResending); await Idle();
        await b.Session.Results.Detail!.Loaded; await Idle();
        File.SetAttributes(ledger, FileAttributes.Normal);
        Assert.Equal("Success", b.Text("DetailStatus"));
        Assert.Contains("could not be recorded", b.Text("ResendError"));
        Assert.Contains("could not be recorded", b.Vm.NoticeText);
        await OpenRow(b, 1); await OpenRow(b, 2);
        Assert.Contains("could not be recorded", b.Session.Errors);               // also after another row was opened
        Assert.DoesNotContain(Token, b.Session.Errors);
    }

    const string OrgRows = "code,org,rate\nA1,1,1\nA2,2,1\nA3,2,1\n";
    static async Task<Bench> StoppedOrgRun(FakeSender s, string body = "{\"code\":\"X1\",\"org\":\"{{org}}\"}", string rows = OrgRows, bool signInDiffers = false)
    {
        var b = new Bench("https://uat.example.com", false, s);
        if (signInDiffers) b.Collection.Auth!.Values[AuthSpec.Token] = "{{token}}{{code}}";
        SetBody(b, body);
        await b.Open(b.Csv(rows), typeIsNumber: false); await b.Check(); await b.Start();
        await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("StopButton")); await b.End();
        return b;
    }

    /// <summary>The rows differed only in the sign-in; from now on they are all the same.</summary>
    static async Task SameSignIn(Bench b)
    {
        Assert.True((await b.Vm.Runner.Library.ChangeCollectionAsync(b.Collection.Id, c => { c.Auth!.Values[AuthSpec.Token] = "{{token}}"; return null; })).Ok);
        await Idle();
    }

    [AvaloniaFact]
    public async Task IdenticalRowsThatAreLeftCanBeContinuedFromTheHistoryWithAWarning()
    {
        var s = new FakeSender();
        using var b = await StoppedOrgRun(s);
        var h = await OpenHistory(b); await OpenRun(b, 0);
        Click(b.Find<Button>("ContinueRunButton")); await Idle();
        Assert.False(b.Shown("ContinueBlockText"), h.Open!.ContinueBlock);
        Assert.Contains("2 rows have different data but would send the same request as another row (rows 2 and 3)", b.Text("ContinueInfo"));
        b.Shot("s50-continue-same-rows");
        Click(b.Find<Button>("StartContinueButton"));
        await Until(() => s.Bodies.Count == 2, "continued " + h.Open?.ContinueError); await Idle();
    }

    [AvaloniaFact]
    public async Task ARunOfOnlyIdenticalRowsIsNotContinuedFromTheHistory()
    {
        var s = new FakeSender();
        using var b = await StoppedOrgRun(s, signInDiffers: true, rows: "code,org,rate\nA1,2,1\nA2,2,1\nA3,2,1\n");
        await SameSignIn(b);
        await OpenHistory(b); await OpenRun(b, 0);
        Click(b.Find<Button>("ContinueRunButton")); await Idle();
        Assert.Contains("every row would send the same request", b.Text("ContinueBlockText"));
        Assert.False(b.Shown("StartContinueButton"));
        Assert.Single(s.Bodies);
    }

    [AvaloniaFact]
    public async Task FailedIdenticalRowsAreRunAgainFromTheHistoryAlsoWhenOnlyAnEditedRowDiffered()
    {
        var s = new FakeSender { Answer = _ => Busy() };
        using var b = new Bench("https://uat.example.com", false, s);
        b.Collection.Auth!.Values[AuthSpec.Token] = "{{token}}{{code}}";
        SetBody(b, "{\"org\":\"{{org}}\"}");
        await b.Open(b.Csv("code,org\nA1,2\nA2,2\nA3,2\n"), typeIsNumber: false); await b.Check();
        await b.Start(stopAfter: "9"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("ContinueButton")); await b.End();
        await OpenRow(b, 1);
        SetText(b.Find<TextBox>("BodyBox"), "{\"org\":\"EDITED\"}");
        Click(b.Find<Button>("ResendButton")); await Until(() => s.Bodies.Count == 4 && !b.Session.Results.IsResending); await Idle();
        // from now on every row would send the same, but for the edited one
        await SameSignIn(b);
        Click(b.Find<Button>("RerunFailedButton")); await Until(() => b.Setup.IsRerun, "rerun " + b.Vm.NoticeText); await Idle();
        await b.Check();
        Assert.False(b.Setup.HasErrors, b.Setup.ErrorText);
        s.Answer = x => x.Contains("EDITED") ? FakeSender.Ok() : Busy();
        await b.Start(stopAfter: "9"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Click(b.Find<Button>("ContinueButton")); await b.End();
        await OpenHistory(b); await OpenRun(b, 0);
        Click(b.Find<Button>("RerunFailedButton")); await Until(() => b.Run.ShowSetup, "rerun " + b.Vm.NoticeText); await Idle();
        await b.Check();
        Assert.Equal("2", b.Text("ReadyCount"));
        Assert.False(b.Setup.HasErrors, b.Setup.ErrorText);
        Assert.Contains("(rows 2 and 3)", b.Setup.WarningText);
        Assert.True(b.CanStart);
    }

    [AvaloniaFact]
    public async Task TheCheckSaysWhenOnlyGeneratedValuesOrHeadersDiffer()
    {
        using var b = new Bench("https://uat.example.com", false, new FakeSender());
        SetBody(b, "{\"org\":\"{{org}}\",\"id\":\"{{$guid}}\"}");
        await b.Open(b.Csv("code,org\nA1,2\nA2,2\n"), typeIsNumber: false); await b.Check();
        Assert.False(b.CanStart);
        Assert.Contains("only generated values (an ID, the time or a random number) would differ", b.Text("CheckErrors"));
        Assert.Contains("only generated values (an ID, the time or a random number) would differ", b.Text("SendText"));
        Assert.DoesNotContain("same request", b.Text("CheckErrors") + b.Text("SendText"));
        Assert.True((await b.Vm.Runner.Library.ChangeCollectionAsync(b.Collection.Id, c => { var r = c.AllRequests().First(); r.Body.Raw = "{\"org\":\"{{org}}\"}"; r.Headers.Add(new("X-Code", "{{code}}")); return null; })).Ok);
        await Idle(); await b.Check();
        Assert.True(b.CanStart, b.Setup.ErrorText);
        Assert.Contains("only the headers differ", b.Setup.WarningText);
        Assert.DoesNotContain("A1", b.Setup.WarningText);
    }
}
