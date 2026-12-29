using System.Text.Json.Serialization;

namespace TrafficScope.Core.Runner;

// Collection and environment model (spec section 1). Kept close to Postman v2.1 so that
// import -> export -> import loses nothing we support. All values are text and are never
// reformatted (spec 0.1). Serialize with RunJson.Options.

[JsonConverter(typeof(JsonStringEnumConverter<BodyMode>))]
public enum BodyMode { None, Raw, UrlEncoded, FormData }

[JsonConverter(typeof(JsonStringEnumConverter<AuthType>))]
public enum AuthType { None, Inherit, Bearer, Basic, ApiKey, Unsupported }

/// <summary>How a variable is inserted in a bare (unquoted) JSON position (spec 3).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<VarType>))]
public enum VarType { Text, Number, Boolean, Json }

/// <summary>What an empty (or null) value does when rendered (spec 3).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EmptyPolicy>))]
public enum EmptyPolicy { Block, EmptyString, Null }

/// <summary>A header, query or form field. <see cref="Enabled"/>=false items are kept but never sent.</summary>
public sealed class KeyValueItem
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Optional Postman description, kept for round trip.</summary>
    public string? Description { get; set; }

    public KeyValueItem() { }
    public KeyValueItem(string key, string value, bool enabled = true) { Key = key; Value = value; Enabled = enabled; }
}

public sealed class RequestBody
{
    public BodyMode Mode { get; set; } = BodyMode.None;
    /// <summary>Raw body template (Mode=Raw). Kept byte-for-byte as text.</summary>
    public string? Raw { get; set; }
    /// <summary>Postman <c>options.raw.language</c>: "json", "xml", "text", "javascript", "html" or null.</summary>
    public string? Language { get; set; }
    /// <summary>Fields for UrlEncoded / FormData (text fields only).</summary>
    public List<KeyValueItem> Fields { get; set; } = new();
}

/// <summary>
/// Auth settings. Value keys (Postman names): Bearer: "token"; Basic: "username", "password";
/// ApiKey: "key", "value", "in" ("header" default, or "query"). Values are templates (may contain {{var}}).
/// </summary>
public sealed class AuthSpec
{
    public AuthType Type { get; set; } = AuthType.None;
    public Dictionary<string, string> Values { get; set; } = new();

    public const string Token = "token", Username = "username", Password = "password", Key = "key", Value = "value", In = "in";
    /// <summary>For <see cref="AuthType.Unsupported"/>: the original Postman auth type (oauth2, digest, awsv4…). The renderer refuses to send.</summary>
    public const string PostmanType = "postmanType";

    public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
}

/// <summary>
/// A variable (spec 1). Names are case-sensitive (ordinal). For a secret variable the stored
/// <see cref="Value"/> is a reference (<see cref="SecretRefs.Prefix"/>...) and the real value lives in
/// the secret store; an in-memory secret whose Value is not a reference is a raw value that
/// CollectionStore moves into the secret store on save. A null Value only occurs for data-row
/// variables built from a JSON <c>null</c> cell (treated as empty under <see cref="Empty"/>).
/// </summary>
public sealed class Variable
{
    public string Key { get; set; } = "";
    public string? Value { get; set; } = "";
    public bool Secret { get; set; }
    public bool Enabled { get; set; } = true;
    public VarType Type { get; set; } = VarType.Text;
    /// <summary>The variable must exist with a value for a row to be Ready.</summary>
    public bool Required { get; set; }
    public EmptyPolicy Empty { get; set; } = EmptyPolicy.Block;
    public string? Description { get; set; }

    public Variable() { }
    public Variable(string key, string? value, VarType type = VarType.Text) { Key = key; Value = value; Type = type; }

    [JsonIgnore] public bool IsSecretRef => Secret && SecretRefs.IsRef(Value);
}

/// <summary>Folder or request. JSON discriminator property "kind": "folder" | "request".</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(CollectionFolder), "folder")]
[JsonDerivedType(typeof(RequestItem), "request")]
public abstract class CollectionNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Pre-request/test scripts found on import (Postman <c>event[]</c>). Never run.</summary>
    public List<string> UnsupportedScripts { get; set; } = new();
}

public sealed class CollectionFolder : CollectionNode
{
    public List<CollectionNode> Items { get; set; } = new();
    /// <summary>Null or Inherit = inherit from the parent folder / collection.</summary>
    public AuthSpec? Auth { get; set; }
}

public sealed class RequestItem : CollectionNode
{
    public string Method { get; set; } = "GET";
    /// <summary>URL template, e.g. <c>{{baseUrl}}/items/{{code}}?q={{q}}</c>. Disabled query params are not part of it (see <see cref="DisabledQuery"/>).</summary>
    public string Url { get; set; } = "";
    /// <summary>Postman query items with <c>disabled: true</c>, kept for round trip only; never sent.</summary>
    public List<KeyValueItem> DisabledQuery { get; set; } = new();
    public List<KeyValueItem> Headers { get; set; } = new();
    public RequestBody Body { get; set; } = new();
    /// <summary>Null or Inherit = inherit folder -> collection.</summary>
    public AuthSpec? Auth { get; set; }
    public long? SourceFlowId { get; set; }
    public string? Notes { get; set; }
    public SuccessRule? SuccessRule { get; set; }
}

public sealed class RunCollection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Postman <c>info._postman_id</c> from import, reused on export. Null when created here.</summary>
    public string? PostmanId { get; set; }
    public List<Variable> Variables { get; set; } = new();
    public AuthSpec? Auth { get; set; }
    public List<CollectionNode> Items { get; set; } = new();
    /// <summary>Collection-level scripts found on import. Never run.</summary>
    public List<string> UnsupportedScripts { get; set; } = new();
    public DateTime Updated { get; set; } = DateTime.UtcNow;
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Every request in tree order (depth first).</summary>
    public IEnumerable<RequestItem> AllRequests() => Walk(Items).OfType<RequestItem>();

    public RequestItem? FindRequest(Guid id) => AllRequests().FirstOrDefault(r => r.Id == id);

    public CollectionNode? FindNode(Guid id) => Walk(Items).FirstOrDefault(n => n.Id == id);

    /// <summary>Folders containing the node, outermost first. Null when the node is not in this collection.</summary>
    public IReadOnlyList<CollectionFolder>? FolderPath(Guid nodeId)
    {
        var path = new List<CollectionFolder>();
        return Find(Items, nodeId, path) ? path : null;

        static bool Find(List<CollectionNode> items, Guid id, List<CollectionFolder> path)
        {
            foreach (var n in items)
            {
                if (n.Id == id) return true;
                if (n is CollectionFolder f)
                {
                    path.Add(f);
                    if (Find(f.Items, id, path)) return true;
                    path.RemoveAt(path.Count - 1);
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Auth that applies to a request: its own unless null/Inherit, else the innermost folder's
    /// unless null/Inherit, else the collection's. Returns null when nothing applies or the result is None.
    /// </summary>
    public AuthSpec? EffectiveAuth(Guid requestId)
    {
        var req = FindRequest(requestId);
        if (req is null) return null;
        AuthSpec? pick = Usable(req.Auth);
        if (pick is null)
        {
            var path = FolderPath(requestId) ?? [];
            for (int i = path.Count - 1; i >= 0 && pick is null; i--) pick = Usable(path[i].Auth);
        }
        pick ??= Usable(Auth);
        return pick is null || pick.Type == AuthType.None ? null : pick;

        static AuthSpec? Usable(AuthSpec? a) => a is null || a.Type == AuthType.Inherit ? null : a;
    }

    /// <summary>Scripts on the request, its folders and the collection (they are never run; spec 8).</summary>
    public IReadOnlyList<string> ScriptsAffecting(Guid requestId)
    {
        var list = new List<string>(UnsupportedScripts);
        foreach (var f in FolderPath(requestId) ?? []) list.AddRange(f.UnsupportedScripts);
        if (FindRequest(requestId) is { } r) list.AddRange(r.UnsupportedScripts);
        return list;
    }

    static IEnumerable<CollectionNode> Walk(List<CollectionNode> items)
    {
        foreach (var n in items)
        {
            yield return n;
            if (n is CollectionFolder f)
                foreach (var c in Walk(f.Items)) yield return c;
        }
    }
}

public sealed class RunEnvironment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public List<Variable> Variables { get; set; } = new();
    public bool IsProduction { get; set; }
    /// <summary>Hosts the user tagged as production (host only, no port; compared with <see cref="HostName.Same"/>).</summary>
    public List<string> ProductionHosts { get; set; } = new();
    public DateTime Updated { get; set; } = DateTime.UtcNow;
    public int SchemaVersion { get; set; } = 1;

    /// <summary>True when the environment is production or the host is one of its tagged production hosts.</summary>
    public bool IsProductionHost(string? host) =>
        IsProduction || (host is not null && ProductionHosts.Any(h => HostName.Same(h, host)));
}
