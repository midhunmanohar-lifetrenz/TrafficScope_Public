using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TrafficScope.ViewModels;

/// <summary>The pages of the sidebar shell. Collections, Runner and Run history are placeholders for now.</summary>
public enum ShellPage { Capture, Collections, Runner, RunHistory }

/// <summary>Sidebar shell: which page is shown, and the proxy state card. Display only, no capture behaviour.</summary>
public partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCapturePage), nameof(IsCollectionsPage), nameof(IsRunnerPage), nameof(IsRunHistoryPage), nameof(PageName))]
    ShellPage _page = ShellPage.Capture;

    public bool IsCapturePage => Page == ShellPage.Capture;
    public bool IsCollectionsPage => Page == ShellPage.Collections;
    public bool IsRunnerPage => Page == ShellPage.Runner;
    public bool IsRunHistoryPage => Page == ShellPage.RunHistory;
    /// <summary>The page's name in the bar at the top of the window.</summary>
    public string PageName => Page == ShellPage.RunHistory ? "Run history" : Page.ToString();

    /// <summary>Nav items pass the page name ("Capture", "Collections", "Runner", "RunHistory").</summary>
    [RelayCommand]
    void ShowPage(string? page)
    {
        if (Enum.TryParse<ShellPage>(page, ignoreCase: true, out var p)) Page = p;
    }

    /// <summary>
    /// Not recording, but the system proxy still points at Tapline (a Stop or Auto-stop that could not switch it off)
    /// or at a dead local port (a session that did not close properly). The line at the top right says so on
    /// every page, in red and with a button.
    /// </summary>
    public bool ProxyLeftOn => !IsCapturing && HasLeftoverProxy;
    public bool ProxyIsOffCard => !IsCapturing && !HasLeftoverProxy && !SwitchingOff;
    public string ProxyStateTitle => ProxyLeftOn ? "Proxy still on" : SwitchingOff ? "Switching proxy off…" : !IsCapturing ? "Proxy off" : IsPaused ? "Proxy on, paused" : "Proxy on";
    public string ProxyStateDetail => ProxyLeftOn
        ? ProxyStillOn ? "The system proxy still points at Tapline. Apps keep working while Tapline is open." : "A dead proxy is still set, so some apps may have no internet."
        : SwitchingOff ? "The system proxy still points at Tapline until this is done."
        : IsCapturing && _engine.Port > 0 ? $"127.0.0.1:{_engine.Port}" : "Press Record to start capturing";
    public string ProxyAutoStopText => !AutoStop ? "Auto-stop off: records until you press Stop"
        : AutoStopRemainingMinutes is { } left ? $"Auto-stop in {left} min of no activity"
        : $"Auto-stop after {AutoStopMinutes} min of no activity";

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // FooterText is rebuilt on every tick, so the proxy details follow the countdown too.
        if (e.PropertyName is nameof(IsCapturing) or nameof(IsPaused) or nameof(AutoStop) or nameof(FooterText) or nameof(HasLeftoverProxy) or nameof(SwitchingOff))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(ProxyLeftOn)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(ProxyIsOffCard)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(ProxyStateTitle)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(ProxyStateDetail)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(ProxyAutoStopText)));
        }
    }
}
