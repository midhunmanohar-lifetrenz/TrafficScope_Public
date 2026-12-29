using System.Globalization;

namespace TrafficScope.Core.Runner;

/// <summary>
/// One request without a data file, as a normal run: a file with one row and no columns. It is stored with the run and
/// read back like any data file, so the check, the confirmation, the record, the ledger and the results are the same.
/// </summary>
public static class SendOnce
{
    /// <summary>.json, because the stored copy is read again by its name.</summary>
    public const string FileName = "send once.json";

    public static DataFile File() => DataFileReader.Read("[{}]"u8.ToArray(), FileName);

    /// <summary>One value for everything that is new in every request, to compare requests without it.</summary>
    internal static readonly IReadOnlyDictionary<string, string> FixedDynamic = VariableResolver.DynamicNames.ToDictionary(n => n, _ => "0", StringComparer.Ordinal);

    /// <summary>
    /// The row hash for the ledger. A row without data columns has nothing that tells it apart, so its identity is what
    /// is sent: address and body of the saved request with its values. A value that is new for every request ($guid...)
    /// does not count, and neither do headers, sign-in and hand edits: they must not make a sent request look new.
    /// </summary>
    internal static string RowHash(RequestPreparer preparer, RunPlan plan, DataRow row) => RowHashes(preparer, plan, row).Now;

    /// <summary>
    /// Also the hashes an older version may have written for the same request: it kept the address as it was typed, so
    /// one server had several (a dot at the end, an international name in either form).
    /// </summary>
    internal static (string Now, IReadOnlyList<string> Earlier) RowHashes(RequestPreparer preparer, RunPlan plan, DataRow row)
    {
        if (plan.Request is not { } saved || DataRow.IdentityColumnCount(plan.DataFile?.Columns ?? []) > 0) return (row.RowHash(), []);
        var request = RunJson.Clone(saved);
        request.Auth = new AuthSpec { Type = AuthType.None };
        var p = preparer.Prepare(plan.Collection, request, VariableResolver.ScopesFor(plan, row), FixedDynamic);
        string Hash(string address) => Hashing.RequestHash(p.Method, address, [], p.Body);
        if (p.Uri is not { } uri) return (Hash(p.Url), []);
        var now = RunAddress.OriginOf(uri) + uri.PathAndQuery;
        return (Hash(now), EarlierSpellings(uri).Where(a => a != now).Distinct(StringComparer.Ordinal).Select(Hash).ToList());
    }

    static IEnumerable<string> EarlierSpellings(Uri uri)
    {
        yield return uri.AbsoluteUri;
        if (uri.HostNameType != UriHostNameType.Dns) yield break;
        var host = HostName.Of(uri);
        var international = host;
        try { international = new IdnMapping().GetUnicode(host); }
        catch (ArgumentException) { }   // not a valid international name: it has one form
        var user = uri.UserInfo.Length > 0 ? uri.UserInfo + "@" : "";
        var rest = (uri.IsDefaultPort ? "" : ":" + uri.Port) + uri.PathAndQuery + uri.Fragment;
        foreach (var h in new[] { host, host + ".", international, international + "." }) yield return $"{uri.Scheme}://{user}{h}{rest}";
    }
}
