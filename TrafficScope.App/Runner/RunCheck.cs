using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

public enum CheckGroup { Ready, Blocked, Duplicate, SentBefore }

/// <summary>A row that will not be sent, and why.</summary>
public sealed record CheckRowVm(int Row, string Value, CheckGroup Group, string Reason, bool IsUnclear = false)
{
    /// <summary><see cref="IsUnclear"/>: an earlier run sent the row and never learned the result.</summary>
    public string GroupText => IsUnclear ? "Unknown" : Group switch { CheckGroup.Blocked => "Blocked", CheckGroup.Duplicate => "Duplicate", CheckGroup.SentBefore => "Sent before", _ => "Ready" };
    public bool IsBlocked => Group == CheckGroup.Blocked;
    public bool IsDuplicate => Group == CheckGroup.Duplicate;
    public bool IsSentBefore => Group == CheckGroup.SentBefore && !IsUnclear;
    public string FullText => $"Row {Row}, {GroupText}, {Reason}";
}

/// <summary>
/// The check of every row before a run, made by <see cref="Preflight"/> and <see cref="RunEngine.CheckGate"/>; nothing
/// is sent. Holds the plan that was checked: exactly this plan is started, so what the user saw is what runs.
/// </summary>
public sealed class RunCheck
{
    /// <summary>What a run sends: the blocked rows are left out, each with its reason.</summary>
    public required RunPlan Plan { get; init; }
    /// <summary>The same plan with every row in it (for the dry run, which lists the blocked rows with their reasons).</summary>
    public required RunPlan FullPlan { get; init; }
    public required PreflightReport Report { get; init; }
    public required IReadOnlyList<CheckRowVm> LeftOut { get; init; }
    /// <summary>Everything that stops the run, except the text the user has to type.</summary>
    public required IReadOnlyList<string> Errors { get; init; }
    /// <summary>What was found per data column, for the column table.</summary>
    public required IReadOnlyDictionary<string, string> ColumnNotes { get; init; }
    public required IReadOnlySet<string> ColumnsWithErrors { get; init; }
    /// <summary>Scheme, host and port of the first row to send.</summary>
    public required string Address { get; init; }
    /// <summary>Body fields with the name of a column, offered when every row would send the same request.</summary>
    public required IReadOnlyList<string> UsableFields { get; init; }

    public int Ready => Report.ReadyCount;
    public int Unclear => LeftOut.Count(r => r.IsUnclear);
    public int Count(CheckGroup g) => g == CheckGroup.Ready ? Ready : LeftOut.Count(r => r.Group == g);

    /// <summary>Slow for a large file: call off the UI thread.</summary>
    public static RunCheck Run(RunnerHost host, RunPlan full, IReadOnlyList<RunEnvironment> environments, string valueColumn)
    {
        var preflight = new Preflight(host.Preparer, host.Services.Ledger);
        var all = preflight.Check(full, keepRequests: false);

        var plan = full;
        var report = all;
        var blocked = all.Rows.Where(r => r.Status == RowCheckStatus.Blocked).ToList();
        if (blocked.Count > 0)
        {
            var wanted = full.RowsIncluded?.ToHashSet();   // a re-run stays with its own rows
            plan = With(full, all.Rows.Where(r => r.Status != RowCheckStatus.Blocked && wanted?.Contains(r.Row) != false).Select(r => r.Row).ToList(),
                blocked.ToDictionary(r => r.Row, r => "Blocked: " + PlainText.Join(r.Reasons)));
            report = preflight.Check(plan, keepRequests: false);
        }

        // Everything but the typed text: judged on a throw-away copy, so the plan that runs never holds a text nobody typed.
        var probe = With(plan, plan.RowsIncluded, plan.ExcludedReasons);
        probe.ConfirmationText = report.ExpectedConfirmation;
        var errors = RunEngine.CheckGate(probe, report).Errors.Distinct().ToList();
        if (report.ReadyCount != all.ReadyCount) errors.Add("The rows changed while they were being checked. Check them again.");
        if (!report.IsProduction && ProductionOwner(report.Host, environments) is { } owner)
            errors.Add($"{report.Host} is a production host of the environment \"{owner.Name}\". Pick that environment, so the production checks apply.");

        var address = "";
        if (report.Rows.FirstOrDefault(r => r.Status == RowCheckStatus.Ready) is { } first && plan.DataFile.Row(first.Row) is { } row
            && host.Preparer.PrepareRow(plan, row).Uri is { } uri) address = RunAddress.OriginOf(uri);

        var (notes, bad) = Columns(full, all);
        var rows = full.RowsIncluded?.ToHashSet();
        return new RunCheck
        {
            Plan = plan, FullPlan = full, Report = report, Errors = errors, Address = address, UsableFields = all.EveryRowSendsTheSame ? FieldsFor(full.Request, full.DataFile).Variables.Select(v => v.Key).ToList() : [], ColumnNotes = notes, ColumnsWithErrors = bad,
            LeftOut = all.Rows.Where(r => r.Status != RowCheckStatus.Ready && rows?.Contains(r.Row) != false).Select(r => new CheckRowVm(r.Row,
                full.DataFile.Row(r.Row) is { } d && d.TryGet(valueColumn, out var v) ? RunRowsVm.Short(v) : "",
                r.Status == RowCheckStatus.Blocked ? CheckGroup.Blocked : r.LedgerMatch is not null ? CheckGroup.SentBefore : CheckGroup.Duplicate,
                Sentence(PlainText.Join(r.Reasons)), r is { Status: RowCheckStatus.Skipped, LedgerMatch.Outcome: Outcome.Unknown or Outcome.Sending })).ToList(),
        };
    }

    /// <summary>The body of the request with the fields that have a column of the same name as variables.</summary>
    public static (string Body, IReadOnlyList<Variable> Variables) FieldsFor(RequestItem? request, DataFile file) => request?.Body is { Mode: BodyMode.Raw } body
        ? FlowToRequest.FieldsAsVariables(body.Raw, file.Columns.Take(DataRow.IdentityColumnCount(file.Columns)).ToHashSet(StringComparer.Ordinal)) : ("", []);

    /// <summary>The environment that names this server as one of its production hosts.</summary>
    public static RunEnvironment? ProductionOwner(string? host, IReadOnlyList<RunEnvironment> environments) => host is null ? null
        : environments.FirstOrDefault(e => e.ProductionHosts.Any(p => HostName.Same(p, host)));

    static string Sentence(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    static RunPlan With(RunPlan p, List<int>? included, Dictionary<int, string> reasons) => new()
    {
        Collection = p.Collection, RequestId = p.RequestId, Environment = p.Environment, Globals = p.Globals, DataFile = p.DataFile, Mapping = p.Mapping,
        RowsIncluded = included, ExcludedReasons = reasons, IncludeAlreadySent = p.IncludeAlreadySent, SuccessRule = p.SuccessRule, DelayMs = p.DelayMs,
        StopAfterConsecutiveFailures = p.StopAfterConsecutiveFailures, StopOnAuthFailure = p.StopOnAuthFailure, TestFirstRows = p.TestFirstRows,
        SendOptions = p.SendOptions, BusinessKeyColumns = p.BusinessKeyColumns, AcknowledgeUnsupportedScripts = p.AcknowledgeUnsupportedScripts, RowOverrides = p.RowOverrides, EarlierRowEdits = p.EarlierRowEdits, ParentRunId = p.ParentRunId,
    };

    static (Dictionary<string, string>, HashSet<string>) Columns(RunPlan plan, PreflightReport report)
    {
        var byVariable = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in plan.DataFile.Columns) byVariable[c] = c;
        foreach (var m in plan.Mapping) if (m.Ignore) byVariable.Remove(m.Column);
        foreach (var m in plan.Mapping) if (!m.Ignore) byVariable[m.Variable] = m.Column;
        var blocked = new Dictionary<string, (int Rows, string First)>(StringComparer.Ordinal);
        var notes = new Dictionary<string, (IssueSeverity Severity, int Rows, string Code)>(StringComparer.Ordinal);
        foreach (var r in report.Rows)
        {
            if (r.Status == RowCheckStatus.Blocked)
                foreach (var p in r.Problems.Select(p => (Column: p.Variable is { } v ? byVariable.GetValueOrDefault(v) : p.Detail, p)).Where(x => x.Column is not null).DistinctBy(x => x.Column))
                    blocked[p.Column!] = blocked.TryGetValue(p.Column!, out var b) ? (b.Rows + 1, b.First) : (1, Problem(p.p));
            foreach (var i in r.Issues.Where(i => i.Column is not null && i.Severity != IssueSeverity.Error).DistinctBy(i => (i.Column, i.Code)))
                if (!notes.TryGetValue(i.Column!, out var n) || i.Severity > n.Severity) notes[i.Column!] = (i.Severity, 1, i.Code);
                else if (n.Code == i.Code) notes[i.Column!] = (n.Severity, n.Rows + 1, n.Code);
        }
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (c, n) in notes) text[c] = $"{RowsText(n.Rows)}: {Note(n.Code)}";
        foreach (var (c, b) in blocked) text[c] = $"{RowsText(b.Rows)} blocked: {b.First}";
        return (text, blocked.Keys.Where(plan.DataFile.Columns.Contains).ToHashSet(StringComparer.Ordinal));
    }

    static string Problem(Problem p) => p.Code switch
    {
        ProblemCode.BareTextValue => "used without quotes, so choose Number, True or false, or JSON as the type",
        ProblemCode.EmptyValueBlocked or ProblemCode.RequiredMissing => "empty",
        ProblemCode.TypeMismatch => "the value does not fit the type",
        ProblemCode.HeaderInvalidCharacter => "a character that cannot be sent in a header",
        ProblemCode.HostFromDataColumn => "the server address may not come from the data file",
        _ => "see the list below",
    };

    static string Note(string code) => code switch
    {
        "whitespace" => "spaces at the start or end, sent as they are",
        "nbsp" => "a non-breaking space, sent as it is",
        "long-number" => "more than 15 digits, kept exactly",
        "leading-zero" => "a leading zero in a number",
        "formula-prefix" => "starts like a formula, sent as text",
        "ambiguous-date" => "day and month could be mixed up, sent as written",
        "excel-scientific" => "scientific notation, digits may be lost",
        _ => "check the values",
    };

    /// <summary>What a run was fed with, for the user.</summary>
    public static string DataName(string fileName) => fileName == SendOnce.FileName ? "sent once, no file" : fileName;

    public static string RowsText(int n) => n == 1 ? "1 row" : $"{n:N0} rows";
}
