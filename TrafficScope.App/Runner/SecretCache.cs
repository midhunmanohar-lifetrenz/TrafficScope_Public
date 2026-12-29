using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>
/// Remembers secret values for a short time. Rendering reads a secret once per row, and on the Mac every read starts a
/// system program: without this, checking 10,000 rows would take minutes. A change made here counts at once; one made by
/// another Tapline window counts after <see cref="KeepFor"/>. Values stay in memory only.
/// </summary>
public sealed class SecretCache(ISecretStore inner) : ISecretStore
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);
    /// <summary>"Not found" is kept shorter: the store may just have been locked.</summary>
    public static readonly TimeSpan KeepMissingFor = TimeSpan.FromSeconds(3);

    readonly Dictionary<string, (string? Value, long At)> _known = new(StringComparer.Ordinal);
    int _changes;   // a read that was under way while a value changed must not put the old one back

    public string? Get(string name)
    {
        int changes;
        lock (_known)
        {
            if (_known.TryGetValue(name, out var k) && System.Diagnostics.Stopwatch.GetElapsedTime(k.At) < (k.Value is null ? KeepMissingFor : KeepFor)) return k.Value;
            changes = _changes;
        }
        var value = inner.Get(name);
        lock (_known) if (changes == _changes) _known[name] = (value, System.Diagnostics.Stopwatch.GetTimestamp());
        return value;
    }

    public bool Set(string name, string value)
    {
        try { return inner.Set(name, value); }
        finally { Forget(name); }
    }

    public void Delete(string name)
    {
        try { inner.Delete(name); }
        finally { Forget(name); }
    }

    /// <summary>Another window saved something: every value is read again.</summary>
    public void Clear() { lock (_known) { _known.Clear(); _changes++; } }

    void Forget(string name) { lock (_known) { _known.Remove(name); _changes++; } }
}
