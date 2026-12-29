using System.Text;

namespace TrafficScope.Core.Runner;

// Owner group: run. Spec sections 0.10 and 6. No sender / HttpClient reachable from here.

public static class DryRun
{
    /// <summary>Runs Preflight and writes one redacted DryRunLine per data row as JSONL (atomic). Nothing is sent.</summary>
    public static DryRunResult Write(RunPlan plan, string path, ISecretStore secrets, IClock clock, RunLedger? ledger = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(clock);
        return Write(plan, path, p => new Preflight(new RequestPreparer(secrets, clock), ledger).Check(p, keepRequests: true));
    }

    /// <summary>Same, with the preflight supplied (tests). The check function only renders; it is given no sender.</summary>
    internal static DryRunResult Write(RunPlan plan, string path, Func<RunPlan, PreflightReport> check)
    {
        var result = new DryRunResult { Path = path };
        try
        {
            var report = check(plan);
            result.PlanErrors = new List<string>(report.PlanErrors);
            var sb = new StringBuilder();
            foreach (var rc in report.Rows.OrderBy(r => r.Row))
            {
                var line = new DryRunLine
                {
                    Row = rc.Row,
                    Status = rc.Status,
                    Reasons = new List<string>(rc.Reasons),
                    Request = rc.Request?.Redacted(),
                };
                if (rc.Request is { } req && req.SecretValues.Count > 0)
                    line.Reasons = line.Reasons.Select(r => Redaction.MaskSecrets(r, req.SecretValues)).ToList();
                sb.Append(RunJson.Serialize(line)).Append('\n');
            }
            result.Rows = report.Rows.Count;
            result.Ready = report.ReadyCount;
            result.Blocked = report.BlockedCount;
            result.Skipped = report.SkippedCount;
            var w = AtomicFile.WriteAllText(path, sb.ToString());
            if (!w.Ok) { result.Ok = false; result.Error = w.Error; return result; }
            result.Ok = true;
            return result;
        }
        catch (Exception ex)
        {
            result.Ok = false;
            result.Error = $"Dry run failed: {ex.Message}";
            return result;
        }
    }
}
