using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

/// <summary>Another Tapline window changes a collection, an environment or a secret while this one is about to send (review findings LYNX-1, LYNX-2 and LYNX-4).</summary>
public partial class RunnerRunUiTests
{
    const string OtherWindow = "another Tapline window";

    /// <summary>A second window on the same data: its own stores, the same files and secrets.</summary>
    static CollectionStore Other(Bench b) => new(b.Dir, b.Secrets);
    static void OtherChangesOrg(Bench b, string value = "RIGHT")
    {
        var s = Other(b);
        var e = s.LoadEnvironment(b.Env.Id).Value!;
        e.Variables.Single(v => v.Key == "org").Value = value;
        Assert.True(s.SaveEnvironment(e).Ok);
    }
    static async Task<Bench> WithOrg(FakeSender s, bool check = true)
    {
        var b = new Bench("https://uat.example.com", false, s);
        b.Collection.AllRequests().First().Body.Raw = "{\"code\":\"{{code}}\",\"rate\":{{rate}},\"org\":\"{{org}}\"}";
        Assert.True(b.Host.Collections.SaveCollection(b.Collection).Ok);
        b.Env.Variables.Add(new("org", "WRONG"));
        Assert.True(b.Host.Collections.SaveEnvironment(b.Env).Ok);
        await b.Open(b.Csv(FiveRows));
        if (check) await b.Check();
        return b;
    }
    static async Task Press(IAsyncRelayCommand c) { await c.ExecuteAsync(null); await Idle(); }

    [AvaloniaFact]
    public async Task StartNoticesAChangeOfAnotherWindow()
    {
        var s = new FakeSender();
        using var b = await WithOrg(s);
        OtherChangesOrg(b);
        await b.Start();
        Assert.Empty(s.Bodies);
        Assert.Contains(OtherWindow, b.Text("CheckHintText"));
        Assert.False(b.CanStart);
        await b.Check(); await b.Start(test: "5");
        await b.WaitFor(RunStatus.Finished);
        Assert.Equal(5, s.Bodies.Count);
        Assert.All(s.Bodies, x => Assert.Contains("RIGHT", x));
    }

    [AvaloniaFact]
    public async Task TheCheckNoticesAChangeOfAnotherWindow()
    {
        var s = new FakeSender();
        using var b = await WithOrg(s, check: false);
        OtherChangesOrg(b);
        await Press(b.Setup.CheckRowsCommand);
        Assert.False(b.Setup.HasCheck);
        Assert.Contains(OtherWindow, b.Text("CheckHintText"));
        await b.Check();
        Assert.Contains("RIGHT", b.Setup.Preview);
    }

    [AvaloniaFact]
    public async Task StartIsRefusedWhenTheFileIsGoneOrBroken()
    {
        var s = new FakeSender();
        using var b = await WithOrg(s);
        var file = Directory.GetFiles(b.Host.Collections.EnvironmentsDir, "*.json").Single();
        var text = File.ReadAllText(file);
        File.Delete(file);
        await b.Start();
        Assert.Empty(s.Bodies);
        Assert.Contains("no longer on this computer", b.Text("CheckHintText"));
        File.WriteAllText(file, "{ broken");
        await Press(b.Setup.CheckRowsCommand);
        Assert.False(b.Setup.HasCheck);
        Assert.Contains("cannot be read", b.Text("CheckHintText"));
        File.WriteAllText(file, text);
        await b.Check(); await b.Start();
        await b.WaitFor(RunStatus.AwaitingContinue);
        Assert.Single(s.Bodies);
    }

    [AvaloniaFact]
    public async Task UnsavedEditsAreKeptAndStopTheStart()
    {
        var s = new FakeSender();
        using var b = await WithOrg(s);
        var pages = b.Vm.Runner.Collections;
        var request = b.Collection.AllRequests().First();
        pages.Show(b.Collection.Id, request.Id);
        pages.Editor!.Name = "My unsaved name";
        var o = Other(b);
        var c = o.LoadCollection(b.Collection.Id).Value!;
        c.AllRequests().First().Body.Raw = "{\"code\":\"{{code}}\",\"org\":\"OTHER\"}";
        Assert.True(o.SaveCollection(c).Ok);
        await b.Start();
        Assert.Empty(s.Bodies);
        Assert.Contains("unsaved changes", b.Text("CheckHintText"));
        Assert.Equal("My unsaved name", pages.Editor!.Name);
        await Press(pages.SaveCommand);                               // and they cannot silently replace the other window's change
        Assert.Contains("OTHER", o.LoadCollection(b.Collection.Id).Value!.AllRequests().First().Body.Raw);
        pages.DiscardCommand.Execute(null);
        await Press(b.Setup.CheckRowsCommand);                        // now the change is taken over, and has to be checked
        Assert.False(b.Setup.HasCheck);
        Assert.Contains("OTHER", pages.Request!.Raw);
        await b.Check();
        Assert.Contains("OTHER", b.Setup.Preview);
    }

    [AvaloniaTheory, InlineData(false), InlineData(true)]
    public async Task AWaitingRunDoesNotGoOnAfterAChangeOfAnotherWindow(bool deleted)
    {
        var s = new FakeSender();
        using var b = await WithOrg(s);
        await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        if (deleted) Assert.True(Other(b).DeleteEnvironment(b.Env.Id).Ok); else OtherChangesOrg(b);
        await Press(b.Session.ContinueCommand); await Task.Delay(100); await Idle();
        Assert.Single(s.Bodies);
        Assert.Equal(RunStatus.AwaitingContinue, b.Session.Status);
        Assert.Contains(deleted ? "no longer on this computer" : "Press Stop, then open the run in Run history", b.Session.Explanation);
    }

    [AvaloniaFact]
    public async Task AnotherWindowsChangeOfAnotherRequestDoesNotStopAWaitingRun()
    {
        var s = new FakeSender();
        using var b = await WithOrg(s);
        await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        var o = Other(b);
        var c = o.LoadCollection(b.Collection.Id).Value!;
        c.Items.Add(new RequestItem { Name = "Other", Url = "https://uat.example.com/x" });
        Assert.True(o.SaveCollection(c).Ok);
        await Press(b.Session.ContinueCommand);
        await b.WaitFor(RunStatus.Finished);
        Assert.Equal(5, s.Bodies.Count);
    }

    [AvaloniaTheory, InlineData(false), InlineData(true)]
    public async Task RunHistoryNoticesAChangeOfAnotherWindow(bool resend)
    {
        var s = new FakeSender { Answer = _ => FakeSender.Ok(500, "{}") };
        using var b = await WithOrg(s);
        await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Press(b.Session.StopCommand); await b.End();
        var h = await OpenHistory(b); await OpenRun(b, 0);
        s.Answer = _ => FakeSender.Ok();
        OtherChangesOrg(b);
        if (resend)
        {
            var r = await h.Open!.Results.ResendAsync(1, null, "checked");
            Assert.False(r.Ok);
        }
        else
        {
            h.Open!.ShowContinueCardCommand.Execute(null);
            await Press(h.Open.StartContinueCommand);
            await Until(() => h.Open is { IsOutdated: false, IsStarting: false }, "opened again"); await Idle();
            Assert.Contains(OtherWindow, b.Text("ContinueError"));   // the reason stays when the run is opened again
        }
        await Until(() => h.Open is { IsOutdated: false, IsBusy: false }, "opened again"); await Idle();
        Assert.Single(s.Bodies);
        Assert.True((await h.Open!.Results.ResendAsync(1, null, "checked")).Ok);
        Assert.Contains("RIGHT", s.Bodies.Last());
    }

    [AvaloniaFact]
    public async Task ASecretChangedDuringARunIsNoticedAndSaidBeforeTheRestIsSent()
    {
        var s = new FakeSender();
        using var b = await WithOrg(s);
        await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        var lib = b.Vm.Runner.Library;
        Assert.True((await lib.ChangeCollectionAsync(b.Collection.Id, c => b.Host.Collections.SetSecret(c.Id, c.Variables[0], "ANOTHER-TOKEN-VALUE").Error)).Ok);
        await Until(() => !b.Session.CanContinue, "the change is noticed"); await Idle();
        Assert.Contains("Press Stop", b.Session.Explanation);
        await Press(b.Session.StopCommand); await b.End();

        var h = await OpenHistory(b); await OpenRun(b, 0);
        h.Open!.ShowContinueCardCommand.Execute(null); await Idle();
        Assert.Contains("is not the one the last row was sent with", h.Open.ContinueText);
        Assert.True((await lib.ChangeCollectionAsync(b.Collection.Id, c => b.Host.Collections.SetSecret(c.Id, c.Variables[0], Token).Error)).Ok);
        await Press(h.Open.StartContinueCommand);
        Assert.Single(s.Bodies);                                       // the text on the card is not true any more
        Assert.Contains("secret", h.Open!.ContinueError);
        Assert.DoesNotContain("is not the one", h.Open.ContinueText);
        await Press(h.Open.StartContinueCommand);
        await b.WaitFor(RunStatus.AwaitingContinue);
        Assert.Equal(2, s.Bodies.Count);
    }

    [AvaloniaFact]
    public async Task APortIsShownWhereverTheServerIsNamed()
    {
        var s = new FakeSender();
        using var b = new Bench("https://his.example.com:8443", true, s);
        await b.Open(b.Csv(FiveRows)); await b.Check();
        Assert.Equal("5 rows to his.example.com:8443", b.Text("ExpectedText"));
        Assert.Equal("his.example.com:8443", b.Setup.HostText);
        Type(b.Find<TextBox>("ConfirmationBox"), "5 rows to his.example.com"); Assert.False(b.CanStart);
        Type(b.Find<TextBox>("ConfirmationBox"), "5 rows to his.example.com:8443");
        await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        Assert.Contains("his.example.com:8443", b.Session.Subtitle);
        await Press(b.Session.StopCommand); await b.End();
        var h = await OpenHistory(b);
        Assert.Contains("his.example.com:8443", h.Items[0].Where);
        await OpenRun(b, 0);
        Assert.Contains("his.example.com:8443", h.Open!.Subtitle);
        Assert.Equal("4 rows to his.example.com:8443", h.Open.ExpectedText);
        h.Open.ShowContinueCardCommand.Execute(null);
        h.Open.Confirmation = h.Open.ExpectedText;
        await Press(h.Open.StartContinueCommand);
        await b.WaitFor(RunStatus.AwaitingContinue);
        Assert.Equal(2, s.Bodies.Count);
    }

    /// <summary>The page and the engine have to ask for the same text (review finding R4-LYNX-1).</summary>
    [AvaloniaTheory]
    [InlineData("https://his.example.com:8443", "his.example.com", "his.example.com:8443", false)]
    [InlineData("http://his.example.com", "his.example.com", "http://his.example.com", false)]
    [InlineData("https://his.example.com.", "his.example.com.", "his.example.com", false)]
    [InlineData("https://münchen.example.com", "münchen.example.com", "xn--mnchen-3ya.example.com", false)]
    [InlineData("https://his.example.com:8443", null, "his.example.com:8443", true)]      // this version, the address is a secret value
    public async Task AProductionRunCanBeContinuedWithTheTextOnThePage(string baseUrl, string? oldHost, string shown, bool secret)
    {
        var s = new FakeSender();
        using var b = new Bench(baseUrl, true, s);
        if (secret)
        {
            Assert.True(b.Host.Collections.SetSecret(b.Env.Id, b.Env.Variables[0], baseUrl).Ok);
            Assert.True(b.Host.Collections.SaveEnvironment(b.Env).Ok);
        }
        await b.Open(b.Csv(FiveRows)); await b.Check();
        Type(b.Find<TextBox>("ConfirmationBox"), "5 rows to " + shown);
        await b.Start(); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
        var path = b.Host.Runs.JournalPath(b.Session.RunId!);
        await Press(b.Session.StopCommand); await b.End();
        if (oldHost is not null)
        {
            // the record as the version before wrote it: the host as it was typed, and no address
            var lines = File.ReadAllText(path).Split('\n');
            var header = System.Text.Json.Nodes.JsonNode.Parse(lines[0])!.AsObject();
            Assert.True(header["plan"]!.AsObject().Remove("target"));
            header["plan"]!["host"] = oldHost;
            lines[0] = header.ToJsonString(RunJson.Options);
            File.WriteAllText(path, string.Join('\n', lines));
        }
        var h = await OpenHistory(b); await OpenRun(b, 0);
        Assert.Equal("4 rows to " + shown, h.Open!.ExpectedText);
        Assert.Contains(shown, h.Open.Subtitle);
        h.Open.ShowContinueCardCommand.Execute(null);
        h.Open.Confirmation = "4 rows to other.example.com";
        Assert.False(h.Open.CanStartContinue);
        h.Open.Confirmation = h.Open.ExpectedText;
        await Press(h.Open.StartContinueCommand);
        await b.WaitFor(RunStatus.AwaitingContinue);
        Assert.Equal(2, s.Bodies.Count);
        Assert.Contains(shown, b.Session.Subtitle);
    }
}
