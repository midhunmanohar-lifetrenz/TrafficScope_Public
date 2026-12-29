using System.Runtime.InteropServices;
using System.Text;

namespace TrafficScope.Core.Runner;

// Owner group: run. Spec section 5 (atomic writes, fsync).

public static class AtomicFile
{
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Writes temp file in the same folder, fsyncs (FullFlush), keeps the previous file as path.bak, then replaces. Errors returned.</summary>
    /// <param name="keepOld">False when the previous file (or an earlier backup) may hold a value that must not stay on
    /// disk: then the new content is also the backup. It is written before the file itself is replaced, so there is always
    /// one whole file, and none with the old value once this returns Ok.</param>
    public static OpResult WriteAllBytes(string path, byte[] bytes, bool keepOld = true)
    {
        string? tmp = null, tmpBak = null;
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            var dir = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmp = full + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            Write(tmp, bytes);
            if (!keepOld && (File.Exists(full) || File.Exists(BackupPath(full))))
            {
                Write(tmpBak = tmp + "b", bytes);
                Replace(tmpBak, BackupPath(full));
                tmpBak = null;
            }
            else if (File.Exists(full))
            {
                // Copy (not rename) so the target never disappears, even for a moment.
                Retry(() => File.Copy(full, BackupPath(full), overwrite: true));
            }
            Replace(tmp, full);
            tmp = null;
            return OpResult.Success;
        }
        catch (Exception ex)
        {
            return OpResult.Fail($"Could not write {path}: {ex.Message}");
        }
        finally
        {
            foreach (var t in new[] { tmp, tmpBak })
                if (t is not null) { try { File.Delete(t); } catch { /* best effort cleanup of our own temp file */ } }
        }

        static void Write(string file, byte[] bytes)
        {
            using var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(bytes, 0, bytes.Length);
            FullFlush(fs);
        }
    }

    /// <summary>
    /// Puts a finished file in the place of another one. rename(2) is atomic on the same volume: readers see the old or the
    /// new file, never a partial one. On Windows it fails while a virus scanner or another reader has the file open, so it
    /// is tried again for a short time.
    /// </summary>
    public static void Replace(string from, string to) => Retry(() => File.Move(from, to, overwrite: true));

    /// <summary>For replacing and deleting files only, never for anything that sends: up to 6 tries within about 0.6 s, then the error.</summary>
    internal static void Retry(Action fileWork)
    {
        for (var wait = 20; ; wait *= 2)
            try { fileWork(); return; }
            catch (Exception ex) when (wait <= 320 && ex is (IOException and not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException)) or UnauthorizedAccessException)
            {
                Thread.Sleep(wait);
            }
    }

    /// <summary>UTF-8 without BOM via WriteAllBytes.</summary>
    public static OpResult WriteAllText(string path, string text, bool keepOld = true) => WriteAllBytes(path, new UTF8Encoding(false).GetBytes(text), keepOld);

    /// <summary>Reads path; never falls back to .bak silently (error says whether a .bak exists).</summary>
    public static OpResult<byte[]> ReadAllBytes(string path)
    {
        try
        {
            if (!File.Exists(path))
                return OpResult<byte[]>.Fail($"File not found: {path}.{BakNote(path)}");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return OpResult<byte[]>.Success(ms.ToArray());
        }
        catch (Exception ex)
        {
            return OpResult<byte[]>.Fail($"Could not read {path}: {ex.Message}.{BakNote(path)}");
        }
    }

    /// <summary>Strict UTF-8 read (BOM tolerated).</summary>
    public static OpResult<string> ReadAllText(string path)
    {
        var r = ReadAllBytes(path);
        if (!r.Ok) return OpResult<string>.Fail(r.Error!);
        var b = r.Value!;
        int start = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? 3 : 0;
        try { return OpResult<string>.Success(StrictUtf8.GetString(b, start, b.Length - start)); }
        catch (DecoderFallbackException) { return OpResult<string>.Fail($"{path} is not valid UTF-8.{BakNote(path)}"); }
    }

    public static string BackupPath(string path) => path + ".bak";

    static string BakNote(string path) =>
        File.Exists(BackupPath(path)) ? $" A backup exists at {BackupPath(path)}; it was not used automatically." : "";

    /// <summary>stream.Flush(true); on macOS also fcntl(F_FULLFSYNC) via P/Invoke, failure ignored.</summary>
    public static void FullFlush(FileStream stream)
    {
        stream.Flush(flushToDisk: true);
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var handle = stream.SafeFileHandle;
            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                // F_FULLFSYNC asks the drive to flush its own cache too (plain fsync on macOS does not).
                _ = fcntl((int)handle.DangerousGetHandle(), F_FULLFSYNC, 0);
            }
            finally { if (added) handle.DangerousRelease(); }
        }
        catch
        {
            // Ignored by design (spec 5): fsync above already succeeded; F_FULLFSYNC is unsupported on some file systems.
        }
    }

    const int F_FULLFSYNC = 51;

    // fcntl is variadic; fd and cmd are fixed arguments and F_FULLFSYNC ignores the third, so this signature is safe on arm64.
    [DllImport("libc", SetLastError = true)]
    static extern int fcntl(int fd, int cmd, int arg);
}
