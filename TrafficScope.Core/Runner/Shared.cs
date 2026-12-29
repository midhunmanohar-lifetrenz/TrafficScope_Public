using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace TrafficScope.Core.Runner;

/// <summary>Result of a load/save. Errors are returned, never swallowed (spec 5).</summary>
public sealed record OpResult(bool Ok, string? Error)
{
    public static readonly OpResult Success = new(true, null);
    public static OpResult Fail(string error) => new(false, error);
}

public sealed record OpResult<T>(bool Ok, T? Value, string? Error)
{
    public static OpResult<T> Success(T value) => new(true, value, null);
    public static OpResult<T> Fail(string error) => new(false, default, error);
}

/// <summary>Bulk load: the items that loaded, plus one message per file/line that failed.</summary>
public sealed class LoadAllResult<T>
{
    public List<T> Items { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public bool Ok => Errors.Count == 0;
}

/// <summary>JSON settings for every Runner file (collections, environments, run.json, journal, ledger, dry run).</summary>
public static class RunJson
{
    /// <summary>Compact (one line), camelCase, enums as strings, nulls written (null != ""), out-of-order discriminators allowed.</summary>
    public static readonly JsonSerializerOptions Options = Make(false);
    /// <summary>Same as <see cref="Options"/> but indented (collections, environments, run.json).</summary>
    public static readonly JsonSerializerOptions Indented = Make(true);

    static JsonSerializerOptions Make(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
            WriteIndented = indented,
            AllowOutOfOrderMetadataProperties = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        // The types the Runner writes come from the source generator (RunJsonContext, trim-safe); any other type a
        // caller passes (a DataFile, a diff, ...) falls back to reflection exactly as before.
        o.TypeInfoResolver = JsonTypeInfoResolver.Combine(RunJsonContext.Default, ReflectionFallback());
        o.MakeReadOnly();
        return o;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Fallback only for types outside RunJsonContext. TrafficScope.Core is a TrimmerRootAssembly of the trimmed app " +
                        "(TrafficScope.App.csproj), so every Runner type keeps all of its members; the self-test runs the Runner in the trimmed build.")]
    static IJsonTypeInfoResolver ReflectionFallback() => new DefaultJsonTypeInfoResolver();

    /// <summary>The metadata for <typeparamref name="T"/> bound to <see cref="Options"/> (or <see cref="Indented"/>).</summary>
    public static JsonTypeInfo<T> Info<T>(bool indented = false) => (JsonTypeInfo<T>)(indented ? Indented : Options).GetTypeInfo(typeof(T));

    public static string Serialize<T>(T value, bool indented = false) => JsonSerializer.Serialize(value, Info<T>(indented));
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize(json, Info<T>());
    /// <summary>Deep copy through JSON.</summary>
    public static T Clone<T>(T value) => JsonSerializer.Deserialize(JsonSerializer.Serialize(value, Info<T>()), Info<T>())!;
}

/// <summary>
/// The types the Runner itself reads and writes as JSON (collections, environments, run.json, journal, ledger, dry run,
/// deep copies). Used only as the first metadata source of <see cref="RunJson.Options"/>, whose settings (camelCase,
/// string enums, relaxed escaping, nulls written) apply unchanged. JsonSourceGenTests pins that the output equals the
/// reflection serializer's.
/// </summary>
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(RunCollection))]
[JsonSerializable(typeof(RunEnvironment))]
[JsonSerializable(typeof(CollectionNode))]
[JsonSerializable(typeof(RequestItem))]
[JsonSerializable(typeof(AuthSpec))]
[JsonSerializable(typeof(Variable))]
[JsonSerializable(typeof(RunInfo))]
[JsonSerializable(typeof(RunState))]
[JsonSerializable(typeof(RowState))]
[JsonSerializable(typeof(SuccessRule))]
[JsonSerializable(typeof(Condition))]
[JsonSerializable(typeof(ColumnMapping))]
[JsonSerializable(typeof(List<ColumnMapping>))]
[JsonSerializable(typeof(SendOptions))]
[JsonSerializable(typeof(RowOverride))]
[JsonSerializable(typeof(RedactedRequest))]
[JsonSerializable(typeof(RunPlanSnapshot))]
[JsonSerializable(typeof(JournalRecord))]
[JsonSerializable(typeof(HeaderRecord))]
[JsonSerializable(typeof(SendingRecord))]
[JsonSerializable(typeof(DoneRecord))]
[JsonSerializable(typeof(ResendRecord))]
[JsonSerializable(typeof(PauseRecord))]
[JsonSerializable(typeof(ResumeRecord))]
[JsonSerializable(typeof(StopRecord))]
[JsonSerializable(typeof(FinishRecord))]
[JsonSerializable(typeof(LedgerEntry))]
[JsonSerializable(typeof(DryRunLine))]
[JsonSerializable(typeof(RunStore.LockFile))]
internal sealed partial class RunJsonContext : JsonSerializerContext;

/// <summary>Suffix for side files kept next to a damaged or replaced file (torn tails, earlier deleted copies).</summary>
public static class SideFile
{
    /// <summary>"yyyyMMddHHmmssfff" in UTC, culture-independent.</summary>
    public static string Stamp() => DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
}

public static class Hashing
{
    /// <summary>Lowercase hex SHA-256.</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public static string Sha256Hex(string utf8Text) => Sha256Hex(Encoding.UTF8.GetBytes(utf8Text));

    /// <summary>
    /// SHA-256 of method + url + headers + body (spec 3). Layout: METHOD \n url \n (name: value \n)* \n body-bytes.
    /// Header order and case are kept as sent.
    /// </summary>
    public static string RequestHash(string method, string url, IEnumerable<KeyValuePair<string, string>> headers, byte[]? body)
    {
        using var ms = new MemoryStream();
        void W(string s) { var b = Encoding.UTF8.GetBytes(s); ms.Write(b); }
        W(method); W("\n"); W(url); W("\n");
        foreach (var h in headers) { W(h.Key); W(": "); W(h.Value); W("\n"); }
        W("\n");
        if (body is not null) ms.Write(body);
        return Sha256Hex(ms.ToArray());
    }

    /// <summary>
    /// Identity of a request template for the ledger (spec 5): SHA-256 of upper-case method + " " + URL template.
    /// Deliberately ignores headers/body so that editing a header does not make already-sent rows look new.
    /// </summary>
    public static string TemplateHash(RequestItem request) =>
        Sha256Hex(request.Method.Trim().ToUpperInvariant() + " " + request.Url);

    /// <summary>
    /// Canonical hash of named values (row hash / business-key hash). Exact text: no Unicode normalization, so two
    /// values that differ in any code unit (e.g. precomposed "é" vs "e" + combining accent) are different rows; a target
    /// with an ordinal/binary collation stores them as different keys. Null and "" hash differently. Order is as given.
    /// (Preflight separately warns about rows that differ only in normalization.)
    /// </summary>
    public static string ValuesHash(IEnumerable<(string Column, string? Value)> values) => ValuesHash(values, normalize: false);

    /// <summary>
    /// <paramref name="normalize"/> = true gives the legacy hash (NFC-normalized names and values) that ledger entries
    /// written before exact hashing used (<see cref="LedgerEntry.HashVersion"/> 0); used only to match those entries.
    /// </summary>
    public static string ValuesHash(IEnumerable<(string Column, string? Value)> values, bool normalize)
    {
        var sb = new StringBuilder();
        foreach (var (c0, v0) in values)
        {
            var c = normalize ? c0.Normalize(NormalizationForm.FormC) : c0;
            var v = normalize ? v0?.Normalize(NormalizationForm.FormC) : v0;
            sb.Append(c.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(c);
            if (v is null) sb.Append("|N;");
            else sb.Append("|S").Append(v.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(v).Append(';');
        }
        // Same layout and UTF-8 encoding as before, so hashes of already-NFC text (almost all data) are unchanged and
        // existing ledger entries still match.
        return Sha256Hex(sb.ToString());
    }
}

public static class HttpMethods
{
    static readonly HashSet<string> Safe = new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS", "TRACE" };
    /// <summary>True for POST/PUT/PATCH/DELETE and any method that is not GET/HEAD/OPTIONS/TRACE (unknown = write, the safe assumption).</summary>
    public static bool IsWrite(string method) => !Safe.Contains(method.Trim());
}

/// <summary>Secret variable references (spec 1): stored Value = "secret-ref:&lt;name in SecretStore&gt;".</summary>
public static class SecretRefs
{
    public const string Prefix = "secret-ref:";
    public static bool IsRef(string? value) => value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);
    public static string MakeRef(string storeName) => Prefix + storeName;
    public static string? NameOf(string? value) => IsRef(value) ? value![Prefix.Length..] : null;
    /// <summary>Keychain-safe store name for a variable of a collection/environment: "runner.&lt;owner:N&gt;.&lt;first 16 hex of SHA-256(key)&gt;".</summary>
    public static string NameFor(Guid ownerId, string key) => $"runner.{ownerId:N}.{Hashing.Sha256Hex(key)[..16]}";
}

/// <summary>Masking for logs, journal, dry run and previews (spec 3, 5). Never log secret values.</summary>
public static class Redaction
{
    public const string Mask = "••••";
    /// <summary>Headers whose value is always masked.</summary>
    public static readonly IReadOnlySet<string> SensitiveHeaders =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie" };

    /// <summary>Replaces every occurrence of each secret (raw, JSON-escaped, percent-encoded, form-encoded forms; longest first) with <see cref="Mask"/>.</summary>
    public static string MaskSecrets(string text, IEnumerable<string> secrets)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in secrets)
        {
            if (string.IsNullOrEmpty(s)) continue;
            variants.Add(s);
            var json = RunJson.Serialize(s);
            variants.Add(json[1..^1]);
            variants.Add(JsonEncodedText.Encode(s).ToString());
            variants.Add(Uri.EscapeDataString(s));
            variants.Add(Uri.EscapeDataString(s).Replace("%20", "+"));
        }
        foreach (var v in variants.Where(v => v.Length > 0).OrderByDescending(v => v.Length))
            text = text.Replace(v, Mask, StringComparison.Ordinal);
        return text;
    }

    /// <summary>UTF-8 text of at most <paramref name="maxBytes"/> bytes of the body (no split characters), secrets masked. Binary-looking data gives "&lt;N bytes, not text&gt;".</summary>
    public static string Snippet(byte[]? body, int maxBytes, IEnumerable<string> secrets)
    {
        if (body is null || body.Length == 0) return "";
        int n = Math.Min(maxBytes, body.Length);
        // back off so we do not cut a multi-byte UTF-8 sequence
        while (n > 0 && n < body.Length && (body[n] & 0xC0) == 0x80) n--;
        string text;
        try { text = new UTF8Encoding(false, true).GetString(body, 0, n); }
        catch (DecoderFallbackException) { return $"<{body.Length} bytes, not text>"; }
        if (text.Contains('\0')) return $"<{body.Length} bytes, not text>";
        return MaskSecrets(text, secrets);
    }
}

/// <summary>Real clock: UtcNow and Task.Delay.</summary>
public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTime UtcNow => DateTime.UtcNow;
    public Task Delay(TimeSpan delay, CancellationToken ct) => delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, ct);
}

/// <summary>Secrets in the OS store (macOS Keychain / Windows DPAPI) via <see cref="SecretStore"/>.</summary>
public sealed class SystemSecretStore : ISecretStore
{
    public static readonly SystemSecretStore Instance = new();
    public string? Get(string name) => SecretStore.Get(name);
    public bool Set(string name, string value) => SecretStore.Set(name, value);
    public void Delete(string name) => SecretStore.Delete(name);
}

/// <summary>In-memory secret store for tests and dry runs. Thread-safe.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    readonly Dictionary<string, string> _d = new(StringComparer.Ordinal);
    readonly object _gate = new();
    public string? Get(string name) { lock (_gate) return _d.TryGetValue(name, out var v) ? v : null; }
    public bool Set(string name, string value) { lock (_gate) _d[name] = value; return true; }
    public void Delete(string name) { lock (_gate) _d.Remove(name); }
}

/// <summary>
/// Finds an item by its row number in a list that callers may change at any time (the models expose plain public
/// lists). Returns exactly what <c>list.FirstOrDefault(x =&gt; key(x) == number)</c> returns, without scanning the list
/// on every call: a position index is built once and rebuilt when the list object or its length changes, and every
/// hit is checked against the list itself (the item at the remembered position must still carry that number). A miss,
/// a list with duplicate numbers or null items, or a stale position falls back to the plain scan, so a list changed
/// behind its back never returns an item with another number; it only costs a scan.
/// </summary>
internal sealed class RowLookup<T> where T : class
{
    sealed class Snapshot(List<T> list, int count, Dictionary<int, int>? positions)
    {
        public readonly List<T> List = list;
        public readonly int Count = count;
        /// <summary>Null when the list cannot be indexed safely (duplicates or null items): always scan then.</summary>
        public readonly Dictionary<int, int>? Positions = positions;
    }

    /// <summary>Below this size a scan is as cheap as the index.</summary>
    const int MinIndexed = 16;
    readonly Func<T, int> _key;
    Snapshot? _snap;   // replaced as a whole, so readers on other threads always see a consistent one

    public RowLookup(Func<T, int> key) => _key = key;

    public T? Find(List<T> list, int number)
    {
        if (list.Count < MinIndexed) return Scan(list, number);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var s = _snap;
            if (s is null || !ReferenceEquals(s.List, list) || s.Count != list.Count) _snap = s = Build(list);
            if (s.Positions is null || !s.Positions.TryGetValue(number, out var i)) return Scan(list, number);
            if (i < list.Count && list[i] is { } item && _key(item) == number) return item;
            _snap = null;   // the list was reordered or changed in place: index it again, once
        }
        return Scan(list, number);
    }

    T? Scan(List<T> list, int number) => list.FirstOrDefault(x => _key(x) == number);

    Snapshot Build(List<T> list)
    {
        var positions = new Dictionary<int, int>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            if (item is null || !positions.TryAdd(_key(item), i)) return new Snapshot(list, list.Count, null);
        }
        return new Snapshot(list, list.Count, positions);
    }
}
