using System.Globalization;

namespace TrafficScope.Core.Runner;

// Owner group: render. Spec section 3.

/// <summary>
/// Resolves {{name}} for one render (one row). Name = any chars except '{' and '}', untrimmed, case-sensitive.
/// Precedence Data > Environment > Collection > Global; disabled variables ignored. Secret references are read from
/// the secret store (missing -> MissingSecret problem); every secret value used is added to <see cref="SecretValuesUsed"/>.
/// Dynamic variables ($guid, $timestamp = Unix seconds, $isoTimestamp = yyyy-MM-ddTHH:mm:ss.fffZ UTC, $randomInt 0..1000)
/// are generated once per instance (same value everywhere in the row) unless supplied in <c>dynamicValues</c>
/// (resend reuse); unknown $name -> UnknownDynamicVariable problem.
/// </summary>
public sealed class VariableResolver
{
    public static readonly IReadOnlyList<string> DynamicNames = ["$guid", "$timestamp", "$isoTimestamp", "$randomInt"];

    readonly VariableScopes _scopes;
    readonly ISecretStore _secrets;
    readonly IClock _clock;
    readonly Dictionary<string, string> _dynamic = new(StringComparer.Ordinal);
    readonly HashSet<string> _secretValues = new(StringComparer.Ordinal);
    // Per-name problems already reported (so a name used five times gives one problem, not five).
    readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    public VariableResolver(VariableScopes scopes, ISecretStore secrets, IClock clock, IReadOnlyDictionary<string, string>? dynamicValues = null)
    {
        _scopes = scopes ?? new VariableScopes();
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        if (dynamicValues is not null)
            foreach (var kv in dynamicValues) _dynamic[kv.Key] = kv.Value;
    }

    /// <summary>Dynamic values used or supplied so far (name with '$' -> value).</summary>
    public IReadOnlyDictionary<string, string> Dynamic => _dynamic;
    public IReadOnlySet<string> SecretValuesUsed => _secretValues;

    /// <summary>Winning variable for <paramref name="name"/> (dynamic names give Scope Dynamic, Type Text); null when unresolved (problem added).</summary>
    public ResolvedVariable? Resolve(string name, List<Problem> problems, ProblemPart part = ProblemPart.Request)
    {
        if (IsDynamicName(name))
        {
            if (!_dynamic.TryGetValue(name, out var v))
            {
                v = Generate(name);
                _dynamic[name] = v;
            }
            return new ResolvedVariable { Name = name, Value = v, Type = VarType.Text, Empty = EmptyPolicy.Block, Scope = VariableScope.Dynamic };
        }

        var (winner, scope, ambiguity) = Find(name);
        if (ambiguity is not null)
        {
            Report(problems, $"dup:{name}", new Problem(ProblemCode.Other, part, ambiguity, name));
            return null;
        }
        if (winner is null)
        {
            if (name.StartsWith('$'))
                Report(problems, $"dyn:{name}", new Problem(ProblemCode.UnknownDynamicVariable, part,
                    $"{{{{{name}}}}} is not a known dynamic variable (known: {string.Join(", ", DynamicNames)}).", name));
            else
                Report(problems, $"unres:{name}", new Problem(ProblemCode.UnresolvedVariable, part,
                    $"{{{{{name}}}}} is not defined in the data row, environment, collection or globals.", name));
            return null;
        }

        string? value = winner.Value;
        if (winner.Secret)
        {
            if (SecretRefs.IsRef(winner.Value))
            {
                string? stored;
                try { stored = _secrets.Get(SecretRefs.NameOf(winner.Value)!); }
                catch { stored = null; }
                if (stored is null)
                {
                    Report(problems, $"secret:{name}", new Problem(ProblemCode.MissingSecret, part,
                        $"The secret value of {{{{{name}}}}} ({scope}) is not in the secret store. Enter it again.", name));
                    return null;
                }
                value = stored;
            }
            if (!string.IsNullOrEmpty(value)) _secretValues.Add(value);
        }
        return Make(name, winner, scope, value);
    }

    /// <summary>Like Resolve but adds no problem and does not generate dynamic values.</summary>
    public ResolvedVariable? Peek(string name)
    {
        if (IsDynamicName(name))
            return _dynamic.TryGetValue(name, out var dv)
                ? new ResolvedVariable { Name = name, Value = dv, Type = VarType.Text, Empty = EmptyPolicy.Block, Scope = VariableScope.Dynamic }
                : null;
        var (winner, scope, ambiguity) = Find(name);
        if (winner is null || ambiguity is not null) return null;
        string? value = winner.Value;
        if (winner.Secret && SecretRefs.IsRef(winner.Value))
        {
            try { value = _secrets.Get(SecretRefs.NameOf(winner.Value)!); } catch { value = null; }
            if (value is null) return null;
        }
        return Make(name, winner, scope, value);
    }

    /// <summary>All {{...}} occurrences in order. "{{{x}}}" etc.: innermost {{x}} only.</summary>
    public static IReadOnlyList<Placeholder> FindPlaceholders(string text)
    {
        var list = new List<Placeholder>();
        if (string.IsNullOrEmpty(text)) return list;
        int i = 0;
        while (i < text.Length - 1)
        {
            if (text[i] != '{' || text[i + 1] != '{') { i++; continue; }
            // run of '{' — the placeholder opens at the last two of the run
            int run = i;
            while (run < text.Length && text[run] == '{') run++;
            int start = run - 2;
            int nameStart = run;
            int j = nameStart;
            while (j < text.Length && text[j] != '{' && text[j] != '}') j++;
            if (j < text.Length - 1 && text[j] == '}' && text[j + 1] == '}' && j > nameStart)
            {
                list.Add(new Placeholder(text[nameStart..j], start, j + 2 - start));
                i = j + 2;
            }
            else
            {
                // not a placeholder here: restart at a '{' that interrupted the name, else continue after j
                i = j < text.Length && text[j] == '{' ? j : j + 1;
            }
        }
        return list;
    }

    /// <summary>
    /// Replaces each placeholder with encode(variable). Unresolved names add a problem and keep the placeholder text.
    /// encode returning null = the caller already added a problem; the placeholder text is kept.
    /// </summary>
    public string Substitute(string template, Func<ResolvedVariable, string?> encode, ProblemPart part, List<Problem> problems, string? detail = null)
        => SubstituteAt(template, (v, _, _) => encode(v), part, problems, detail);

    /// <summary>Like <see cref="Substitute"/>, but the encoder also gets the placeholder and the output so far (position-aware callers).</summary>
    internal string SubstituteAt(string template, Func<ResolvedVariable, Placeholder, System.Text.StringBuilder, string?> encode, ProblemPart part, List<Problem> problems, string? detail = null)
    {
        if (string.IsNullOrEmpty(template)) return template ?? "";
        var phs = FindPlaceholders(template);
        if (phs.Count == 0) return template;
        var sb = new System.Text.StringBuilder(template.Length + 32);
        int pos = 0;
        foreach (var ph in phs)
        {
            sb.Append(template, pos, ph.Start - pos);
            var before = problems.Count;
            var v = Resolve(ph.Name, problems, part);
            if (detail is not null)
                for (int k = before; k < problems.Count; k++) problems[k].Detail ??= detail;
            string? text = v is null ? null : encode(v, ph, sb);
            sb.Append(text ?? template.Substring(ph.Start, ph.Length));
            pos = ph.Start + ph.Length;
        }
        sb.Append(template, pos, template.Length - pos);
        return sb.ToString();
    }

    /// <summary>Names of every enabled variable marked Required, in any scope.</summary>
    internal IEnumerable<string> RequiredNames() =>
        _scopes.Data.Concat(_scopes.Environment).Concat(_scopes.Collection).Concat(_scopes.Global)
            .Where(v => v is not null && v.Enabled && v.Required).Select(v => v.Key).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Data-scope variables for one row per <see cref="ColumnMapping"/> rules (unmapped columns bind by name; Type/Empty/
    /// Required from a same-named declared variable in <paramref name="declared"/>, else from the cell kind). A null cell
    /// gives Value null. Cell values are never altered.
    /// </summary>
    public static List<Variable> DataVariables(DataRow row, IReadOnlyList<ColumnMapping> mapping, VariableScopes declared)
    {
        var list = new List<Variable>();
        var columns = row.Columns;
        // the result columns of a re-loaded export (_row, _status, ...) are not data and never feed a request
        int dataColumns = DataRow.IdentityColumnCount(columns);
        for (int i = 0; i < dataColumns; i++)
        {
            var col = columns[i];
            string? cell = i < row.Cells.Count ? row.Cells[i] : null;
            if (i >= row.Cells.Count) continue; // ragged short row: the variable is absent (row is blocked anyway)
            foreach (var b in BindingsFor(col, row.KindAt(i), mapping, declared))
                list.Add(new Variable(b.Variable, cell, b.Type) { Empty = b.Empty, Required = b.Required });
        }
        return list;
    }

    /// <summary>The effective bindings (variable name, type, empty policy, required) of one column.</summary>
    internal static List<ColumnMapping> BindingsFor(string column, CellKind kind, IReadOnlyList<ColumnMapping>? mapping, VariableScopes declared)
    {
        var explicitMaps = (mapping ?? []).Where(m => m is not null && string.Equals(m.Column, column, StringComparison.Ordinal)).ToList();
        if (explicitMaps.Count > 0)
            return explicitMaps.Where(m => !m.Ignore && !string.IsNullOrEmpty(m.Variable)).ToList();
        var decl = FindDeclared(declared, column);
        if (decl is not null)
            return [new ColumnMapping { Column = column, Variable = column, Type = decl.Type, Empty = decl.Empty, Required = decl.Required }];
        var type = kind switch
        {
            CellKind.Number => VarType.Number,
            CellKind.Boolean => VarType.Boolean,
            CellKind.Json => VarType.Json,
            _ => VarType.Text,
        };
        return [new ColumnMapping { Column = column, Variable = column, Type = type, Empty = EmptyPolicy.Block }];
    }

    static Variable? FindDeclared(VariableScopes declared, string name)
    {
        foreach (var scope in new[] { declared.Environment, declared.Collection, declared.Global })
        {
            var v = (scope ?? []).LastOrDefault(x => x is not null && x.Enabled && string.Equals(x.Key, name, StringComparison.Ordinal));
            if (v is not null) return v;
        }
        return null;
    }

    /// <summary>Scopes for a plan + row: Globals, Collection.Variables, Environment?.Variables, DataVariables(row).</summary>
    public static VariableScopes ScopesFor(RunPlan plan, DataRow? row)
    {
        var s = new VariableScopes
        {
            Global = plan.Globals ?? new(),
            Collection = plan.Collection?.Variables ?? new(),
            Environment = plan.Environment?.Variables ?? new(),
        };
        s.Data = row is null ? new() : DataVariables(row, plan.Mapping ?? new(), s);
        return s;
    }

    // ───────── internals ─────────

    static bool IsDynamicName(string name) => DynamicNames.Contains(name, StringComparer.Ordinal);

    string Generate(string name)
    {
        var now = _clock.UtcNow;
        if (now.Kind == DateTimeKind.Local) now = now.ToUniversalTime();
        return name switch
        {
            "$guid" => Guid.NewGuid().ToString("D"),
            "$timestamp" => new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            "$isoTimestamp" => now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            "$randomInt" => Random.Shared.Next(0, 1001).ToString(CultureInfo.InvariantCulture),
            _ => throw new InvalidOperationException(name),
        };
    }

    /// <summary>
    /// Highest-precedence scope that defines <paramref name="name"/> (enabled only). Two enabled definitions with
    /// different values in the same scope are ambiguous: refused rather than guessing which one wins.
    /// </summary>
    (Variable? Winner, VariableScope Scope, string? Ambiguity) Find(string name)
    {
        foreach (var (list, scope) in new[]
                 {
                     (_scopes.Data, VariableScope.Data), (_scopes.Environment, VariableScope.Environment),
                     (_scopes.Collection, VariableScope.Collection), (_scopes.Global, VariableScope.Global),
                 })
        {
            var hits = (list ?? []).Where(v => v is not null && v.Enabled && string.Equals(v.Key, name, StringComparison.Ordinal)).ToList();
            if (hits.Count == 0) continue;
            if (hits.Count > 1)
            {
                var first = hits[0];
                bool same = hits.All(h => h.Secret == first.Secret && string.Equals(h.Value, first.Value, StringComparison.Ordinal)
                                          && h.Type == first.Type && h.Empty == first.Empty);
                if (!same)
                    return (null, scope, $"{{{{{name}}}}} is defined more than once in the {scope.ToString().ToLowerInvariant()} scope with different values or settings.");
            }
            return (hits[0], scope, null);
        }
        return (null, VariableScope.Global, null);
    }

    static ResolvedVariable Make(string name, Variable v, VariableScope scope, string? value) => new()
    {
        Name = name, Value = value, Type = v.Type, Empty = v.Empty, Scope = scope, Secret = v.Secret, Required = v.Required,
    };

    void Report(List<Problem> problems, string key, Problem p)
    {
        if (_reported.Add(key + "|" + p.Part)) problems.Add(p);
    }
}
