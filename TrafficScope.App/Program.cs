using Avalonia;

namespace TrafficScope;

class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Hidden release check (see SelfTest): proves a published, trimmed binary still works. Not shown in the UI.
        if (args.Length > 0 && args[0] == SelfTest.Flag) return SelfTest.Run(args);
        if (args.Length > 0 && args[0] == SelfTest.FetchFlag) return SelfTest.Fetch(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
