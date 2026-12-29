using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>One {{name}} used by a request and where its value comes from.</summary>
public sealed class VariableUseVm
{
    public required string Name { get; init; }
    public required string Source { get; init; }
    /// <summary>Value as it would be used; masked for a secret.</summary>
    public string Value { get; init; } = "";
    public string Note { get; init; } = "";
    public bool HasValue => Value.Length > 0;
    public bool HasNote => Note.Length > 0;
    public string Display => "{{" + Name + "}}";
    public bool IsEnvironment { get; init; }
    public bool IsCollection { get; init; }
    public bool IsSecret { get; init; }
    public bool IsDynamic { get; init; }
    /// <summary>Not defined here: a data file column of this name has to supply it.</summary>
    public bool IsOpen { get; init; }
    public bool IsProblem { get; init; }
    public string FullText => $"{Display}, {Source}{(HasValue ? ", " + Value : "")}{(HasNote ? ". " + Note : "")}";
}

public sealed class AnalysisResult
{
    public List<VariableUseVm> Variables { get; } = new();
    public string Preview { get; set; } = "";
    /// <summary>Things that would block every row, whatever the data file says.</summary>
    public List<string> Problems { get; } = new();
}

/// <summary>
/// Reads a request the way a run would, without sending: placeholders are found and resolved by
/// <see cref="VariableResolver"/> and the preview is rendered by <see cref="RequestPreparer"/>. Reads the secret
/// store, so it runs off the UI thread. Secret values never leave this class unmasked.
/// </summary>
public static class RequestAnalysis
{
    public static AnalysisResult Run(RunnerHost host, RunCollection stored, RequestItem draft, RunEnvironment? env)
    {
        var result = new AnalysisResult();
        // the same steps as Save, on a private copy
        var c = RunJson.Clone(stored);
        var request = RunJson.Clone(draft);
        if (CollectionEdits.Replace(c, request) is not null) c.Items.Add(request);
        SecretMover.Move(c, [request.Auth], request.Headers, env?.Variables.Select(v => v.Key) ?? []);
        var scopes = new VariableScopes { Collection = c.Variables, Environment = env?.Variables ?? new() };

        var open = false;
        foreach (var name in Names(c, request))
        {
            var use = Describe(host, scopes, name);
            open |= use.IsOpen;
            result.Variables.Add(use);
        }

        var prepared = host.Preparer.Prepare(c, request, scopes);
        var safe = prepared.Redacted();
        result.Preview = RequestText.Of(safe);
        for (var i = 0; i < prepared.Problems.Count; i++)
        {
            var p = prepared.Problems[i];
            if (open && p.Code is ProblemCode.UnresolvedVariable or ProblemCode.LeftoverPlaceholder) continue;            // the data file supplies it
            if (open && p.Code is ProblemCode.RequiredMissing or ProblemCode.EmptyValueBlocked or ProblemCode.InvalidUrl or ProblemCode.InvalidJsonBody) continue;   // cannot be judged before the values are there
            var plain = PlainText.Of(safe.Problems[i]);
            if (!result.Problems.Contains(plain)) result.Problems.Add(plain);
        }
        return result;
    }

    /// <summary>Names in the parts that are sent, in reading order, each once.</summary>
    public static IEnumerable<string> Names(RunCollection c, RequestItem r)
    {
        var texts = new List<string?> { r.Url };
        foreach (var h in r.Headers.Where(h => h.Enabled)) { texts.Add(h.Key); texts.Add(h.Value); }
        if (c.EffectiveAuth(r.Id) is { } auth) texts.AddRange(auth.Values.Values);
        if (r.Body.Mode == BodyMode.Raw) texts.Add(r.Body.Raw);
        else if (r.Body.Mode is BodyMode.UrlEncoded or BodyMode.FormData) foreach (var f in r.Body.Fields.Where(f => f.Enabled)) { texts.Add(f.Key); texts.Add(f.Value); }
        return texts.Where(t => t is not null).SelectMany(t => VariableResolver.FindPlaceholders(t!)).Select(p => p.Name).Distinct(StringComparer.Ordinal);
    }

    static VariableUseVm Describe(RunnerHost host, VariableScopes scopes, string name)
    {
        var problems = new List<Problem>();
        var v = new VariableResolver(scopes, host.Services.Secrets, host.Services.Clock).Resolve(name, problems);
        if (v is null)
            return problems.FirstOrDefault()?.Code == ProblemCode.UnresolvedVariable
                ? new() { Name = name, Source = "Data file", IsOpen = true, Note = "Not set here. The data file needs a column with this name." }
                : new() { Name = name, Source = problems.FirstOrDefault()?.Code == ProblemCode.MissingSecret ? "No saved value" : "Cannot be used", IsProblem = true, Note = problems.FirstOrDefault()?.Message ?? "" };
        if (v.Scope == VariableScope.Dynamic) return new() { Name = name, Source = "New for each row", IsDynamic = true };
        if (v.IsEmpty && !v.Secret && v.Empty == EmptyPolicy.Block)
            return new() { Name = name, Source = "Data file", IsOpen = true, Note = "It has no value here. The data file needs a column with this name." };
        var env = v.Scope == VariableScope.Environment;
        var also = env && scopes.Collection.Any(x => x.Enabled && x.Key == name);
        var note = v.IsEmpty ? "It has no value yet." : also ? "The collection has this name too; the environment is used." : "";
        return new()
        {
            Name = name, Source = v.Secret ? env ? "Secret, environment" : "Secret, collection" : env ? "Environment" : "Collection",
            IsSecret = v.Secret, IsEnvironment = env && !v.Secret, IsCollection = !env && !v.Secret, IsProblem = false,
            Value = v.IsEmpty ? "" : v.Secret ? Redaction.Mask : v.Value!.Length > 200 ? v.Value[..200] + "…" : v.Value, Note = note,
        };
    }
}
