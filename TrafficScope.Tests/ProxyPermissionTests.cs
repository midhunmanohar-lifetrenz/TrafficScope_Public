using System.Diagnostics;
using TrafficScope.Core;

namespace TrafficScope.Tests;

public class ProxyPermissionTests
{
    [Fact]
    public void RuleAllowsOnlyTheFourProxyCommands()
    {
        var rule = ProxyPermission.BuildRule("jane.doe");
        var line = rule.Split('\n').Single(l => l.Length > 0 && !l.StartsWith('#'));
        Assert.StartsWith("jane.doe ALL=(root) NOPASSWD: ", line);
        var cmds = line[(line.IndexOf("NOPASSWD:") + 9)..].Split(',').Select(c => c.Trim()).ToList();
        Assert.Equal(new[]
        {
            "/usr/sbin/networksetup -setwebproxy * 127.0.0.1 *", "/usr/sbin/networksetup -setsecurewebproxy * 127.0.0.1 *",
            "/usr/sbin/networksetup -setwebproxystate * off", "/usr/sbin/networksetup -setsecurewebproxystate * off",
        }, cmds);
        Assert.DoesNotContain("ALL\n", rule.Replace("ALL=(root)", ""));
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("x;rm")]
    [InlineData("root\nALL")]
    [InlineData("")]
    [InlineData("%admin")]
    public void UnsafeUserNamesAreRefused(string user)
    {
        Assert.False(ProxyPermission.IsValidUser(user));
        Assert.Throws<ArgumentException>(() => ProxyPermission.BuildRule(user));
    }

    [Fact]
    public void RulePassesVisudoSyntaxCheck()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var f = Path.Combine(Path.GetTempPath(), "ts-rule-" + Guid.NewGuid().ToString("N")[..6]);
        File.WriteAllText(f, ProxyPermission.BuildRule(ProxyPermission.CurrentUser));
        var psi = new ProcessStartInfo("/usr/sbin/visudo") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-cf"); psi.ArgumentList.Add(f);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        File.Delete(f);
        Assert.True(p.ExitCode == 0, output);
        Assert.Contains("parsed OK", output);
    }

    [Fact]
    public void ProxyCommandsAreCoveredByTheRuleAndKeepServiceNamesWhole()
    {
        var on = SystemProxy.MacCommands(true, 8888, new[] { "Wi-Fi", "USB 10/100/1000 LAN" });
        var off = SystemProxy.MacCommands(false, 0, new[] { "Wi-Fi", "USB 10/100/1000 LAN" });
        Assert.Equal(4, on.Count); Assert.Equal(4, off.Count);
        Assert.All(on.Concat(off), c => Assert.Contains(c[0], ProxyPermission.AllowedVerbs));
        Assert.Equal(new[] { "-setwebproxy", "USB 10/100/1000 LAN", "127.0.0.1", "8888" }, on[2]);
        Assert.Equal(new[] { "-setsecurewebproxystate", "Wi-Fi", "off" }, off[1]);
    }

    [Fact]
    public void InstallScriptBuildsTheRuleAsRootInsideSudoersDir()
    {
        var script = ProxyPermission.InstallScript("jane.doe");
        Assert.Contains("mktemp /etc/sudoers.d/.tapline.", script);       // never a user-writable temp file
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('/'), script);
        Assert.Contains("visudo -cf \"$T\"", script);
        Assert.Contains("mv -f \"$T\" /etc/sudoers.d/tapline && /bin/rm -f /etc/sudoers.d/trafficscope ||", script);   // the old rule goes last
        Assert.True(script.IndexOf("visudo") < script.IndexOf("/bin/mv"));
    }

    [Fact]
    public void InstallScriptWritesExactlyTheRuleText()
    {
        if (!OperatingSystem.IsMacOS()) return;
        // Run only the harmless printf part of the script and compare with the rule.
        var script = ProxyPermission.InstallScript("jane.doe");
        var start = script.IndexOf("/usr/bin/printf"); var end = script.IndexOf(" > \"$T\"");
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(script[start..end]);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd(); p.WaitForExit();
        Assert.Equal(ProxyPermission.BuildRule("jane.doe"), output);
    }

    [Fact]
    public void RestorePutsBackAPreviousProxyAndSwitchesOursOff()
    {
        var backup = new[] { new SystemProxy.MacProxy("Wi-Fi", true, "proxy.corp.example", "3128") };
        var cmds = SystemProxy.MacRestoreCommands(new[] { "Wi-Fi", "USB 10/100/1000 LAN" }, backup);
        Assert.Equal(4, cmds.Count);
        Assert.Equal(new[] { "-setwebproxystate", "Wi-Fi", "off" }, cmds[0]);
        Assert.Equal(new[] { "-setsecurewebproxy", "Wi-Fi", "proxy.corp.example", "3128" }, cmds[1]);
        Assert.Equal(new[] { "-setsecurewebproxystate", "USB 10/100/1000 LAN", "off" }, cmds[3]);
        Assert.Equal(SystemProxy.MacCommands(false, 0, new[] { "Wi-Fi" }), SystemProxy.MacRestoreCommands(new[] { "Wi-Fi" }, Array.Empty<SystemProxy.MacProxy>()));
    }

    [Theory]
    [InlineData("Enabled: Yes\nServer: proxy.corp.example\nPort: 3128\n", "proxy.corp.example", "3128")]
    [InlineData("Enabled: Yes\nServer: 127.0.0.1\nPort: 61462\n", null, null)]     // ours: nothing to restore
    [InlineData("Enabled: No\nServer: proxy.corp.example\nPort: 3128\n", null, null)]
    [InlineData("Enabled: No\nServer: \nPort: 0\n", null, null)]
    public void OnlyARealPreviousProxyIsRemembered(string output, string? host, string? port)
    {
        var p = SystemProxy.ParseMacProxy("Wi-Fi", false, output);
        Assert.Equal(host, p?.Host); Assert.Equal(port, p?.Port);
    }

    [Theory]
    [InlineData("proxy.corp.example", "3128", true)]
    [InlineData("10.0.0.8", "8080", true)]
    [InlineData("evil.example; rm -rf ~", "3128", false)]
    [InlineData("proxy.corp.example", "99999", false)]
    [InlineData("proxy.corp.example", "abc", false)]
    [InlineData("127.0.0.1", "8888", false)]
    public void SavedProxyIsValidatedBeforeItIsRestored(string host, string port, bool ok) =>
        Assert.Equal(ok, SystemProxy.IsValidBackup(new SystemProxy.MacProxy("Wi-Fi", false, host, port)));

    // ---------- review round 2 ----------
    [Theory]
    [InlineData(0, "Enabled: Yes\nServer: 127.0.0.1\nPort: 8888\n", true)]
    [InlineData(0, "Enabled: Yes\nServer: proxy.corp.example\nPort: 8888\n", false)]
    [InlineData(0, "Enabled: No\nServer: 127.0.0.1\nPort: 8888\nAuthenticated Proxy Enabled: 0\n", false)]
    [InlineData(0, "AuthorizationCreate() failed: -60008\n", null)]              // networksetup exits 0 here
    [InlineData(0, "", null)]
    [InlineData(1, "Enabled: No\n", null)]
    public void OnlyARealAnswerSaysWhereTheProxyPoints(int code, string output, bool? expected) =>
        Assert.Equal(expected, SystemProxy.ReadPointsAt(code, output, 8888));

    const string Ours = "Enabled: Yes\nServer: 127.0.0.1\nPort: 61462\n", Corp = "Enabled: Yes\nServer: proxy.corp.example\nPort: 3128\n",
        Off = "Enabled: No\nServer: 127.0.0.1\nPort: 61462\n", Failed = "AuthorizationCreate() failed: -60008\n";

    [Theory]
    [InlineData(0, Ours, false)]
    [InlineData(0, Corp, true)]
    [InlineData(0, Off, true)]
    [InlineData(0, Failed, false)]      // not known: treat it as still ours
    [InlineData(1, Off, false)]
    public void OnlyAReadableSettingThatIsNotOursCountsAsChangedElsewhere(int code, string output, bool changed) =>
        Assert.Equal(changed, SystemProxy.ChangedElsewhere(code, output));

    [Fact]
    public void StopLeavesAServiceAloneWhoseProxyWasChangedElsewhere()
    {
        // Recording pointed both services here; then the company proxy was set on Wi-Fi only.
        var now = new Dictionary<(string, bool), string>
        {
            [("Wi-Fi", false)] = Corp, [("Wi-Fi", true)] = Off, [("Dock", false)] = Ours, [("Dock", true)] = Failed,
        };
        var saved = new[] { new SystemProxy.MacProxy("Wi-Fi", false, "old.example", "8080"), new SystemProxy.MacProxy("Dock", true, "old.example", "8080") };
        var cmds = SystemProxy.MacRestoreCommands(new[] { "Wi-Fi", "Dock" }, saved, (svc, secure) => SystemProxy.ChangedElsewhere(0, now[(svc, secure)]));
        Assert.Equal(new[] { new[] { "-setwebproxystate", "Dock", "off" }, new[] { "-setsecurewebproxy", "Dock", "old.example", "8080" } }, cmds);
    }

    [Fact]
    public void TheBackupIsMergedPerServiceAndProtocol()
    {
        SystemProxy.MacProxy Old(string svc, bool secure) => new(svc, secure, "old.example", "8080");
        var saved = new[] { Old("Wi-Fi", false), Old("Wi-Fi", true), Old("Dock", false), Old("Dock", true), Old("Unplugged", false) };
        var merged = SystemProxy.MergeMacBackup(saved, new[]
        {
            ("Wi-Fi", false, 0, Corp),      // changed since: use the current one
            ("Wi-Fi", true, 0, Off),        // switched off since: forget the old one
            ("Dock", false, 0, Ours),       // still ours after a crash: keep the old one
            ("Dock", true, 0, Failed),      // not known: keep the old one
        });
        Assert.Equal(new[] { Old("Dock", false), Old("Dock", true), Old("Unplugged", false), new SystemProxy.MacProxy("Wi-Fi", false, "proxy.corp.example", "3128") }, merged);
        Assert.Empty(SystemProxy.MergeMacBackup(Array.Empty<SystemProxy.MacProxy>(), new[] { ("Wi-Fi", false, 0, Ours), ("Wi-Fi", true, 0, Off) }));
        Assert.Equal(saved, SystemProxy.MergeMacBackup(saved, Array.Empty<(string, bool, int, string)>()));
    }

    [Fact]
    public void WindowsNeverRemembersOurOwnProxyAsTheEarlierOne()
    {
        static bool Dead(int port) => false;
        (object?, object?) corp = (1, "corp:3128"), none = (null, null), off = (0, null), deadOne = (1, "127.0.0.1:5000");
        Assert.Equal(corp, SystemProxy.WindowsEarlier(1, "corp:3128", none, 8888, Dead));
        Assert.Equal(corp, SystemProxy.WindowsEarlier(1, "127.0.0.1:5000", corp, 8888, Dead));      // after a crash
        Assert.Equal(corp, SystemProxy.WindowsEarlier(1, "127.0.0.1:8888", corp, 8888, _ => true)); // still ours
        Assert.Equal(none, SystemProxy.WindowsEarlier(1, "127.0.0.1:5000", none, 8888, Dead));
        Assert.Equal(off, SystemProxy.WindowsEarlier(1, "127.0.0.1:5000", deadOne, 8888, Dead));
        Assert.Equal((0, "new:1"), SystemProxy.WindowsEarlier(0, "new:1", corp, 8888, Dead));       // changed since: use the current setting
    }

    [Fact]
    public void InstalledCheckIsReadOnlyAndDoesNotThrow()
    {
        var _ = ProxyPermission.IsInstalled();   // runs `sudo -n -l`, which never executes the command
    }
}
