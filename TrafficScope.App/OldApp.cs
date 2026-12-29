using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TrafficScope;

/// <summary>
/// The app was called TrafficScope before. An old copy that is still open uses the same settings, proxy and Runner
/// records, so Tapline waits for it to be closed before it loads anything.
/// </summary>
public static class OldApp
{
    public const string ProcessName = "TrafficScope";

    public static Func<bool> IsRunning { get; set; } = static () => IsOpen(ProcessName);

    /// <summary>Another process of that name, in this user's session (on a shared PC another user's copy has its own data).</summary>
    public static bool IsOpen(string name)
    {
        var open = false;
        using var self = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName(name))
            using (p)
                try { open |= p.Id != self.Id && (!OperatingSystem.IsWindows() || p.SessionId == self.SessionId); }
                catch (InvalidOperationException) { }   // it has just ended
        return open;
    }
}

/// <summary>Shown instead of the main window while the old copy is open. <see cref="OldCopyClosed"/> is raised once it is gone.</summary>
public sealed class OldAppWindow : Window
{
    public event Action? OldCopyClosed;
    public Button CheckButton { get; } = new() { Content = "Check again", Classes = { "primary" }, IsDefault = true };
    public Button CloseButton { get; } = new() { Content = "Close Tapline", Classes = { "secondary" }, IsCancel = true };
    public TextBlock StillOpen { get; } = new() { Text = "TrafficScope is still open.", Classes = { "caption" }, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };

    public OldAppWindow()
    {
        Title = "Tapline"; Width = 460; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        CheckButton.Click += (_, _) =>
        {
            if (OldApp.IsRunning()) StillOpen.IsVisible = true;
            else OldCopyClosed?.Invoke();
        };
        CloseButton.Click += (_, _) => Close();
        Content = Runner.RunnerDialogs.Layout("Close TrafficScope first",
            [Runner.RunnerDialogs.Message("TrafficScope is the old name of Tapline, and the old app is still open. Both use the same settings, so only one can run.\n\n"
                + "In TrafficScope, press Stop if it is recording, then quit it. Then press Check again.\n\n"
                + "You can then delete the old TrafficScope app. Your settings and run history stay in Tapline.")],
            Runner.RunnerDialogs.Buttons(StillOpen, CloseButton, CheckButton));
    }
}
