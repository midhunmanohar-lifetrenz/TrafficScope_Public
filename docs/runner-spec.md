# Runner core spec (phase 1)

Goal: a Postman-like collection runner that posts one request per data-file row, built for
**production** targets where a wrong value or a duplicate post is unacceptable. Phase 1 is the
Core library only (`TrafficScope.Core/Runner/`, namespace `TrafficScope.Core.Runner`) plus tests
(`TrafficScope.Tests/Runner/`). No App/UI changes in phase 1. Core must not reference Avalonia.

Product name will become "Tapline" later; internal names (namespace, DataDir, cert, Keychain)
stay `TrafficScope`. Do not rename anything.

## 0. Non-negotiables

1. **Values are text, never reformatted.** `007731` stays `007731`, `1.50` stays `1.50`, `1e5`
   stays `1e5`, 16+ digit numbers stay exact. No trimming (warn instead). No number casting.
2. **One render function** (`RequestPreparer.Prepare`) is used by preview, dry run, real send,
   and resend. Nothing else builds a request.
3. **Never send a request with problems**: unresolved `{{...}}`, invalid JSON body, CR/LF in a
   header value, a non-absolute or non-http(s) URL, a type mismatch in a bare JSON position.
4. **Sequential, one row at a time.** No parallel sends. No automatic retry of a write
   (POST/PUT/PATCH/DELETE) for any reason except an outcome that is provably `NotSent`
   (and even then only if the plan opts in; default off).
5. **Outcome states**: `Success`, `Failed`, `AlreadyExists`, `Unknown`, `NotSent`, `Skipped`
   (+ `Pending`, `Sending` while running). A timeout or connection loss after the request
   may have reached the server is `Unknown`. `Unknown` is never resent automatically.
   502/504 (and 408) on a write = `Unknown`.
6. **Crash-safe journal**: a `sending` record is fsynced before each send; a `done` record after.
   On load, `sending` without `done` = `Unknown`.
7. **Production gate enforced in Core**, not only in UI: a production run needs a success rule
   with at least one body condition, and the exact confirmation text
   `"{rowsToSend} rows to {server}"` (`RunPlan.ConfirmationFor`; the server is the host alone for
   https on port 443, else `host:8443`, and `http://host[:port]` for plain http); and, unless the plan has `TestFirstRows = 0` explicitly
   acknowledged, it stops after the first N rows (default 1) awaiting `Continue()`.
8. **Runner traffic does not use any proxy** (`UseProxy = false`) unless the plan opts in.
   No redirects followed. No cookie container unless the plan opts in.
9. **No hidden transport retries.** .NET `SocketsHttpHandler` can silently re-send a request
   on a reused pooled connection that the server had closed. Writes must go on a fresh
   connection so this cannot happen. Note: a fresh connection or `Connection: close` alone does
   not stop .NET 10 re-sending a body-less request; all runner traffic goes through `HttpSender`,
   which refuses to open a second connection for the same send. Prove it with a test: a server that closes
   kept-alive connections must receive each POST exactly once.
10. **Nothing is sent on import/open/preview.** Dry run is a separate code path with no
    `HttpClient` reachable from it.

## 1. Models (`CollectionModels.cs`, `RunModels.cs`)

Close to Postman v2.1 so import/export loses nothing we support:
`RunCollection { Guid Id; string Name; List<Variable> Variables; AuthSpec? Auth; List<CollectionNode> Items; DateTime Updated; int SchemaVersion=1 }`,
`CollectionNode` = folder (`Name`, `Items`, `Auth?`) or `RequestItem`.
`RequestItem { Guid Id; string Name; string Method; string Url; List<KeyValueItem> Headers; RequestBody Body; AuthSpec? Auth; long? SourceFlowId; string? Notes; List<string> UnsupportedScripts; SuccessRule? SuccessRule }`.
`KeyValueItem { Key; Value; bool Enabled=true }`. `RequestBody { Mode: None|Raw|UrlEncoded|FormData; string? Raw; string? Language; List<KeyValueItem> Fields }`.
`AuthSpec { Type: None|Inherit|Bearer|Basic|ApiKey; Dictionary<string,string> Values }`.
`Variable { Key; Value; bool Secret; bool Enabled=true; VarType Type=Text; bool Required; EmptyPolicy Empty=Block }`
(`VarType`: Text|Number|Boolean|Json; `EmptyPolicy`: Block|EmptyString|Null).
`RunEnvironment { Guid Id; Name; List<Variable>; bool IsProduction; List<string> ProductionHosts }`.
Hosts are compared and stored in one spelling (`HostName`: lower case, `xn--` form, no dot at the end). Ledger lines
of older versions are read the same way.
A secret variable's `Value` in stored JSON is a reference; the real value lives in `SecretStore`.

## 2. Data file (`DataFileReader`)

- Inputs: CSV (comma; also detect `;` and tab by header line), JSON (array of flat objects).
  `.xlsx` is **out of scope for phase 1** (tell the user to save as CSV UTF-8).
- CSV: RFC 4180 — quoted fields, `""` escapes, embedded CR/LF in quotes, CRLF or LF line ends.
  Strip a UTF-8 BOM. First row = header. Header cells: report (not silently apply) trims and
  case-only clashes; empty or duplicate header names = error.
- Encoding: decode UTF-8 strictly. If invalid UTF-8, fail with "save the file as CSV UTF-8"
  (do not guess Windows-1252 silently). Warn on `U+FFFD` or literal `?` runs replacing letters
  in otherwise non-ASCII columns (ANSI round-trip damage). Keep ZWJ/ZWNJ and all other
  characters exactly.
- Ragged rows (more/fewer cells than header) = row error, not silent padding. Fully blank rows
  are skipped with a warning listing their line numbers.
- JSON: values keep their raw token text (`GetRawText()` for numbers/bools so `1.50` stays
  `1.50`); strings unescaped; `null` = null value (distinct from empty string); nested
  object/array = raw JSON text with kind Json.
- Caps: 50 MB, 100,000 rows, 1,000 columns → clear error. SHA-256 of the raw bytes.
- Result: `DataFile { FileName; Sha256; Columns; Rows: List<DataRow>; Warnings; Errors }`,
  `DataRow { int Number /*1-based data row*/; int Line /*file line*/; IReadOnlyList<string?> Cells; Get(column) }`.
- Cell checks (`CellChecks`, warnings attached per row/column, used by preflight):
  leading/trailing whitespace, non-breaking space, Excel scientific damage
  (`^\d(\.\d+)?E\+\d+$` → **error** when the column is a code/text), >15 digit numbers
  (info: kept exact), leading zeros in a Number-typed column (warn), formula prefix
  `= + - @` (info), ambiguous dates like `03/04/2025` (info).

## 3. Variables and rendering (`VariableResolver`, `RequestPreparer`)

- Syntax `{{name}}`; name = any chars except `{`, `}`; trim nothing inside.
- Precedence (high→low): data row > environment > collection > global. Disabled vars ignored.
- Dynamic vars `{{$guid}}`, `{{$timestamp}}`, `{{$isoTimestamp}}`, `{{$randomInt}}`: generated
  **once per row** (same value everywhere in that row) and returned in
  `PreparedRequest.Dynamic` so the journal records them and a resend reuses them.
  Unknown `$name` = problem.
- **Context-aware substitution**:
  - URL: values in path segments are percent-encoded as a path segment; in the query, as a
    query component. The host part may only come from an environment/collection variable,
    never from a data column (problem if it would).
  - Headers: value inserted as-is; CR, LF or NUL = problem.
  - Raw JSON body (Language json, or Content-Type json, or body parses as JSON after
    substitution with placeholders): tokenize to know whether each `{{x}}` sits inside a JSON
    string literal or in a bare value position.
    - Inside a string: JSON-escape the value (`"`, `\`, control chars, U+2028/9).
    - Bare position: by the variable's `VarType` — Number: value must match the JSON number
      grammar exactly and is inserted verbatim; Boolean: `true`/`false` only; Json: must parse;
      Text: problem ("put quotes around {{x}} or set its type").
    - Empty value: by `EmptyPolicy` — Block = problem; EmptyString = `""`/nothing inside a
      string; Null = `null` in a bare position (inside a string → problem).
    - After rendering, the body must parse with `JsonDocument` (problem otherwise).
  - urlencoded body: form-encode values. Other raw bodies: insert as-is.
- Leftover `{{` … `}}` after rendering anywhere = problem.
- Auth: Bearer/Basic/ApiKey resolved from variables (secrets via `SecretStore`), inherited
  folder→collection. Never log secret values; `PreparedRequest.Redacted()` masks
  Authorization, Cookie, and any header/value that came from a secret variable.
- `PreparedRequest { Method; Uri; Headers; byte[]? Body; ContentType; List<Problem> Problems; List<string> Warnings; IReadOnlyDictionary<string,string> Dynamic; string RequestHash /*SHA-256 of method+url+headers+body*/ }`.
- `Preflight.Check(...)` renders every row (no sending), returns per-row status Ready / Blocked
  (with reasons) / Skipped (duplicate key inside file, already sent per ledger, excluded),
  plus a "diff vs row 1" helper.

## 4. Sending (`HttpSender`, `SuccessRule`)

- `Task<SendResult> SendAsync(PreparedRequest, SendOptions, CancellationToken)`;
  `SendOptions { Timeout=60s; ConnectTimeout=10s; bool UseProxy=false; Uri? Proxy; bool FollowRedirects=false; bool UseCookies=false; int MaxStoredBodyBytes=1 MiB }`.
- `SendResult { Outcome; int? Status; headers; byte[] Body (capped) ; long BodyLength; string BodySha256; TimeSpan Duration; string? Error; SendPhase FailedAt }`.
- Classification: DNS failure, connection refused, TLS handshake failure **before any request
  byte was written** = `NotSent`. Anything after that without a full response (timeout, reset,
  response ended) = `Unknown`. When unsure = `Unknown`. A response = evaluate the rule.
- `SuccessRule { StatusMin=200; StatusMax=299; List<Condition> All; Condition? AlreadyExists; string? ErrorMessagePath; string? CreatedIdPath }`.
  Conditions: `JsonEquals(path, value)`, `JsonContains(path, text)`, `BodyNotContains(text)`,
  `HeaderEquals`. JSON path subset: `$.a.b[0].c`, `$['a b']`. Equality compares raw JSON text
  of numbers (`200` equals `200` and `200.0`? → compare numerically when both numbers) and
  string values exactly.
- Evaluation order: 401/403 → Failed (+ auth stop signal); 408/502/504 on a write → Unknown;
  AlreadyExists condition matches → AlreadyExists; status in range AND all conditions true →
  Success; a JSON condition on a non-JSON/empty body → Failed ("response was not JSON");
  else Failed. Reason text from `ErrorMessagePath` when present, else status + first 200 chars.
- 429/503 with `Retry-After`: Failed for that row's attempt but returns a `PauseFor` hint; the
  engine pauses and does **not** resend.

## 5. Journal, ledger, storage

- `DataDir` from `AppCatalog.DataDir` (tests set `TS_DATA_DIR`). Layout:
  `collections/<id>.json`, `environments/<id>.json`, `runs/<runId>/run.json`,
  `runs/<runId>/journal.jsonl`, `runs/<runId>/data.csv` (snapshot copy of the input bytes),
  `ledger.jsonl`.
- Atomic writes (temp + replace, keep `.bak`); load/save errors are returned, never swallowed. When a value has just
  become secret, the new content is also written to `.bak`, so the plain text stays nowhere. Replacing a file and
  removing the run lock are tried up to 6 times within about 0.6 s (Windows: a virus scanner may have the file open).
  Sending is never repeated.
- The header also holds `target` (`RunAddress`): scheme, host and port, and the path with the values of the environment
  and collection filled in. Data columns, generated values and secrets stay as `{{name}}`; no user name, no query.
  Only the four generated names of section 3 are kept as generated; another name with `$` is a normal variable.
  Run history shows, and asks the user to type, the server of the reopened engine, so a run whose header has no `target`
  (older version) is confirmed with the same text the engine expects.
- Journal JSONL records: `header` (frozen plan: request template, non-secret variables,
  mapping, rule, file name+hash, host, IsProduction, app version, machine), `sending`
  (row, attempt, request hash, dynamic values, at), `done` (row, attempt, outcome, status,
  reason, ms, created id, response snippet ≤ 4 KB redacted), `resend` (row, reason, edited
  body hash), `pause`/`resume`/`stop`/`finish`. Flush with fsync before sending
  (`FileStream.Flush(true)`; on macOS also `fcntl(F_FULLFSYNC)` via P/Invoke, ignore failure).
  Reader tolerates a torn last line.
- Ledger: on Success/AlreadyExists append `{host, requestTemplateHash, keyHash, rowHash, runId, row, at}`.
  `keyHash` = SHA-256 of the chosen business-key column values (default: none → rowHash only).
  Preflight marks rows already in the ledger for the same host+template as Skipped
  ("sent OK on <date> in run <id>") by default; the plan may include them explicitly.
  Same-file-hash + same host as an earlier run = warning.
- Rows that send the same request (`Preflight.JudgeSameRequests`). Compared is what is sent: edits of the plan included;
  `{{$guid}}`-like values and the part of the address after `#` do not count (`RowSend`, not the journaled `RequestHash`).
  - More than one row with different data and no column used by the request = plan error. Exact duplicates are one row;
    rows sent before count. A one-row file only gets the "not used" warnings.
  - All rows left to send are the same = plan error, unless another row sends something else: a row sent before, a row
    of the run that is continued, or, in a re-run, any row of the file. Then it is a warning, so a run that was accepted
    can be finished. Blocked rows, duplicates and rows that a new run leaves out prove nothing.
  - An edit of a row that is not sent now is only known by its hash (`RowOverrideHashes`, and `EarlierRowEdits` in a
    re-run). It counts as different unless it equals what the rows left send. The file itself stays refused.
  - Only some rows are the same = warning with the row numbers. Rows that differ only in headers = warning, without values.
- "Send once" without a data file is a normal run of `SendOnce.File()` (one row, no columns). Such a row is known in
  the ledger by the address and body that are sent (without `{{$guid}}`-like values, headers and sign-in). The host is
  in its one spelling, and the user name and the part after `#` are left out. Older versions hashed the address as it was
  typed: those hashes (with and without a dot at the end, `xn--` and international form) are looked up as well.
- Only one run may be active per DataDir (lock file `runs/.active`, stale-lock detection by PID and start
  time). `runs/.active.guard` is held by the system while a lock is judged and taken, so only one process can take over
  a stale lock. A lock this process gave back but could not delete does not count.

## 6. Run engine (`RunEngine`)

- `RunPlan { Collection, RequestId, Environment, DataFile, Mapping (column→variable, types, empty policy, required), RowsIncluded, DelayMs=100, StopAfterConsecutiveFailures=3, StopOnAuthFailure=true, TestFirstRows=1, ConfirmationText, SendOptions, BusinessKeyColumns, ParentRunId? }`.
- `StartAsync` validates the gate (section 0.7), writes the header, then for each Ready row:
  render → journal `sending` (fsync) → send → evaluate → journal `done` → ledger → report
  `RowResult` via `IProgress`. Pause/Resume/Stop take effect between rows; Stop during a send
  waits for that send to finish (cancel only via hard Abort, which marks the row Unknown).
- **One server per run.** `Reopen`, the start of a continued run and every resend of a reopened run compare the target in
  the header (for older headers: worked out from the variables in them) with where the rows go now. Scheme, host, port and
  the fixed path must be the same, else nothing is sent and the user is told to start a new run with the same file. When
  a secret value is part of the address, the last row sent without an edit is rendered again; only the same
  `RequestHash` proves that the address is the same.
- **One set of secrets per run.** `RunSecrets` keeps every value from the start of the run (in memory only). A resend in a
  run whose secrets changed since is refused; the run is opened again from Run history and then uses the values of now.
  `CheckSecrets` compares that same `RequestHash` to say on the continue card whether a secret is another one; nothing
  about a secret alone is stored.
- **The newest record.** A continued run reads its journal again after it has the run lock. When rows changed since it was
  opened (another window sent them), it is refused.
- **The newest request.** Before a check, Start, Continue, Resume and Resend the app compares the collection and all
  environments with the files on disk (`RunnerLibrary.CheckDiskAsync`). A change of another window is taken over and the
  rows have to be checked again; a run only stops when its own request, folder, variables or environment changed. A file
  that is gone or cannot be read, or unsaved edits in a collection that changed on disk, stop the send. Unsaved edits are
  never overwritten.
- Stops itself: N consecutive Failed/Unknown, any 401/403, `PauseFor` hint (pauses),
  `Unknown` outcome (pauses: user must decide before continuing), after TestFirstRows
  (pauses awaiting `Continue()`).
- `ResendRowAsync(row, editedBody?, editedHeaders?, reason)`: renders again with the same
  dynamic values; a row whose current state is Success/AlreadyExists/Unknown requires a
  non-empty reason; NotSent/Failed/Skipped do not. Journals `resend` then `sending`/`done`
  with attempt+1; updates state immediately.
- `CreateRerunOfFailed()` → new plan with ParentRunId and only Failed rows (current edits).
  Unknown rows only when individually listed by the caller.
- `RunStore.LoadUnfinished()` → runs whose journal has no `finish`, with per-row states, so the
  App can show "Run X stopped at row N; row N outcome Unknown". Never auto-resume. Resume
  re-checks the data file hash and refuses if it changed.
- `DryRun.Write(plan, path)` renders all rows to JSONL (redacted) — no sender reachable.

## 7. Export (`RunResultExporter`)

- Filter All/Success/Failed/Unknown/AlreadyExists/Skipped/NotSent/FailedAndUnknown.
- Columns: the **original data columns, values verbatim** (no formula protection, no trimming),
  then `_row,_status,_http,_reason,_ms,_attempts,_created_id`. UTF-8 with BOM, CRLF, RFC-4180
  quoting. Re-reading an exported failed file with `DataFileReader` must give the same cell
  values (round-trip test).
- `FileName(requestName, filter, DateTime at, Func<string,bool> exists)` →
  `<stem>_<status>_<yyyyMMdd_HHmmss>.csv`, `_2`, `_3` on collision. `ToClipboardText` = TSV.

## 8. Postman v2.1 (`PostmanCollectionFormat`) and capture (`FlowToRequest`)

- Import v2.0/v2.1: nested folders; `url` string or object (use `raw`; honour `query[].disabled`);
  `header[].disabled`; body modes raw (keep `options.raw.language`), urlencoded (with
  `disabled`), formdata (text fields; `type:file` → warning, field dropped), graphql (as raw
  JSON), none; auth bearer/basic/apikey/noauth/inherit; `variable[]`; `event[]` scripts →
  `UnsupportedScripts` + warning (never run). Simple test patterns
  `pm.response.to.have.status(N)` / `pm.expect(jsonData.a.b).to.eql(V)` may be converted to a
  `SuccessRule` suggestion (returned, not applied silently).
- Environment import (`values[]` with `enabled`, `type: secret`).
- Export v2.1: `info{name,_postman_id,schema}`, folders, url as `raw` + parsed `host/path/query`,
  `variable[]` (secrets blank unless `includeSecrets`), auth. Import→export→import round trip
  must be lossless for supported fields.
- `FlowToRequest.FromFlow(Flow f, options)`: method, URL, headers minus
  Host/Content-Length/Connection/Accept-Encoding/Transfer-Encoding/Proxy-*; body as text
  (refuse binary with a clear message); options: replace scheme+host with `{{baseUrl}}`,
  move Authorization/Cookie into secret variables `{{token}}`/`{{cookie}}`, turn top-level
  JSON body string/number fields into `{{field}}` placeholders (keeping quotes for strings,
  bare for numbers with VarType Number). Unmasked regardless of the app's mask setting.

## 9. Tests (xUnit, `TrafficScope.Tests/Runner/`)

Use `TS_DATA_DIR` temp folders and local `HttpListener` or raw `TcpListener` servers (see
`IntegrationTests.cs`). Strip HTTP_PROXY/HTTPS_PROXY/NO_PROXY env in tests that send.
Must cover every non-negotiable in section 0 with at least one test, plus the CSV fidelity
cases (007, 1.50, 1e5, 1.23E+15, 16-digit id, quotes, embedded newline, BOM, CRLF, ZWJ,
ragged, blank lines), JSON-context substitution cases, sender classification
(refused port → NotSent; accept-then-hang → Unknown on timeout; 502 POST → Unknown;
HTML 500 → Failed; 200 with error body → Failed; already-exists body → AlreadyExists),
exactly-once delivery with a connection-closing server, journal crash recovery (torn line,
sending-without-done), ledger skip, production gate, pause/stop/continue, resend guard,
export round trip, Postman round trip.
Run tests with `~/.dotnet/dotnet test` (dotnet is not on PATH).
