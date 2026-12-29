using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TrafficScope.Core;

/// <summary>Points the OS HTTP/HTTPS proxy at TrafficScope and restores it afterwards.</summary>
public static class SystemProxy
{
    const string WinKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    static object? _prevEnable, _prevServer;

    [DllImport("wininet.dll")] static extern bool InternetSetOption(IntPtr h, int option, IntPtr buf, int len);

    public static (bool Ok, string Message) Enable(int port)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WinKey, true)!;
                var saved = _prevEnable == null && _prevServer == null ? LoadBackup() : (_prevEnable, _prevServer);
                (_prevEnable, _prevServer) = WindowsEarlier(k.GetValue("ProxyEnable"), k.GetValue("ProxyServer"), saved, port);
                SaveBackup(_prevEnable, _prevServer);
                k.SetValue("ProxyServer", $"127.0.0.1:{port}");
                k.SetValue("ProxyEnable", 1, Microsoft.Win32.RegistryValueKind.DWord);
                Notify();
                ProxyLog.Write($"switch on, port {port}: ok");
                return (true, "System proxy enabled.");
            }
            var services = Services();
            SaveMacBackup(services);
            var on = RunMac(MacCommands(true, port, services), "Tapline needs to set the system proxy.", true);
            ProxyLog.Write($"switch on, port {port}: {(on.Ok ? "ok" : "FAILED " + on.Message)}");
            return on;
        }
        catch (Exception ex)
        {
            ProxyLog.Write($"switch on, port {port}: FAILED {ex.Message}");
            return (false, ex.Message);
        }
    }

    /// <summary>True when the proxy can be switched without anyone typing a password (Windows, or the Mac permission rule).</summary>
    public static bool CanSwitchWithoutPassword => !OperatingSystem.IsMacOS() || ProxyPermission.IsInstalled();

    /// <summary>
    /// Read-only check (no password): does the system HTTP or HTTPS proxy still point at this port?
    /// Used to confirm that switching off really worked, and to notice when someone switched it off elsewhere.
    /// Errs on the side of "yes": see <see cref="PointsAtState"/>.
    /// </summary>
    public static bool PointsAt(int port) => PointsAtState(port) != false;

    /// <summary>
    /// True or false when the setting could be read; null when it could not (a command failed or timed out, or no
    /// network service was listed). Callers must only treat a definite false as "the proxy is off": counting a failed
    /// check as off would stop the retries and the switch-off on quit while the proxy still points here.
    /// </summary>
    public static bool? PointsAtState(int port)
    {
        if (port <= 0) return false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WinKey, false);
                var on = Convert.ToInt32(k?.GetValue("ProxyEnable") ?? 0) == 1;
                var server = k?.GetValue("ProxyServer") as string ?? "";
                return on && server.Contains($"127.0.0.1:{port}");
            }
            if (!OperatingSystem.IsMacOS()) return false;
            var services = Services();
            if (services.Count == 0) return null;
            bool? state = false;
            foreach (var svc in services)
                foreach (var verb in new[] { "-getwebproxy", "-getsecurewebproxy" })
                {
                    var (code, output) = ProxyPermission.Run(ProxyPermission.NetworkSetup, verb, svc);
                    var here = ReadPointsAt(code, output, port);
                    if (here == true) return true;
                    if (here == null) state = null;
                }
            return state;
        }
        catch { return null; }
    }

    /// <summary>
    /// networksetup can fail and still exit 0 (it prints "AuthorizationCreate() failed: -60008", say),
    /// so only output with an "Enabled:" line is an answer.
    /// </summary>
    public static bool WasRead(int code, string output) =>
        code == 0 && output.Split('\n').Any(l => l.TrimStart().StartsWith("Enabled:", StringComparison.OrdinalIgnoreCase));

    /// <summary>One `networksetup -getwebproxy` answer: does it point at this port? Null when it could not be read.</summary>
    public static bool? ReadPointsAt(int code, string output, int port)
    {
        if (!WasRead(code, output)) return null;
        var (enabled, server) = ParseNetworkSetup(output);
        return enabled && server == $"127.0.0.1:{port}";
    }

    /// <summary>
    /// True when switching off also has to put back a proxy that was on before recording (macOS: a company proxy, say).
    /// The no-password permission only allows pointing the proxy at this computer and switching it off, so this case
    /// always needs the password prompt.
    /// </summary>
    public static bool HasEarlierProxyToRestore => OperatingSystem.IsMacOS() && LoadMacBackup().Count > 0;

    public static (bool Ok, string Message) Disable() => Disable(allowPrompt: true);

    /// <summary>Switches the proxy off. With allowPrompt false it never shows a password prompt and fails instead.</summary>
    public static (bool Ok, string Message) Disable(bool allowPrompt)
    {
        var r = DisableCore(allowPrompt);
        ProxyLog.Write($"switch off ({(allowPrompt ? "may ask for password" : "no password")}): {(r.Ok ? "ok" : "FAILED " + r.Message)}");
        return r;
    }

    static (bool Ok, string Message) DisableCore(bool allowPrompt)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WinKey, true)!;
                if (_prevEnable == null && _prevServer == null) (_prevEnable, _prevServer) = LoadBackup();
                if (IsDeadLocalProxy(IsOn(_prevEnable), _prevServer as string)) (_prevEnable, _prevServer) = (0, null);   // never put a dead port back
                k.SetValue("ProxyEnable", _prevEnable ?? 0, Microsoft.Win32.RegistryValueKind.DWord);
                if (_prevServer != null) k.SetValue("ProxyServer", _prevServer); else k.DeleteValue("ProxyServer", false);
                _prevEnable = _prevServer = null;
                DeleteBackup();
                Notify();
                return (true, "System proxy restored.");
            }
            var services = Services();
            var cmds = MacRestoreCommands(services, LoadMacBackup(), (svc, secure) => ReadMac(svc, secure) is var (code, output) && ChangedElsewhere(code, output));
            // Every setting was changed elsewhere since: nothing of ours is left to switch off.
            (bool Ok, string Message) result = services.Count > 0 && cmds.Count == 0 ? (true, "The proxy no longer pointed here.")
                : RunMac(cmds, "Tapline needs to switch your proxy off.", allowPrompt);
            if (result.Ok) DeleteMacBackup();
            return result;
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    // ---------- macOS: remember and restore the proxy that was set before recording ----------
    public sealed record MacProxy(string Service, bool Secure, string Host, string Port);

    static string MacBackupFile => Path.Combine(FavoritesStore.DataDir, "proxy-backup-mac.json");

    static bool IsLocal(string host) => host is "127.0.0.1" or "localhost" or "::1" or "[::1]";

    /// <summary>
    /// Forgets the proxy that was on before recording. For when ours turned out to be off without <see cref="Disable()"/>
    /// having worked (switched off or replaced in the system settings): putting the old one back later would undo that.
    /// </summary>
    public static void ForgetEarlierProxy()
    {
        if (OperatingSystem.IsWindows()) { _prevEnable = _prevServer = null; DeleteBackup(); }
        else DeleteMacBackup();
    }

    static bool IsOn(object? enable) => enable?.ToString() == "1";

    /// <summary>
    /// Windows: what to put back after recording. Normally the current setting; when that is our own proxy (a recording
    /// that did not finish), what was saved then, and never a local port nobody answers on.
    /// </summary>
    public static (object? Enable, object? Server) WindowsEarlier(object? enable, object? server, (object? Enable, object? Server) saved, int port, Func<int, bool>? isListening = null)
    {
        bool Ours(object? e, object? s) => IsOn(e) && (s as string == $"127.0.0.1:{port}" || IsDeadLocalProxy(true, s as string, isListening));
        if (!Ours(enable, server)) return (enable, server);
        return Ours(saved.Enable, saved.Server) ? (0, null) : saved;
    }

    static (int Code, string Output) ReadMac(string service, bool secure) =>
        ProxyPermission.Run(ProxyPermission.NetworkSetup, secure ? "-getsecurewebproxy" : "-getwebproxy", service);

    /// <summary>
    /// True when this setting was read and definitely does not point at this computer: someone switched it off or set
    /// another proxy, one network service at a time, so it is left as it is. False when it is ours or was not readable.
    /// </summary>
    public static bool ChangedElsewhere(int code, string output) =>
        WasRead(code, output) && !(ParseNetworkSetup(output) is { Enabled: true, Server: { } s } && IsLocal(s[..s.LastIndexOf(':')]));

    /// <summary>
    /// What to put back after this recording, decided per service and protocol: the current setting where it is known
    /// and not ours, otherwise (ours after a session that did not finish, not readable, or not listed now) what was saved then.
    /// </summary>
    public static List<MacProxy> MergeMacBackup(IReadOnlyCollection<MacProxy> saved, IReadOnlyCollection<(string Service, bool Secure, int Code, string Output)> current)
    {
        var known = current.Where(c => ChangedElsewhere(c.Code, c.Output)).ToList();
        return saved.Where(p => !known.Any(c => c.Service == p.Service && c.Secure == p.Secure))
            .Concat(known.Select(c => ParseMacProxy(c.Service, c.Secure, c.Output)).OfType<MacProxy>()).ToList();
    }

    /// <summary>Records the proxies to put back after recording, see <see cref="MergeMacBackup"/>.</summary>
    static void SaveMacBackup(IEnumerable<string> services)
    {
        try
        {
            var current = new List<(string, bool, int, string)>();
            foreach (var svc in services)
                foreach (var secure in new[] { false, true })
                {
                    var (code, output) = ReadMac(svc, secure);
                    current.Add((svc, secure, code, output));
                }
            var list = MergeMacBackup(LoadMacBackup(), current);
            if (list.Count > 0) File.WriteAllText(MacBackupFile, MacBackupJson(list));
            else DeleteMacBackup();
        }
        catch (Exception ex) { ProxyLog.Write("could not save the earlier proxy settings: " + ex.Message); }
    }

    /// <summary>The proxy to restore later, or null when none is switched on or it points at this computer.</summary>
    public static MacProxy? ParseMacProxy(string service, bool secure, string output)
    {
        var (enabled, server) = ParseNetworkSetup(output);
        if (!enabled || string.IsNullOrEmpty(server)) return null;
        var i = server.LastIndexOf(':');
        if (i <= 0) return null;
        var host = server[..i]; var port = server[(i + 1)..];
        return IsLocal(host) || !int.TryParse(port, out var n) || n <= 0 ? null : new MacProxy(service, secure, host, port);
    }

    static List<MacProxy> LoadMacBackup()
    {
        try
        {
            if (!File.Exists(MacBackupFile)) return new();
            return ParseMacBackupJson(File.ReadAllText(MacBackupFile)).Where(IsValidBackup).ToList();
        }
        catch (Exception ex) { ProxyLog.Write("could not read the earlier proxy settings: " + ex.Message); return new(); }
    }

    /// <summary>The contents of the macOS backup file (compact JSON array).</summary>
    public static string MacBackupJson(List<MacProxy> list) => System.Text.Json.JsonSerializer.Serialize(list, CoreJson.Compact.ListMacProxy);
    /// <summary>Reads the macOS backup file contents; throws on malformed JSON (callers fall back to "no backup").</summary>
    public static List<MacProxy> ParseMacBackupJson(string json) => System.Text.Json.JsonSerializer.Deserialize(json, CoreJson.Compact.ListMacProxy) ?? new();

    /// <summary>The backup is a plain file, so only well-formed host names and ports are ever passed on.</summary>
    public static bool IsValidBackup(MacProxy p) =>
        p is { Service.Length: > 0, Host.Length: > 0 and <= 253 } && !IsLocal(p.Host)
        && p.Host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']')
        && int.TryParse(p.Port, out var n) && n is > 0 and <= 65535;

    static void DeleteMacBackup() { try { File.Delete(MacBackupFile); } catch { } }

    /// <summary>Switches our proxy off and puts back any proxy that was on before recording, except where leaveAlone says so.</summary>
    public static List<string[]> MacRestoreCommands(IEnumerable<string> services, IReadOnlyCollection<MacProxy> backup, Func<string, bool, bool>? leaveAlone = null)
    {
        var cmds = new List<string[]>();
        foreach (var svc in services)
            foreach (var secure in new[] { false, true })
            {
                if (leaveAlone?.Invoke(svc, secure) == true) continue;
                var prev = backup.FirstOrDefault(b => b.Service == svc && b.Secure == secure);
                if (prev != null) cmds.Add(new[] { secure ? "-setsecurewebproxy" : "-setwebproxy", svc, prev.Host, prev.Port });
                else cmds.Add(new[] { secure ? "-setsecurewebproxystate" : "-setwebproxystate", svc, "off" });
            }
        return cmds;
    }

    static string BackupFile => Path.Combine(FavoritesStore.DataDir, "proxy-backup.json");

    static void SaveBackup(object? enable, object? server)
    {
        try
        {
            File.WriteAllText(BackupFile, WindowsBackupJson(enable, server));
        }
        catch (Exception ex) { ProxyLog.Write("could not save the earlier proxy settings: " + ex.Message); }
    }

    static (object? Enable, object? Server) LoadBackup()
    {
        try
        {
            if (!File.Exists(BackupFile)) return (null, null);
            return ParseWindowsBackupJson(File.ReadAllText(BackupFile));
        }
        catch (Exception ex) { ProxyLog.Write("could not read the earlier proxy settings: " + ex.Message); return (null, null); }
    }

    /// <summary>The contents of the Windows backup file: {"enable":"1","server":"host:port"}.</summary>
    public static string WindowsBackupJson(object? enable, object? server) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?> { ["enable"] = enable?.ToString(), ["server"] = server?.ToString() },
            CoreJson.Compact.DictionaryStringString);

    /// <summary>Reads the Windows backup file contents; throws on malformed JSON (callers fall back to "no backup").</summary>
    public static (object? Enable, object? Server) ParseWindowsBackupJson(string json)
    {
        var d = System.Text.Json.JsonSerializer.Deserialize(json, CoreJson.Compact.DictionaryStringString)!;
        object? e = int.TryParse(d.GetValueOrDefault("enable"), out var n) ? n : null;
        return (e, d.GetValueOrDefault("server"));
    }

    static void DeleteBackup() { try { File.Delete(BackupFile); } catch { } }

    /// <summary>
    /// Finds a system proxy that still points at a TrafficScope port nobody is listening on
    /// (left behind if the app crashed or was force-quit while recording). Read-only.
    /// Leftover is null when none was found but not every setting could be read.
    /// </summary>
    public static (bool? Leftover, string Detail) DetectLeftover()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WinKey, false);
                var enabled = Convert.ToInt32(k?.GetValue("ProxyEnable") ?? 0) == 1;
                var server = k?.GetValue("ProxyServer") as string;
                return IsDeadLocalProxy(enabled, server) ? (true, server!) : (false, "");
            }
            if (!OperatingSystem.IsMacOS()) return (false, "");
            var services = Services();
            var allRead = services.Count > 0;
            foreach (var svc in services)
                foreach (var verb in new[] { "-getwebproxy", "-getsecurewebproxy" })
                {
                    var (code, output) = ProxyPermission.Run(ProxyPermission.NetworkSetup, verb, svc);
                    allRead &= WasRead(code, output);
                    var (enabled, server) = ParseNetworkSetup(output);
                    if (IsDeadLocalProxy(enabled, server)) return (true, $"{svc}: {server}");
                }
            return (allRead ? false : null, "");
        }
        catch { return (null, ""); }
    }

    /// <summary>Parses `networksetup -getwebproxy` output into (enabled, "host:port").</summary>
    public static (bool Enabled, string? Server) ParseNetworkSetup(string output)
    {
        string? V(string key) => output.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))?[(key.Length + 1)..].Trim();
        var enabled = string.Equals(V("Enabled"), "Yes", StringComparison.OrdinalIgnoreCase);
        var host = V("Server"); var port = V("Port");
        return (enabled, string.IsNullOrEmpty(host) ? null : $"{host}:{port}");
    }

    public static bool IsDeadLocalProxy(bool enabled, string? server, Func<int, bool>? isListening = null)
    {
        if (!enabled || string.IsNullOrEmpty(server)) return false;
        var s = server.Contains('=') ? server.Split(';')[0].Split('=').Last() : server;   // "http=127.0.0.1:8888;https=…"
        var i = s.LastIndexOf(':');
        if (i < 0 || !int.TryParse(s[(i + 1)..], out var port)) return false;
        var host = s[..i].Trim();
        if (host != "127.0.0.1" && host != "localhost" && host != "[::1]") return false;
        return !(isListening ?? IsListening)(port);
    }

    static bool IsListening(int port)
    {
        try
        {
            using var c = new System.Net.Sockets.TcpClient();
            return c.ConnectAsync(System.Net.IPAddress.Loopback, port).Wait(300) && c.Connected;
        }
        catch { return false; }
    }

    static void Notify()
    {
        InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
    }

    /// <summary>True when the last Mac change ran without a password prompt.</summary>
    public static bool LastRunWithoutPrompt { get; private set; }

    static List<string> Services()
    {
        var psi = new ProcessStartInfo(ProxyPermission.NetworkSetup, "-listallnetworkservices") { RedirectStandardOutput = true };
        using var p = Process.Start(psi)!;
        return p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('*')).ToList();
    }

    public static List<string[]> MacCommands(bool on, int port, IEnumerable<string> services)
    {
        var cmds = new List<string[]>();
        foreach (var svc in services)
        {
            if (on)
            {
                cmds.Add(new[] { "-setwebproxy", svc, "127.0.0.1", port.ToString() });
                cmds.Add(new[] { "-setsecurewebproxy", svc, "127.0.0.1", port.ToString() });
            }
            else
            {
                cmds.Add(new[] { "-setwebproxystate", svc, "off" });
                cmds.Add(new[] { "-setsecurewebproxystate", svc, "off" });
            }
        }
        return cmds;
    }

    static (bool Ok, string Message) RunMac(List<string[]> cmds, string prompt, bool allowPrompt)
    {
        // Nothing to run means the services could not be listed; that is not "done".
        if (cmds.Count == 0) return (false, "macOS did not list any network service.");
        if (ProxyPermission.IsInstalled())
        {
            var failed = new List<string>();
            foreach (var c in cmds)
            {
                var (code, output) = ProxyPermission.Run("/usr/bin/sudo", new[] { "-n", ProxyPermission.NetworkSetup }.Concat(c).ToArray());
                if (code != 0) failed.Add($"{string.Join(' ', c)}: {output.Trim()}");
            }
            if (failed.Count == 0) { LastRunWithoutPrompt = true; return (true, "Done."); }
            ProxyLog.Write("no-password switch failed: " + string.Join(" | ", failed));
            // fall through to the password prompt if the rule stopped working
        }
        LastRunWithoutPrompt = false;
        if (!allowPrompt) return (false, "Switching the proxy off needs your Mac password.");
        var script = string.Join("; ", cmds.Select(c => ProxyPermission.NetworkSetup + " " + string.Join(' ', c.Select(MacShell.Quote))));
        return MacShell.RunAdmin(script, prompt);
    }

}

public static class PostmanLauncher
{
    public static void Open()
    {
        try
        {
            if (OperatingSystem.IsMacOS()) Process.Start("/usr/bin/open", new[] { "-a", "Postman" });
            else Process.Start(new ProcessStartInfo("postman://") { UseShellExecute = true });
        }
        catch { }
    }
}
