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
        set
        {
            var turnedOn = value && !Settings.AutoStopWhenIdle;
            Settings.AutoStopWhenIdle = value; SaveSettings(); _lastActivity = Now(); OnPropertyChanged(); OnPropertyChanged(nameof(AutoStopTip)); Tick();
            if (turnedOn && IsMac()) _ = OfferNoPasswordForAutoStopAsync();
        }
    }

    public static Func<bool> IsMac { get; set; } = OperatingSystem.IsMacOS;

    /// <summary>
    /// Auto-stop usually fires while nobody is at the Mac, so a password prompt there would go unanswered and the
    /// proxy would stay on. Turning Auto-stop on therefore offers the one-time permission to switch it off silently.
    /// </summary>
    async Task OfferNoPasswordForAutoStopAsync()
    {
        if (Ui == null || await Task.Run(CanRestoreSilently)) return;
        var ok = await Ui.ConfirmAsync("Let Auto-stop switch the proxy off on its own?",
            "Auto-stop usually ends a recording while you are away, when nobody can type your Mac password, so your proxy would stay on until you come back.\n\n"
            + "Allow Tapline to switch only the HTTP/HTTPS proxy on and off without a password. macOS asks for your password once, now. "
            + "(Putting back a different proxy you had on before recording, such as a company proxy, still needs your password.) "
            + "You can remove this at any time in Settings > Proxy permission.\n\n"
            + "If you choose Not now, Auto-stop still ends the recording and asks for your password as soon as you are back.",
            "Allow");
        if (!ok) { Say("Auto-stop is on. Without the permission it will ask for your password when you are back, to switch the proxy off.", NoticeKind.Info); return; }
        Status = "Waiting for your Mac password (asked once)…";
        var (installed, msg) = await Task.Run(RulesVm.InstallPermission);
        if (installed) Say(await Task.Run(HasEarlierProxy)
                ? "Done. Stop and Auto-stop now switch Tapline's proxy off without a password. Putting back the proxy you had before recording still needs your password, so until that is done they ask for it."
                : "Done. Stop and Auto-stop now switch the proxy off without asking for a password.", NoticeKind.Success);
        else Fail("The permission was not added. " + msg + " Auto-stop will ask for your password when you are back.");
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
            await (_stopTask ??= StopOnceAsync(unattended: true));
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

        _starting = true;
        _watchCts?.Cancel();
        if (_switchTask is { IsCompleted: false } pending)
        {
            // A switch-off is still running (a retry, or a password prompt): let it finish first,
            // so it cannot switch off the proxy this recording is about to switch on.
            Status = "Finishing switching the proxy off…";
            try { await pending; } catch { }
        }
        if (_disposed) return;
        Status = "Starting proxy…";
        try
        {
            var wasRunning = _engine.IsRunning;   // still passing traffic through from an earlier recording
            _engine.Start();
            var cert = _engine.RootCertificate!;
            var trusted = await Task.Run(() => CertIsTrusted(cert));
            if (!trusted)
            {
                Status = "Trusting the Tapline certificate (admin approval needed)…";
                await Task.Run(() => CertificateService.Install(cert, FavoritesStore.DataDir));
                trusted = await Task.Run(() => CertIsTrusted(cert));
            }
            CertTrusted = trusted;
            if (!trusted)
            {
                // Never intercept HTTPS without a trusted certificate: apps would show "certificate invalid" errors.
                if (!wasRunning) _engine.Stop();
                Fail("Not started: the Tapline certificate is not trusted yet, so your apps would show certificate errors. Use Install certificate, then press Record again.");
                return;
            }
            Status = "Setting system proxy…";
            if (_disposed) return;
            var port = _engine.Port;
            _mayBeOn = true;
            var (pok, pmsg) = await RunSwitch(() => EnableSystemProxy(port), off: false);
            if (_disposed) return;   // the app is closing: Dispose has switched it off again
            if (!pok)
            {
                // Some of the commands may have worked: then the proxy points here, so keep answering and say so.
                var here = await Task.Run(() => ProxyPointsHere(port));
                if (_disposed) return;
                if (here == true) ProxyStillOn = true;
                else if (here == false && !wasRunning) _engine.Stop();
                _mayBeOn = here == null;   // could not be checked: quitting looks again
                Fail("Could not set the system proxy. " + pmsg);
                return;
            }
            _engine.BeginCapture(SelectedKeys());
            ResetLeftoverState();
            ProxyStillOn = false;
            LeftoverProxy = "";   // a dead proxy from a crash has just been replaced by this one
            IsPaused = false;
            IsCapturing = true;
            _mayBeOn = false;
            Status = $"Recording since {_engine.CaptureStartedAt:HH:mm:ss}. Only selected apps are recorded."
                + (OperatingSystem.IsMacOS() && !SystemProxy.LastRunWithoutPrompt ? " Tip: to stop the password prompts, open Settings > Proxy permission." : "");
            Tick();
        }
        catch (Exception ex) { Fail("Failed to start: " + ex.Message); }
        finally
        {
            _starting = false;
            // Record cancelled the leftover watch; when the start failed the proxy is still on, so keep watching it.
            if (!IsCapturing && ProxyStillOn) StartLeftoverWatch();
        }
    }

    /// <summary>Record's certificate check and proxy switch-on; tests replace them so nothing outside the app is changed.</summary>
    public static Func<System.Security.Cryptography.X509Certificates.X509Certificate2, bool> CertIsTrusted { get; set; } = CertificateService.IsTrusted;
    public static Func<int, (bool Ok, string Message)> EnableSystemProxy { get; set; } = SystemProxy.Enable;

    Task? _stopTask;

    /// <summary>Stops recording. A Stop pressed while auto-stop is already stopping joins it instead of running twice.</summary>
    public Task StopAsync() => _stopTask ??= StopOnceAsync(unattended: false);

    async Task StopOnceAsync(bool unattended)
    {
        try { await StopCoreAsync(unattended); }
        finally { _stopTask = null; }
    }

    async Task StopCoreAsync(bool unattended)
    {
        _engine.EndCapture();
        // The proxy keeps listening as a silent pass-through until TrafficScope quits: some apps
        // (Adobe AIR, Java, Electron) keep using the proxy they saw at launch and would lose
        // their connection ("No response from server") if it vanished.
        _offConfirmed = false;
        SwitchingOff = true;   // until the switch-off is confirmed the proxy is still ours (see Dispose)
        IsCapturing = false;
        IsPaused = false;
        if (unattended && !await Task.Run(SilentSwitchCanFinish))
        {
            // Nobody is there to type a password: do not show a prompt that would go unanswered. Tapline keeps passing
            // traffic through meanwhile, so apps keep working.
            ProxyLog.Write("auto-stop: recording ended; switching the proxy off waits until you are back (needs your password)");
            _stoppedWhileAway = true; _askWhenBack = AskWhen.AnyInput;
            _awayRestoresEarlierProxy = await Task.Run(() => CanRestoreSilently() && HasEarlierProxy());
            ProxyStillOn = true;
            SwitchingOff = false;
            NotifyLeftover();
            StartLeftoverWatch();
            Tick();
            return;
        }
        var (ok, msg) = await SwitchProxyOffAsync(interactive: !unattended);
        ProxyStillOn = !ok;
        if (ok) LeftoverProxy = "";
        SwitchingOff = false;
        if (ok) Say("Stopped. System proxy restored; apps that are still using it keep working while Tapline is open.", NoticeKind.Success);
        else
        {
            Fail("Could not turn the system proxy off. " + msg + " Press Turn proxy off and approve the prompt.");
            _askWhenBack = AskWhen.Activation;
            _lastAsked = Now();   // a prompt was just shown (and cancelled): wait before asking again
            StartLeftoverWatch();
        }
        Tick();
    }

    // ---------- making sure the proxy really ends up off ----------
    /// <summary>Switches off without a password prompt (Windows, or the Mac permission rule). Tests replace it.</summary>
    public static Func<(bool Ok, string Message)> RestoreProxySilently { get; set; } = () => SystemProxy.Disable(allowPrompt: false);
    public static Func<bool> CanRestoreSilently { get; set; } = () => SystemProxy.CanSwitchWithoutPassword;
    /// <summary>
    /// Read-only: does the system proxy still point at this port? Null when it could not be checked: only a definite
    /// false counts as "off", so one failed check never clears the warning, stops the retries or the switch-off on quit.
    /// </summary>
    public static Func<int, bool?> ProxyPointsHere { get; set; } = SystemProxy.PointsAtState;
    /// <summary>
    /// True when switching off must also put back a proxy that was on before recording. The no-password permission
    /// cannot do that (it only allows pointing the proxy here and switching it off), so silent tries would always fail.
    /// </summary>
    public static Func<bool> HasEarlierProxy { get; set; } = () => SystemProxy.HasEarlierProxyToRestore;

    /// <summary>The proxy can be switched off completely without a password prompt.</summary>
    static bool SilentSwitchCanFinish() => CanRestoreSilently() && !HasEarlierProxy();
    static bool ProxyIsOff(int port) => ProxyPointsHere(port) == false;
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);
    public static TimeSpan WatchInterval { get; set; } = TimeSpan.FromSeconds(15);
    const int SilentRetries = 3;
    const int WatchSilentAttempts = 40;   // about ten minutes of background retries

    enum AskWhen { Never, AnyInput, Activation }
    AskWhen _askWhenBack;
    bool _stoppedWhileAway, _switching, _starting;
    /// <summary>Auto-stop could not switch off silently only because an earlier proxy has to be put back.</summary>
    bool _awayRestoresEarlierProxy;
    Task? _switchTask;
    /// <summary>Record is switching the proxy on, or that failed and the setting could not be read.</summary>
    bool _mayBeOn;
    bool _disposed;
    /// <summary>The last switch was a switch-off that worked. A second one would find no backup and switch off a restored company proxy.</summary>
    volatile bool _offConfirmed;

    /// <summary>Forgets the proxy that was on before recording, once ours is known to be off without a switch-off that worked.</summary>
    public static Action ForgetEarlierProxy { get; set; } = SystemProxy.ForgetEarlierProxy;

    /// <summary>Every switch goes through here, so Record and quitting can wait for one that is still running.</summary>
    Task<(bool Ok, string Message)> RunSwitch(Func<(bool Ok, string Message)> action, bool off = true)
    {
        var t = Task.Run(() =>
        {
            _offConfirmed = false;
            var r = action();
            _offConfirmed = off && r.Ok;
            return r;
        });
        _switchTask = t;
        return t;
    }

    /// <summary>
    /// Quitting: the proxy must not keep pointing at a port that is about to close. Waits for a switch that is still
    /// running (a password prompt, say), then switches off unless that worked or the proxy definitely points elsewhere.
    /// </summary>
    void SwitchProxyOffOnQuit()
    {
        var mayBeOurs = IsCapturing || ProxyStillOn || SwitchingOff || _mayBeOn;
        try { _switchTask?.Wait(); } catch { }   // runs on a worker thread and never needs this one
        if (!mayBeOurs || (_offConfirmed && !IsCapturing) || ProxyIsOff(_engine.Port)) return;
        RestoreProxy();
    }

    bool Busy => IsCapturing || _starting || _disposed;
    DateTime _lastAsked = DateTime.MinValue;
    CancellationTokenSource? _watchCts;

    /// <summary>
    /// Switches the proxy off, retrying when that can be done silently, and counts it as done when the
    /// system proxy no longer points here even if the command itself reported an error.
    /// </summary>
    async Task<(bool Ok, string Message)> SwitchProxyOffAsync(bool interactive)
    {
        var silent = await Task.Run(SilentSwitchCanFinish);
        if (!silent && !interactive)
            return (false, await Task.Run(HasEarlierProxy) ? "Putting back the proxy you had before recording needs your Mac password." : "Switching the proxy off needs your Mac password.");
        var port = _engine.Port;
        // Switched off or replaced elsewhere already (System Settings, company policy): leave that setting alone.
        var alreadyOff = await Task.Run(() => ProxyIsOff(port));
        if (Busy) return (false, "A new recording started.");
        if (alreadyOff) return AlreadyOff("the proxy no longer points here; nothing to switch off");
        (bool Ok, string Message) r = (false, "");
        if (silent)
        {
            for (var i = 0; i < SilentRetries; i++)
            {
                if (Busy) return (false, "A new recording started.");
                r = await RunSwitch(RestoreProxySilently);
                if (r.Ok) return r;
                if (await Task.Run(() => ProxyIsOff(port))) return AlreadyOff("switch off reported an error, but the proxy is off");
                if (i < SilentRetries - 1) await Task.Delay(RetryDelay * (i + 1));
            }
            // The permission stopped working: when someone is here, fall back to the password prompt.
            // (Putting back a proxy you had before recording never gets here: that goes straight to the prompt.)
            if (!interactive) return r;
        }
        if (Busy) return (false, "A new recording started.");
        r = await RunSwitch(RestoreProxy);
        if (r.Ok) return r;
        if (await Task.Run(() => ProxyIsOff(port))) return AlreadyOff("switch off reported an error, but the proxy is off");
        return r;
    }

    (bool Ok, string Message) AlreadyOff(string log)
    {
        ProxyLog.Write(log);
        if (!Busy) ForgetEarlierProxy();   // a new recording may just have saved its own
        return (true, "Done.");
    }

    /// <summary>
    /// While the proxy is still on after a recording: keep checking the real setting, notice when it was switched
    /// off elsewhere, and keep retrying silently when that is possible.
    /// </summary>
    void StartLeftoverWatch()
    {
        _ = WatchAsync(Renew(ref _watchCts));
    }

    async Task WatchAsync(CancellationToken ct)
    {
        var silentTries = 0;
        try
        {
            while (ProxyStillOn && !Busy && !ct.IsCancellationRequested)
            {
                await Task.Delay(WatchInterval, ct);
                if (!ProxyStillOn || Busy || _switching) continue;
                var port = _engine.Port;
                var off = await Task.Run(() => ProxyIsOff(port), ct);   // a failed check is not "off"
                if (ct.IsCancellationRequested || Busy || _switching) continue;   // Record or a manual switch-off started meanwhile
                if (off) { MarkProxyOff("Your proxy is off now."); break; }
                // No silent retries when an earlier proxy has to be put back: the permission cannot do that.
                if (silentTries < WatchSilentAttempts && await Task.Run(SilentSwitchCanFinish, ct))
                {
                    if (ct.IsCancellationRequested || Busy || _switching) continue;
                    silentTries++;
                    var r = await RunSwitch(RestoreProxySilently);
                    if (r.Ok && !Busy) { MarkProxyOff("Your proxy is switched off now. Your apps connect directly again."); break; }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    void MarkProxyOff(string message)
    {
        if (Busy) return;   // a new recording owns the proxy now
        ProxyStillOn = false;
        LeftoverProxy = "";
        ForgetEarlierProxy();
        ResetLeftoverState();
        NotifyLeftover();
        Say(message, NoticeKind.Success);
    }

    void ResetLeftoverState()
    {
        CancelAndDispose(ref _watchCts);
        _askWhenBack = AskWhen.Never; _stoppedWhileAway = false; _awayRestoresEarlierProxy = false;
    }

    /// <summary>
    /// Called by the window when the user is back (it is activated, clicked or typed in). If switching the proxy off
    /// is waiting for a password, ask now, while someone is there to answer.
    /// </summary>
    public void UserIsBack(bool activated)
    {
        if (!ProxyStillOn || Busy || _switching || _askWhenBack == AskWhen.Never) return;
        if (_askWhenBack == AskWhen.Activation && !activated) return;
        if (Now() - _lastAsked < TimeSpan.FromSeconds(30)) return;
        _askWhenBack = AskWhen.Never;
        _lastAsked = Now();
        _ = TurnProxyOffNowAsync();
    }

    async Task TurnProxyOffNowAsync()
    {
        if (_switching) return;
        _switching = true;
        try
        {
            var (ok, msg) = await SwitchProxyOffAsync(interactive: true);
            if (ok) MarkProxyOff("Proxy turned off. Your apps connect directly again.");
            else
            {
                Fail("Could not turn the proxy off. " + msg);
                _askWhenBack = AskWhen.Activation;   // ask again next time TrafficScope is brought to the front
                _lastAsked = Now();
                StartLeftoverWatch();
            }
        }
        finally { _switching = false; }
    }

    [RelayCommand] void TogglePause() { if (IsCapturing) IsPaused = !IsPaused; Tick(); }

    [RelayCommand]
    void Clear()
    {
        _all.Clear(); _byFlow.Clear(); Flows.Clear(); _statsDirty = true; SelectedFlow = null; _counts.Clear(); DroppedFlows = 0;
        foreach (var a in Favorites.Concat(Others)) a.Count = 0;
        NotifyCounts();
    }
}
