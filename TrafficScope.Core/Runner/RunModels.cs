using System.Text;
using System.Text.Json.Serialization;

namespace TrafficScope.Core.Runner;

// Run-time models (spec sections 2-7). Serialize with RunJson.Options.

// ───────────────────────── Rendering (spec 3) ─────────────────────────

[JsonConverter(typeof(JsonStringEnumConverter<ProblemCode>))]
public enum ProblemCode
{
    UnresolvedVariable, UnknownDynamicVariable, MissingSecret, RequiredMissing, EmptyValueBlocked,
    InvalidUrl, HostFromDataColumn, InvalidMethod, InvalidHeaderName, HeaderInvalidCharacter,
    InvalidJsonBody, BareTextValue, TypeMismatch, NullInsideString, LeftoverPlaceholder,
    UnsupportedBody, UnsupportedScript, DataRowError, CellError, Other,
}

[JsonConverter(typeof(JsonStringEnumConverter<ProblemPart>))]
public enum ProblemPart { Request, Method, Url, Header, Body, Auth, Row }

/// <summary>A reason a request must not be sent (spec 0.3). Any Problem blocks the row.</summary>
public sealed class Problem
{
    public ProblemCode Code { get; set; }
    public ProblemPart Part { get; set; }
    public string Message { get; set; } = "";
    /// <summary>Variable name involved, without braces.</summary>
    public string? Variable { get; set; }
    /// <summary>Extra location, e.g. the header name or JSON offset.</summary>
    public string? Detail { get; set; }

    public Problem() { }
    public Problem(ProblemCode code, ProblemPart part, string message, string? variable = null, string? detail = null)
    { Code = code; Part = part; Message = message; Variable = variable; Detail = detail; }
    public override string ToString() => Message;
}

/// <summary>
/// User edits for one row (resend / re-run). Body replaces the rendered body verbatim (no substitution) and
/// is then validated like any body; Headers, when not null, replace the rendered header list entirely.
/// </summary>
public sealed class RowOverride
{
    public string? Body { get; set; }
    public List<KeyValueItem>? Headers { get; set; }
    /// <summary>SHA-256 of the override (body text + headers) for the journal.</summary>
    public string Hash() =>
        Hashing.Sha256Hex((Body ?? "\0null") + "\n" + string.Join("\n", (Headers ?? []).Select(h => $"{h.Enabled}:{h.Key}: {h.Value}")));
}

/// <summary>Output of <see cref="RequestPreparer.Prepare"/>, the single render function (spec 0.2, 3).</summary>
public sealed class PreparedRequest
{
    /// <summary>Data row number (1-based), null for a request rendered without a row.</summary>
    public int? Row { get; set; }
    public string Method { get; set; } = "";
    /// <summary>The URL text after rendering (kept even when invalid, for display).</summary>
    public string Url { get; set; } = "";
    /// <summary>Parsed absolute http(s) URI; null when the URL is invalid (then Problems is non-empty).</summary>
    public Uri? Uri { get; set; }
    /// <summary>Headers to send, in order, including Content-Type and auth headers. Never contains Host/Content-Length.</summary>
    public List<KeyValuePair<string, string>> Headers { get; set; } = new();
    public byte[]? Body { get; set; }
    public string? ContentType { get; set; }
    public List<Problem> Problems { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    /// <summary>Dynamic values ($guid etc.) used in this row; journaled and reused on resend.</summary>
    public IReadOnlyDictionary<string, string> Dynamic { get; set; } = new Dictionary<string, string>();
    /// <summary>Real values of secret variables used in this request, for masking. Never serialized.</summary>
    [JsonIgnore] public HashSet<string> SecretValues { get; set; } = new(StringComparer.Ordinal);

    [JsonIgnore] public bool CanSend => Problems.Count == 0 && Uri is not null;
    /// <summary>Host of <see cref="Uri"/> in the spelling of <see cref="HostName"/>, or null.</summary>
    [JsonIgnore] public string? Host => Uri is { } u ? HostName.Of(u) : null;

    /// <summary>SHA-256 of method + url + headers + body, computed from current values (<see cref="Hashing.RequestHash"/>).</summary>
    public string RequestHash => Hashing.RequestHash(Method, Uri?.AbsoluteUri ?? Url, Headers, Body);

    /// <summary>Copy safe to log/journal/show: sensitive headers fully masked, any secret value masked everywhere.</summary>
    public RedactedRequest Redacted()
    {
        string M(string s) => Redaction.MaskSecrets(s, SecretValues);
        string bodyText = "";
        if (Body is { Length: > 0 })
        {
            try { bodyText = M(new UTF8Encoding(false, true).GetString(Body)); }
            catch (DecoderFallbackException) { bodyText = $"<{Body.Length} bytes, not text>"; }
        }
        return new RedactedRequest
        {
            Row = Row,
            Method = Method,
            Url = M(Uri?.AbsoluteUri ?? Url),
            Headers = Headers.Select(h => new KeyValuePair<string, string>(h.Key,
                Redaction.SensitiveHeaders.Contains(h.Key) ? Redaction.Mask : M(h.Value))).ToList(),
            Body = bodyText,
            BodyLength = Body?.Length ?? 0,
            ContentType = ContentType,
            RequestHash = RequestHash,
            Problems = Problems.Select(p => M(p.Message)).ToList(),
            Warnings = Warnings.Select(M).ToList(),
            Dynamic = new Dictionary<string, string>(Dynamic),
        };
    }
}

/// <summary>Masked view of a <see cref="PreparedRequest"/> (dry run, preview, journal).</summary>
public sealed class RedactedRequest
{
    public int? Row { get; set; }
    public string Method { get; set; } = "";
    public string Url { get; set; } = "";
    public List<KeyValuePair<string, string>> Headers { get; set; } = new();
    public string Body { get; set; } = "";
    public long BodyLength { get; set; }
    public string? ContentType { get; set; }
    public string RequestHash { get; set; } = "";
    public List<string> Problems { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public Dictionary<string, string> Dynamic { get; set; } = new();
}

[JsonConverter(typeof(JsonStringEnumConverter<VariableScope>))]
public enum VariableScope { Data, Environment, Collection, Global, Dynamic }

/// <summary>Variable sets by scope. Precedence high→low: Data > Environment > Collection > Global (spec 3). Disabled ignored.</summary>
public sealed class VariableScopes
{
    public List<Variable> Global { get; set; } = new();
    public List<Variable> Collection { get; set; } = new();
    public List<Variable> Environment { get; set; } = new();
    public List<Variable> Data { get; set; } = new();
}

/// <summary>The winning variable for a name, with the secret already read from the store.</summary>
public sealed class ResolvedVariable
{
    public string Name { get; set; } = "";
    /// <summary>Real value (secret resolved). Null = JSON null data cell.</summary>
    public string? Value { get; set; }
    public VarType Type { get; set; }
    public EmptyPolicy Empty { get; set; }
    public VariableScope Scope { get; set; }
    public bool Secret { get; set; }
    public bool Required { get; set; }
    [JsonIgnore] public bool IsEmpty => string.IsNullOrEmpty(Value);
}

/// <summary>A <c>{{name}}</c> occurrence: Start/Length cover the braces; Name is the text between them, untrimmed.</summary>
public readonly record struct Placeholder(string Name, int Start, int Length);

// ───────────────────────── Data file (spec 2) ─────────────────────────

[JsonConverter(typeof(JsonStringEnumConverter<DataFormat>))]
public enum DataFormat { Csv, Json }

/// <summary>Kind of a cell. CSV cells are always Text. JSON: Number/Boolean keep raw token text, Null has a null value, Json = nested raw text.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CellKind>))]
public enum CellKind { Text, Number, Boolean, Null, Json }

[JsonConverter(typeof(JsonStringEnumConverter<IssueSeverity>))]
public enum IssueSeverity { Info, Warning, Error }

/// <summary>A data-file or cell finding. Row is the 1-based data row, Line the file line.</summary>
public sealed class DataIssue
{
    public IssueSeverity Severity { get; set; }
    /// <summary>Short stable id, e.g. "ragged", "blank-rows", "whitespace", "nbsp", "excel-scientific", "long-number", "leading-zero", "formula-prefix", "ambiguous-date", "replacement-char", "question-run", "header-trim", "header-case", "encoding", "cap".</summary>
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public int? Row { get; set; }
    public int? Line { get; set; }
    public string? Column { get; set; }

    public DataIssue() { }
    public DataIssue(IssueSeverity severity, string code, string message, int? row = null, int? line = null, string? column = null)
    { Severity = severity; Code = code; Message = message; Row = row; Line = line; Column = column; }
    public override string ToString() => Message;
}

/// <summary>
/// Parsed data file. <see cref="Errors"/> are file-level and fatal (encoding, caps, empty/duplicate header):
/// when any exist no row may be used. Row-level errors (ragged rows) are on <see cref="DataRow.Errors"/>.
/// </summary>
public sealed class DataFile : IJsonOnDeserialized
{
    public string FileName { get; set; } = "";
    /// <summary>SHA-256 (hex) of the raw bytes.</summary>
    public string Sha256 { get; set; } = "";
    public DataFormat Format { get; set; }
    /// <summary>CSV delimiter detected from the header line (',', ';' or '\t'); null for JSON.</summary>
    public char? Delimiter { get; set; }
    public List<string> Columns { get; set; } = new();
    public List<DataRow> Rows { get; set; } = new();
    public List<DataIssue> Warnings { get; set; } = new();
    public List<DataIssue> Errors { get; set; } = new();
    /// <summary>The exact input bytes (for the run snapshot). Not serialized.</summary>
    [JsonIgnore] public byte[]? RawBytes { get; set; }

    [JsonIgnore] public bool Ok => Errors.Count == 0;
    public int ColumnIndex(string column) => Columns.IndexOf(column);
    public DataRow? Row(int number) => _rowLookup.Find(Rows, number);
    readonly RowLookup<DataRow> _rowLookup = new(r => r.Number);

    /// <summary>
    /// DataRow.Columns is not serialized; without this a DataFile loaded from JSON would give every row the same
    /// RowHash (no columns) and bind no data variables.
    /// </summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        foreach (var r in Rows) if (r is not null && r.Columns.Count == 0) r.Columns = Columns;
    }
}

public sealed class DataRow
{
    /// <summary>1-based data row number: counts every record after the header in file order (skipped blank rows still consume a number, so numbers are stable).</summary>
    public int Number { get; set; }
    /// <summary>1-based file line where the record starts (CSV); array index + 1 for JSON.</summary>
    public int Line { get; set; }
    /// <summary>Cell text exactly as in the file. Null only for a JSON null.</summary>
    public IReadOnlyList<string?> Cells { get; set; } = Array.Empty<string?>();
    /// <summary>Per-cell kinds (JSON input); null for CSV (all Text).</summary>
    public IReadOnlyList<CellKind>? Kinds { get; set; }
    /// <summary>Row-level errors (e.g. ragged). A row with errors is Blocked.</summary>
    public List<string> Errors { get; set; } = new();
    /// <summary>Header names of the owning file (set by the reader). Not serialized.</summary>
    [JsonIgnore] public IReadOnlyList<string> Columns { get; set; } = Array.Empty<string>();

    public bool TryGet(string column, out string? value)
    {
        int i = -1;
        for (int k = 0; k < Columns.Count; k++) if (string.Equals(Columns[k], column, StringComparison.Ordinal)) { i = k; break; }
        if (i < 0 || i >= Cells.Count) { value = null; return false; }
        value = Cells[i];
        return true;
    }

    /// <summary>Cell by exact (ordinal) column name. Throws KeyNotFoundException when absent (null means JSON null).</summary>
    public string? Get(string column) =>
        TryGet(column, out var v) ? v : throw new KeyNotFoundException($"Column '{column}' is not in row {Number}.");

    public CellKind KindAt(int index) => Kinds is not null && index < Kinds.Count ? Kinds[index] : CellKind.Text;

    /// <summary>
    /// Hash of every data column/value pair (ledger rowHash, spec 5), exact text. The trailing result columns of an
    /// exported results file (<see cref="RunResultExporter.ResultColumns"/>) are left out, so a row re-loaded from an
    /// export keeps the identity of the row that was sent (otherwise the ledger would not recognise it and it would be
    /// posted again).
    /// </summary>
    public string RowHash() => Hashing.ValuesHash(IdentityPairs(), normalize: false);

    /// <summary>RowHash as written by ledger entries before exact hashing (NFC-normalized); matching old entries only.</summary>
    public string LegacyRowHash() => Hashing.ValuesHash(IdentityPairs(), normalize: true);

    IEnumerable<(string, string?)> IdentityPairs()
    {
        int n = IdentityColumnCount(Columns);
        return Columns.Take(n).Select((c, i) => (c, i < Cells.Count ? Cells[i] : null));
    }

    /// <summary>Hash of the business-key columns (ledger keyHash); null when no key columns are given.</summary>
    public string? KeyHash(IReadOnlyList<string>? keyColumns) => KeyHash(keyColumns, normalize: false);

    /// <summary>KeyHash as written by ledger entries before exact hashing (NFC-normalized); matching old entries only.</summary>
    public string? LegacyKeyHash(IReadOnlyList<string>? keyColumns) => KeyHash(keyColumns, normalize: true);

    string? KeyHash(IReadOnlyList<string>? keyColumns, bool normalize) =>
        keyColumns is null || keyColumns.Count == 0 ? null : Hashing.ValuesHash(keyColumns.Select(c => (c, TryGet(c, out var v) ? v : null)), normalize);

    /// <summary>
    /// Number of leading data columns: all of them, unless the header ends with exactly
    /// <see cref="RunResultExporter.ResultColumns"/> (a re-loaded results export), which are then not data: they do
    /// not count for the row's identity and are not bound as variables. 0 = nothing but result columns (a request sent once).
    /// </summary>
    public static int IdentityColumnCount(IReadOnlyList<string> columns)
    {
        var rc = RunResultExporter.ResultColumns;
        int n = columns.Count - rc.Count;
        if (n < 0) return columns.Count;
        for (int i = 0; i < rc.Count; i++)
            if (!string.Equals(columns[n + i], rc[i], StringComparison.Ordinal)) return columns.Count;
        return n;
    }

    /// <summary>True when the row comes from a re-loaded results export (see <see cref="IdentityColumnCount"/>).</summary>
    [JsonIgnore] public bool HasResultColumns => IdentityColumnCount(Columns) < Columns.Count;
}

/// <summary>
/// Column → variable binding (spec 6). Columns not listed bind to a variable of the same name; its Type/Empty/Required
/// then come from a same-named declared variable (environment/collection/global) if any, else from the cell kind
/// (JSON Number→Number, Boolean→Boolean, Json→Json, otherwise Text), Empty=Block, Required=false.
/// </summary>
public sealed class ColumnMapping
{
    public string Column { get; set; } = "";
    public string Variable { get; set; } = "";
    public VarType Type { get; set; } = VarType.Text;
    public EmptyPolicy Empty { get; set; } = EmptyPolicy.Block;
    public bool Required { get; set; }
    /// <summary>
    /// The user chose not to use this column: it fills no variable, not even the one with its own name (needed when
    /// another column is mapped to that name). The other settings are ignored.
    /// </summary>
    public bool Ignore { get; set; }
}

// ───────────────────────── Sending (spec 4) ─────────────────────────

/// <summary>Row outcome (spec 0.5). Pending/Sending only while running.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Outcome>))]
public enum Outcome { Pending, Sending, Success, Failed, AlreadyExists, Unknown, NotSent, Skipped }

/// <summary>What the transport proved. Responded = a full response was read; evaluate it with SuccessRuleEvaluator.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransportOutcome>))]
public enum TransportOutcome { Responded, NotSent, Unknown }

/// <summary>Where a send stopped. None = full response received.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SendPhase>))]
public enum SendPhase { None, BeforeSend, Dns, Connect, Tls, SendingRequest, AwaitingResponse, ReadingResponse }

public sealed class SendOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Default false: runner traffic is direct (spec 0.8).</summary>
    public bool UseProxy { get; set; }
    /// <summary>Explicit proxy when UseProxy is true; null = system proxy. Must not be TrafficScope's own listener.</summary>
    public Uri? Proxy { get; set; }
    public bool FollowRedirects { get; set; }
    public bool UseCookies { get; set; }
    public int MaxStoredBodyBytes { get; set; } = 1024 * 1024;
}

public sealed class SendResult
{
    public TransportOutcome Transport { get; set; }
    public int? Status { get; set; }
    public string? ReasonPhrase { get; set; }
    /// <summary>Response headers (including content headers), in order.</summary>
    public List<KeyValuePair<string, string>> Headers { get; set; } = new();
    /// <summary>Response body, capped at SendOptions.MaxStoredBodyBytes.</summary>
    public byte[] Body { get; set; } = Array.Empty<byte>();
    /// <summary>Full response body length (bytes read), even when Body is capped.</summary>
    public long BodyLength { get; set; }
    public bool BodyTruncated { get; set; }
    /// <summary>SHA-256 of the full response body (all bytes read).</summary>
    public string BodySha256 { get; set; } = "";
    public string? ContentType { get; set; }
    public TimeSpan Duration { get; set; }
    public string? Error { get; set; }
    public SendPhase FailedAt { get; set; }

    /// <summary>NotSent/Unknown from the transport, or Pending meaning "responded; evaluate the rule".</summary>
    [JsonIgnore]
    public Outcome Outcome => Transport switch
    {
        TransportOutcome.NotSent => Outcome.NotSent,
        TransportOutcome.Unknown => Outcome.Unknown,
        _ => Outcome.Pending,
    };
}

[JsonConverter(typeof(JsonStringEnumConverter<ConditionKind>))]
public enum ConditionKind { JsonEquals, JsonContains, BodyNotContains, HeaderEquals }

/// <summary>
/// One success condition (spec 4). JsonEquals: <see cref="Path"/> + <see cref="Value"/> = expected value as a JSON
/// literal text (<c>"OK"</c> with quotes, <c>200</c>, <c>true</c>, <c>null</c>); must parse. JsonContains: Path + plain
/// text that the selected value's text (string value, or raw text for non-strings) contains (ordinal). BodyNotContains: plain text.
/// HeaderEquals: <see cref="Header"/> name (case-insensitive) + exact value.
/// </summary>
public sealed class Condition
{
    public ConditionKind Kind { get; set; }
    public string? Path { get; set; }
    public string? Value { get; set; }
    public string? Header { get; set; }

    public static Condition JsonEquals(string path, string jsonLiteral) => new() { Kind = ConditionKind.JsonEquals, Path = path, Value = jsonLiteral };
    /// <summary>JsonEquals with a string value (JSON-encodes <paramref name="text"/>).</summary>
    public static Condition JsonEqualsText(string path, string text) => JsonEquals(path, RunJson.Serialize(text));
    public static Condition JsonContains(string path, string text) => new() { Kind = ConditionKind.JsonContains, Path = path, Value = text };
    public static Condition BodyNotContains(string text) => new() { Kind = ConditionKind.BodyNotContains, Value = text };
    public static Condition HeaderEquals(string header, string value) => new() { Kind = ConditionKind.HeaderEquals, Header = header, Value = value };

    [JsonIgnore] public bool IsBodyCondition => Kind is ConditionKind.JsonEquals or ConditionKind.JsonContains or ConditionKind.BodyNotContains;
    [JsonIgnore] public bool IsJsonCondition => Kind is ConditionKind.JsonEquals or ConditionKind.JsonContains;

    public override string ToString() => Kind switch
    {
        ConditionKind.JsonEquals => $"{Path} == {Value}",
        ConditionKind.JsonContains => $"{Path} contains \"{Value}\"",
        ConditionKind.BodyNotContains => $"body does not contain \"{Value}\"",
        _ => $"header {Header} == \"{Value}\"",
    };
}

public sealed class SuccessRule
{
    public int StatusMin { get; set; } = 200;
    public int StatusMax { get; set; } = 299;
    /// <summary>All must be true for Success.</summary>
    public List<Condition> All { get; set; } = new();
    /// <summary>When it matches the outcome is AlreadyExists (checked before success).</summary>
    public Condition? AlreadyExists { get; set; }
    /// <summary>JSON path of the server's error message, used as the Failed reason.</summary>
    public string? ErrorMessagePath { get; set; }
    /// <summary>JSON path of the created record id, recorded on Success.</summary>
    public string? CreatedIdPath { get; set; }

    /// <summary>Production gate (spec 0.7): at least one body condition in <see cref="All"/>.</summary>
    [JsonIgnore] public bool HasBodyCondition => All.Any(c => c.IsBodyCondition);
}

/// <summary>Result of <see cref="SuccessRuleEvaluator.Evaluate"/>.</summary>
public sealed class RuleEvaluation
{
    /// <summary>Success, Failed, AlreadyExists, Unknown or NotSent.</summary>
    public Outcome Outcome { get; set; }
    public string? Reason { get; set; }
    public string? CreatedId { get; set; }
    /// <summary>401/403: the engine stops when StopOnAuthFailure.</summary>
    public bool AuthFailure { get; set; }
    /// <summary>429/503 with Retry-After: the engine pauses (never resends).</summary>
    public TimeSpan? PauseFor { get; set; }
    public List<ConditionResult> Details { get; set; } = new();
}

public sealed class ConditionResult
{
    public string Condition { get; set; } = "";
    public bool Passed { get; set; }
    /// <summary>What was found (raw JSON text / header value), or why it could not be checked.</summary>
    public string? Actual { get; set; }
}

// ───────────────────────── Preflight (spec 3) ─────────────────────────

[JsonConverter(typeof(JsonStringEnumConverter<RowCheckStatus>))]
public enum RowCheckStatus { Ready, Blocked, Skipped }

public sealed class RowCheck
{
    public int Row { get; set; }
    public RowCheckStatus Status { get; set; }
    /// <summary>Human-readable reasons (blocked or skipped, e.g. "sent OK on 2026-12-01 in run X", "duplicate key of row 4", "excluded").</summary>
    public List<string> Reasons { get; set; } = new();
    public List<Problem> Problems { get; set; } = new();
    /// <summary>Cell findings for this row (info/warning/error).</summary>
    public List<DataIssue> Issues { get; set; } = new();
    public string? Host { get; set; }
    public string? RequestHash { get; set; }
    /// <summary>What the row sends, to compare rows: for ready rows, rows sent before and, in a re-run, the other rows of the file. Null when it proves nothing (blocked, duplicate, left out).</summary>
    internal RowSend? Send { get; set; }
    public string RowHash { get; set; } = "";
    public string? KeyHash { get; set; }
    /// <summary>Ledger entry that made the row Skipped, if any.</summary>
    public LedgerEntry? LedgerMatch { get; set; }
    /// <summary>The rendered request (null when keepRequests=false). Not serialized.</summary>
    [JsonIgnore] public PreparedRequest? Request { get; set; }
}

public sealed class PreflightReport
{
    public List<RowCheck> Rows { get; set; } = new();
    /// <summary>Plan-level problems that block the whole run (data file errors, request missing, mixed hosts, scripts, invalid rule…).</summary>
    public List<string> PlanErrors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    /// <summary>The single target host of all Ready rows; null when none or mixed (mixed = PlanError).</summary>
    public string? Host { get; set; }
    /// <summary>Scheme, host and port of all Ready rows (<see cref="RunAddress.Origin"/>); null when there is not exactly one.</summary>
    public string? Origin { get; set; }
    /// <summary>The server as the user reads and types it.</summary>
    [JsonIgnore] public string Server => RunAddress.Display(Origin ?? Host ?? "");
    public bool IsProduction { get; set; }
    /// <summary>More than one row with different data, and every one would send the same request (also a PlanError).</summary>
    public bool EveryRowSendsTheSame { get; set; }
    /// <summary>With <see cref="EveryRowSendsTheSame"/>: the requests are not equal, but only an ID, the time or a random number differs.</summary>
    [JsonIgnore] public bool OnlyGeneratedValuesDiffer { get; set; }
    /// <summary>The warnings about rows that send the same request or differ only in their headers, for a screen without the full list.</summary>
    [JsonIgnore] public IReadOnlyList<string> SameRequestWarnings => EveryRowSendsTheSame ? [] : SameRequestTexts;
    internal bool UsesNoColumn { get; set; }
    /// <summary>What <see cref="Preflight.JudgeSameRequests"/> works with: the rows with different data when the request uses no column (else 0), and what it said.</summary>
    internal int NoColumnUsedRows { get; set; }
    internal bool IsRerun { get; set; }
    internal List<string> SameRequestTexts { get; } = new();

    [JsonIgnore] public int ReadyCount => Rows.Count(r => r.Status == RowCheckStatus.Ready);
    [JsonIgnore] public int BlockedCount => Rows.Count(r => r.Status == RowCheckStatus.Blocked);
    [JsonIgnore] public int SkippedCount => Rows.Count(r => r.Status == RowCheckStatus.Skipped);
    /// <summary>Text the user must type for a production run (spec 0.7).</summary>
    [JsonIgnore] public string ExpectedConfirmation => RunPlan.ConfirmationFor(ReadyCount, Origin ?? Host ?? "");
    public RowCheck? Row(int row) => _rowLookup.Find(Rows, row);
    readonly RowLookup<RowCheck> _rowLookup = new(r => r.Row);
}

/// <summary>One difference between two rendered requests (values redacted).</summary>
public sealed class DiffLine
{
    /// <summary>"method", "url", "header:&lt;Name&gt;", "body" or "body:&lt;json path&gt;".</summary>
    public string Part { get; set; } = "";
    public string? First { get; set; }
    public string? Other { get; set; }
}

// ───────────────────────── Plan and engine (spec 6) ─────────────────────────

public sealed class RunPlan
{
    public RunCollection Collection { get; set; } = new();
    public Guid RequestId { get; set; }
    public RunEnvironment? Environment { get; set; }
    public List<Variable> Globals { get; set; } = new();
    public DataFile DataFile { get; set; } = new();
    public List<ColumnMapping> Mapping { get; set; } = new();
    /// <summary>1-based data row numbers to run, in file order; null = all rows. Others are Skipped ("excluded").</summary>
    public List<int>? RowsIncluded { get; set; }
    /// <summary>
    /// Why a row is left out of <see cref="RowsIncluded"/> (for example what blocked it), by row number. Becomes the row's
    /// skip reason in the preflight report, the journal and the results instead of the bare "excluded". Never includes a row.
    /// </summary>
    public Dictionary<int, string> ExcludedReasons { get; set; } = new();
    /// <summary>Rows already in the ledger that the user explicitly wants sent again.</summary>
    public List<int> IncludeAlreadySent { get; set; } = new();
    /// <summary>Overrides the request's own SuccessRule when set.</summary>
    public SuccessRule? SuccessRule { get; set; }
    public int DelayMs { get; set; } = 100;
    public int StopAfterConsecutiveFailures { get; set; } = 3;
    public bool StopOnAuthFailure { get; set; } = true;
    /// <summary>Pause after this many sent rows awaiting Continue(). 0 needs <see cref="TestFirstRowsAcknowledged"/> on production.</summary>
    public int TestFirstRows { get; set; } = 1;
    public bool TestFirstRowsAcknowledged { get; set; }
    /// <summary>Must equal <see cref="ConfirmationFor"/>(ready rows, server) exactly for a production run.</summary>
    public string? ConfirmationText { get; set; }
    public SendOptions SendOptions { get; set; } = new();
    public List<string> BusinessKeyColumns { get; set; } = new();
    /// <summary>
    /// For a re-run: <see cref="RowOverride.Hash"/> of the rows of the earlier runs that were sent with an edit and are not
    /// in this one. The edits are gone, but they are why that run was not refused as "every row sends the same".
    /// </summary>
    public Dictionary<int, string> EarlierRowEdits { get; set; } = new();
    public string? ParentRunId { get; set; }
    /// <summary>Opt-in: automatically retry a write whose outcome is provably NotSent (spec 0.4). Default off.</summary>
    public bool RetryNotSent { get; set; }
    public int MaxNotSentRetries { get; set; } = 2;
    /// <summary>Scripts are never run; the user must acknowledge them or preflight blocks the plan.</summary>
    public bool AcknowledgeUnsupportedScripts { get; set; }
    /// <summary>Per-row edits (from resend / re-run of failed), keyed by row number.</summary>
    public Dictionary<int, RowOverride> RowOverrides { get; set; } = new();

    public RequestItem? Request => Collection.FindRequest(RequestId);
    /// <summary>plan rule ?? request rule ?? default (2xx only).</summary>
    public SuccessRule EffectiveRule() => SuccessRule ?? Request?.SuccessRule ?? new SuccessRule();
    /// <summary>The text to type before a production run. The only place it is made: the screen and the engine both use it.</summary>
    /// <param name="server">A host, or a <see cref="RunAddress.Origin"/>: then the text also names a port or plain http.</param>
    public static string ConfirmationFor(int rowsToSend, string server) => $"{rowsToSend} {(rowsToSend == 1 ? "row" : "rows")} to {RunAddress.Display(server)}";
}

/// <summary>Dependencies of the engine. Tests substitute Sender/Clock/Secrets.</summary>
public sealed class RunnerServices
{
    public required IRequestSender Sender { get; init; }
    public required ISecretStore Secrets { get; init; }
    public required IClock Clock { get; init; }
    public required RunStore Store { get; init; }
    public required RunLedger Ledger { get; init; }
    public string AppVersion { get; init; } = AppInfo.Version;
    public string Machine { get; init; } = System.Environment.MachineName;

    public static RunnerServices CreateDefault(string? dataDir = null)
    {
        var dir = dataDir ?? FavoritesStore.DataDir;
        return new RunnerServices
        {
            Sender = new HttpSender(),
            Secrets = SystemSecretStore.Instance,
            Clock = SystemClock.Instance,
            Store = new RunStore(dir),
            Ledger = RunLedger.ForDataDir(dir),
        };
    }
}

public sealed class GateResult
{
    public List<string> Errors { get; set; } = new();
    public bool Ok => Errors.Count == 0;
}

[JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
public enum RunStatus { NotStarted, Refused, Running, Paused, AwaitingContinue, Stopping, Stopped, Finished, Interrupted }

[JsonConverter(typeof(JsonStringEnumConverter<PauseReason>))]
public enum PauseReason { User, TestRows, UnknownOutcome, RetryAfter }

[JsonConverter(typeof(JsonStringEnumConverter<StopReason>))]
public enum StopReason { User, Aborted, AuthFailure, ConsecutiveFailures, JournalError, Error }

public sealed class AttemptInfo
{
    public int Attempt { get; set; }
    public Outcome Outcome { get; set; }
    public int? Status { get; set; }
    public string? Reason { get; set; }
    public long? Ms { get; set; }
    public string? RequestHash { get; set; }
    public DateTime At { get; set; }
    public bool Resend { get; set; }
}

/// <summary>What the run record keeps of an edited row: enough to recognise the edit, not to repeat it.</summary>
public sealed class SentEdit
{
    /// <summary><see cref="RowOverride.Hash"/>, for a row that was planned with an edit.</summary>
    public string? OverrideHash { get; set; }
    /// <summary>For a row that was resent.</summary>
    public string? BodyHash { get; set; }
    public bool Headers { get; set; }

    public static SentEdit? Of(RowOverride? e) => e is null ? null : OfResend(e.Body is { } b ? Hashing.Sha256Hex(b) : null, e.Headers is not null);
    public static SentEdit? OfResend(string? bodyHash, bool headers) => bodyHash is null && !headers ? null : new() { BodyHash = bodyHash, Headers = headers };

    public bool Matches(RowOverride e) => OverrideHash is { } h ? e.Hash() == h
        : BodyHash == (e.Body is { } b ? Hashing.Sha256Hex(b) : null) && Headers == e.Headers is not null;
}

/// <summary>Current state of one data row in a run.</summary>
public sealed class RowState
{
    public int Row { get; set; }
    public Outcome State { get; set; } = Outcome.Pending;
    public int Attempts { get; set; }
    public int? Status { get; set; }
    public string? Reason { get; set; }
    public long? Ms { get; set; }
    public string? CreatedId { get; set; }
    public DateTime? At { get; set; }
    /// <summary>Why the row is Skipped (excluded, duplicate key, already sent, blocked).</summary>
    public string? SkipReason { get; set; }
    public string? RequestHash { get; set; }
    /// <summary>Dynamic values of the first render; reused by every resend.</summary>
    public Dictionary<string, string> Dynamic { get; set; } = new();
    /// <summary>Redacted response snippet (≤ 4 KB).</summary>
    public string? ResponseSnippet { get; set; }
    /// <summary>Current user edits (not persisted across restarts; journal holds only their hash).</summary>
    public RowOverride? Edit { get; set; }
    /// <summary>Fingerprint of the edit the last attempt was sent with; null when it was sent as rendered. The edit itself is never written down.</summary>
    public SentEdit? SentEdit { get; set; }
    public List<AttemptInfo> History { get; set; } = new();
}

/// <summary>Progress event for one row (IProgress).</summary>
public sealed class RowResult
{
    public int Row { get; set; }
    public Outcome Outcome { get; set; }
    public int Attempt { get; set; }
    public int? Status { get; set; }
    public string? Reason { get; set; }
    public long? Ms { get; set; }
    public string? CreatedId { get; set; }
    public DateTime At { get; set; }
    public bool AuthFailure { get; set; }
    public TimeSpan? PauseFor { get; set; }
    public string? ResponseSnippet { get; set; }
    public RunStatus RunStatus { get; set; }
}

public sealed class RunCounts
{
    public int Total { get; set; }
    public int Pending { get; set; }
    public int Sending { get; set; }
    public int Success { get; set; }
    public int Failed { get; set; }
    public int AlreadyExists { get; set; }
    public int Unknown { get; set; }
    public int NotSent { get; set; }
    public int Skipped { get; set; }
}

/// <summary>Whole-run state. Rows covers every data row (excluded rows are Skipped), ordered by row number.</summary>
public sealed class RunState
{
    public string RunId { get; set; } = "";
    public RunStatus Status { get; set; } = RunStatus.NotStarted;
    public PauseReason? PauseReason { get; set; }
    public StopReason? StopReason { get; set; }
    public string? Message { get; set; }
    /// <summary>Gate / fatal errors (Status Refused) and journal read problems.</summary>
    public List<string> Errors { get; set; } = new();
    public List<RowState> Rows { get; set; } = new();
    public int ConsecutiveFailures { get; set; }
    /// <summary>Rows sent so far in this run (counts toward TestFirstRows).</summary>
    public int SentCount { get; set; }
    public HeaderRecord? Header { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>True when the journal has a finish record.</summary>
    public bool Finished { get; set; }

    public RowState? Get(int row) => _rowLookup.Find(Rows, row);
    readonly RowLookup<RowState> _rowLookup = new(r => r.Row);

    public RunCounts Counts()
    {
        var c = new RunCounts { Total = Rows.Count };
        foreach (var r in Rows)
            switch (r.State)
            {
                case Outcome.Pending: c.Pending++; break;
                case Outcome.Sending: c.Sending++; break;
                case Outcome.Success: c.Success++; break;
                case Outcome.Failed: c.Failed++; break;
                case Outcome.AlreadyExists: c.AlreadyExists++; break;
                case Outcome.Unknown: c.Unknown++; break;
                case Outcome.NotSent: c.NotSent++; break;
                case Outcome.Skipped: c.Skipped++; break;
            }
        return c;
    }

    public RunState Clone() => RunJson.Clone(this);
}

/// <summary>Light state-change event (<see cref="RunEngine.Updated"/>): no copy of every row.</summary>
public sealed class RunUpdate
{
    public string? RunId { get; set; }
    public RunStatus Status { get; set; }
    public PauseReason? PauseReason { get; set; }
    public StopReason? StopReason { get; set; }
    public string? Message { get; set; }
    public RunCounts Counts { get; set; } = new();
    /// <summary>A copy of the row that changed, when the change was about one row.</summary>
    public RowState? Row { get; set; }
}

public sealed class ResendResult
{
    public bool Ok { get; set; }
    /// <summary>Why the resend was refused (missing reason, run active, row blocked, journal error…).</summary>
    public string? Error { get; set; }
    /// <summary>Refused only because no reason was given: the row may be in the target system already.</summary>
    public bool NeedsReason { get; set; }
    public RowResult? Result { get; set; }
    /// <summary>Problems of the re-rendered request when it was refused for them.</summary>
    public List<Problem> Problems { get; set; } = new();
}

// ───────────────────────── Journal (spec 5) ─────────────────────────

/// <summary>One JSONL line. Discriminator "type": header|sending|done|resend|pause|resume|stop|finish. At is UTC.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HeaderRecord), "header")]
[JsonDerivedType(typeof(SendingRecord), "sending")]
[JsonDerivedType(typeof(DoneRecord), "done")]
[JsonDerivedType(typeof(ResendRecord), "resend")]
[JsonDerivedType(typeof(PauseRecord), "pause")]
[JsonDerivedType(typeof(ResumeRecord), "resume")]
[JsonDerivedType(typeof(StopRecord), "stop")]
[JsonDerivedType(typeof(FinishRecord), "finish")]
public abstract class JournalRecord
{
    public DateTime At { get; set; }
}

public sealed class RowSkip
{
    public int Row { get; set; }
    public string Reason { get; set; } = "";
    public RowSkip() { }
    public RowSkip(int row, string reason) { Row = row; Reason = reason; }
}

/// <summary>Frozen, secret-free copy of a plan (journal header and run.json).</summary>
public sealed class RunPlanSnapshot
{
    public string RunId { get; set; } = "";
    public string? ParentRunId { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid CollectionId { get; set; }
    public string CollectionName { get; set; } = "";
    public Guid RequestId { get; set; }
    public string RequestName { get; set; } = "";
    /// <summary>The request template; Authorization/Cookie/Proxy-Authorization values that are not pure placeholders are masked.</summary>
    public RequestItem RequestTemplate { get; set; } = new();
    /// <summary>Effective auth with literal (non-placeholder) values masked.</summary>
    public AuthSpec? Auth { get; set; }
    public string RequestTemplateHash { get; set; } = "";
    /// <summary>Variables; secret ones keep only Key/flags with Value = null.</summary>
    public List<Variable> Globals { get; set; } = new();
    public List<Variable> CollectionVariables { get; set; } = new();
    public Guid? EnvironmentId { get; set; }
    public string? EnvironmentName { get; set; }
    public List<Variable> EnvironmentVariables { get; set; } = new();
    public string Host { get; set; } = "";
    /// <summary>The server and base path of the run; null in a run of an older version.</summary>
    public RunAddress? Target { get; set; }
    /// <summary>The server as the user reads it.</summary>
    [JsonIgnore] public string Server => RunAddress.Display(Target?.Origin ?? Host);
    public bool IsProduction { get; set; }
    public List<ColumnMapping> Mapping { get; set; } = new();
    public SuccessRule Rule { get; set; } = new();
    public string DataFileName { get; set; } = "";
    public string DataFileSha256 { get; set; } = "";
    public List<string> Columns { get; set; } = new();
    public int DataRowCount { get; set; }
    /// <summary>Rows to send, in order.</summary>
    public List<int> PlannedRows { get; set; } = new();
    public List<RowSkip> Skipped { get; set; } = new();
    public List<int>? RowsIncluded { get; set; }
    public List<int> IncludeAlreadySent { get; set; } = new();
    public List<string> BusinessKeyColumns { get; set; } = new();
    public int DelayMs { get; set; }
    public int StopAfterConsecutiveFailures { get; set; }
    public bool StopOnAuthFailure { get; set; }
    public int TestFirstRows { get; set; }
    public bool TestFirstRowsAcknowledged { get; set; }
    public bool RetryNotSent { get; set; }
    public int MaxNotSentRetries { get; set; }
    public string? ConfirmationText { get; set; }
    public SendOptions SendOptions { get; set; } = new();
    public Dictionary<int, string> RowOverrideHashes { get; set; } = new();
    /// <summary><see cref="RunPlan.EarlierRowEdits"/>.</summary>
    public Dictionary<int, string> EarlierRowEdits { get; set; } = new();

    public static RunPlanSnapshot Create(RunPlan plan, string runId, string host, bool isProduction,
        IReadOnlyList<int> plannedRows, IReadOnlyList<RowSkip> skipped, DateTime createdAtUtc)
    {
        var req = plan.Request ?? throw new InvalidOperationException("The plan's request is not in the collection.");
        var template = RunJson.Clone(req);
        foreach (var h in template.Headers)
            if (Redaction.SensitiveHeaders.Contains(h.Key) && !PurePlaceholders(h.Value)) h.Value = Redaction.Mask;
        AuthSpec? auth = plan.Collection.EffectiveAuth(req.Id) is { } a ? RunJson.Clone(a) : null;
        if (auth is not null)
            foreach (var k in auth.Values.Keys.ToList())
                if (k != AuthSpec.In && k != AuthSpec.Key && !PurePlaceholders(auth.Values[k])) auth.Values[k] = Redaction.Mask;
        if (template.Auth is { } ta)
            foreach (var k in ta.Values.Keys.ToList())
                if (k != AuthSpec.In && k != AuthSpec.Key && !PurePlaceholders(ta.Values[k])) ta.Values[k] = Redaction.Mask;

        return new RunPlanSnapshot
        {
            RunId = runId, ParentRunId = plan.ParentRunId, CreatedAt = createdAtUtc,
            CollectionId = plan.Collection.Id, CollectionName = plan.Collection.Name,
            RequestId = req.Id, RequestName = req.Name, RequestTemplate = template, Auth = auth,
            RequestTemplateHash = Hashing.TemplateHash(req),
            Globals = StripSecrets(plan.Globals), CollectionVariables = StripSecrets(plan.Collection.Variables),
            EnvironmentId = plan.Environment?.Id, EnvironmentName = plan.Environment?.Name,
            EnvironmentVariables = StripSecrets(plan.Environment?.Variables ?? []),
            Host = host, IsProduction = isProduction,
            Mapping = RunJson.Clone(plan.Mapping), Rule = RunJson.Clone(plan.EffectiveRule()),
            DataFileName = plan.DataFile.FileName, DataFileSha256 = plan.DataFile.Sha256,
            Columns = new(plan.DataFile.Columns), DataRowCount = plan.DataFile.Rows.Count,
            PlannedRows = new(plannedRows), Skipped = skipped.Select(s => new RowSkip(s.Row, s.Reason)).ToList(),
            RowsIncluded = plan.RowsIncluded is null ? null : new(plan.RowsIncluded),
            IncludeAlreadySent = new(plan.IncludeAlreadySent), BusinessKeyColumns = new(plan.BusinessKeyColumns),
            DelayMs = plan.DelayMs, StopAfterConsecutiveFailures = plan.StopAfterConsecutiveFailures,
            StopOnAuthFailure = plan.StopOnAuthFailure, TestFirstRows = plan.TestFirstRows,
            TestFirstRowsAcknowledged = plan.TestFirstRowsAcknowledged, RetryNotSent = plan.RetryNotSent,
            MaxNotSentRetries = plan.MaxNotSentRetries, ConfirmationText = plan.ConfirmationText,
            SendOptions = RunJson.Clone(plan.SendOptions),
            RowOverrideHashes = plan.RowOverrides.ToDictionary(kv => kv.Key, kv => kv.Value.Hash()), EarlierRowEdits = new(plan.EarlierRowEdits ?? new()),
        };
    }

    static List<Variable> StripSecrets(IEnumerable<Variable> vars) => vars.Select(v =>
    {
        var c = RunJson.Clone(v);
        if (c.Secret) c.Value = null;
        return c;
    }).ToList();

    /// <summary>True when the text is empty or only {{...}} placeholders and whitespace / a scheme word like "Bearer".</summary>
    internal static bool PurePlaceholders(string value)
    {
        var stripped = System.Text.RegularExpressions.Regex.Replace(value, @"\{\{[^{}]*\}\}", "");
        stripped = System.Text.RegularExpressions.Regex.Replace(stripped, @"^\s*(Bearer|Basic)\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return stripped.Trim().Length == 0;
    }
}

public sealed class HeaderRecord : JournalRecord
{
    public RunPlanSnapshot Plan { get; set; } = new();
    public string AppVersion { get; set; } = "";
    public string Machine { get; set; } = "";
}

/// <summary>Written and fsynced before each send (spec 0.6).</summary>
public sealed class SendingRecord : JournalRecord
{
    public int Row { get; set; }
    public int Attempt { get; set; }
    public string RequestHash { get; set; } = "";
    public Dictionary<string, string> Dynamic { get; set; } = new();
    public string Method { get; set; } = "";
    /// <summary>Redacted URL.</summary>
    public string Url { get; set; } = "";
}

public sealed class DoneRecord : JournalRecord
{
    public int Row { get; set; }
    public int Attempt { get; set; }
    public Outcome Outcome { get; set; }
    public int? Status { get; set; }
    public string? Reason { get; set; }
    public long Ms { get; set; }
    public string? CreatedId { get; set; }
    /// <summary>≤ 4 KB, redacted.</summary>
    public string? ResponseSnippet { get; set; }
    public string? ResponseSha256 { get; set; }
    public SendPhase FailedAt { get; set; }
}

public sealed class ResendRecord : JournalRecord
{
    public int Row { get; set; }
    public string? Reason { get; set; }
    public Outcome PreviousOutcome { get; set; }
    public string? EditedBodyHash { get; set; }
    public bool HeadersEdited { get; set; }
}

public sealed class PauseRecord : JournalRecord
{
    public PauseReason Reason { get; set; }
    public string? Message { get; set; }
    public int? Row { get; set; }
    public TimeSpan? PauseFor { get; set; }
}

public sealed class ResumeRecord : JournalRecord
{
    /// <summary>True when this is Continue() after the test rows.</summary>
    public bool Continue { get; set; }
    /// <summary>Set when a run reopened from disk is resumed.</summary>
    public bool Reopened { get; set; }
}

public sealed class StopRecord : JournalRecord
{
    public StopReason Reason { get; set; }
    public string? Message { get; set; }
    public int? Row { get; set; }
}

/// <summary>Written only when every planned row has a terminal outcome.</summary>
public sealed class FinishRecord : JournalRecord
{
    public RunCounts Counts { get; set; } = new();
}

public sealed class JournalReadResult
{
    public List<JournalRecord> Records { get; set; } = new();
    /// <summary>The last line was incomplete/unparseable and was ignored (crash mid-write).</summary>
    public bool TornTail { get; set; }
    /// <summary>Unparseable lines that are not the last line (corruption): reported, never ignored silently.</summary>
    public List<string> Errors { get; set; } = new();
}

// ───────────────────────── Ledger and storage (spec 5) ─────────────────────────

public sealed class LedgerEntry
{
    /// <summary>Lower-case host.</summary>
    public string Host { get; set; } = "";
    public string RequestTemplateHash { get; set; } = "";
    public string? KeyHash { get; set; }
    public string RowHash { get; set; } = "";
    public string RunId { get; set; } = "";
    public int Row { get; set; }
    public DateTime At { get; set; }
    public string FileSha256 { get; set; } = "";
    /// <summary>
    /// Sending = marker written before the request goes out (a crash leaves it as the row's last line: outcome
    /// unknown). Otherwise the attempt's final outcome (Success, AlreadyExists, Failed, Unknown, NotSent).
    /// </summary>
    public Outcome Outcome { get; set; }
    /// <summary>Attempt number within the run (0 in entries written before attempts were recorded).</summary>
    public int Attempt { get; set; }
    /// <summary>
    /// How KeyHash/RowHash were computed: 0 = legacy (NFC-normalized text, entries written before exact hashing),
    /// <see cref="CurrentHashVersion"/> = exact text, result columns of a re-loaded export left out.
    /// </summary>
    public int HashVersion { get; set; }
    public const int CurrentHashVersion = 2;
}

/// <summary>run.json: frozen plan plus summary.</summary>
public sealed class RunInfo
{
    public string RunId { get; set; } = "";
    public RunPlanSnapshot Plan { get; set; } = new();
    public RunStatus Status { get; set; }
    public RunCounts Counts { get; set; } = new();
    public DateTime CreatedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

/// <summary>A run whose journal has no finish record (spec 6). Never auto-resumed.</summary>
public sealed class UnfinishedRun
{
    public string RunId { get; set; } = "";
    public HeaderRecord Header { get; set; } = new();
    public RunState State { get; set; } = new();
    /// <summary>Row of the last sending/done record, if any.</summary>
    public int? StoppedAtRow { get; set; }
    public Outcome? StoppedRowOutcome { get; set; }
    /// <summary>e.g. "Run X stopped at row N; row N outcome Unknown".</summary>
    public string Summary { get; set; } = "";
    public bool TornTail { get; set; }
}

// ───────────────────────── Export and dry run (spec 6, 7) ─────────────────────────

[JsonConverter(typeof(JsonStringEnumConverter<ExportFilter>))]
public enum ExportFilter { All, Success, Failed, Unknown, AlreadyExists, Skipped, NotSent, FailedAndUnknown }

public static class ExportFilterExtensions
{
    /// <summary>All includes every row (Pending too); the others match their outcome; FailedAndUnknown = Failed or Unknown.</summary>
    public static bool Includes(this ExportFilter f, Outcome o) => f switch
    {
        ExportFilter.All => true,
        ExportFilter.Success => o == Outcome.Success,
        ExportFilter.Failed => o == Outcome.Failed,
        ExportFilter.Unknown => o == Outcome.Unknown,
        ExportFilter.AlreadyExists => o == Outcome.AlreadyExists,
        ExportFilter.Skipped => o == Outcome.Skipped,
        ExportFilter.NotSent => o == Outcome.NotSent,
        ExportFilter.FailedAndUnknown => o is Outcome.Failed or Outcome.Unknown,
        _ => false,
    };

    /// <summary>The &lt;status&gt; part of export file names.</summary>
    public static string FileTag(this ExportFilter f) => f switch
    {
        ExportFilter.All => "all",
        ExportFilter.Success => "success",
        ExportFilter.Failed => "failed",
        ExportFilter.Unknown => "unknown",
        ExportFilter.AlreadyExists => "already-exists",
        ExportFilter.Skipped => "skipped",
        ExportFilter.NotSent => "not-sent",
        ExportFilter.FailedAndUnknown => "failed-unknown",
        _ => "rows",
    };
}

/// <summary>One line of a dry-run JSONL file.</summary>
public sealed class DryRunLine
{
    public int Row { get; set; }
    public RowCheckStatus Status { get; set; }
    public List<string> Reasons { get; set; } = new();
    public RedactedRequest? Request { get; set; }
}

public sealed class DryRunResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string Path { get; set; } = "";
    public int Rows { get; set; }
    public int Ready { get; set; }
    public int Blocked { get; set; }
    public int Skipped { get; set; }
    public List<string> PlanErrors { get; set; } = new();
}
