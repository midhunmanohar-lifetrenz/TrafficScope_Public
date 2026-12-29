using System.Text;
using System.Text.Json.Serialization;

namespace TrafficScope.Core.Runner;

// Owner group: run. Which server a run sends to.

/// <summary>
/// One spelling per host: lower case, international names in their xn-- form, no dot at the end. Every comparison of hosts
/// (production hosts, ledger, run record) uses it, so another spelling of the same server is never taken for another one.
/// </summary>
public static class HostName
{
    public static string Of(Uri uri)
    {
        string host;
        try { host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost; }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException) { host = uri.Host; }
        host = host.ToLowerInvariant();
        return host.Length > 1 ? host.TrimEnd('.') : host;
    }

    /// <summary>For a host that was typed or written down earlier; a scheme, port or path around it is ignored.</summary>
    public static string Normalize(string? host)
    {
        var h = host?.Trim() ?? "";
        if (h.Length == 0 || IsPlain(h)) return h;
        if (Uri.TryCreate(h.Contains("://", StringComparison.Ordinal) ? h : "https://" + h, UriKind.Absolute, out var u) && u.Host.Length > 0) return Of(u);
        return h.ToLowerInvariant().TrimEnd('.');
    }

    public static bool Same(string? a, string? b) => a is not null && b is not null && Normalize(a) is { Length: > 0 } x && x == Normalize(b);

    /// <summary>Already in the one spelling (nearly every host): no need to parse it. Names that end in a digit may be an IP address.</summary>
    static bool IsPlain(string h)
    {
        foreach (var c in h) if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')) return false;
        return h[^1] is >= 'a' and <= 'z' && !h.Contains("0x", StringComparison.Ordinal);
    }
}

/// <summary>
/// Where the rows of a run go, without what differs per row: scheme, host and port, and the path with the values of the
/// environment and the collection filled in. Kept in the run record, so the rest of a run or a single row is never sent
/// to another server or another base path. Holds no user name, no query and no secret value.
/// </summary>
public sealed class RunAddress
{
    /// <summary>"https://his.example.com" or "https://his.example.com:8443"; null when it cannot be told without a secret value.</summary>
    public string? Origin { get; set; }
    /// <summary>"/prod/items/{{code}}": data columns, generated values and secret values stay as their variables.</summary>
    public string Path { get; set; } = "";
    /// <summary>A secret variable is part of the address, so <see cref="Path"/> alone does not prove it is the same one.</summary>
    public bool HasSecretPart { get; set; }
    /// <summary>"db=test&amp;id={{code}}": what comes after the "?", filled in like <see cref="Path"/>. Never written down here; the run record has the variables it is made from.</summary>
    [JsonIgnore] public string Query { get; private set; } = "";
    /// <summary>Like <see cref="HasSecretPart"/>, for <see cref="Query"/>.</summary>
    [JsonIgnore] public bool HasSecretQuery { get; private set; }

    public static string OriginOf(Uri uri) => $"{uri.Scheme}://{HostName.Of(uri)}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}";

    /// <summary>What the user reads and types: the host alone for https on port 443, else with the port, and with the scheme for plain http.</summary>
    public static string Display(string server) => server.StartsWith("https://", StringComparison.Ordinal) ? server[8..] : server;

    public override string ToString() => (Origin ?? "") + Path;

    public static RunAddress Of(RunPlan plan) =>
        Of(plan.Request?.Url, VariableResolver.ScopesFor(plan, null), plan.DataFile?.Columns ?? [], plan.Mapping, plan.Request is { } r ? plan.Collection?.EffectiveAuth(r.Id) : null);

    /// <summary>From the variables in the record of a run that was started before the address was kept.</summary>
    public static RunAddress Of(RunPlanSnapshot h) => Of(h.RequestTemplate.Url,
        new VariableScopes { Global = h.Globals, Collection = h.CollectionVariables, Environment = h.EnvironmentVariables }, h.Columns, h.Mapping, h.Auth);

    static RunAddress Of(string? template, VariableScopes scopes, IReadOnlyList<string> columns, IReadOnlyList<ColumnMapping>? mapping, AuthSpec? auth)
    {
        var url = template ?? "";
        var data = columns.Take(DataRow.IdentityColumnCount(columns))
            .SelectMany(c => VariableResolver.BindingsFor(c, CellKind.Text, mapping, scopes)).Select(b => b.Variable).ToHashSet(StringComparer.Ordinal);
        var a = new RunAddress();
        var known = true;   // the scheme, host and port have no placeholder left
        var sb = new StringBuilder();
        var pos = 0;
        foreach (var ph in VariableResolver.FindPlaceholders(url))
        {
            sb.Append(url, pos, ph.Start - pos);
            pos = ph.Start + ph.Length;
            var part = RequestPreparer.PartOf(sb);
            if (part is UrlPart.Fragment) break;   // never sent
            var v = Fixed(ph.Name);
            if (v is { Secret: false }) sb.Append(part == UrlPart.Authority ? v.Value : Uri.EscapeDataString(v.Value ?? ""));
            else
            {
                if (part == UrlPart.Query) a.HasSecretQuery |= v is not null; else a.HasSecretPart |= v is not null;
                known &= part != UrlPart.Authority;
                sb.Append("{{").Append(Uri.EscapeDataString(ph.Name)).Append("}}");
            }
        }
        if (pos < url.Length && RequestPreparer.PartOf(sb) is not UrlPart.Fragment) sb.Append(url, pos, url.Length - pos);

        var text = sb.ToString();
        if (text.IndexOf('#') is >= 0 and var hash) text = text[..hash];
        if (text.IndexOf('?') is >= 0 and var q) { a.Query = text[(q + 1)..]; text = text[..q]; }
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        var slash = scheme < 0 ? -1 : text.IndexOf('/', scheme + 3);
        // without a scheme the base address is a secret variable: "{{baseUrl}}/items"
        a.Path = slash >= 0 ? text[slash..] : scheme < 0 && text.StartsWith("{{", StringComparison.Ordinal) ? text : "";
        if (known && scheme > 0 && Uri.TryCreate(slash < 0 ? text : text[..slash], UriKind.Absolute, out var u) && u.Host.Length > 0) a.Origin = OriginOf(u);
        if (auth is { Type: AuthType.ApiKey } && auth.Get(AuthSpec.In)?.Trim().Equals("query", StringComparison.OrdinalIgnoreCase) == true)
        {
            // the sign-in adds its key after the "?" too; a value that was typed in is masked in the run record, so it counts as a secret
            var value = auth.Get(AuthSpec.Value) ?? "";
            var typedIn = !RunPlanSnapshot.PurePlaceholders(value);
            a.HasSecretQuery |= typedIn;
            a.Query += (a.Query.Length > 0 ? "&" : "") + Fill(auth.Get(AuthSpec.Key) ?? "") + "=" + (typedIn ? Uri.EscapeDataString(Redaction.Mask) : Fill(value));
        }
        return a;

        // the variable with the same value in every row; null for a data column, a generated value or an unknown name
        Variable? Fixed(string name) => data.Contains(name) || VariableResolver.DynamicNames.Contains(name) ? null
            : new[] { scopes.Environment, scopes.Collection, scopes.Global }.Select(l => l.FirstOrDefault(x => x.Enabled && x.Key == name)).FirstOrDefault(x => x is not null);

        string Fill(string t)
        {
            var filled = new StringBuilder();
            var at = 0;
            foreach (var ph in VariableResolver.FindPlaceholders(t))
            {
                filled.Append(Uri.EscapeDataString(t[at..ph.Start]));
                at = ph.Start + ph.Length;
                var v = Fixed(ph.Name);
                a.HasSecretQuery |= v is { Secret: true };
                filled.Append(v is { Secret: false } ? Uri.EscapeDataString(v.Value ?? "") : "{{" + Uri.EscapeDataString(ph.Name) + "}}");
            }
            return filled.Append(Uri.EscapeDataString(t[at..])).ToString();
        }
    }

    /// <summary>
    /// What is different after the "?", for the user: "db" was "test", and now it is "prod". Values that are secret, or look
    /// like a key or password by their name, are not shown.
    /// </summary>
    public static string QueryChange(RunAddress was, RunAddress now)
    {
        var hidden = was.HasSecretPart || was.HasSecretQuery || now.HasSecretPart || now.HasSecretQuery;
        var (a, b) = (Parts(was.Query), Parts(now.Query));
        var texts = a.Select(p => p.Name).Union(b.Select(p => p.Name)).Select(name =>
        {
            var (x, y) = (Values(a, name), Values(b, name));
            if (x == y) return null;
            if (hidden && (x is null || y is null)) return "a part that is or was secret is different";   // the "name" itself may be the value
            var n = Short(name);
            if (hidden || SensitiveNames.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase))) return $"\"{n}\" is different";
            return x is null ? $"\"{n}\" was not there, and now it is \"{Short(y!)}\"" : y is null ? $"\"{n}\" was \"{Short(x)}\", and now it is not there" : $"\"{n}\" was \"{Short(x)}\", and now it is \"{Short(y)}\"";
        }).OfType<string>().Distinct().ToList();
        return texts.Count == 0 ? "the order is different" : string.Join("; ", texts.Take(3)) + (texts.Count > 3 ? $"; and {texts.Count - 3} more" : "");

        static List<(string Name, string Value)> Parts(string query) => query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Select(p => (Uri.UnescapeDataString(p[0]), p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "")).ToList();
        static string? Values(List<(string Name, string Value)> parts, string name) =>
            parts.Where(p => p.Name == name).Select(p => p.Value).ToList() is { Count: > 0 } v ? string.Join(", ", v) : null;
        static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;
    }
    static readonly string[] SensitiveNames = ["key", "token", "secret", "pass", "pwd", "auth", "sig", "session", "cred"];
}
