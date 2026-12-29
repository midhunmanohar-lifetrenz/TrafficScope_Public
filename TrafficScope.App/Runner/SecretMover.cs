using TrafficScope.Core;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>
/// Keeps passwords and tokens out of the collection files: a value typed straight into a sign-in field or a sensitive
/// header becomes a secret variable of the collection (stored by <see cref="CollectionStore"/>), and the field keeps
/// only the {{name}} placeholder. What is sent does not change.
/// </summary>
public static class SecretMover
{
    /// <summary>Has text and no placeholder.</summary>
    public static bool IsLiteral(string? text) => !string.IsNullOrEmpty(text) && VariableResolver.FindPlaceholders(text).Count == 0;

    public static bool IsSensitiveHeader(string? name) =>
        name is not null && (Redaction.SensitiveHeaders.Contains(name.Trim()) || Redactor.IsSecret(name.Trim()));

    /// <summary>The auth value keys that hold a secret for a type.</summary>
    static string? SecretKey(AuthType type) => type switch
    {
        AuthType.Bearer => AuthSpec.Token, AuthType.Basic => AuthSpec.Password, AuthType.ApiKey => AuthSpec.Value, _ => null,
    };

    /// <summary>Moves the literal secrets of these parts into secret variables of <paramref name="c"/>; returns the variable names created.</summary>
    /// <param name="reserved">Names used elsewhere (environments): a variable there would win over the new one, so they are avoided.</param>
    public static List<string> Move(RunCollection c, IEnumerable<AuthSpec?> auths, IEnumerable<KeyValueItem> headers, IEnumerable<string> reserved)
    {
        var used = new HashSet<string>(c.Variables.Select(v => v.Key).Concat(reserved), StringComparer.Ordinal);
        var made = new Dictionary<string, string>(StringComparer.Ordinal);   // value -> variable name
        string Placeholder(string value, string baseName)
        {
            if (!made.TryGetValue(value, out var name))
            {
                name = baseName;
                for (var i = 2; !used.Add(name); i++) name = $"{baseName}_{i}";
                made[value] = name;
                c.Variables.Add(new Variable(name, value) { Secret = true });
            }
            return "{{" + name + "}}";
        }

        foreach (var a in auths)
            if (a is not null && SecretKey(a.Type) is { } key && a.Get(key) is { } v && IsLiteral(v))
                a.Values[key] = Placeholder(v, a.Type switch { AuthType.Bearer => "token", AuthType.Basic => "password", _ => "apiKey" });

        foreach (var h in headers)
        {
            if (!IsSensitiveHeader(h.Key) || !IsLiteral(h.Value) || h.Value.Trim().Length == 0) continue;
            var (scheme, value) = SplitScheme(h.Key, h.Value);
            h.Value = scheme + Placeholder(value, h.Key.Trim().Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "cookie"
                : h.Key.Contains("key", StringComparison.OrdinalIgnoreCase) ? "apiKey" : "token");
        }
        return made.Values.ToList();
    }

    /// <summary>Everything in a collection (used on import).</summary>
    public static List<string> MoveAll(RunCollection c, IEnumerable<string> reserved)
    {
        var auths = new List<AuthSpec?> { c.Auth };
        var headers = new List<KeyValueItem>();
        void Walk(List<CollectionNode> items)
        {
            foreach (var n in items)
                if (n is CollectionFolder f) { auths.Add(f.Auth); Walk(f.Items); }
                else if (n is RequestItem r) { auths.Add(r.Auth); headers.AddRange(r.Headers); }
        }
        Walk(c.Items);
        return Move(c, auths, headers, reserved);
    }

    /// <summary>"Bearer abc" -> ("Bearer ", "abc"); the scheme stays readable, only the credential is secret.</summary>
    static (string Scheme, string Value) SplitScheme(string header, string value)
    {
        if (!header.Contains("Authorization", StringComparison.OrdinalIgnoreCase)) return ("", value);
        foreach (var s in new[] { "Bearer ", "Basic ", "Token " })
            if (value.StartsWith(s, StringComparison.OrdinalIgnoreCase) && value.Length > s.Length && !char.IsWhiteSpace(value[s.Length]))
                return (value[..s.Length], value[s.Length..]);
        return ("", value);
    }

    /// <summary>
    /// The secret store files a value under the variable's name. After a rename the old entry would still be used, and a
    /// new variable with the old name would overwrite it, so the value is moved to an entry of the new name. All values
    /// are read before any is written (two variables may have swapped names). Returns an error text, or null.
    /// </summary>
    public static string? MatchNames(CollectionStore store, Guid ownerId, List<Variable> variables)
    {
        var moves = new List<(Variable Var, string Value)>();
        foreach (var v in variables.Where(v => v.IsSecretRef && v.Value != SecretRefs.MakeRef(SecretRefs.NameFor(ownerId, v.Key))))
        {
            if (store.ReadSecret(v) is not { } value) return $"The saved value of the secret \"{v.Key}\" could not be read. Type it again, then save.";
            moves.Add((v, value));
        }
        foreach (var (v, value) in moves) v.Value = value;
        return null;
    }
}
