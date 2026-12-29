using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>
/// The saved request and environment a run was started or opened with. When either is changed later, that run still has the
/// old values, so nothing more may be sent with them unseen: every send of a run asks <see cref="Changed"/> first.
/// </summary>
public sealed class SavedState(RunnerLibrary library, Guid collectionId, Guid requestId, Guid? environmentId, RunCollection? collection, RunEnvironment? environment, string host, bool isProduction)
{
    readonly string _before = Text(collection, requestId, environment);
    // both lists are replaced as a whole on every change, so one comparison per change is enough
    object? _collections, _environments;
    bool _changed;

    public bool Changed()
    {
        if (ReferenceEquals(_collections, library.Collections) && ReferenceEquals(_environments, library.Environments)) return _changed;
        (_collections, _environments) = (library.Collections, library.Environments);
        var e = environmentId is { } id ? library.Environments.FirstOrDefault(x => x.Id == id) : null;
        _changed = Text(library.Collection(collectionId), requestId, e) != _before
            || (!isProduction && RunCheck.ProductionOwner(host, library.Environments) is not null);
        return _changed;
    }

    /// <summary>Everything of the collection and environment that has a say in the request. Other requests of the collection do not count.</summary>
    static string Text(RunCollection? c, Guid requestId, RunEnvironment? e)
    {
        if (c?.FindRequest(requestId) is not { } request) return "";
        var part = new RunCollection
        {
            Id = c.Id, Variables = c.Variables, Auth = c.Auth, UnsupportedScripts = c.UnsupportedScripts, Updated = default,
            Items = [.. (c.FolderPath(requestId) ?? []).Select(f => new CollectionFolder { Id = f.Id, Auth = f.Auth, UnsupportedScripts = f.UnsupportedScripts }), request],
        };
        return RunJson.Serialize(part) + "\n" + (e is null ? "" : RunJson.Serialize(new RunEnvironment
            { Id = e.Id, Variables = e.Variables, IsProduction = e.IsProduction, ProductionHosts = e.ProductionHosts, Updated = default }));
    }
}
