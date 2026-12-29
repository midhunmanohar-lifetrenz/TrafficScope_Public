using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TrafficScope.Core;
using TrafficScope.Core.Runner;
using TrafficScope.Setup;

namespace TrafficScope.Tests;

/// <summary>What an existing TrafficScope user keeps when Tapline starts for the first time.</summary>
public class RenameUpgradeTests
{
    static string NewDir() => Directory.CreateTempSubdirectory("ts-upgrade").FullName;

    static (string Parent, string Old, string Now) Folders()
    {
        var parent = NewDir();
        return (parent, Path.Combine(parent, "TrafficScope"), Path.Combine(parent, "Tapline"));
    }

    [Fact]
    public void TheWholeDataFolderIsRenamedOnce()
    {
        var (parent, old, now) = Folders();
        Directory.CreateDirectory(Path.Combine(old, "runs", "r1"));
        File.WriteAllText(Path.Combine(old, "ledger.jsonl"), "sent rows");
        File.WriteAllText(Path.Combine(old, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(old, "runs", "r1", "journal.jsonl"), "journal");
        Directory.CreateDirectory(now);                                       // empty, for example made by a test run
        File.WriteAllText(Path.Combine(now, ".DS_Store"), "finder");
        Assert.Equal(old, DataFolder.Pick(parent));                           // before the move nothing looks lost
        Assert.Equal(old, Uninstall.DataDir(parent));
        Assert.True(DataFolder.MoveFromOldName(parent));
        Assert.False(Directory.Exists(old));
        Assert.Equal("sent rows", File.ReadAllText(Path.Combine(now, "ledger.jsonl")));
        Assert.Equal("journal", File.ReadAllText(Path.Combine(now, "runs", "r1", "journal.jsonl")));
        Assert.Equal(now, DataFolder.Pick(parent));
        Assert.Equal(now, Uninstall.DataDir(parent));
        Assert.False(DataFolder.MoveFromOldName(parent));
    }

    /// <summary>What every version of the old app does first: it creates its folder. That must fail, or it starts without the record of sent rows.</summary>
    [Fact]
    public void AfterTheRenameTheOldAppCannotStartWithAnEmptyFolder()
    {
        var (parent, old, now) = Folders();
        Directory.CreateDirectory(old); File.WriteAllText(Path.Combine(old, "ledger.jsonl"), "sent rows");
        Assert.True(DataFolder.MoveFromOldName(parent));
        Assert.ThrowsAny<IOException>(() => Directory.CreateDirectory(old));
        Assert.Contains("Tapline", File.ReadAllText(old));                    // says what it is, and how to go back
        File.Delete(old);
        DataFolder.MoveFromOldName(parent);                                   // put back at the next start
        Assert.ThrowsAny<IOException>(() => Directory.CreateDirectory(old));
        Assert.Equal(now, DataFolder.Pick(parent));
        Assert.Equal(now, Uninstall.DataDir(parent));
        // going back by hand, as the file says
        File.Delete(old); Directory.Move(now, old);
        Assert.Equal("sent rows", File.ReadAllText(Path.Combine(old, "ledger.jsonl")));
        Assert.Equal(old, DataFolder.Pick(parent));
    }

    [Fact]
    public void ANewUserGetsNoFileWithTheOldName()
    {
        var (parent, old, now) = Folders();
        Directory.CreateDirectory(now); File.WriteAllText(Path.Combine(now, "settings.json"), "{}");
        DataFolder.MoveFromOldName(parent);
        Assert.False(File.Exists(old) || Directory.Exists(old));
    }

    [Fact]
    public void RowsOfAnOldFolderStillCountAsSentAfterItIsDeleted()
    {
        var (_, old, now) = Folders();
        static LedgerEntry Entry(string row, Outcome o = Outcome.Success, int hash = LedgerEntry.CurrentHashVersion) => new() { Host = "api.example.com", RequestTemplateHash = "t", RowHash = row, RunId = "r-" + row, Row = 1, Outcome = o, HashVersion = hash };
        var ledger = RunLedger.ForDataDir(now); var oldLedger = RunLedger.ForDataDir(old);
        Assert.True(ledger.TakeOverOld().Ok);
        Assert.False(File.Exists(ledger.Path));                              // nothing to take over, nothing written
        ledger.Append(Entry("a")); oldLedger.Append(Entry("a")); oldLedger.Append(Entry("b", Outcome.Sending)); oldLedger.Append(Entry("b"));
        // an entry hashed the older way keeps its version: stamped as new it would never match again
        File.AppendAllText(oldLedger.Path, RunJson.Serialize(Entry("c", hash: 0)) + "\n");
        Assert.Equal(4, ledger.ReadAll().Items.Count);                       // no doubles
        var store = new RunStore(now);
        using (store.AcquireActiveLock(store.NewRunId(DateTime.UtcNow)).Value!)
        {
            var before = File.ReadAllText(ledger.Path);
            Assert.False(ledger.TakeOverOld().Ok);                           // a run is going on and writes the same file
            Assert.Equal(before, File.ReadAllText(ledger.Path));
        }
        Assert.True(ledger.TakeOverOld().Ok);
        Assert.False(File.Exists(store.ActiveLockPath));
        Assert.True(ledger.TakeOverOld().Ok);                                // once is enough
        Directory.Delete(old, true);
        var items = ledger.ReadAll().Items;
        Assert.Equal(new[] { "a", "b", "b", "c" }, items.Select(e => e.RowHash));
        Assert.Equal(0, items[3].HashVersion);
        Assert.NotNull(ledger.FindSent("api.example.com", "t", null, "b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UninstallRemovesTheOldNameFileOnlyWithTheSentRecord(bool deleteRecord)
    {
        var (parent, old, now) = Folders();
        Directory.CreateDirectory(old); File.WriteAllText(Path.Combine(old, "ledger.jsonl"), "x\n");
        DataFolder.MoveFromOldName(parent);
        Assert.True(File.Exists(old));
        Uninstall.AskAndRemove(now, (_, defaultNo) => !defaultNo || deleteRecord, () => { });
        Assert.Equal(!deleteRecord, File.Exists(old));
        Assert.Equal(!deleteRecord, File.Exists(Path.Combine(now, "ledger.jsonl")));
        if (deleteRecord) return;
        File.Delete(old);
        DataFolder.MoveFromOldName(parent);                                   // installed again: the file is put back
        Assert.True(File.Exists(old));
    }

    [Fact]
    public void WhenBothFoldersHoldDataNothingIsMovedOrOverwritten()
    {
        var (parent, old, now) = Folders();
        foreach (var d in new[] { old, now }) { Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, "ledger.jsonl"), d); }
        Assert.False(DataFolder.MoveFromOldName(parent));
        Assert.Equal(now, DataFolder.Pick(parent));
        foreach (var d in new[] { old, now }) Assert.Equal(d, File.ReadAllText(Path.Combine(d, "ledger.jsonl")));
    }

    [Fact]
    public void AFolderThatCannotBeRenamedStaysInUse()
    {
        if (OperatingSystem.IsWindows()) return;
        var (parent, old, _) = Folders();
        Directory.CreateDirectory(old); File.WriteAllText(Path.Combine(old, "ledger.jsonl"), "x");
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { Assert.False(DataFolder.MoveFromOldName(parent)); Assert.Equal(old, DataFolder.Pick(parent)); }
        finally { File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.True(File.Exists(Path.Combine(old, "ledger.jsonl")));
    }

    [Fact]
    public void ANewUserGetsTheNewFolder()
    {
        var (parent, _, now) = Folders();
        Assert.False(DataFolder.MoveFromOldName(parent));
        Assert.Equal(now, DataFolder.Pick(parent));
    }

    [Theory]
    [InlineData(true, true)]      // moved
    [InlineData(false, false)]    // could not be written: the old entry must stay
    public void ASavedPasswordMovesOnlyWhenTheNewEntryIsReadBack(bool canSave, bool moved)
    {
        var chain = new Dictionary<string, string> { ["TrafficScope"] = "s3cret" };
        string? Get() => SecretStore.GetOrMove(s => chain.GetValueOrDefault(s), v => { if (canSave) chain["Tapline"] = v; return canSave; }, () => chain.Remove("TrafficScope"));
        Assert.Equal("s3cret", Get());
        Assert.Equal(moved ? new[] { "Tapline" } : new[] { "TrafficScope" }, chain.Keys);
        Assert.Equal("s3cret", Get());
    }

    [Fact]
    public void TheNewEntryWinsOverALeftoverOldOne()
    {
        var chain = new Dictionary<string, string> { ["TrafficScope"] = "old", ["Tapline"] = "new" };
        Assert.Equal("new", SecretStore.GetOrMove(s => chain.GetValueOrDefault(s), _ => throw new Exception("must not write"), () => throw new Exception("must not delete")));
        Assert.Null(SecretStore.GetOrMove(_ => null, _ => throw new Exception("must not write"), () => throw new Exception("must not delete")));
    }

    [Fact]
    public void ALockedKeychainIsNotTakenForAMissingEntry()
    {
        Assert.Equal("v", SecretStore.Found(0, "v\n"));
        Assert.Null(SecretStore.Found(44, ""));
        Assert.Throws<IOException>(() => SecretStore.Found(128, ""));
        Assert.Throws<IOException>(() => SecretStore.GetOrMove(s => s == "Tapline" ? SecretStore.Found(36, "") : "stale", _ => throw new Exception("must not write"), () => throw new Exception("must not delete")));
        // saved, but the read-back fails: the value is used and the old entry stays
        var reads = 0;
        Assert.Equal("old", SecretStore.GetOrMove(s => s == "TrafficScope" ? "old" : reads++ == 0 ? null : throw new IOException(), _ => true, () => throw new Exception("must not delete")));
    }

    [Fact]
    public void RowsSentFromAnOldCopyAfterTheRenameStillCountAsSent()
    {
        var (_, old, now) = Folders();
        static LedgerEntry Entry(string row) => new() { Host = "api.example.com", RequestTemplateHash = "t", RowHash = row, RunId = "r-" + row, Row = 1, Outcome = Outcome.Success, HashVersion = LedgerEntry.CurrentHashVersion };
        var ledger = RunLedger.ForDataDir(now);
        Assert.True(ledger.Append(Entry("a")).Ok);
        Assert.Single(ledger.ReadAll().Items);
        Assert.True(RunLedger.ForDataDir(old).Append(Entry("b")).Ok);
        Assert.Equal(new[] { "a", "b" }, ledger.ReadAll().Items.Select(e => e.RowHash));
        Assert.NotNull(ledger.FindSent("api.example.com", "t", null, "b"));
        var file = Path.Combine(old, "ledger.jsonl"); var before = File.ReadAllText(file);
        Assert.True(ledger.Append(Entry("c")).Ok);
        Assert.Equal(before, File.ReadAllText(file));                        // read only
        File.WriteAllText(file, "damaged\n" + before);
        Assert.Contains("Old TrafficScope folder", Assert.Single(ledger.ReadAll().Errors));   // an unreadable record blocks, never passes silently
    }

    [Fact]
    public void RemovingTheCertificateSaysSoWhenTheOldOneIsLeft()
    {
        Assert.True(CertificateService.RemoveResult(true, true).Ok);
        var (ok, message) = CertificateService.RemoveResult(true, false);
        Assert.False(ok); Assert.Contains(CertificateService.OldRootName, message);
        Assert.False(CertificateService.RemoveResult(false, true).Ok);
    }

    [Fact]
    public void SetupNamesTheAppThatIsOpen()
    {
        Assert.StartsWith("TrafficScope", Installer.RunningMessage(true));
        Assert.StartsWith("Tapline", Installer.RunningMessage(false));
    }

    static X509Certificate2 OldRoot(string dir, string password, string name = CertificateService.OldRootName)
    {
        using var key = RSA.Create(2048);
        var cert = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
        File.WriteAllBytes(CertificateService.OldKeyPath(dir), cert.Export(X509ContentType.Pkcs12, password));
        File.WriteAllBytes(CertificateService.OldExportPath(dir), cert.Export(X509ContentType.Cert));
        return cert;
    }

    [Fact]
    public void TheNewCertificateHasTheNewNameAndLeavesTheOldKeyAlone()
    {
        var dir = NewDir();
        using var old = OldRoot(dir, CertificateService.LegacyPassword);
        var before = File.ReadAllBytes(CertificateService.OldKeyPath(dir));
        using var e = new ProxyEngine(dir);
        e.EnsureRootCertificate();
        Assert.Contains("Tapline Root CA", e.RootCertificate!.Subject);
        Assert.DoesNotContain("TrafficScope", e.RootCertificate.Subject + e.RootCertificate.Issuer);
        Assert.NotEqual(old.Thumbprint, e.RootCertificate.Thumbprint);
        Assert.Equal(before, File.ReadAllBytes(CertificateService.OldKeyPath(dir)));
    }

    [Theory]
    [InlineData("random-password")]
    [InlineData(CertificateService.LegacyPassword)]
    public void TheOldCertificateIsRemovedAndAskedForAgainWhenThePromptWasCancelled(string password)
    {
        var dir = NewDir();
        using var old = OldRoot(dir, password);
        var asked = new List<string>();
        Assert.False(CertificateService.RemoveOld(dir, () => "random-password", c => { asked.Add(c.Thumbprint); return false; }));
        Assert.True(File.Exists(CertificateService.OldKeyPath(dir)) && File.Exists(CertificateService.OldExportPath(dir)));
        Assert.True(CertificateService.RemoveOld(dir, () => "random-password", c => { asked.Add(c.Thumbprint); return true; }));
        Assert.False(File.Exists(CertificateService.OldKeyPath(dir)) || File.Exists(CertificateService.OldExportPath(dir)));
        Assert.Equal(new[] { old.Thumbprint, old.Thumbprint }, asked);
        Assert.True(CertificateService.RemoveOld(dir, () => throw new Exception("not read"), _ => throw new Exception("not asked")));
    }

    [Fact]
    public void ACertificateThatIsNotOursIsNeverRemoved()
    {
        var dir = NewDir();
        using var other = OldRoot(dir, CertificateService.LegacyPassword, "Company Root CA");
        Assert.False(CertificateService.RemoveOld(dir, () => null, _ => throw new Exception("must not be touched")));
        Assert.True(File.Exists(CertificateService.OldKeyPath(dir)));
    }

    [Fact]
    public void AnOlderEnvironmentExportKeepsItsProductionMark()
    {
        var json = PostmanCollectionFormat.ExportEnvironment(new RunEnvironment { Name = "Live", IsProduction = true });
        Assert.Contains("\"_tapline\"", json);
        foreach (var text in new[] { json, json.Replace("_tapline", "_trafficscope") })
            Assert.True(PostmanCollectionFormat.ImportEnvironment(text).Environment!.IsProduction);
    }
}
