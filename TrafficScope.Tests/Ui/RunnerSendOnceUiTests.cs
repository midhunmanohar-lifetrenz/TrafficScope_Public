using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

public partial class RunnerRunUiTests
{
    const string FixedBody = "{\n  \"code\": \"X1\",\n  \"name\": \"Old\",\n  \"rate\": 2.5,\n  \"active\": true,\n  \"note\": {\"code\": \"inner\"}\n}";

    static void SetBody(Bench b, string body) { b.Collection.AllRequests().First().Body.Raw = body; Assert.True(b.Host.Collections.SaveCollection(b.Collection).Ok); }

    [AvaloniaFact]
    public async Task RowsThatWouldAllSendTheSameAreBlockedUntilTheColumnsAreUsedInTheBody()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        SetBody(b, FixedBody);
        await b.Open(b.Csv("code,name,rate,active,other\nA1,One,1.50,true,x\nB2,Two,2,false,y\n"), typeIsNumber: false);
        Assert.False(b.Shown("UseColumnsButton"));
        await b.Check();
        Assert.False(b.CanStart);
        Assert.Contains("every row would send the same request", b.Text("CheckErrors"));
        foreach (var f in new[] { "code", "name", "rate", "active" }) Assert.Contains(f, b.Text("UseColumnsText"));
        Assert.DoesNotContain("note", b.Text("UseColumnsText"));
        Assert.Contains("every row would send the same request", b.Text("SendText"));   // the reason is next to the disabled Start button too
        b.W.Width = 980; b.W.Height = 600; await Idle();
        b.Find<Button>("UseColumnsButton").BringIntoView(); await Idle();
        b.Shot("r40-same-request");
        b.ScrollTo(0); b.Shot("r40-same-request-top");
        string Saved() => b.Host.Collections.LoadCollection(b.Collection.Id).Value!.AllRequests().First().Body.Raw!;
        Assert.Equal(FixedBody, Saved());                                      // offered, not done

        Click(b.Find<Button>("UseColumnsButton"));
        await Until(() => !b.Setup.HasCheck && b.Setup.Columns.Count(c => c.IsUsed) == 4, "columns are used"); await Idle();
        Assert.Equal(FixedBody.Replace("\"X1\"", "\"{{code}}\"").Replace("\"Old\"", "\"{{name}}\"").Replace("2.5", "{{rate}}").Replace("true", "{{active}}"), Saved());
        Assert.False(b.CanStart);                                              // the changed request has to be checked again
        Assert.False(b.Shown("UseColumnsButton"));
        await b.Check();
        Assert.True(b.CanStart, b.Setup.ErrorText + b.Setup.WarningText);
        Assert.Empty(sender.Bodies);
        await b.Start(test: "0"); await b.End();
        Assert.Equal([FixedBody.Replace("X1", "A1").Replace("Old", "One").Replace("2.5", "1.50"), FixedBody.Replace("X1", "B2").Replace("Old", "Two").Replace("2.5", "2").Replace("true", "false")], sender.Bodies);
    }

    [AvaloniaFact]
    public async Task OneConstantColumnDoesNotLetTheSameRequestGoOutForEveryRow()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        SetBody(b, "{\"code\":\"X1\",\"name\":\"Captured\",\"org\":{{org}}}");
        await b.Open(b.Csv("code,name,org\nA1,One,42\nA2,Two,42\nA3,Three,42\n"), typeIsNumber: false);
        b.SetType("org", "Number");
        await b.Check();
        Assert.Equal("3", b.Text("ReadyCount"));
        Assert.True(b.Shown("PreviousRowButton"));
        Assert.Contains("every row would send the same request", b.Text("CheckErrors"));
        Assert.Contains("every row would send the same request", b.Text("SendText"));
        Assert.DoesNotContain("no column is used", b.Text("SendText"));
        Type(b.Find<TextBox>("ConfirmationBox"), b.Setup.ExpectedText);
        Assert.False(b.CanStart);
        Click(b.Find<Button>("UseColumnsButton"));
        await Until(() => !b.Setup.HasCheck && b.Setup.Columns.All(c => c.IsUsed), "columns are used"); await Idle();
        b.SetType("org", "Number");
        await b.Check();
        Assert.False(b.Setup.HasErrors, b.Setup.ErrorText);
        Type(b.Find<TextBox>("ConfirmationBox"), "3 rows to api.example.com");
        Assert.True(b.CanStart);
        Assert.Empty(sender.Bodies);
    }

    [AvaloniaFact]
    public async Task UnsavedEditsAreNeverOverwrittenByUsingTheColumns()
    {
        using var b = new Bench("https://uat.example.com", false, new NoSender());
        SetBody(b, FixedBody);
        await b.Open(b.Csv("code\nA1\nB2\n"), typeIsNumber: false);
        await b.Check();
        var pages = b.Vm.Runner.Collections;
        pages.Show(b.Collection.Id, b.Collection.AllRequests().First().Id);
        pages.Request!.Name = "Mine";
        Click(b.Find<Button>("UseColumnsButton")); await Idle();
        Assert.Contains("unsaved", b.Text("UseColumnsError"));
        Assert.Equal(FixedBody, b.Host.Collections.LoadCollection(b.Collection.Id).Value!.AllRequests().First().Body.Raw);
        pages.DiscardCommand.Execute(null);
        Click(b.Find<Button>("UseColumnsButton"));
        await Until(() => b.Setup.Columns.Any(c => c.IsUsed)); await Idle();
        Assert.Contains("{{code}}", pages.Request!.Raw);                       // the open editor shows the saved request, not the old one
        Assert.False(pages.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public async Task OneRequestIsSentOnceWithoutAFileThroughTheSameChecks()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        SetBody(b, FixedBody);
        await b.Open(null, typeIsNumber: false);
        Click(b.Find<Button>("SendOnceButton")); await Idle();
        Assert.False(b.CanStart);
        Assert.False(b.Shown("ColumnsCard"));
        await b.Check();
        Assert.Equal("1", b.Text("ReadyCount"));
        Assert.False(b.Setup.HasWarnings, b.Setup.WarningText);
        Assert.Contains("\"code\": \"X1\"", b.Text("RowPreview"));
        foreach (var n in new[] { "PreviousRowButton", "NextRowButton", "PreviewRowBox" }) Assert.False(b.Shown(n), n);   // there is only one request
        Assert.DoesNotContain("business-key", b.Setup.WarningText);
        Assert.Equal("1 row to api.example.com", b.Text("ExpectedText"));
        Assert.DoesNotContain(Token, b.Text("RowPreview"));
        Assert.True(b.Shown("ConfirmProductionMark"));
        b.Shot("r41-send-once");
        Assert.False(b.CanStart);                                              // production: the text has to be typed
        Assert.Equal("", b.Find<TextBox>("ConfirmationBox").Text ?? "");
        Type(b.Find<TextBox>("ConfirmationBox"), b.Text("ExpectedText"));
        Assert.True(b.CanStart);
        await b.Start(); await b.End();
        Assert.Equal([FixedBody], sender.Bodies);
        Assert.Equal(Outcome.Success, b.Row(1).State);
        b.Shot("r42-send-once-done");

        // the run record can be read again, like any other run
        var id = Assert.Single(Directory.GetDirectories(Path.Combine(b.Dir, "runs"))) is var d ? Path.GetFileName(d) : "";
        Assert.Single(b.Host.Runs.LoadDataSnapshot(id).Value!.Rows);
        Assert.Equal(Outcome.Success, b.Host.Runs.LoadRunState(id).Value!.Get(1)!.State);

        // the same request is recognised as sent; another body is another request
        Click(b.Find<Button>("NewRunButton")); await Idle();
        await b.Check();
        Assert.Equal(("0", "1"), (b.Text("ReadyCount"), b.Text("SentBeforeCount")));
        Assert.False(b.CanStart);
        Assert.True((await b.Vm.Runner.Library.ChangeCollectionAsync(b.Collection.Id, c => { c.AllRequests().First().Body.Raw = FixedBody.Replace("X1", "X2"); return null; })).Ok);
        await Idle(); await b.Check();
        Assert.Equal("1", b.Text("ReadyCount"));
        Assert.Single(sender.Bodies);
    }

    [AvaloniaFact]
    public async Task SendOnceIsBlockedWhileAVariableHasNoValue()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://uat.example.com", false, sender);
        await b.Open(null);                                                     // the body needs code, name and rate
        Click(b.Find<Button>("SendOnceButton")); await Idle();
        await b.Check();
        Assert.Equal(("0", "1"), (b.Text("ReadyCount"), b.Text("BlockedCount")));
        Assert.Contains("code", b.Setup.LeftOut[0].Reason);
        Assert.False(b.CanStart);
        Assert.Empty(sender.Bodies);
    }
}
