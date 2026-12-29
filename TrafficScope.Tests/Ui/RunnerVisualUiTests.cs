using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using TrafficScope.Core.Runner;
using TrafficScope.Runner;
using static TrafficScope.Tests.Ui.RunnerCollectionsUiTests;

namespace TrafficScope.Tests.Ui;

public partial class RunnerRunUiTests
{
    static double FullWidth(TextBlock t)
    {
        var free = new TextBlock { Text = t.Text, FontSize = t.FontSize, FontFamily = t.FontFamily, FontWeight = t.FontWeight };
        free.Measure(Size.Infinity);
        return free.DesiredSize.Width;
    }

    static async Task Stopped(Bench b, FakeSender sender, int width, int height)
    {
        sender.Answer = Answers;
        await b.Open(b.Csv(FiveRows), width, height);
        await b.Check(); SetText(b.Find<TextBox>("ConfirmationBox"), b.Text("ExpectedText"));
        await b.Start(stopAfter: "9"); await b.WaitFor(RunStatus.AwaitingContinue); await Idle();
    }

    static async Task StopAtUnknown(Bench b)
    {
        Click(b.Find<Button>("ContinueButton")); await b.WaitFor(RunStatus.Paused); await Idle();
        Click(b.Find<Button>("StopButton")); await b.End();
    }

    [AvaloniaFact]
    public async Task ValuesInASmallWindowAreReadableOrEndInDots()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await Stopped(b, sender, 980, 600);
        var cells = b.Find<DataGrid>("RowGrid").GetVisualDescendants().OfType<DataGridRow>().Single(r => r.DataContext is RunRowVm { Row: 1 })
            .GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
        var headers = b.Find<DataGrid>("RowGrid").GetVisualDescendants().OfType<DataGridColumnHeader>().SelectMany(h => h.GetVisualDescendants().OfType<TextBlock>()).ToList();
        foreach (var name in new[] { "Row", "HTTP" })
        {
            var header = headers.Single(t => t.Text == name);
            Assert.True(header.Bounds.Width + 0.5 >= FullWidth(header), $"the header {name} is cut: {header.Bounds.Width} of {FullWidth(header)}");
        }
        foreach (var value in new[] { "007731", "Paracetamol" })
        {
            var cell = cells.Single(t => t.Text == value);
            Assert.Equal(TextTrimming.CharacterEllipsis, cell.TextTrimming);
            Assert.Equal(value, ToolTip.GetTip(cell));
            Assert.True(cell.Bounds.Width + 0.5 >= FullWidth(cell), $"{value} is cut: {cell.Bounds.Width} of {FullWidth(cell)}");
        }
    }

    [AvaloniaFact]
    public async Task AnOpenRowInAShortWindowHasRoomForTheBody()
    {
        var sender = new FakeSender();
        using var b = new Bench("https://api.example.com", true, sender);
        await Stopped(b, sender, 980, 600);
        await StopAtUnknown(b);
        Assert.True(b.Shown("RunProgress"));
        Assert.True(b.Shown("StateText"));
        await OpenRow(b, 4);
        var scroll = b.Find<ScrollViewer>("DetailScroll");
        var body = b.Find<TextBox>("BodyBox");
        var top = body.TranslatePoint(default, scroll)!.Value.Y;
        var seen = Math.Min(top + body.Bounds.Height, scroll.Bounds.Height) - Math.Max(top, 0);
        b.Shot("v3-unknown-row");
        Assert.True(seen >= body.Bounds.Height - 1 && scroll.Bounds.Height >= 180, $"only {seen} of {body.Bounds.Height} of the body is in sight, scroll area {scroll.Bounds.Height}");
        Assert.False(b.Shown("RunProgress"));
        Assert.False(b.Shown("StateText"));
        Assert.True(b.Shown("StateTitle"));
        Click(b.Find<Button>("CloseDetailButton")); await Idle();
        Assert.True(b.Shown("RunProgress"));
        Assert.True(b.Shown("StateText"));
        b.W.Height = 900; await Idle();
        await OpenRow(b, 4);
        b.Theme("Dark"); b.W.Width = 1440; await Idle(); b.Shot("v3-Dark-wide");
        b.Theme("Light"); await Idle(); b.Shot("v3-Light-wide");
        b.Theme("Dark"); b.W.Width = 980; b.W.Height = 600; await Idle(); b.Shot("v3-Dark-980");
        b.Theme("Light"); b.W.Width = 1440; b.W.Height = 900; await Idle();
        Assert.True(b.Shown("RunProgress"));
        Assert.True(b.Shown("StateText"));
    }

    [AvaloniaFact]
    public async Task TheConfirmCardNamesTheNextStep()
    {
        using var b = new Bench("https://api.example.com", false, new FakeSender());
        await b.Open(null);
        Assert.StartsWith("Choose the request", b.Text("CheckFirstText"));
        await b.Load(b.Csv(FiveRows));
        Assert.Equal("Now press \"Check all 5 rows\". Nothing is sent by checking.", b.Text("CheckFirstText"));
        foreach (var theme in new[] { "Light", "Dark" })
        {
            b.Theme(theme);
            b.W.Width = 1440; b.W.Height = 900; await Idle(); b.ScrollTo(0); b.Shot($"v5-{theme}-wide");
            b.W.Width = 980; b.W.Height = 600; await Idle(); b.ScrollTo(5000); b.Shot($"v5-{theme}-980");
        }
    }

    [AvaloniaFact]
    public async Task ErrorsAreInPlainWords()
    {
        var sender = new FakeSender { Answer = _ => FakeSender.Ok(400, """{"status":400,"message":"no"}""") };
        using var b = new Bench("https://api.example.com", false, sender);
        await b.Open(b.Csv("code,name,rate\nA1,Gauze,2\n,Mask,4\n"));
        b.Key("code");
        await b.Check();
        var reason = b.Setup.LeftOut.Single().Reason;
        Assert.Contains("business-key column", reason);
        Assert.DoesNotContain(".;", reason);
        await b.Start(stopAfter: "9"); await b.End();
        await OpenRow(b, 1);
        SetText(b.Find<TextBox>("BodyBox"), "{ \"code\": \"B2\", ");
        Click(b.Find<Button>("ResendButton"));
        await Until(() => b.Shown("ResendError"));
        var error = b.Text("ResendError");
        Assert.Contains("The body is not valid JSON near line 1, position 17.", error);
        Assert.DoesNotContain("LineNumber", error);
        Assert.DoesNotContain("..", error);
        foreach (var theme in new[] { "Light", "Dark" })
        {
            b.Theme(theme);
            b.W.Width = 1440; b.W.Height = 900; await Idle(); b.Shot($"v6-{theme}-wide");
            b.W.Width = 980; b.W.Height = 600; await Idle(); b.Shot($"v6-{theme}-980");
        }
        Assert.Single(sender.Bodies);
    }
}
