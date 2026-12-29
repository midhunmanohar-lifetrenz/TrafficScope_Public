using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TrafficScope.Core.Runner;

// Owner group: render. Spec sections 3 and 5.

/// <summary>Renders every row without sending and classifies it Ready / Blocked / Skipped.</summary>
public sealed class Preflight
{
    readonly RequestPreparer _preparer;
    readonly RunLedger? _ledger;

    /// <param name="ledger">Null = no ledger skip (dry run without history). The engine always passes the real ledger.</param>
    public Preflight(RequestPreparer preparer, RunLedger? ledger)
    {
        _preparer = preparer ?? throw new ArgumentNullException(nameof(preparer));
        _ledger = ledger;
    }

    /// <summary>
    /// PlanErrors: data file errors, request missing, no rows, unsupported scripts not acknowledged, mixed hosts among
    /// Ready rows, SuccessRuleEvaluator.Validate errors, business-key columns not in the file. Per row (in file order):
    /// Skipped when not in RowsIncluded ("excluded"), duplicate business key (or duplicate row hash when no key) of an
    /// earlier row in the file, or found in the ledger for host + template hash unless in IncludeAlreadySent
    /// ("sent OK on yyyy-MM-dd in run &lt;id&gt;"); Blocked when the request has Problems, the row has errors, or a cell check
    /// is an Error; else Ready. Warnings: cell warnings summary, same file hash + host in the ledger ("this file was sent
    /// to &lt;host&gt; before in run &lt;id&gt;"). Sets Host and IsProduction (Environment.IsProductionHost).
    /// </summary>
    public PreflightReport Check(RunPlan plan, bool keepRequests = true)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        var report = new PreflightReport { IsRerun = plan.ParentRunId is not null };
        var file = plan.DataFile ?? new DataFile();

        foreach (var e in file.Errors) report.PlanErrors.Add("Data file: " + e.Message);
        var request = plan.Request;
        if (request is null) report.PlanErrors.Add("The selected request was not found in the collection.");
        if (file.Rows.Count == 0 && file.Errors.Count == 0) report.PlanErrors.Add("The data file has no rows.");

        if (request is not null)
        {
            var scripts = plan.Collection.ScriptsAffecting(request.Id);
            if (scripts.Count > 0 && !plan.AcknowledgeUnsupportedScripts)
                report.PlanErrors.Add($"{(scripts.Count == 1 ? "1 Postman script applies" : $"{scripts.Count} Postman scripts apply")} to this request and will NOT be run. Review {(scripts.Count == 1 ? "it" : "them")} and acknowledge before running.");
        }

        try
        {
            foreach (var e in SuccessRuleEvaluator.Validate(plan.EffectiveRule())) report.PlanErrors.Add("Success rule: " + e);
        }
        catch (Exception ex)
        {
            report.PlanErrors.Add($"The success rule could not be validated: {ex.Message}");
        }

        var keyCols = (plan.BusinessKeyColumns ?? new()).ToList();
        int dataColumns = DataRow.IdentityColumnCount(file.Columns);
        var identityColumns = file.Columns.Take(dataColumns).ToList();
        var missingKeys = keyCols.Where(k => !identityColumns.Contains(k, StringComparer.Ordinal)).ToList();
        foreach (var k in missingKeys)
            report.PlanErrors.Add(file.Columns.Contains(k, StringComparer.Ordinal)
                ? $"Business-key column \"{k}\" is a result column of an exported results file, not data."
                : $"Business-key column \"{k}\" is not in the data file.");
        if (keyCols.Distinct(StringComparer.Ordinal).Count() != keyCols.Count) report.PlanErrors.Add("A business-key column is listed twice.");
        foreach (var m in plan.Mapping ?? new())
        {
            if (m is null) continue;
            if (!file.Columns.Contains(m.Column, StringComparer.Ordinal))
                report.PlanErrors.Add($"Mapped column \"{m.Column}\" is not in the data file.");
            if (!m.Ignore && string.IsNullOrEmpty(m.Variable))
                report.PlanErrors.Add($"Mapped column \"{m.Column}\" has no variable name.");
        }
        var rowNumbers = new HashSet<int>(file.Rows.Select(r => r.Number));
        HashSet<int>? included = plan.RowsIncluded is null ? null : new HashSet<int>(plan.RowsIncluded);
        if (included is not null)
            foreach (var n in plan.RowsIncluded!.Where(n => !rowNumbers.Contains(n)).Distinct())
                report.PlanErrors.Add($"Row {n} is selected but is not in the data file.");
        var includeAgain = new HashSet<int>(plan.IncludeAlreadySent ?? new());
        foreach (var n in includeAgain.Where(n => !rowNumbers.Contains(n)))
            report.Warnings.Add($"Row {n} is marked to send again but is not in the data file.");
        foreach (var n in (plan.RowOverrides ?? new()).Keys.Where(n => !rowNumbers.Contains(n)))
            report.Warnings.Add($"Row {n} has edits but is not in the data file.");

        // ledger
        List<LedgerEntry>? ledgerEntries = null;
        LedgerIndex? ledgerIndex = null;   // built once, on first use: one ledger scan per check, not one per row
        if (_ledger is not null)
        {
            try
            {
                var all = _ledger.ReadAll();
                foreach (var e in all.Errors)
                    report.PlanErrors.Add($"The sent-rows ledger has an unreadable entry, so rows sent before might not be detected: {e}");
                ledgerEntries = all.Items ?? new();
            }
            catch (Exception ex)
            {
                report.PlanErrors.Add($"The sent-rows ledger could not be read, so rows sent before cannot be detected: {ex.Message}");
            }
        }
        string? templateHash = request is null ? null : Hashing.TemplateHash(request);

        // cell checks with each column's effective type
        var declared = VariableResolver.ScopesFor(plan, null);
        var issuesByRow = new Dictionary<int, List<DataIssue>>();
        foreach (var row in file.Rows)
        {
            if (row.Columns.Count == 0 && file.Columns.Count > 0) row.Columns = file.Columns;
            issuesByRow[row.Number] = CellIssues(plan, file, row, declared);
        }

        if (request is not null && file.Rows.Count > 0) CheckColumnBindings(plan, request, identityColumns, declared, keyCols, report);

        var firstByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var firstByNfc = new Dictionary<string, (int Row, string Hash)>(StringComparer.Ordinal);
        var normalizationPairs = new List<(int First, int Other)>();
        var authorityByRow = new Dictionary<int, string>();
        bool keysUsable = keyCols.Count > 0 && missingKeys.Count == 0;
        foreach (var row in file.Rows)
        {
            var (rowHash, earlierHashes) = SendOnce.RowHashes(_preparer, plan, row);
            var rc = new RowCheck { Row = row.Number, RowHash = rowHash };
            rc.KeyHash = keysUsable ? row.KeyHash(keyCols) : null;
            var legacyKey = keysUsable ? row.LegacyKeyHash(keyCols) : null;
            var legacyRow = dataColumns == 0 ? rc.RowHash : row.LegacyRowHash();
            var nfcKey = legacyKey ?? legacyRow;
            if (firstByNfc.TryGetValue(nfcKey, out var nfcFirst) && nfcFirst.Hash != (rc.KeyHash ?? rc.RowHash))
                normalizationPairs.Add((nfcFirst.Row, row.Number));
            else if (!firstByNfc.ContainsKey(nfcKey)) firstByNfc[nfcKey] = (row.Number, rc.KeyHash ?? rc.RowHash);
            rc.Issues = issuesByRow.TryGetValue(row.Number, out var iss) ? iss : new();

            PreparedRequest? pr = null;
            if (request is not null)
            {
                pr = _preparer.PrepareRow(plan, row);
                rc.Problems = pr.Problems.ToList();
                rc.Host = pr.Host;
                rc.RequestHash = pr.CanSend ? pr.RequestHash : null;
                if (pr.Uri is { } u) authorityByRow[row.Number] = RunAddress.OriginOf(u);
            }
            if (keepRequests) rc.Request = pr;

            bool CouldBeSent() => pr is { CanSend: true } && !rc.Issues.Any(i => i.Severity == IssueSeverity.Error) && !(keysUsable && EmptyKeyBlockers(keyCols, row).Any());
            LedgerVerdict? Verdict() => ledgerEntries is null || rc.Host is null || templateHash is null ? null
                : (ledgerIndex ??= new LedgerIndex(ledgerEntries)).Classify(rc.Host, templateHash, rc.KeyHash, rc.RowHash, legacyKeyHash: legacyKey, legacyRowHash: legacyRow, earlierRowHashes: earlierHashes);

            var dupKey = rc.KeyHash ?? rc.RowHash;
            int? duplicateOf = firstByKey.TryGetValue(dupKey, out var firstRow) ? firstRow : null;
            if (duplicateOf is null) firstByKey[dupKey] = row.Number;

            if (included is not null && !included.Contains(row.Number))
            {
                rc.Status = RowCheckStatus.Skipped;
                rc.Reasons.Add(plan.ExcludedReasons is { } why && why.TryGetValue(row.Number, out var text) && !string.IsNullOrWhiteSpace(text) ? text : "excluded");
                // the other rows of the original run; a row that would be blocked proves nothing
                if (report.IsRerun && duplicateOf is null && CouldBeSent() && (EarlierResultBlocker(row) is null || Verdict() is not null)) rc.Send = SendOf(plan, row, pr!);
            }
            else if (duplicateOf is not null)
            {
                rc.Status = RowCheckStatus.Skipped;
                rc.Reasons.Add(keysUsable
                    ? $"duplicate key of row {duplicateOf} ({string.Join(", ", keyCols)})"
                    : $"duplicate of row {duplicateOf} (every value is the same)");
            }
            else
            {
                var verdict = Verdict();
                var match = verdict?.Entry;
                string date = match is null ? "" : match.At.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string sentText = verdict is null ? "" : verdict.Kind == LedgerVerdictKind.SentOk
                    ? $"sent OK on {date} in run {match!.RunId}"
                    : $"outcome unknown: sent on {date} in run {match!.RunId} (row {match.Row}) without a confirmed result; " +
                      "check the target system, then mark the row to send again only if it was not created";
                if (match is not null && !includeAgain.Contains(row.Number))
                {
                    rc.Status = RowCheckStatus.Skipped;
                    rc.LedgerMatch = match;
                    rc.Reasons.Add(sentText);
                    if (CouldBeSent()) rc.Send = SendOf(plan, row, pr!);
                }
                else
                {
                    if (match is not null) rc.Reasons.Add(sentText + " (sending again as requested)");
                    var blocked = new List<string>();
                    if (request is null) blocked.Add("the request was not found");
                    if (pr is not null)
                    {
                        foreach (var p in pr.Problems)
                            blocked.Add(Redaction.MaskSecrets(p.Message, pr.SecretValues));
                        if (pr.Problems.Count == 0 && !pr.CanSend) blocked.Add("the request cannot be sent (invalid URL)");
                    }
                    foreach (var i in rc.Issues.Where(i => i.Severity == IssueSeverity.Error))
                    {
                        blocked.Add(i.Message);
                        rc.Problems.Add(new Problem(ProblemCode.CellError, ProblemPart.Row, i.Message, detail: i.Column));
                    }
                    if (keysUsable)
                        foreach (var (msg, k) in EmptyKeyBlockers(keyCols, row))
                        {
                            blocked.Add(msg);
                            rc.Problems.Add(new Problem(ProblemCode.CellError, ProblemPart.Row, msg, detail: k));
                        }
                    if (match is null && EarlierResultBlocker(row) is { } earlier)
                    {
                        // A re-loaded results export whose row no longer matches the ledger (its data was edited): the
                        // earlier attempt may have created the record, so do not send it unless the user says so.
                        if (includeAgain.Contains(row.Number)) rc.Reasons.Add(earlier + " (sending again as requested)");
                        else
                        {
                            blocked.Add(earlier);
                            rc.Problems.Add(new Problem(ProblemCode.CellError, ProblemPart.Row, earlier, detail: "_status"));
                        }
                    }
                    if (blocked.Count > 0)
                    {
                        rc.Status = RowCheckStatus.Blocked;
                        rc.Reasons.AddRange(blocked.Distinct());
                    }
                    else
                    {
                        rc.Status = RowCheckStatus.Ready;
                        if (pr is not null) rc.Send = SendOf(plan, row, pr);
                    }
                }
            }
            report.Rows.Add(rc);
        }

        var ready = report.Rows.Where(r => r.Status == RowCheckStatus.Ready).ToList();
        // Exact duplicates are one request. Rows sent before and blocked rows do count, and without data columns nothing tells rows apart.
        if (report.UsesNoColumn) report.NoColumnUsedRows = dataColumns == 0 ? file.Rows.Count : report.Rows.Select(r => r.RowHash).Distinct(StringComparer.Ordinal).Count();
        JudgeSameRequests(report, null, (plan.EarlierRowEdits ?? new()).Where(e => rowNumbers.Contains(e.Key) && included?.Contains(e.Key) == false).ToDictionary());

        // single target host among Ready rows
        var authorities = ready.Select(r => authorityByRow.TryGetValue(r.Row, out var a) ? a : null)
            .Where(a => a is not null).Distinct().ToList();
        var hosts = ready.Select(r => r.Host).Where(h => h is not null).Distinct().ToList();
        if (hosts.Count > 1)
            report.PlanErrors.Add($"Rows go to different hosts ({string.Join(", ", hosts)}). A run may target only one host.");
        else if (authorities.Count > 1)
            report.PlanErrors.Add($"Rows go to different addresses ({string.Join(", ", authorities)}). A run may target only one scheme, host and port.");
        report.Host = hosts.Count == 1 ? hosts[0] : null;
        report.Origin = authorities.Count == 1 ? authorities[0] : null;
        report.IsProduction = plan.Environment?.IsProductionHost(report.Host) ?? false;

        // warnings
        int warnCount = report.Rows.Sum(r => r.Issues.Count(i => i.Severity == IssueSeverity.Warning));
        if (warnCount > 0)
            report.Warnings.Add($"{warnCount} cell warning{(warnCount == 1 ? "" : "s")} (spaces, non-breaking spaces, leading zeros…). Values are sent exactly as in the file.");
        foreach (var w in file.Warnings) report.Warnings.Add("Data file: " + w.Message);
        if (report.IsProduction && keyCols.Count == 0 && dataColumns > 0 && file.Rows.Count > 0)
            report.Warnings.Add("No business-key columns are set: a row counts as already sent only when every one of its values is identical to a sent row. " +
                                "If the data may be edited or re-exported, choose the column(s) that identify a record so a changed row is not posted twice.");
        foreach (var (a, b) in normalizationPairs)
            report.Warnings.Add($"Rows {a} and {b} differ only in Unicode normalization (the same letters written with different code points, e.g. \"é\" vs \"e\" + accent). They are sent as two separate rows, each exactly as in the file; check that the target treats them as different.");
        if (ledgerEntries is not null && report.Host is not null && file.Columns.Count > 0 && !string.IsNullOrEmpty(file.Sha256))
        {
            var earlier = ledgerEntries
                .Where(e => HostName.Same(e.Host, report.Host) && string.Equals(e.FileSha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.RunId).Distinct().ToList();
            if (earlier.Count > 0)
                report.Warnings.Add($"This file was sent to {report.Host} before in run {string.Join(", ", earlier)}.");
        }
        return report;
    }

    /// <summary>A method of its own, so that what is kept with the report does not hold the rendered request.</summary>
    RowSend SendOf(RunPlan plan, DataRow row, PreparedRequest pr) =>
        new(pr, plan.RowOverrides?.GetValueOrDefault(row.Number), edit => _preparer.PrepareRow(plan, row, SendOnce.FixedDynamic, edit));

    /// <summary>Cell checks of one row with each data column's effective type (result columns of a re-loaded export are not checked).</summary>
    internal static List<DataIssue> CellIssues(RunPlan plan, DataFile file, DataRow row, VariableScopes declared)
    {
        var list = new List<DataIssue>();
        int dataColumns = DataRow.IdentityColumnCount(file.Columns);
        for (int c = 0; c < dataColumns && c < row.Cells.Count; c++)
        {
            var bindings = VariableResolver.BindingsFor(file.Columns[c], row.KindAt(c), plan.Mapping, declared);
            // strictest type wins: a column bound as Text anywhere is checked as Text
            var type = bindings.Count == 0 || bindings.Any(b => b.Type == VarType.Text) ? VarType.Text : bindings[0].Type;
            list.AddRange(CellChecks.CheckCell(row.Cells[c], type, file.Columns[c], row.Number, row.Line));
        }
        return list;
    }

    static IEnumerable<(string Message, string Column)> EmptyKeyBlockers(IReadOnlyList<string> keyCols, DataRow row)
    {
        foreach (var k in keyCols)
            if (row.TryGet(k, out var kv) && string.IsNullOrEmpty(kv))
                yield return ($"business-key column \"{k}\" is empty", k);
    }

    /// <summary>For a row of a re-loaded results export: why its earlier result forbids a blind send, else null.</summary>
    internal static string? EarlierResultBlocker(DataRow row)
    {
        if (!row.HasResultColumns || !row.TryGet("_status", out var status) || status is null) return null;
        var st = status.Trim();
        if (st is "Success" or "AlreadyExists" or "Unknown" or "Sending")
            return $"this row's earlier result was {st} (column _status of the exported results file) and its data does not match a row in the sent-rows ledger any more; " +
                   "the record may already exist. Check the target system, then remove the row or mark it to send again";
        return null;
    }

    /// <summary>
    /// Row-level blockers that do not come from rendering (spec 2/3): cell-check errors (e.g. Excel scientific damage in a
    /// code column) and empty business-key columns. Used by the engine before a resend, so a row that preflight would
    /// block can never be sent by resending it. (The earlier result of a re-loaded export row is checked separately:
    /// a reason overrides it, as "send again" does in preflight.)
    /// </summary>
    public static List<string> RowBlockers(RunPlan plan, DataRow row)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(row);
        var file = plan.DataFile ?? new DataFile();
        if (row.Columns.Count == 0 && file.Columns.Count > 0) row.Columns = file.Columns;
        var declared = VariableResolver.ScopesFor(plan, null);
        var list = CellIssues(plan, file, row, declared).Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Message).ToList();
        var keyCols = (plan.BusinessKeyColumns ?? new()).ToList();
        int dataColumns = DataRow.IdentityColumnCount(file.Columns);
        if (keyCols.Count > 0)
        {
            foreach (var k in keyCols.Where(k => !file.Columns.Take(dataColumns).Contains(k, StringComparer.Ordinal)))
                list.Add($"business-key column \"{k}\" is not in the data file");
            list.AddRange(EmptyKeyBlockers(keyCols, row).Select(x => x.Message));
        }
        return list;
    }

    /// <summary>
    /// Data columns vs the request's placeholders (a column-name mismatch would otherwise silently send a collection
    /// default on every row): PlanError when a column matches a placeholder only after ignoring case/spaces; warnings
    /// for data columns the request does not use and for body/path placeholders that take their value from the
    /// collection or globals although a data file is in use. Notes when no column is used at all; <see cref="JudgeSameRequests"/> makes the
    /// PlanError of it.
    /// </summary>
    static void CheckColumnBindings(RunPlan plan, RequestItem request, IReadOnlyList<string> columns, VariableScopes declared,
        IReadOnlyList<string> keyCols, PreflightReport report)
    {
        var (all, rowLevel) = PlaceholderNames(plan, request);
        var bound = new HashSet<string>(StringComparer.Ordinal);
        var byColumn = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var c in columns)
        {
            var vars = VariableResolver.BindingsFor(c, CellKind.Text, plan.Mapping, declared).Select(b => b.Variable).ToList();
            byColumn[c] = vars;
            bound.UnionWith(vars);
        }
        static string Norm(string s) => s.Trim().ToLowerInvariant();
        var ignored = (plan.Mapping ?? new()).Where(m => m is { Ignore: true }).Select(m => m.Column).ToHashSet(StringComparer.Ordinal);
        foreach (var c in columns)
        {
            var vars = byColumn[c];
            if (vars.Any(all.Contains)) continue;
            if (vars.Count == 0 && ignored.Contains(c))
            {
                // the user's own choice; still say so when the request has a variable of that name and no other column fills it
                if (all.Contains(c) && !bound.Contains(c))
                    report.Warnings.Add($"Data column \"{c}\" is set to not used, although the request uses {{{{{c}}}}}{FallbackText(c, declared)}.");
                continue;
            }
            var near = all.Where(u => !bound.Contains(u) && !u.StartsWith('$') && (Norm(u) == Norm(c) || vars.Any(v => Norm(u) == Norm(v)))).ToList();
            if (near.Count > 0)
            {
                foreach (var u in near)
                    report.PlanErrors.Add($"Data column \"{c}\" does not match {{{{{u}}}}} in the request (names must match exactly, including case and spaces), " +
                                          $"so {{{{{u}}}}} would not take its value from the data file{FallbackText(u, declared)}. Rename the column or map it to {u}.");
            }
            else if (!keyCols.Contains(c, StringComparer.Ordinal))
                report.Warnings.Add($"Data column \"{c}\" is not used by the request.");
        }
        report.UsesNoColumn = !bound.Any(all.Contains);
        foreach (var u in rowLevel)
        {
            if (u.StartsWith('$') || bound.Contains(u)) continue;
            var scope = DeclaredScope(u, declared);
            if (scope is "collection" or "globals")
                report.Warnings.Add($"{{{{{u}}}}} is not a column of the data file: every row sends the same value from the {scope}.");
        }
    }

    const string OnlyGenerated = "only generated values (an ID, the time or a random number) would differ";

    /// <summary>
    /// Rows with different data that would send the same request (rows to send always have different data: equal rows are
    /// duplicates). PlanError and <see cref="PreflightReport.EveryRowSendsTheSame"/> when no column is used, or when the
    /// rows to send are all the same and nothing shows that the rows of the file or of the original run differ: rows sent
    /// before count too (<see cref="RowCheck.Send"/>), so a run that was accepted can be finished. Otherwise a warning
    /// with the row numbers, and one for rows that differ only in their headers. Replaces what an earlier call found.
    /// </summary>
    /// <param name="only">The rows a reopened run still has to send; null = every ready row.</param>
    /// <param name="lostEdits">Rows of this or the earlier run that had an edited body or headers, of which only the
    /// <see cref="RowOverride.Hash"/> is known. What such a row sends is not what the file says.</param>
    internal static void JudgeSameRequests(PreflightReport report, IReadOnlySet<int>? only, IReadOnlyDictionary<int, string> lostEdits)
    {
        foreach (var old in report.SameRequestTexts) { report.PlanErrors.Remove(old); report.Warnings.Remove(old); }
        report.SameRequestTexts.Clear();
        report.EveryRowSendsTheSame = report.OnlyGeneratedValuesDiffer = false;

        var rows = report.Rows.Where(r => r is { Status: RowCheckStatus.Ready, Send: not null } && only?.Contains(r.Row) != false).ToList();
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        string Id(RowCheck r) => lostEdits.TryGetValue(r.Row, out var h) ? $"edit {h} {r.Send!.Address}" : r.Send!.Full;
        if (rows.Count > 1) foreach (var r in rows) count[Id(r)] = count.GetValueOrDefault(Id(r)) + 1;   // one row is not compared, so it is not rendered again
        var same = rows.Count > 1 ? rows.Where(r => count[Id(r)] > 1).ToList() : [];
        bool generated = (rows.Count > 1 ? same : report.Rows.Where(r => r.Send is not null)).Any(r => r.Send!.HasGenerated);
        bool fragments = same.Select(r => r.Send!.Fragment).Distinct(StringComparer.Ordinal).Skip(1).Any();
        const string put = " Put a column in the request as {{column name}}, or use a file with one row.";

        string? error = null;
        // A re-run may still be right: the user chose its rows, and edited bodies are sent as they are.
        if (report.NoColumnUsedRows > 1 && !(report.IsRerun && rows.Count > 0 && same.Count == 0))
        {
            int n = report.IsRerun ? same.Count : report.Rows.Count(r => r.Send is not null);   // a re-run: its own rows, not the whole file
            var times = n > 1 ? $" ({n} times)" : "";
            error = "The request uses no column of the data file, so every row would send the same " + (generated ? $"data{times}: {OnlyGenerated}." : $"request{times}.") + put;
        }
        else if (count.Count == 1 && !OthersDiffer(report, rows, lostEdits))
        {
            error = $"The {rows.Count} rows to send have different data, but " + (generated ? OnlyGenerated : "every row would send the same request")
                + (fragments ? ": the part of the address after \"#\" is never sent, and everything else is the same in all of them."
                    : ": the columns that are used have the same value in all of them.") + put.Replace("a column", "a column that differs");
        }
        if (error is not null)
        {
            report.EveryRowSendsTheSame = true;
            report.OnlyGeneratedValuesDiffer = generated;
            report.SameRequestTexts.Add(error);
            report.PlanErrors.Add(error);
            return;
        }
        if (same.Count > 0)
            report.SameRequestTexts.Add($"{same.Count} rows have different data but would send the same {(generated ? $"data as another row ({Numbers(same)}): {OnlyGenerated}" : $"request as another row ({Numbers(same)})")}, so a record may be created more than once. " +
                                        "Check that the request uses every column that makes these rows different." + (fragments ? " The part of the address after \"#\" is never sent." : ""));
        var headersOnly = rows.Count < 2 ? [] : rows.Where(r => !lostEdits.ContainsKey(r.Row)).GroupBy(r => r.Send!.Content, StringComparer.Ordinal)
            .Where(g => g.Select(r => r.Send!.Headers).Distinct(StringComparer.Ordinal).Skip(1).Any()).SelectMany(g => g).OrderBy(r => r.Row).ToList();
        if (headersOnly.Count > 0)
            report.SameRequestTexts.Add($"{headersOnly.Count} rows would send the same address and body as another row, only the headers {(headersOnly.Any(r => r.Send!.HasGenerated) ? "and generated values " : "")}differ ({Numbers(headersOnly)}). " +
                                        "Check that the server tells these rows apart, or a record may be created more than once.");
        report.Warnings.InsertRange(0, report.SameRequestTexts);   // first: the list on the screen is cut after some lines
    }

    static string Numbers(IReadOnlyList<RowCheck> rows) => "rows " + (rows.Count > 5 ? string.Join(", ", rows.Take(5).Select(r => r.Row)) + $" and {rows.Count - 5} more"
        : string.Join(", ", rows.Take(rows.Count - 1).Select(r => r.Row)) + " and " + rows[^1].Row);

    /// <summary>
    /// The rows to send are all the same: does another row of the file or of the original run send something else? It must
    /// differ from what these rows send and, when these were edited, also from what the file has for them: a file whose
    /// rows are all the same stays refused, whatever the edits. Of a row with a lost edit only the hash is known, but an
    /// edit never changes the address, and one that equals a body alone left the headers as the file has them.
    /// </summary>
    static bool OthersDiffer(PreflightReport report, List<RowCheck> rows, IReadOnlyDictionary<int, string> lostEdits)
    {
        var mine = rows.Select(r => r.Row).ToHashSet();
        var first = rows[0].Send!;
        var edited = rows.Where(r => r.Send!.IsEdited).Select(r => r.Send!).ToList();
        lostEdits.TryGetValue(rows[0].Row, out var myEdit);
        foreach (var (row, hash) in lostEdits)
            if (!mine.Contains(row) && (myEdit is not null ? hash != myEdit : !first.IsSameAsEdit(hash) && !edited.Any(e => e.IsSameAsEdit(hash)))) return true;
        foreach (var r in report.Rows)
        {
            if (r.Send is not { } other || mine.Contains(r.Row)) continue;
            if (lostEdits.ContainsKey(r.Row))   // its edit equals what these rows send, see above
            {
                if (other.Address != first.Address) return true;
                if (myEdit is null && !edited.Any(e => e.HasEditedHeaders) && other.HeadersFromFile is { } a && first.HeadersFromFile is { } b && a != b) return true;
                continue;
            }
            if (myEdit is not null ? !other.IsSameAsEdit(myEdit)
                : other.Full != first.Full && (edited.Count < rows.Count || edited.Any(e => e.FullFromFile is { } f && f != other.Full))) return true;
        }
        return false;
    }

    static string FallbackText(string name, VariableScopes declared) => DeclaredScope(name, declared) switch
    {
        null => " (it is not defined anywhere else either)",
        var s => $"; every row would send the value from the {s}",
    };

    static string? DeclaredScope(string name, VariableScopes declared)
    {
        bool Has(List<Variable>? l) => (l ?? []).Any(v => v is not null && v.Enabled && string.Equals(v.Key, name, StringComparison.Ordinal));
        if (Has(declared.Environment)) return "environment";
        if (Has(declared.Collection)) return "collection";
        if (Has(declared.Global)) return "globals";
        return null;
    }

    /// <summary>
    /// Placeholder names of the request: All (URL, enabled headers, body, effective auth) and RowLevel (body and URL
    /// path/query only; the scheme/host part is left out, it is meant to come from the environment).
    /// </summary>
    static (HashSet<string> All, HashSet<string> RowLevel) PlaceholderNames(RunPlan plan, RequestItem request)
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        var rowLevel = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? text, bool row)
        {
            foreach (var ph in VariableResolver.FindPlaceholders(text ?? ""))
            {
                all.Add(ph.Name);
                if (row) rowLevel.Add(ph.Name);
            }
        }
        var url = request.Url ?? "";
        foreach (var ph in VariableResolver.FindPlaceholders(url))
        {
            all.Add(ph.Name);
            var prefix = url[..ph.Start];
            int scheme = prefix.IndexOf("://", StringComparison.Ordinal);
            bool authority = scheme >= 0 ? prefix.IndexOf('/', scheme + 3) < 0 : prefix.IndexOf('/') < 0 && prefix.IndexOf('?') < 0;
            if (!authority) rowLevel.Add(ph.Name);
        }
        foreach (var h in request.Headers ?? new())
            if (h is not null && h.Enabled) { Add(h.Key, false); Add(h.Value, false); }
        var body = request.Body ?? new RequestBody();
        if (body.Mode == BodyMode.Raw) Add(body.Raw, true);
        else if (body.Mode is BodyMode.UrlEncoded or BodyMode.FormData)
            foreach (var f in body.Fields)
                if (f is not null && f.Enabled) { Add(f.Key, true); Add(f.Value, true); }
        AuthSpec? auth = null;
        try { auth = plan.Collection.EffectiveAuth(request.Id); } catch { }
        foreach (var v in auth?.Values.Values ?? Enumerable.Empty<string>()) Add(v, false);
        return (all, rowLevel);
    }

    /// <summary>Differences between two rendered requests (method, url, each header, body; JSON bodies compared per path). Values redacted.</summary>
    public static List<DiffLine> Diff(PreparedRequest first, PreparedRequest other)
    {
        var a = first.Redacted();
        var b = other.Redacted();
        // mask each side with both sides' secrets so no secret leaks through the other request
        var secrets = first.SecretValues.Concat(other.SecretValues).ToList();
        string M(string s) => Redaction.MaskSecrets(s, secrets);

        var diffs = new List<DiffLine>();
        if (!string.Equals(a.Method, b.Method, StringComparison.Ordinal))
            diffs.Add(new DiffLine { Part = "method", First = a.Method, Other = b.Method });
        if (!string.Equals(M(a.Url), M(b.Url), StringComparison.Ordinal))
            diffs.Add(new DiffLine { Part = "url", First = M(a.Url), Other = M(b.Url) });

        var names = new List<string>();
        foreach (var h in a.Headers.Concat(b.Headers))
            if (!names.Contains(h.Key, StringComparer.OrdinalIgnoreCase)) names.Add(h.Key);
        foreach (var n in names)
        {
            string? va = Join(a.Headers, n), vb = Join(b.Headers, n);
            va = va is null ? null : M(va);
            vb = vb is null ? null : M(vb);
            if (!string.Equals(va, vb, StringComparison.Ordinal))
                diffs.Add(new DiffLine { Part = "header:" + n, First = va, Other = vb });
        }

        string ba = M(a.Body), bb = M(b.Body);
        if (!string.Equals(ba, bb, StringComparison.Ordinal))
        {
            var fa = Flatten(ba);
            var fb = Flatten(bb);
            if (fa is not null && fb is not null)
            {
                var paths = fa.Keys.Concat(fb.Keys.Where(k => !fa.ContainsKey(k))).ToList();
                foreach (var p in paths)
                {
                    fa.TryGetValue(p, out var x);
                    fb.TryGetValue(p, out var y);
                    if (!string.Equals(x, y, StringComparison.Ordinal))
                        diffs.Add(new DiffLine { Part = "body:" + p, First = x, Other = y });
                }
                if (!diffs.Any(d => d.Part.StartsWith("body", StringComparison.Ordinal)))
                    diffs.Add(new DiffLine { Part = "body", First = ba, Other = bb }); // same values, different formatting
            }
            else diffs.Add(new DiffLine { Part = "body", First = ba, Other = bb });
        }
        return diffs;

        static string? Join(List<KeyValuePair<string, string>> hs, string name)
        {
            var vs = hs.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
            return vs.Count == 0 ? null : string.Join(", ", vs);
        }
    }

    /// <summary>Diff of <paramref name="row"/> against the first row of the report (requires keepRequests).</summary>
    public static List<DiffLine> DiffVsFirst(PreflightReport report, int row)
    {
        var first = report.Rows.FirstOrDefault()?.Request;
        var other = report.Row(row)?.Request;
        if (first is null || other is null) return new();
        return Diff(first, other);
    }

    /// <summary>Leaf path -> raw JSON text; null when the text is not JSON.</summary>
    static Dictionary<string, string>? Flatten(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            Walk(doc.RootElement, "$", d);
            return d;
        }
        catch (JsonException) { return null; }

        static void Walk(JsonElement e, string path, Dictionary<string, string> d)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    bool any = false;
                    foreach (var p in e.EnumerateObject())
                    {
                        any = true;
                        Walk(p.Value, path + Seg(p.Name), d);
                    }
                    if (!any) d[path] = "{}";
                    break;
                case JsonValueKind.Array:
                    int i = 0;
                    foreach (var x in e.EnumerateArray()) Walk(x, $"{path}[{i++}]", d);
                    if (i == 0) d[path] = "[]";
                    break;
                default:
                    d[path] = e.GetRawText();
                    break;
            }
        }

        static string Seg(string name)
        {
            bool ident = name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_' || name[0] == '$')
                         && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$');
            if (ident) return "." + name;
            var sb = new StringBuilder("['");
            foreach (var c in name) sb.Append(c is '\'' or '\\' ? "\\" + c : c.ToString());
            return sb.Append("']").ToString();
        }
    }
}
