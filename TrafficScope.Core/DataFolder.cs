namespace TrafficScope.Core;

/// <summary>
/// Where settings, collections, run history and the record of rows already sent are kept. The folder was called
/// TrafficScope before the rename; <see cref="MoveFromOldName"/> renames it as a whole (nothing is copied or merged),
/// so the record of sent rows cannot end up half in each.
/// </summary>
public static class DataFolder
{
    public const string Name = "Tapline", OldName = "TrafficScope";

    static string Parent => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
        : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>TS_DATA_DIR (tests, self-test) or the user's folder. Only picks a folder; never moves one.</summary>
    public static string Current => Environment.GetEnvironmentVariable("TS_DATA_DIR") is { Length: > 0 } set ? set : Pick(Parent);

    /// <summary>The new folder, unless it is missing or empty while the old one is still there (it could not be renamed).</summary>
    public static string Pick(string parent)
    {
        var now = Path.Combine(parent, Name); var old = Path.Combine(parent, OldName);
        return !HasContent(now) && HasContent(old) ? old : now;
    }

    /// <summary>Called once by the app at start, after it has made sure that no old copy is open.</summary>
    public static void MoveFromOldName()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TS_DATA_DIR"))) MoveFromOldName(Parent);
    }

    /// <summary>True when the old folder was renamed. When both hold data the new one is used and the old one is left alone.</summary>
    public static bool MoveFromOldName(string parent)
    {
        var moved = Move(parent);
        KeepOldAppOut(parent);
        return moved;
    }

    /// <summary>In the new folder when it came from the old name.</summary>
    const string CameFromOldName = "renamed-from-trafficscope.txt";

    /// <summary>
    /// An old copy opened after the rename would make a new, empty folder: without the record of sent rows it could send
    /// them all again. Every old version creates its folder first and cannot start when a file has that name.
    /// </summary>
    static void KeepOldAppOut(string parent)
    {
        var now = Path.Combine(parent, Name); var old = Path.Combine(parent, OldName);
        try
        {
            if (!File.Exists(Path.Combine(now, CameFromOldName)) || File.Exists(old) || HasContent(old)) return;
            if (Directory.Exists(old)) { File.Delete(Path.Combine(old, ".DS_Store")); Directory.Delete(old); }
            using var f = new StreamWriter(new FileStream(old, FileMode.CreateNew));
            f.Write($"""
                TrafficScope is now called Tapline. Its settings, collections and run history are in:
                {now}

                This file keeps an old copy of TrafficScope from starting without the record of rows that were already sent.
                It can be deleted once no old copy is left; Tapline puts it back when it starts.

                To go back to TrafficScope: quit Tapline, delete this file and rename the Tapline folder to TrafficScope.
                """);
        }
        catch { }   // the rows of an old copy are still read (RunLedger)
    }

    static bool Move(string parent)
    {
        var now = Path.Combine(parent, Name); var old = Path.Combine(parent, OldName);
        try
        {
            if (!HasContent(old) || HasContent(now)) return false;
            if (Directory.Exists(now))
            {
                File.Delete(Path.Combine(now, ".DS_Store"));
                Directory.Delete(now);   // fails, and nothing is moved, if anything else is in it
            }
            File.WriteAllText(Path.Combine(old, CameFromOldName), "This folder was called TrafficScope before the app was renamed to Tapline.");   // first: it moves along
            Directory.Move(old, now);
            return true;
        }
        catch { return false; }   // Pick keeps using the old folder
    }

    /// <summary>
    /// The old folder, when it exists beside <paramref name="dataDir"/> (the new one): an old copy of the app was opened
    /// after the rename. Null for any other folder. Rows sent from there still count as sent (<see cref="Runner.RunLedger"/>).
    /// </summary>
    public static string? LeftBeside(string dataDir)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
        if (Path.GetFileName(full) != Name || Path.GetDirectoryName(full) is not { } parent) return null;
        var old = Path.Combine(parent, OldName);
        return HasContent(old) ? old : null;
    }

    static bool HasContent(string dir)
    {
        try { return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(e => Path.GetFileName(e) != ".DS_Store"); }
        catch { return true; }   // there, but cannot be read: never treat it as empty
    }
}
