using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace TrafficScope.Setup;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var silent = args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase));
        var uninstall = args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase));
        var noDesktop = args.Any(a => a.Equals("/nodesktop", StringComparison.OrdinalIgnoreCase));
        var sys = new WindowsSystem();
        var paths = InstallPaths.ForCurrentUser();
        try { return uninstall ? RunUninstall(paths, sys, silent) : RunInstall(paths, sys, silent, !noDesktop); }
        catch (Exception ex)
        {
            if (!silent) Dialog.Show("Something went wrong:\n\n" + ex.Message, Dialog.Ok | Dialog.Error);
            return 1;
        }
    }

    static bool WaitForAppToClose(ISystem sys, bool silent)
    {
        while (sys.IsAppRunning())
        {
            if (silent) { foreach (var p in Installer.ProcessNames.SelectMany(Process.GetProcessesByName)) try { p.CloseMainWindow(); p.WaitForExit(5000); } catch { } return !sys.IsAppRunning(); }
            if (Dialog.Show(Installer.RunningMessage(Process.GetProcessesByName("TrafficScope").Length > 0) + " Close it (press Stop first if it is recording), then press Retry.", Dialog.RetryCancel | Dialog.Warning) != Dialog.IdRetry)
                return false;
        }
        return true;
    }

    static int RunInstall(InstallPaths paths, ISystem sys, bool silent, bool desktop)
    {
        using var payload = Installer.OpenPayload();
        if (payload == null) { if (!silent) Dialog.Show("This setup file is incomplete (no application inside). Download it again.", Dialog.Ok | Dialog.Error); return 2; }
        if (!silent && Dialog.Show(
                $"Install Tapline {Installer.Version} for {Environment.UserName}?\n\n" +
                $"It is installed in your user profile (no administrator rights needed):\n{paths.InstallDir}\n\n" +
                "Start menu and Desktop shortcuts will be added.", Dialog.YesNo | Dialog.Question) != Dialog.IdYes)
            return 3;
        if (!WaitForAppToClose(sys, silent)) return 4;
        Installer.Install(payload, Environment.ProcessPath!, paths, sys, desktop);
        if (!silent && Dialog.Show("Tapline is installed.\n\nOpen it now?", Dialog.YesNo | Dialog.Info) == Dialog.IdYes)
            Process.Start(new ProcessStartInfo(paths.AppExe) { UseShellExecute = true, WorkingDirectory = paths.InstallDir });
        return 0;
    }

    static int RunUninstall(InstallPaths paths, ISystem sys, bool silent)
    {
        if (!silent && Dialog.Show("Remove Tapline from this PC?", Dialog.YesNo | Dialog.Question) != Dialog.IdYes) return 3;
        if (!WaitForAppToClose(sys, silent)) return 4;
        var data = Uninstall.DataDir(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        // If the proxy could not be put back, its backup stays in the data folder.
        var keep = RestoreProxyIfLeftOn(data) ? Array.Empty<string>() : new[] { ProxyBackupName };
        Installer.Uninstall(paths, sys);
        if (!silent)   // a silent uninstall removes no data
        {
            var done = Uninstall.AskAndRemove(data,
                (text, defaultNo) => Dialog.Show(text, Dialog.YesNo | (defaultNo ? Dialog.Warning | Dialog.DefaultSecond : Dialog.Question)) == Dialog.IdYes,
                RemoveCertificate, keep);
            Dialog.Show(done, Dialog.Ok | Dialog.Info);
        }
        // The uninstaller cannot delete itself while running: let cmd remove the folder once we exit.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{paths.InstallDir}\"")
        { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        return 0;
    }

    const string ProxyBackupName = "proxy-backup.json";

    /// <summary>
    /// If our proxy was left on, puts back the one that was set before recording, or switches it off, so the PC keeps
    /// working. False only when that failed.
    /// </summary>
    static bool RestoreProxyIfLeftOn(string dataDir)
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true);
            if (k == null) return true;
            var file = Path.Combine(dataDir, ProxyBackupName);
            string? backup = null;
            try { if (File.Exists(file)) backup = File.ReadAllText(file); } catch { }
            var fix = Uninstall.PlanProxy(Convert.ToInt32(k.GetValue("ProxyEnable") ?? 0), k.GetValue("ProxyServer") as string, backup, IsListening);
            if (!fix.Change) return true;
            k.SetValue("ProxyEnable", fix.Enable, Microsoft.Win32.RegistryValueKind.DWord);
            if (fix.Server != null) k.SetValue("ProxyServer", fix.Server); else k.DeleteValue("ProxyServer", false);
            InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);   // tell running programs the setting changed
            InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
            return true;
        }
        catch { return false; }
    }

    [System.Runtime.InteropServices.DllImport("wininet.dll")]
    static extern bool InternetSetOption(IntPtr h, int option, IntPtr buf, int len);

    static bool IsListening(int port)
    {
        try
        {
            using var c = new System.Net.Sockets.TcpClient();
            return c.ConnectAsync(System.Net.IPAddress.Loopback, port).Wait(300) && c.Connected;
        }
        catch { return false; }
    }

    static void RemoveCertificate()
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            foreach (var name in new[] { "Tapline Root CA", "TrafficScope Root CA" })
                foreach (var c in store.Certificates.Find(X509FindType.FindBySubjectName, name, false)) store.Remove(c);
        }
        catch { }
    }
}
