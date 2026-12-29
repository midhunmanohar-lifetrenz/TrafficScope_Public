using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace TrafficScope.Tests.Ui;

public class OldAppUiTests
{
    static void Press(Button b) { b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }

    [AvaloniaFact]
    public void TaplineWaitsUntilTheOldAppIsClosed()
    {
        var keep = OldApp.IsRunning;
        try
        {
            var running = true;
            OldApp.IsRunning = () => running;
            Window? main = null;
            var first = Assert.IsType<OldAppWindow>(App.FirstWindow(w => main = w));
            first.Show(); Dispatcher.UIThread.RunJobs();
            if (Environment.GetEnvironmentVariable("TS_SHOT_DIR") is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                first.CaptureRenderedFrame()!.Save(Path.Combine(dir, "old-app-open.png"));
            }
            Press(first.CheckButton);
            Assert.Null(main);                                   // nothing is loaded while the old copy is open
            Assert.True(first.StillOpen.IsVisible && first.IsVisible);
            running = false;
            Press(first.CheckButton);
            Assert.IsType<MainWindow>(main);
            Assert.True(main!.IsVisible);
            Assert.False(first.IsVisible);
            main.Close();
        }
        finally { OldApp.IsRunning = keep; }
    }

    [AvaloniaFact]
    public void CloseTaplineOpensNothing()
    {
        var keep = OldApp.IsRunning;
        try
        {
            OldApp.IsRunning = () => true;
            Window? main = null;
            var first = Assert.IsType<OldAppWindow>(App.FirstWindow(w => main = w));
            first.Show();
            Press(first.CloseButton);
            Assert.False(first.IsVisible);
            Assert.Null(main);
        }
        finally { OldApp.IsRunning = keep; }
    }

    [AvaloniaFact]
    public void WithoutAnOldAppTheMainWindowOpensAtOnce()
    {
        var keep = OldApp.IsRunning;
        try { OldApp.IsRunning = () => false; Assert.IsType<MainWindow>(App.FirstWindow(_ => { })).Close(); }
        finally { OldApp.IsRunning = keep; }
    }
}
