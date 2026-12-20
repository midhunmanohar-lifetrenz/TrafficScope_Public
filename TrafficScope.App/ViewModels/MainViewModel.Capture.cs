using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core;

namespace TrafficScope.ViewModels;

/// <summary>Record, Stop and Pause.</summary>
public partial class MainViewModel
{
    // ---------- auto-stop when idle ----------
    /// <summary>Clock used for the idle check (UTC, so clock and daylight-saving changes do not shift it); tests move it forward.</summary>
    public static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;
    DateTime _lastActivity;
    bool _autoStopping;

    public bool AutoStop
    {
        get => Settings.AutoStopWhenIdle;
        set { Settings.AutoStopWhenIdle = value; SaveSettings(); _lastActivity = Now(); OnPropertyChanged(); OnPropertyChanged(nameof(AutoStopTip)); Tick(); }
    }
    public int AutoStopMinutes => Math.Clamp(Settings.AutoStopMinutes, 1, 24 * 60);
    public string AutoStopTip => $"When on, recording stops by itself after {AutoStopMinutes} minutes with no new requests from the selected apps. "
        + "Off: recording runs until you press Stop.";

    /// <summary>Minutes left before an idle recording stops, or null when auto-stop does not apply.</summary>
    public int? AutoStopRemainingMinutes => IsCapturing && AutoStop && !IsPaused
        ? Math.Max(0, (int)Math.Ceiling(AutoStopMinutes - (Now() - _lastActivity).TotalMinutes)) : null;

    void CheckAutoStop()
    {
        if (!IsCapturing || !AutoStop || IsPaused || _autoStopping || _stopTask != null) return;
        if (Now() - _lastActivity < TimeSpan.FromMinutes(AutoStopMinutes)) return;
        _autoStopping = true;
        _ = AutoStopNowAsync();
    }

    async Task AutoStopNowAsync()
    {
        try
        {
            await StopAsync();
            if (!ProxyStillOn) Say($"Recording stopped automatically: no new requests for {AutoStopMinutes} minutes. Turn off Auto-stop to keep recording until you press Stop.", NoticeKind.Info);
        }
        finally { _autoStopping = false; }
    }

    // ---------- capture ----------
    [RelayCommand]
    async Task ToggleCaptureAsync()
    {
        if (IsCapturing || _stopTask != null) { await StopAsync(); return; }
        if (SelectedKeys().Length == 0) { Say("Select at least one app on the left first.", NoticeKind.Warning); return; }

        Status = "Starting proxy…";
        try
        {
            var wasRunning = _engine.IsRunning;   // still passing traffic through from an earlier recording
            _engine.Start();
            var cert = _engine.RootCertificate!;
            var trusted = await Task.Run(() => CertificateService.IsTrusted(cert));
            if (!trusted)
            {
                Status = "Trusting the TrafficScope certificate (admin approval needed)…";
                await Task.Run(() => CertificateService.Install(cert, FavoritesStore.DataDir));
                trusted = await Task.Run(() => CertificateService.IsTrusted(cert));
            }
            CertTrusted = trusted;
            if (!trusted)
            {
                // Never intercept HTTPS without a trusted certificate: apps would show "certificate invalid" errors.
                if (!wasRunning) _engine.Stop();
                Fail("Not started: the TrafficScope certificate is not trusted yet, so your apps would show certificate errors. Use Install certificate, then press Record again.");
                return;
            }
            Status = "Setting system proxy…";
            var (pok, pmsg) = await Task.Run(() => SystemProxy.Enable(_engine.Port));
            if (!pok) { if (!wasRunning) _engine.Stop(); Fail("Could not set the system proxy. " + pmsg); return; }
            _engine.BeginCapture(SelectedKeys());
            ProxyStillOn = false;
            IsPaused = false;
            IsCapturing = true;
            Status = $"Recording since {_engine.CaptureStartedAt:HH:mm:ss}. Only selected apps are recorded."
                + (OperatingSystem.IsMacOS() && !SystemProxy.LastRunWithoutPrompt ? " Tip: to stop the password prompts, open Settings > Proxy permission." : "");
            Tick();
        }
        catch (Exception ex) { Fail("Failed to start: " + ex.Message); }
    }

    Task? _stopTask;

    /// <summary>Stops recording. A Stop pressed while auto-stop is already stopping joins it instead of running twice.</summary>
    public Task StopAsync() => _stopTask ??= StopOnceAsync();

    async Task StopOnceAsync()
    {
        try { await StopCoreAsync(); }
        finally { _stopTask = null; }
    }

    async Task StopCoreAsync()
    {
        _engine.EndCapture();
        var (ok, msg) = await Task.Run(RestoreProxy);
        // Keep the proxy listening as a silent pass-through until TrafficScope quits: some apps
        // (Adobe AIR, Java, Electron) keep using the proxy they saw at launch and would lose
        // their connection ("No response from server") if it vanished.
        IsCapturing = false;
        IsPaused = false;
        ProxyStillOn = !ok;
        if (ok) Say("Stopped. System proxy restored; apps that are still using it keep working while TrafficScope is open.", NoticeKind.Success);
        else Fail("Could not turn the system proxy off. " + msg + " Press Turn proxy off and approve the prompt.");
        Tick();
    }

    [RelayCommand] void TogglePause() { if (IsCapturing) IsPaused = !IsPaused; Tick(); }

    [RelayCommand]
    void Clear()
    {
        _all.Clear(); _byFlow.Clear(); Flows.Clear(); SelectedFlow = null; _counts.Clear(); DroppedFlows = 0;
        foreach (var a in Favorites.Concat(Others)) a.Count = 0;
        NotifyCounts();
    }
}
