using TrafficScope.Core;
using TrafficScope.Setup;

namespace TrafficScope.Tests;

public sealed class UninstallTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ts-unin-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    static readonly string[] Record = { "ledger.jsonl", "ledger.jsonl.torn-20261225", "runs/r1/journal.jsonl" };
    static readonly string[] Other =
    {
        "settings.json", "favorites.json", "collections/c1.json", "environments/e1.json", "tapline-token.secret",
        "rootCert.pfx", "proxy.log", "proxy-backup.json", "icons/a.png",
    };

    void Fill()
    {
        foreach (var f in Record.Concat(Other))
        {
            var path = Path.Combine(_dir, f);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    bool Has(string f) => File.Exists(Path.Combine(_dir, f));

    /// <summary>Runs the uninstaller's questions with these answers and returns what was asked.</summary>
    (List<(string Text, bool DefaultNo)> Asked, string Done, bool CertRemoved) Run(params bool[] answers)
    {
        var asked = new List<(string, bool)>();
        var cert = false;
        var done = Uninstall.AskAndRemove(_dir, (t, no) => { asked.Add((t, no)); return answers[asked.Count - 1]; }, () => cert = true);
        return (asked, done, cert);
    }

    [Fact]
    public void Removing_settings_keeps_the_record_of_sent_rows_and_says_where_it_is()
    {
        Fill();
        var (asked, done, cert) = Run(true, false);
        Assert.True(cert);
        Assert.All(Record, f => Assert.True(Has(f), f));
        Assert.All(Other, f => Assert.False(Has(f), f));
        foreach (var word in new[] { "certificate", "favourites", "rules", "Postman", "collections", "environments", "saved secrets" })
            Assert.Contains(word, asked[0].Text);
        Assert.Contains(_dir, done);
    }

    [Fact]
    public void Deleting_the_record_is_a_second_question_that_defaults_to_no_and_warns()
    {
        Fill();
        var (asked, done, _) = Run(true, true);
        Assert.Equal(2, asked.Count);
        Assert.True(asked[1].DefaultNo);
        Assert.Contains("rows already sent", asked[1].Text);
        Assert.Contains("could be sent again", asked[1].Text);
        Assert.Contains(_dir, asked[1].Text);
        Assert.False(Directory.Exists(_dir));
        Assert.DoesNotContain(_dir, done);
    }

    [Fact]
    public void Answering_no_removes_nothing_and_says_where_the_record_is()
    {
        Fill();
        var (asked, done, cert) = Run(false);
        Assert.Single(asked);
        Assert.False(cert);
        Assert.All(Record.Concat(Other), f => Assert.True(Has(f), f));
        Assert.Contains(_dir, done);
    }

    [Fact]
    public void Without_a_record_there_is_no_second_question()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "runs"));
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "x");
        var (asked, done, _) = Run(true);
        Assert.Single(asked);
        Assert.False(Directory.Exists(_dir));
        Assert.Equal("Tapline has been removed.", done);
    }

    // ── the proxy ──

    static string Backup(int enable, string? server) => SystemProxy.WindowsBackupJson(enable, server);
    static ProxyFix Plan(int enable, string? server, string? backup, params int[] listening) =>
        Uninstall.PlanProxy(enable, server, backup, p => listening.Contains(p));

    [Fact]
    public void A_leftover_proxy_is_replaced_by_the_earlier_one() =>
        Assert.Equal(new ProxyFix(true, 1, "proxy.corp.example:8080"), Plan(1, "127.0.0.1:8888", Backup(1, "proxy.corp.example:8080")));

    [Fact]
    public void An_earlier_proxy_that_was_off_stays_off() =>
        Assert.Equal(new ProxyFix(true, 0, "proxy.corp.example:8080"), Plan(1, "127.0.0.1:8888", Backup(0, "proxy.corp.example:8080")));

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""{"enable":"1","server":"127.0.0.1:9999"}""")]   // a dead local port is never put back
    public void A_leftover_proxy_without_a_usable_backup_is_switched_off(string? backup) =>
        Assert.Equal(new ProxyFix(true, 0, null), Plan(1, "127.0.0.1:8888", backup));

    [Theory]
    [InlineData(1, "127.0.0.1:8888")]            // something listens: another debugging tool
    [InlineData(1, "proxy.corp.example:8080")]
    [InlineData(0, "127.0.0.1:9000")]            // already off
    [InlineData(1, "http=127.0.0.1:9000;https=127.0.0.1:9000")]   // not the form this app writes
    [InlineData(1, "127.0.0.1:abc")]
    [InlineData(1, null)]
    public void Any_other_proxy_setting_is_left_alone(int enable, string? server) =>
        Assert.False(Plan(enable, server, Backup(1, "old.example:1"), 8888).Change);
}
