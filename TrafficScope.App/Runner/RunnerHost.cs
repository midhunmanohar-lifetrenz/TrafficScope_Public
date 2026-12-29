using TrafficScope.Core;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>
/// The one place that creates the Runner's stores and services. Every page works on this object, so a test replaces
/// <see cref="Create"/> (own data folder, in-memory secrets, a fake sender) and nothing reaches the real ones.
/// </summary>
public sealed class RunnerHost
{
    /// <summary>Test seam. The default uses the app's data folder and the system secret store.</summary>
    public static Func<RunnerHost> Create { get; set; } = () => new RunnerHost(FavoritesStore.DataDir, SystemSecretStore.Instance);

    public RunnerHost(string dataDir, ISecretStore secrets, IRequestSender? sender = null, IClock? clock = null)
    {
        secrets = _cache = new SecretCache(secrets);   // one cache for all pages, so a new value counts everywhere at once
        Collections = new CollectionStore(dataDir, secrets);
        Services = new RunnerServices
        {
            Sender = sender ?? new HttpSender(),
            Secrets = secrets,
            Clock = clock ?? SystemClock.Instance,
            Store = new RunStore(dataDir),
            Ledger = RunLedger.ForDataDir(dataDir),
        };
        Preparer = new RequestPreparer(secrets, Services.Clock);
    }

    readonly SecretCache _cache;
    /// <summary>The files are read again, so the secrets are too.</summary>
    public void ReadSecretsAgain() => _cache.Clear();

    public CollectionStore Collections { get; }
    /// <summary>What the run engine needs (used by the Runner and Run history pages).</summary>
    public RunnerServices Services { get; }
    public RunStore Runs => Services.Store;
    /// <summary>The single render function; previews use it too.</summary>
    public RequestPreparer Preparer { get; }
}

/// <summary>
/// The collections and environments as they are on disk, shared by all Runner pages. The objects handed out are never
/// changed in place: a change is made on a copy, the copy is saved, and only a saved copy replaces the old object, so
/// the screen can never show something that is not stored. File and secret-store work runs off the UI thread, one
/// operation at a time; the lists and <see cref="Changed"/> belong to the UI thread.
/// </summary>
public sealed class RunnerLibrary(RunnerHost host)
{
    readonly SemaphoreSlim _gate = new(1, 1);
    Task? _loading;

    public RunnerHost Host { get; } = host;
    public List<RunCollection> Collections { get; private set; } = new();
    public List<RunEnvironment> Environments { get; private set; } = new();
    /// <summary>Files that could not be read. They are left alone on disk.</summary>
    public List<string> LoadErrors { get; private set; } = new();
    public bool Loaded { get; private set; }
    /// <summary>The environment picked on the Collections page; the Runner page starts with it. Not remembered between sessions, so production is never preselected.</summary>
    public Guid? SelectedEnvironmentId { get; set; }
    public RunEnvironment? SelectedEnvironment => Environments.FirstOrDefault(e => e.Id == SelectedEnvironmentId);
    public event Action? Changed;

    public RunCollection? Collection(Guid id) => Collections.FirstOrDefault(c => c.Id == id);

    public Task EnsureLoadedAsync() => Loaded ? Task.CompletedTask : _loading ??= ReloadAsync();

    public async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var (c, e) = await Task.Run(() => (Host.Collections.LoadCollections(), Host.Collections.LoadEnvironments()));
            Collections = c.Items.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            Environments = e.Items.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            LoadErrors = c.Errors.Concat(e.Errors).ToList();
            Host.ReadSecretsAgain();
            Loaded = true;
        }
        finally { _loading = null; _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>The collection with unsaved edits on the Collections page, if any. Set by the pages.</summary>
    public Func<Guid?> UnsavedCollection { get; set; } = () => null;
    /// <summary>A collection was read again because another window changed it.</summary>
    public event Action<Guid>? Reread;

    /// <summary>
    /// Asked before a check and before every send: are the collection and the environments on disk still the ones known here?
    /// When another Tapline window changed them, they are taken over and <see cref="DiskCheck.Changed"/> is true: what was
    /// checked before does not count any more. <see cref="DiskCheck.Problem"/> says why nothing may be sent at all: a file
    /// is gone or cannot be read, or taking it over would lose unsaved edits.
    /// </summary>
    public async Task<DiskCheck> CheckDiskAsync(Guid collectionId, Guid? environmentId)
    {
        Guid? changed;
        await _gate.WaitAsync();
        try
        {
            var known = Collection(collectionId);
            var (environments, picked) = (Environments, environmentId is { } id ? Environments.FirstOrDefault(e => e.Id == id) : null);
            if (known is null || (environmentId is not null && picked is null)) return new(false, null);   // deleted here: the callers know that already
            var store = Host.Collections;
            var (collection, fresh, problem) = await Task.Run(Read);
            (RunCollection?, List<RunEnvironment>?, string?) Read()
            {
                if (!store.HasCollection(known.Id)) return (null, null, Gone("collection", known.Name));
                var c = store.LoadCollection(known.Id);
                if (!c.Ok || c.Value is null) return (null, null, Unreadable("collection", known.Name, c.Error));
                if (picked is not null)
                {
                    if (!store.HasEnvironment(picked.Id)) return (null, null, Gone("environment", picked.Name));
                    var e = store.LoadEnvironment(picked.Id);
                    if (!e.Ok || e.Value is null) return (null, null, Unreadable("environment", picked.Name, e.Error));
                }
                // The other environments count too: one of them may name this server as a production host now. One that
                // cannot be read at the moment stays as it is known.
                var all = store.LoadEnvironments().Items;
                all.AddRange(environments.Where(e => all.All(x => x.Id != e.Id) && store.HasEnvironment(e.Id)));
                all = all.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
                var same = all.Count == environments.Count && all.All(e => environments.FirstOrDefault(x => x.Id == e.Id) is { } old && Same(old, e));
                return (Same(known, c.Value) ? null : c.Value, same ? null : all, null);
            }
            if (problem is not null) return new(false, problem);
            if (collection is null && fresh is null) return new(false, null);
            if (collection is not null && UnsavedCollection() == collection.Id)   // taking it over would let the edits replace the other window's change unseen
                return new(false, $"The collection \"{collection.Name}\" was changed in another Tapline window, and there are unsaved changes in it on the Collections page. Copy what you still need and discard them there, then try again.");
            if (collection is not null) Collections = Collections.Where(c => c.Id != collection.Id).Append(collection).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (fresh is not null) Environments = fresh;
            Host.ReadSecretsAgain();
            changed = collection?.Id;
        }
        catch (Exception ex) { return new(false, "The saved request and environment could not be read again: " + ex.Message); }
        finally { _gate.Release(); }
        if (changed is { } c2) Reread?.Invoke(c2);
        Changed?.Invoke();
        return new(true, null);

        static bool Same<T>(T known, T disk) => RunJson.Serialize(RunJson.Clone(known)) == RunJson.Serialize(disk);
        static string Gone(string what, string name) => $"The {what} \"{name}\" is no longer on this computer. It may have been deleted in another Tapline window. Open the Collections page, press Reload and look at it there.";
        static string Unreadable(string what, string name, string? error) => $"The {what} \"{name}\" cannot be read any more, so nothing is sent: {error} Open the Collections page and press Reload.";
    }

    /// <summary>
    /// Changes a collection: reads it again, checks nobody else changed it, applies <paramref name="change"/> to that
    /// copy and saves it. <paramref name="change"/> runs off the UI thread and returns an error text to stop, or null.
    /// </summary>
    public Task<OpResult<RunCollection>> ChangeCollectionAsync(Guid id, Func<RunCollection, string?> change) =>
        SaveAsync(() =>
        {
            var known = Collection(id);
            return () =>
            {
                var disk = Host.Collections.LoadCollection(id);
                if (!disk.Ok || disk.Value is null) return OpResult<RunCollection>.Fail(disk.Error ?? "The collection could not be read.");
                if (known is null || known.Updated != disk.Value.Updated)
                    return OpResult<RunCollection>.Fail($"\"{disk.Value.Name}\" was changed by another Tapline window. Reload and make your change again.");
                return Store(disk.Value, change);
            };
        });

    public Task<OpResult<RunCollection>> AddCollectionAsync(RunCollection collection, Func<RunCollection, string?>? change = null) =>
        SaveAsync(() => () => Store(collection, change));

    async Task<OpResult<RunCollection>> SaveAsync(Func<Func<OpResult<RunCollection>>> prepare)
    {
        await _gate.WaitAsync();
        OpResult<RunCollection> r;
        try
        {
            var work = prepare();
            r = await Task.Run(work);
            if (r is { Ok: true, Value: { } saved })
                Collections = Collections.Where(c => c.Id != saved.Id).Append(saved).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) { r = OpResult<RunCollection>.Fail("The collection was not saved: " + ex.Message); }
        finally { _gate.Release(); }
        if (r.Ok) Changed?.Invoke();
        return r;
    }

    OpResult<RunCollection> Store(RunCollection copy, Func<RunCollection, string?>? change)
    {
        if (change?.Invoke(copy) is { } stop) return OpResult<RunCollection>.Fail(stop);
        if (SecretMover.MatchNames(Host.Collections, copy.Id, copy.Variables) is { } lost) return OpResult<RunCollection>.Fail(lost);
        var saved = Host.Collections.SaveCollection(copy);
        return saved.Ok ? OpResult<RunCollection>.Success(copy) : OpResult<RunCollection>.Fail(saved.Error ?? "The collection was not saved.");
    }

    public async Task<OpResult> DeleteCollectionAsync(Guid id)
    {
        await _gate.WaitAsync();
        OpResult r;
        try
        {
            r = await Task.Run(() => Host.Collections.DeleteCollection(id));
            if (r.Ok) Collections = Collections.Where(c => c.Id != id).ToList();
        }
        finally { _gate.Release(); }
        if (r.Ok) Changed?.Invoke();
        return r;
    }

    /// <summary>Saves a new or changed environment (a copy the caller no longer touches). <paramref name="knownUpdated"/> is null for a new one.</summary>
    public async Task<OpResult<RunEnvironment>> SaveEnvironmentAsync(RunEnvironment copy, DateTime? knownUpdated)
    {
        await _gate.WaitAsync();
        OpResult<RunEnvironment> r;
        try
        {
            r = await Task.Run(() =>
            {
                if (knownUpdated is { } known)
                {
                    var disk = Host.Collections.LoadEnvironment(copy.Id);
                    if (!disk.Ok || disk.Value is null) return OpResult<RunEnvironment>.Fail(disk.Error ?? "The environment could not be read.");
                    if (disk.Value.Updated != known) return OpResult<RunEnvironment>.Fail($"\"{copy.Name}\" was changed by another Tapline window. Close this window and open it again.");
                }
                if (SecretMover.MatchNames(Host.Collections, copy.Id, copy.Variables) is { } lost) return OpResult<RunEnvironment>.Fail(lost);
                var saved = Host.Collections.SaveEnvironment(copy);
                return saved.Ok ? OpResult<RunEnvironment>.Success(copy) : OpResult<RunEnvironment>.Fail(saved.Error ?? "The environment was not saved.");
            });
            if (r.Ok) Environments = Environments.Where(e => e.Id != copy.Id).Append(copy).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) { r = OpResult<RunEnvironment>.Fail("The environment was not saved: " + ex.Message); }
        finally { _gate.Release(); }
        if (r.Ok) Changed?.Invoke();
        return r;
    }

    public async Task<OpResult> DeleteEnvironmentAsync(Guid id)
    {
        await _gate.WaitAsync();
        OpResult r;
        try
        {
            r = await Task.Run(() => Host.Collections.DeleteEnvironment(id));
            if (r.Ok) Environments = Environments.Where(e => e.Id != id).ToList();
        }
        finally { _gate.Release(); }
        if (r.Ok) Changed?.Invoke();
        return r;
    }
}

/// <param name="Changed">Another window changed something, and it was read again.</param>
/// <param name="Problem">Why nothing may be sent, else null.</param>
public sealed record DiskCheck(bool Changed, string? Problem)
{
    public const string ChangedText = "The request or the environment was changed in another Tapline window.";
}

/// <summary>Finds and changes nodes of a collection copy.</summary>
public static class CollectionEdits
{
    /// <summary>The list that holds a node (the collection's own list or a folder's), and its position.</summary>
    public static (List<CollectionNode> List, int Index)? Locate(RunCollection c, Guid nodeId)
    {
        var path = c.FolderPath(nodeId);
        if (path is null) return null;
        var list = path.Count == 0 ? c.Items : path[^1].Items;
        return (list, list.FindIndex(n => n.Id == nodeId));
    }

    public static string? Replace(RunCollection c, CollectionNode node)
    {
        if (Locate(c, node.Id) is not { } at) return "This item is no longer in the collection.";
        at.List[at.Index] = node;
        return null;
    }

    public static string? Remove(RunCollection c, Guid nodeId)
    {
        if (Locate(c, nodeId) is not { } at) return "This item is no longer in the collection.";
        at.List.RemoveAt(at.Index);
        return null;
    }

    /// <summary>Adds to the folder, or to the top level when <paramref name="folderId"/> is null.</summary>
    public static string? Add(RunCollection c, Guid? folderId, CollectionNode node)
    {
        if (folderId is not { } id) { c.Items.Add(node); return null; }
        if (c.FindNode(id) is not CollectionFolder f) return "The folder is no longer in the collection.";
        f.Items.Add(node);
        return null;
    }

    public static string? Duplicate(RunCollection c, Guid requestId, Guid newId)
    {
        if (Locate(c, requestId) is not { } at || at.List[at.Index] is not RequestItem r) return "This request is no longer in the collection.";
        var copy = RunJson.Clone(r);
        copy.Id = newId;
        copy.Name = r.Name + " copy";
        at.List.Insert(at.Index + 1, copy);
        return null;
    }
}
