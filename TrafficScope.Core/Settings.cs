using System.Text.Json;

namespace TrafficScope.Core;

public sealed class MockRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "New mock";
    public string Method { get; set; } = "";          // empty = any
    public string UrlContains { get; set; } = "";
    public int Status { get; set; } = 200;
    public string ContentType { get; set; } = "application/json";
    public string Body { get; set; } = "{}";
    public string ExtraHeaders { get; set; } = "";     // "Name: value" per line

    public bool Matches(string method, string url) =>
        Enabled && !string.IsNullOrWhiteSpace(UrlContains)
        && url.Contains(UrlContains, StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrEmpty(Method) || Method.Equals(method, StringComparison.OrdinalIgnoreCase));
}

public sealed class BreakpointRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string UrlContains { get; set; } = "";
    public string Method { get; set; } = "";
    public bool OnRequest { get; set; } = true;
    public bool OnResponse { get; set; }

    public bool Matches(string method, string url) =>
        Enabled && !string.IsNullOrWhiteSpace(UrlContains)
        && url.Contains(UrlContains, StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrEmpty(Method) || Method.Equals(method, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Map Local answers a matching request from a file on this computer. Map Remote sends it to a
/// different server (for example staging or localhost) and returns that server's answer.
/// </summary>
public sealed class MapRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "New map";
    public bool IsRemote { get; set; }                 // false = Map Local
    public string Method { get; set; } = "";          // empty = any
    public string UrlContains { get; set; } = "";
    public string LocalPath { get; set; } = "";       // Map Local: file to answer with
    public string RemoteUrl { get; set; } = "";       // Map Remote: new origin, e.g. https://staging.example.com
    public int Status { get; set; } = 200;             // Map Local only

    public bool Matches(string method, string url) =>
        Enabled && !string.IsNullOrWhiteSpace(UrlContains)
        && url.Contains(UrlContains, StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrEmpty(Method) || Method.Equals(method, StringComparison.OrdinalIgnoreCase))
        && (IsRemote ? Uri.TryCreate(RemoteUrl.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" : !string.IsNullOrWhiteSpace(LocalPath));

    /// <summary>The request URL moved onto the target origin; a path on the target is put in front of the original path.</summary>
    public static string Remap(string url, string target)
    {
        var from = new Uri(url); var to = new Uri(target.Trim());
        var prefix = to.AbsolutePath.TrimEnd('/');
        return new UriBuilder(to.Scheme, to.Host, to.IsDefaultPort ? -1 : to.Port).Uri.GetLeftPart(UriPartial.Authority) + prefix + from.PathAndQuery;
    }

    public static string ContentTypeFor(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".json" => "application/json", ".html" or ".htm" => "text/html; charset=utf-8", ".xml" => "application/xml",
        ".js" or ".mjs" => "text/javascript", ".css" => "text/css", ".txt" or ".log" or ".csv" => "text/plain; charset=utf-8",
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".svg" => "image/svg+xml", ".webp" => "image/webp",
        ".pdf" => "application/pdf", ".zip" => "application/zip",
        _ => "application/octet-stream",
    };
}

public sealed class AppSettings
{
    public string Theme { get; set; } = "System";       // System, Light, Dark
    public bool MaskSecrets { get; set; }
    public bool ShowTunnels { get; set; }
    /// <summary>The request list shows the whole address on as many lines as it needs.</summary>
    public bool ShowFullUrls { get; set; }
    public int DelayMs { get; set; }
    public List<string> DecryptOnlyHosts { get; set; } = new();
    public string PostmanWorkspaceId { get; set; } = "";
    public string PostmanWorkspaceName { get; set; } = "";
    public const string DefaultPostmanCollection = "Tapline";
    public string PostmanCollection { get; set; } = DefaultPostmanCollection;
    /// <summary>The collection name saved before the rename has been looked at once; after that, any name is the user's own choice.</summary>
    public bool CollectionRenameDone { get; set; }
    public string PostmanUser { get; set; } = "";
    public List<MockRule> Mocks { get; set; } = new();
    public List<BreakpointRule> Breakpoints { get; set; } = new();
    public List<MapRule> Maps { get; set; } = new();
    /// <summary>Stop recording by itself after this many minutes with no new requests from the selected apps.</summary>
    public bool AutoStopWhenIdle { get; set; }
    public int AutoStopMinutes { get; set; } = 15;
}

public sealed class SettingsStore
{
    readonly string _file;
    public SettingsStore(string? dir = null) => _file = Path.Combine(dir ?? FavoritesStore.DataDir, "settings.json");

    public AppSettings Load()
    {
        AppSettings s;
        try { s = JsonSerializer.Deserialize(File.ReadAllText(_file), CoreJson.Compact.AppSettings) ?? new(); }
        catch { s = new(); }
        if (!s.CollectionRenameDone && s.PostmanCollection == "TrafficScope") s.PostmanCollection = AppSettings.DefaultPostmanCollection;   // the old default
        s.CollectionRenameDone = true;
        return s;
    }

    /// <summary>Writes settings.json. Returns null when saved, else why it could not be written.</summary>
    public string? Save(AppSettings s)
    {
        try { File.WriteAllText(_file, JsonSerializer.Serialize(s, CoreJson.Indented.AppSettings)); return null; }
        catch (Exception ex) { return ex.Message; }
    }
}

public static class HostPattern
{
    /// <summary>"*.example.com" and "example.com" (also matches subdomains) or "*" wildcards anywhere.</summary>
    public static bool Matches(string host, string pattern)
    {
        pattern = pattern.Trim();
        if (pattern.Length == 0) return false;
        host = host.ToLowerInvariant(); pattern = pattern.ToLowerInvariant();
        if (pattern.Contains('*'))
        {
            var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(host, rx);
        }
        return host == pattern || host.EndsWith("." + pattern);
    }

    public static bool MatchesAny(string host, IEnumerable<string> patterns) => patterns.Any(p => Matches(host, p));

    /// <summary>
    /// The site a host belongs to, as a decrypt-only entry that also covers its subdomains:
    /// "prod-eu.example.com" -> "example.com", "api.shop.co.uk" -> "shop.co.uk". IPs and single labels stay as-is.
    /// </summary>
    public static string Suggest(string host)
    {
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _)) return host;
        var labels = host.Split('.');
        if (labels.Length <= 2) return host;
        // country-code second levels such as co.uk, com.au, co.in, org.in
        var keep = labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2;
        return string.Join('.', labels[^Math.Min(keep, labels.Length)..]);
    }

    /// <summary>Distinct suggestions for the given hosts, most frequent first.</summary>
    public static List<string> SuggestAll(IEnumerable<string> hosts) =>
        hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(Suggest).GroupBy(s => s)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key).ToList();
}
