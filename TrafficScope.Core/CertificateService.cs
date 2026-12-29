using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace TrafficScope.Core;

public static class CertificateService
{
    public const string RootName = "Tapline Root CA";
    /// <summary>The certificate of versions before the rename, with its own key file. Replaced by a new one, then removed.</summary>
    public const string OldRootName = "TrafficScope Root CA";

    public static string ExportPath(string dataDir) => Path.Combine(dataDir, "TaplineRootCA.cer");
    public static string KeyPath(string dataDir) => Path.Combine(dataDir, "TaplineRootCA.pfx");
    public static string OldExportPath(string dataDir) => Path.Combine(dataDir, "TrafficScopeRootCA.cer");
    public static string OldKeyPath(string dataDir) => Path.Combine(dataDir, "rootCert.pfx");

    /// <summary>Password of key files written before 0.3.3, and of isolated test folders.</summary>
    public const string LegacyPassword = "trafficscope-local";
    public const string PasswordName = "root-ca-key";

    /// <summary>Owner-only access to the data folder and the root key (macOS). Windows profiles are already per-user.</summary>
    public static void RestrictKeyFile(string dataDir)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            if (Directory.Exists(dataDir)) File.SetUnixFileMode(dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var pfx = KeyPath(dataDir);
            if (File.Exists(pfx)) File.SetUnixFileMode(pfx, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { }
    }

    /// <summary>
    /// Returns the password for the root key file. In the real data folder the password is random and
    /// lives in the Keychain / DPAPI; an older key file is re-encrypted in place (same certificate, so
    /// it stays trusted). Other folders (tests, TS_DATA_DIR) keep the fixed password and never touch the Keychain.
    /// </summary>
    public static string ProtectKey(string dataDir)
    {
        var real = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TS_DATA_DIR"))
                   && string.Equals(Path.GetFullPath(dataDir).TrimEnd('/', '\\'), Path.GetFullPath(FavoritesStore.DataDir).TrimEnd('/', '\\'), StringComparison.Ordinal);
        if (!real) { RestrictKeyFile(dataDir); return LegacyPassword; }
        return ProtectKey(dataDir, () => SecretStore.Get(PasswordName), v => SecretStore.Set(PasswordName, v));
    }

    public static string ProtectKey(string dataDir, Func<string?> getSecret, Func<string, bool> setSecret)
    {
        RestrictKeyFile(dataDir);
        try
        {
            var pfx = KeyPath(dataDir);
            var stored = getSecret();
            if (!File.Exists(pfx))
            {
                if (!string.IsNullOrEmpty(stored)) return stored;
                var fresh = NewPassword();
                return setSecret(fresh) ? fresh : LegacyPassword;
            }
            if (!string.IsNullOrEmpty(stored) && CanOpen(pfx, stored)) return stored;
            if (!CanOpen(pfx, LegacyPassword))
            {
                // Neither password opens the key (for example the Keychain could not be read). The proxy
                // library would now write a new key over it, so keep one copy of the unreadable file.
                try
                {
                    var keep = Path.Combine(dataDir, "rootCert.unreadable.pfx");
                    if (!File.Exists(keep)) { File.Copy(pfx, keep); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keep, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                }
                catch { }
                return string.IsNullOrEmpty(stored) ? LegacyPassword : stored;
            }

            // Older key file: same key and certificate, new random password.
            var next = NewPassword();
            var tmp = pfx + ".new";
            using (var cert = X509CertificateLoader.LoadPkcs12FromFile(pfx, LegacyPassword, X509KeyStorageFlags.Exportable))
                File.WriteAllBytes(tmp, cert.Export(X509ContentType.Pkcs12, next));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (!CanOpen(tmp, next) || !setSecret(next)) { try { File.Delete(tmp); } catch { } return LegacyPassword; }
            File.Move(tmp, pfx, overwrite: true);
            return next;
        }
        catch { return LegacyPassword; }
    }

    static string NewPassword() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));

    static bool CanOpen(string pfx, string password)
    {
        try { using var c = X509CertificateLoader.LoadPkcs12FromFile(pfx, password, X509KeyStorageFlags.Exportable); return c.HasPrivateKey; }
        catch { return false; }
    }

    /// <summary>Stops trusting the root CA and removes it from the user's store (login keychain / CurrentUser Root).</summary>
    public static (bool Ok, string Message) Remove(X509Certificate2 cert, string dataDir)
    {
        try
        {
            var oldGone = RemoveOld(dataDir);
            return RemoveResult(RemoveTrust(cert, ExportPath(dataDir)), oldGone);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    internal static (bool Ok, string Message) RemoveResult(bool gone, bool oldGone) => (gone, oldGone) switch
    {
        (true, true) => (true, "Certificate removed. HTTPS can no longer be read until you install it again."),
        (true, false) => (false, "The old certificate \"" + OldRootName + "\" may still be trusted. Try again and approve the system prompt, or remove it in " + Where + "."),
        _ => (false, "The certificate is still trusted. Approve the system prompt, or remove \"" + RootName + "\" in " + Where + "."),
    };

    static string Where => OperatingSystem.IsWindows() ? "certmgr.msc, Trusted Root Certification Authorities" : "Keychain Access";

    /// <summary>True when the computer no longer trusts the certificate.</summary>
    static bool RemoveTrust(X509Certificate2 cert, string file)
    {
        if (OperatingSystem.IsWindows())
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            foreach (var c in store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false)) store.Remove(c);
        }
        else
        {
            File.WriteAllBytes(file, cert.Export(X509ContentType.Cert));
            var keychain = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Keychains", "login.keychain-db");
            RunSecurity("remove-trusted-cert", file);
            RunSecurity("delete-certificate", "-Z", cert.Thumbprint, keychain);
        }
        return !IsTrusted(cert);
    }

    /// <summary>
    /// Stops trusting the certificate from before the rename, then deletes its key. When that is refused (a cancelled
    /// prompt) the files stay, so it is tried again the next time. True when nothing of it is left.
    /// </summary>
    public static bool RemoveOld(string dataDir) => RemoveOld(dataDir, () => SecretStore.Get(PasswordName), c => RemoveTrust(c, OldExportPath(dataDir)));

    public static bool RemoveOld(string dataDir, Func<string?> getSecret, Func<X509Certificate2, bool> removeTrust)
    {
        var cer = OldExportPath(dataDir); var pfx = OldKeyPath(dataDir);
        try
        {
            if (!File.Exists(cer) && !File.Exists(pfx)) return true;
            using var old = LoadOld(cer, pfx, getSecret);
            // Not readable or not ours: we cannot tell which certificate to stop trusting, so keep the files.
            if (old == null || !old.Subject.Contains(OldRootName, StringComparison.Ordinal) || !removeTrust(old)) return false;
            File.Delete(pfx);
            File.Delete(cer);
            return true;
        }
        catch { return false; }
    }

    /// <summary>From the key file when it opens (the certificate that was really in use), else from the exported copy.</summary>
    static X509Certificate2? LoadOld(string cer, string pfx, Func<string?> getSecret)
    {
        if (File.Exists(pfx))
            foreach (var password in new[] { getSecret(), LegacyPassword })
                try { if (!string.IsNullOrEmpty(password)) return X509CertificateLoader.LoadPkcs12FromFile(pfx, password); } catch { }
        try { return File.Exists(cer) ? X509CertificateLoader.LoadCertificateFromFile(cer) : null; } catch { return null; }
    }

    static int RunSecurity(params string[] args)
    {
        var psi = new ProcessStartInfo("/usr/bin/security") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    public static bool IsTrusted(X509Certificate2 cert)
    {
        if (OperatingSystem.IsWindows())
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count > 0;
        }
        // verify-cert fails (non-zero) unless the system actually trusts the root, not merely stores it.
        var file = Path.Combine(Path.GetTempPath(), "ts-verify-" + Guid.NewGuid().ToString("N")[..8] + ".cer");
        File.WriteAllBytes(file, cert.Export(X509ContentType.Cert));
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/security") { RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("verify-cert"); psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(file);
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        finally { try { File.Delete(file); } catch { } }
    }

    /// <summary>Installs the root CA. Windows shows a security prompt; macOS asks for the admin password.</summary>
    public static (bool Ok, string Message) Install(X509Certificate2 cert, string dataDir)
    {
        var file = ExportPath(dataDir);
        File.WriteAllBytes(file, cert.Export(X509ContentType.Cert));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                store.Add(X509CertificateLoader.LoadCertificateFromFile(file));
                RemoveOld(dataDir);
                return (true, "Certificate installed for the current user.");
            }
            // Trust for the current user (login keychain). Run as the user, not via an admin script:
            // macOS only allows trust changes when it can show its own password / Touch ID prompt,
            // and a root shell from osascript has no way to show it ("no user interaction was possible").
            var keychain = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Keychains", "login.keychain-db");
            var psi = new ProcessStartInfo("/usr/bin/security") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in MacTrustArgs(keychain, file)) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0) { RemoveOld(dataDir); return (true, "Done."); }
            return (false, err.Contains("canceled", StringComparison.OrdinalIgnoreCase) || err.Contains("denied", StringComparison.OrdinalIgnoreCase)
                ? "macOS did not get your approval. Press Install certificate again and approve the macOS password or Touch ID prompt."
                : err.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>Arguments for user-domain trust (no -d admin flag, no sudo).</summary>
    public static string[] MacTrustArgs(string keychain, string certFile) =>
        new[] { "add-trusted-cert", "-r", "trustRoot", "-p", "ssl", "-p", "basic", "-k", keychain, certFile };
}

public static class MacShell
{
    /// <summary>Single-quotes a word for a POSIX shell (a quote inside becomes '\'').</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    public static (bool Ok, string Message) RunAdmin(string shellScript, string prompt)
    {
        var escaped = shellScript.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var apple = $"do shell script \"{escaped}\" with prompt \"{prompt}\" with administrator privileges";
        var psi = new ProcessStartInfo("/usr/bin/osascript") { RedirectStandardError = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add("-e"); psi.ArgumentList.Add(apple);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? (true, "Done.") : (false, err.Trim());
    }
}
