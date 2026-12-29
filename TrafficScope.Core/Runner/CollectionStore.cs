using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: collections. Spec sections 1 and 5.

/// <summary>
/// Collections (DataDir/collections/&lt;id&gt;.json) and environments (DataDir/environments/&lt;id&gt;.json), indented
/// RunJson. Writes go through <see cref="AtomicFile"/> (temp + replace, .bak kept, but never one
/// with the plain text of a value that has become secret). Load/save errors are returned, never
/// swallowed, and a corrupt file is never silently replaced by defaults or by its .bak.
/// Secrets: on save, every Secret variable whose Value is not already a reference has its value moved to the secret
/// store under <see cref="SecretRefs.NameFor"/>(owner id, key) and Value replaced by the reference (the object passed in
/// is updated). If the store refuses, the save fails and nothing is written.
/// </summary>
/// <remarks>
/// Extra safety checks (a wrong value posted to production is the worst outcome):
/// a save is refused when two nodes share an id (a run could target the wrong request), when two secret variables share
/// a name (they would share one store entry, so one value would silently replace the other), or when the serialized
/// JSON would still contain a raw secret value. A load is refused when the file's id does not match its file name, when
/// the file was written by a newer schema version, or when two nodes share an id.
/// </remarks>
public sealed class CollectionStore
{
    readonly string _dataDir;
    readonly ISecretStore _secrets;

    /// <summary>Uses FavoritesStore.DataDir (TS_DATA_DIR in tests) and the system secret store.</summary>
    public CollectionStore() : this(FavoritesStore.DataDir, SystemSecretStore.Instance) { }
    public CollectionStore(string dataDir, ISecretStore secrets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        ArgumentNullException.ThrowIfNull(secrets);
        _dataDir = dataDir;
        _secrets = secrets;
    }

    public string DataDir => _dataDir;
    public string CollectionsDir => Path.Combine(_dataDir, "collections");
    public string EnvironmentsDir => Path.Combine(_dataDir, "environments");
    public ISecretStore Secrets => _secrets;

    /// <summary>Highest schema version this build understands.</summary>
    public const int SupportedSchemaVersion = 1;

    string CollectionPath(Guid id) => Path.Combine(CollectionsDir, id.ToString("D") + ".json");
    string EnvironmentPath(Guid id) => Path.Combine(EnvironmentsDir, id.ToString("D") + ".json");

    // ───────────────────────────── collections ─────────────────────────────

    /// <summary>Loads every collections/*.json; files that fail are listed in Errors (file name + reason).</summary>
    public LoadAllResult<RunCollection> LoadCollections() =>
        LoadAll(CollectionsDir, "collection", (id, path) => LoadFile<RunCollection>(path, "Collection", id, c => c.Id, c => c.SchemaVersion, ValidateLoaded));

    /// <summary>Error names the file, and says whether a .bak exists, when the file is missing or corrupt.</summary>
    public OpResult<RunCollection> LoadCollection(Guid id) =>
        LoadFile<RunCollection>(CollectionPath(id), "Collection", id, c => c.Id, c => c.SchemaVersion, ValidateLoaded);

    /// <summary>Moves raw secrets to the store, sets Updated = UtcNow, writes atomically.</summary>
    public OpResult SaveCollection(RunCollection collection)
    {
        if (collection is null) return OpResult.Fail("No collection was given.");
        if (collection.Id == Guid.Empty) return OpResult.Fail("The collection has no id.");
        if (ValidateLoaded(collection) is { } invalid) return OpResult.Fail($"Collection \"{collection.Name}\" was not saved: {invalid}");
        return Save(collection.Id, collection.Variables, CollectionPath(collection.Id), $"collection \"{collection.Name}\"",
            () => collection.Updated, u => collection.Updated = u, () => RunJson.Serialize(collection, indented: true));
    }

    /// <summary>Renames the file to &lt;id&gt;.json.deleted (recoverable). Secrets are left in the store.</summary>
    public OpResult DeleteCollection(Guid id) => Delete(CollectionPath(id), "Collection");

    // ───────────────────────────── environments ─────────────────────────────

    public LoadAllResult<RunEnvironment> LoadEnvironments() =>
        LoadAll(EnvironmentsDir, "environment", (id, path) => LoadFile<RunEnvironment>(path, "Environment", id, e => e.Id, e => e.SchemaVersion, ValidateLoaded));

    public OpResult<RunEnvironment> LoadEnvironment(Guid id) =>
        LoadFile<RunEnvironment>(EnvironmentPath(id), "Environment", id, e => e.Id, e => e.SchemaVersion, ValidateLoaded);

    public OpResult SaveEnvironment(RunEnvironment environment)
    {
        if (environment is null) return OpResult.Fail("No environment was given.");
        if (environment.Id == Guid.Empty) return OpResult.Fail("The environment has no id.");
        if (ValidateLoaded(environment) is { } invalid) return OpResult.Fail($"Environment \"{environment.Name}\" was not saved: {invalid}");
        return Save(environment.Id, environment.Variables, EnvironmentPath(environment.Id), $"environment \"{environment.Name}\"",
            () => environment.Updated, u => environment.Updated = u, () => RunJson.Serialize(environment, indented: true));
    }

    public OpResult DeleteEnvironment(Guid id) => Delete(EnvironmentPath(id), "Environment");

    // ───────────────────────────── secrets ─────────────────────────────

    /// <summary>Stores <paramref name="value"/> for a variable owned by a collection/environment, sets Secret=true and Value=reference.</summary>
    public OpResult SetSecret(Guid ownerId, Variable variable, string value)
    {
        if (variable is null) return OpResult.Fail("No variable was given.");
        if (ownerId == Guid.Empty) return OpResult.Fail("The owner has no id.");
        if (string.IsNullOrEmpty(variable.Key)) return OpResult.Fail("The variable has no name.");
        ArgumentNullException.ThrowIfNull(value);
        var name = SecretRefs.NameFor(ownerId, variable.Key);
        bool ok;
        try { ok = _secrets.Set(name, value); }
        catch (Exception ex) { return OpResult.Fail($"The secret store refused the value of \"{variable.Key}\": {ex.Message}"); }
        if (!ok) return OpResult.Fail($"The secret store refused the value of \"{variable.Key}\".");
        variable.Secret = true;
        variable.Value = SecretRefs.MakeRef(name);
        return OpResult.Success;
    }

    /// <summary>The real value: reference -> store lookup (null when missing); non-secret or raw in-memory secret -> Value.</summary>
    public string? ReadSecret(Variable variable)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (variable.IsSecretRef)
        {
            try { return _secrets.Get(SecretRefs.NameOf(variable.Value)!); }
            catch { return null; }
        }
        return variable.Value;
    }

    // ───────────────────────────── internals ─────────────────────────────

    static string? ValidateLoaded(RunCollection c)
    {
        if (c.Items is null || c.Variables is null) return "it is missing its items or variables.";
        var ids = new HashSet<Guid>();
        var dup = new List<string>();
        void Walk(List<CollectionNode> items)
        {
            foreach (var n in items)
            {
                if (n is null) { dup.Add("(an empty item)"); continue; }
                if (n.Id == Guid.Empty || !ids.Add(n.Id)) dup.Add($"\"{n.Name}\" ({n.Id})");
                if (n is CollectionFolder f && f.Items is not null) Walk(f.Items);
            }
        }
        Walk(c.Items);
        if (dup.Count > 0) return "these items have a missing or repeated id: " + string.Join(", ", dup) + ".";
        return ValidateVariables(c.Variables);
    }

    static string? ValidateLoaded(RunEnvironment e) =>
        e.Variables is null ? "it is missing its variables." : ValidateVariables(e.Variables);

    static string? ValidateVariables(List<Variable> vars)
    {
        // Two secret variables with the same name map to the same store entry: one value would replace the other.
        var dup = vars.Where(v => v is not null && v.Secret).GroupBy(v => v.Key, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (vars.Any(v => v is null)) return "a variable entry is empty.";
        if (dup.Count > 0) return "more than one secret variable is named " + string.Join(", ", dup.Select(d => $"\"{d}\"")) + ".";
        return null;
    }

    OpResult Save(Guid ownerId, List<Variable> variables, string path, string what,
        Func<DateTime> getUpdated, Action<DateTime> setUpdated, Func<string> serialize)
    {
        // 1. Store every raw secret first. Nothing on the object changes until all of them are stored.
        var moves = new List<(Variable Var, string Ref)>();
        foreach (var v in variables)
        {
            if (!v.Secret || v.IsSecretRef) continue;
            var name = SecretRefs.NameFor(ownerId, v.Key);
            bool ok;
            try { ok = _secrets.Set(name, v.Value ?? ""); }
            catch (Exception ex) { return OpResult.Fail($"The {what} was not saved: the secret store refused the value of \"{v.Key}\" ({ex.Message})."); }
            if (!ok) return OpResult.Fail($"The {what} was not saved: the secret store refused the value of \"{v.Key}\".");
            moves.Add((v, SecretRefs.MakeRef(name)));
        }
        var rawSecrets = moves.Select(m => m.Var.Value).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();
        var oldValues = moves.Select(m => m.Var.Value).ToList();
        foreach (var (v, r) in moves) v.Value = r;

        // 2. Serialize and check that no raw secret slipped into the file.
        var oldUpdated = getUpdated();
        setUpdated(DateTime.UtcNow);
        string json;
        try { json = serialize(); }
        catch (Exception ex)
        {
            setUpdated(oldUpdated);
            return OpResult.Fail($"The {what} could not be saved: {ex.Message}");
        }
        if (variables.Any(v => v.Secret && !v.IsSecretRef))
        {
            setUpdated(oldUpdated);
            return OpResult.Fail($"The {what} was not saved: a secret value would have been written to the file.");
        }
        foreach (var s in rawSecrets)
        {
            if (s.Length < 8) continue; // too short to search for without false alarms; it is a reference now anyway
            var escaped = RunJson.Serialize(s)[1..^1];
            if (json.Contains(s, StringComparison.Ordinal) || json.Contains(escaped, StringComparison.Ordinal))
            {
                // The value also appears elsewhere (e.g. pasted literally into a header); writing it would leak it.
                setUpdated(oldUpdated);
                for (int i = 0; i < moves.Count; i++) moves[i].Var.Value = oldValues[i];
                return OpResult.Fail($"The {what} was not saved: a secret value also appears as plain text elsewhere in it (for example in a header, URL, body or auth field). Replace it with the variable placeholder first.");
            }
        }

        // 3. Write atomically.
        OpResult written;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            written = AtomicFile.WriteAllText(path, json, keepOld: moves.Count == 0 && HasTheseSecrets(path, variables));
        }
        catch (Exception ex) { written = OpResult.Fail(ex.Message); }
        if (!written.Ok)
        {
            setUpdated(oldUpdated);
            return OpResult.Fail($"The {what} could not be saved to {path}: {written.Error}");
        }
        return OpResult.Success;
    }

    /// <summary>
    /// Every secret of the new content is a reference in the file already. If not, a value has just become secret and the
    /// file on disk may still have it as plain text, so that file must not be kept as the backup.
    /// </summary>
    static bool HasTheseSecrets(string path, List<Variable> variables)
    {
        var refs = variables.Where(v => v.IsSecretRef).Select(v => v.Value!).ToList();
        return refs.Count == 0 || !File.Exists(path) || (AtomicFile.ReadAllText(path) is { Ok: true, Value: { } old } && refs.All(r => old.Contains(r, StringComparison.Ordinal)));
    }

    /// <summary>The file is there (it may still be unreadable).</summary>
    public bool HasCollection(Guid id) => File.Exists(CollectionPath(id));
    public bool HasEnvironment(Guid id) => File.Exists(EnvironmentPath(id));

    static OpResult<T> LoadFile<T>(string path, string kind, Guid expectedId, Func<T, Guid> idOf, Func<T, int> schemaOf, Func<T, string?> validate)
        where T : class
    {
        var bak = AtomicFile.BackupPath(path);
        string BakNote() => File.Exists(bak) ? $" A backup exists at {bak}; it was not used. Restore it yourself if it is correct." : " No backup file exists.";
        if (!File.Exists(path)) return OpResult<T>.Fail($"{kind} file {path} was not found.{BakNote()}");

        OpResult<string> read;
        try { read = AtomicFile.ReadAllText(path); }
        catch (Exception ex) { read = OpResult<string>.Fail(ex.Message); }
        if (!read.Ok || read.Value is null) return OpResult<T>.Fail($"{kind} file {path} could not be read: {read.Error}{BakNote()}");

        T? value;
        try { value = JsonSerializer.Deserialize(read.Value, RunJson.Info<T>()); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return OpResult<T>.Fail($"{kind} file {path} is corrupt: {ex.Message}{BakNote()}");
        }
        if (value is null) return OpResult<T>.Fail($"{kind} file {path} is corrupt: it contains null.{BakNote()}");
        if (schemaOf(value) > SupportedSchemaVersion)
            return OpResult<T>.Fail($"{kind} file {path} was written by a newer version of the app (schema {schemaOf(value)}); update the app to open it.");
        if (idOf(value) != expectedId)
            return OpResult<T>.Fail($"{kind} file {path} contains id {idOf(value)}, which does not match its file name; it was not loaded.");
        if (validate(value) is { } invalid) return OpResult<T>.Fail($"{kind} file {path} is not valid: {invalid}");
        return OpResult<T>.Success(value);
    }

    static LoadAllResult<T> LoadAll<T>(string dir, string kind, Func<Guid, string, OpResult<T>> load)
    {
        var result = new LoadAllResult<T>();
        if (!Directory.Exists(dir)) return result;
        string[] files;
        try { files = Directory.GetFiles(dir); }
        catch (Exception ex) { result.Errors.Add($"The {kind} folder {dir} could not be listed: {ex.Message}"); return result; }
        foreach (var path in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var file = Path.GetFileName(path);
            if (!file.EndsWith(".json", StringComparison.Ordinal)) continue; // .bak, .deleted, temp files
            if (!Guid.TryParseExact(file[..^5], "D", out var id))
            {
                result.Errors.Add($"{file}: not a {kind} file name (expected <id>.json); it was not loaded.");
                continue;
            }
            var r = load(id, path);
            if (r.Ok && r.Value is not null) result.Items.Add(r.Value);
            else result.Errors.Add($"{file}: {r.Error}");
        }
        return result;
    }

    static OpResult Delete(string path, string kind)
    {
        try
        {
            if (!File.Exists(path)) return OpResult.Fail($"{kind} file {path} was not found.");
            var target = path + ".deleted";
            if (File.Exists(target))
            {
                // keep the earlier deleted copy too
                var older = $"{target}.{SideFile.Stamp()}";
                File.Move(target, older);
            }
            File.Move(path, target);
            return OpResult.Success;
        }
        catch (Exception ex)
        {
            return OpResult.Fail($"{kind} file {path} could not be deleted: {ex.Message}");
        }
    }
}
