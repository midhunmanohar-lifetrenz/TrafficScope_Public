using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace TrafficScope;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    void About(object? sender, EventArgs e)
    {
        if ((ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is MainWindow w)
            w.ViewModel.Notify($"Tapline {Core.AppInfo.Version}. Free and open source (MIT licence).", ViewModels.NoticeKind.Info);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = FirstWindow(main => desktop.MainWindow = main);
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The main window, or first the request to close the old TrafficScope app, which then opens the main window.</summary>
    public static Window FirstWindow(Action<Window> replace)
    {
        if (!OldApp.IsRunning()) return Main();
        var wait = new OldAppWindow();
        wait.OldCopyClosed += () =>
        {
            var main = Main();
            replace(main);
            main.Show();
            wait.Close();
        };
        return wait;

        static MainWindow Main()
        {
            // Before anything reads the folder, and never under another Tapline window that may be using it.
            if (!OldApp.IsOpen("Tapline")) Core.DataFolder.MoveFromOldName();
            Core.Runner.RunLedger.ForDataDir(Core.FavoritesStore.DataDir).TakeOverOld();
            return new MainWindow();
        }
    }
}
