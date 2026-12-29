using System.Text.Json;

namespace TrafficScope.Setup;

/// <summary>What the uninstaller does to the Windows proxy. Change false: the setting is left exactly as it is.</summary>
public sealed record ProxyFix(bool Change, int Enable, string? Server);

/// <summary>The uninstaller's decisions, apart from the registry and the dialogs, so they can be tested anywhere.</summary>
public static class Uninstall
{
    // ── The proxy. A small copy of the rules in Core's SystemProxy (IsDeadLocalProxy, the proxy-backup.json format):
    //    referencing Core would add the whole proxy library to the installer. UninstallTests reads Core's backup format. ──

    const string Ours = "127.0.0.1:";

    /// <summary>Only our own leftover is touched: switched on, "127.0.0.1:port" (the form the app writes), nobody listening.</summary>
    static bool IsLeftover(int enable, string? server, Func<int, bool> isListening) =>
        enable == 1 && server != null && server.StartsWith(Ours, StringComparison.Ordinal)
        && int.TryParse(server[Ours.Length..], out var port) && port is > 0 and <= 65535 && !isListening(port);

    public static ProxyFix PlanProxy(int enable, string? server, string? backupJson, Func<int, bool> isListening)
    {
        if (!IsLeftover(enable, server, isListening)) return new(false, 0, null);
        var off = new ProxyFix(true, 0, null);
        if (backupJson == null) return off;
        try
        {
            using var doc = JsonDocument.Parse(backupJson);
            string? Value(string name) => doc.RootElement.TryGetProperty(name, out var v) ? v.GetString() : null;
            var earlierOn = Value("enable") == "1" ? 1 : 0;
            var earlier = Value("server");
            return IsLeftover(earlierOn, earlier, isListening) ? off : new(true, earlierOn, earlier);
        }
        catch { return off; }   // damaged backup: at least leave the PC with a working connection
    }

    // ── The data folder ──

    /// <summary>The same choice as Core's DataFolder.Pick: the old name only while the app has not renamed the folder yet.</summary>
    public static string DataDir(string parent)
    {
        static bool HasContent(string dir) { try { return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(e => Path.GetFileName(e) != ".DS_Store"); } catch { return true; } }
        var now = Path.Combine(parent, "Tapline"); var old = Path.Combine(parent, "TrafficScope");
        return !HasContent(now) && HasContent(old) ? old : now;
    }

    /// <summary>The record that stops a row being sent twice: ledger.jsonl (and its set-aside lines) and the run history.</summary>
    static bool IsSentRecord(string name) =>
        name.StartsWith("ledger.jsonl", StringComparison.OrdinalIgnoreCase) || name.Equals("runs", StringComparison.OrdinalIgnoreCase);

    /// <summary>Core's DataFolder looks for it to keep an old copy of the app out: needed as long as the sent record is there.</summary>
    const string CameFromOldName = "renamed-from-trafficscope.txt";

    public static bool HasSentRecord(string dataDir)
    {
        try
        {
            if (!Directory.Exists(dataDir)) return false;
            return Directory.EnumerateFileSystemEntries(dataDir).Any(e => IsSentRecord(Path.GetFileName(e))
                && (File.Exists(e) || Directory.EnumerateDirectories(e).Any()));
        }
        catch { return true; }   // cannot look: treat it as there
    }

    /// <summary>Deletes what is in the data folder, and the folder once empty. Returns the names that could not be deleted.</summary>
    public static List<string> RemoveData(string dataDir, bool alsoSentRecord, params string[] alsoKeep)
    {
        var failed = new List<string>();
        if (!Directory.Exists(dataDir)) return failed;
        foreach (var entry in Directory.GetFileSystemEntries(dataDir))
        {
            var name = Path.GetFileName(entry);
            if ((!alsoSentRecord && (IsSentRecord(name) || name == CameFromOldName)) || alsoKeep.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, true); else File.Delete(entry);
            }
            catch { failed.Add(name); }
        }
        try { if (!Directory.EnumerateFileSystemEntries(dataDir).Any()) Directory.Delete(dataDir); } catch { }
        return failed;
    }

    /// <summary>The questions after the app is removed. ask(text, defaultNo) is true for Yes. Returns the closing message.</summary>
    public static string AskAndRemove(string dataDir, Func<string, bool, bool> ask, Action removeCertificate, params string[] alsoKeep)
    {
        var record = HasSentRecord(dataDir);
        var deleteRecord = false;
        var failed = new List<string>();
        if (ask("Also remove Tapline's certificate and your data?\n\n" +
                "This deletes favourites, rules, settings, the Postman connection, collections, environments and saved secrets." +
                (record ? "\n\nThe record of rows already sent is not part of this." : ""), false))
        {
            deleteRecord = record && ask(
                "Also delete the record of rows already sent, and the run history?\n\n" +
                "If you delete it, Tapline will no longer recognise rows already sent. " +
                "They could be sent again, also to a live database.\n\n" +
                "Choose No to keep it (recommended). It is in:\n" + dataDir, true);
            removeCertificate();
            failed = RemoveData(dataDir, deleteRecord || !record, alsoKeep);
        }
        // The file Tapline leaves under its old name (Core's DataFolder) goes with the data, but stays while sent rows are kept.
        if (!Directory.Exists(dataDir) && Path.GetDirectoryName(dataDir) is { } parent && Path.GetFileName(dataDir) == "Tapline")
            try { File.Delete(Path.Combine(parent, "TrafficScope")); } catch { }
        var done = "Tapline has been removed.";
        if (record && !deleteRecord)
            done += "\n\nThe record of rows already sent and the run history were kept in:\n" + dataDir +
                    "\n(ledger.jsonl and the runs folder). If you install Tapline again, it still uses them. " +
                    "Use the same request, server and key columns so that sent rows are recognised.";
        if (failed.Count > 0)
            done += "\n\nCould not delete: " + string.Join(", ", failed) + "\nThey are in:\n" + dataDir;
        return done;
    }
}
