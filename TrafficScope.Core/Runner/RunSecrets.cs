namespace TrafficScope.Core.Runner;

/// <summary>
/// The secret values of one run. While held, every value that was read once stays the same, whatever is saved meanwhile:
/// all rows of a run go out with the values it was started with. The values are in memory only and are never written down.
/// </summary>
internal sealed class RunSecrets(ISecretStore inner) : ISecretStore
{
    readonly object _gate = new();
    Dictionary<string, string>? _held;

    public void Hold() { lock (_gate) _held ??= new(StringComparer.Ordinal); }
    public void Release() { lock (_gate) _held = null; }

    public string? Get(string name)
    {
        lock (_gate) if (_held is { } h && h.TryGetValue(name, out var known)) return known;
        var value = inner.Get(name);
        if (value is null) return null;   // asked again next time: the store may just have been locked
        lock (_gate)
        {
            if (_held is not { } h) return value;
            if (!h.TryAdd(name, value)) return h[name];
        }
        return value;
    }

    /// <summary>Another value is saved now than the one held. A value that cannot be read does not count.</summary>
    public bool Changed()
    {
        List<KeyValuePair<string, string>> held;
        lock (_gate) held = _held?.ToList() ?? [];
        return held.Any(k => inner.Get(k.Key) is { } now && now != k.Value);
    }

    public bool Set(string name, string value) => inner.Set(name, value);
    public void Delete(string name) => inner.Delete(name);
}

/// <summary>What is known about the secret values, compared with the last row a run sent.</summary>
public enum SecretCheck { NoSecrets, Same, Changed, CannotTell }
