using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace TrafficScope.Core;

/// <summary>Stores small secrets (the Postman API key): macOS Keychain, Windows DPAPI (current user).</summary>
public static class SecretStore
{
    const string Service = "Tapline";
    /// <summary>Keychain service before the rename. An entry found there is moved to the new one when it is read.</summary>
    const string OldService = "TrafficScope";

    public static string? Get(string name)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var f = WinFile(name);
                return File.Exists(f) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(f), null, DataProtectionScope.CurrentUser)) : null;
            }
            return GetOrMove(service => Find(service, name), value => SetMac(name, value), () => Run("delete-generic-password", "-s", OldService, "-a", name));
        }
        catch { return null; }
    }

    /// <summary>The new entry, else the old one: written to the new place, read back, and only then deleted from the old place.</summary>
    internal static string? GetOrMove(Func<string, string?> find, Func<string, bool> save, Action deleteOld)
    {
        if (find(Service) is { } value) return value;
        if (find(OldService) is not { } old) return null;
        try { if (save(old) && find(Service) == old) deleteOld(); }
        catch (IOException) { }   // could not be read back: the old entry stays
        return old;
    }

    static string? Find(string service, string name)
    {
        var (code, output) = Run("find-generic-password", "-s", service, "-a", name, "-w");
        return Found(code, output);
    }

    /// <summary>Null only when there is no such entry (44). A locked keychain or a cancelled prompt is an error, so an old value never replaces a newer one.</summary>
    internal static string? Found(int code, string output) => code switch
    {
        0 => output.TrimEnd('\n', '\r'),
        44 => null,
        _ => throw new IOException($"The keychain could not be read ({code})."),
    };

    public static bool Set(string name, string value)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllBytes(WinFile(name), ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
                return true;
            }
            if (!SetMac(name, value)) return false;
            Run("delete-generic-password", "-s", OldService, "-a", name);   // an old value must not outlive the new one
            return true;
        }
        catch { return false; }
    }

    static bool SetMac(string name, string value)
    {
        try
        {
            // Pass the secret on stdin, not as a command-line argument: arguments are visible to other
            // programs (ps) while the command runs. Unusual characters fall back to the argument form.
            if (StdinSafe.IsMatch(value) && StdinSafe.IsMatch(name))
                return RunStdin($"add-generic-password -U -s {Service} -a {name} -l \"Tapline {name}\" -w {value}\n") == 0;
            return Run("add-generic-password", "-U", "-s", Service, "-a", name, "-l", "Tapline " + name, "-w", value).Code == 0;
        }
        catch { return false; }
    }

    public static void Delete(string name)
    {
        try
        {
            if (OperatingSystem.IsWindows()) { File.Delete(WinFile(name)); return; }
            foreach (var service in new[] { Service, OldService }) Run("delete-generic-password", "-s", service, "-a", name);
        }
        catch { }
    }

    static readonly System.Text.RegularExpressions.Regex StdinSafe = new("^[A-Za-z0-9._~+/=-]{1,512}$");

    static int RunStdin(string commands)
    {
        var psi = new ProcessStartInfo("/usr/bin/security") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-i");
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(commands);
        p.StandardInput.Close();
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit(10000);
        return p.ExitCode;
    }

    static string WinFile(string name) => Path.Combine(FavoritesStore.DataDir, name + ".secret");

    static (int Code, string Output) Run(params string[] args)
    {
        var psi = new ProcessStartInfo("/usr/bin/security") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit(10000);
        return (p.ExitCode, o);
    }
}
