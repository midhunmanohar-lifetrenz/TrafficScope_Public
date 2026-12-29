namespace TrafficScope.Core.Runner;

/// <summary>
/// Sends one prepared request (spec 4). Implemented by <see cref="HttpSender"/>; tests use fakes.
/// Note: on .NET 10 a fresh connection, PooledConnectionLifetime=Zero or "Connection: close" is NOT enough to stop
/// SocketsHttpHandler re-sending a body-less request (it retries up to 3 times when the server closes before
/// answering). HttpSender blocks any second connection per send; all runner traffic must go through it.
/// </summary>
public interface IRequestSender
{
    /// <summary>
    /// Sends exactly once (no retries of any kind). Never throws for network errors: they are classified in
    /// <see cref="SendResult.Transport"/>. A request with Problems is refused (Transport NotSent, FailedAt BeforeSend).
    /// Cancelling <paramref name="ct"/> = hard abort: NotSent if no request byte could have been written, else Unknown.
    /// </summary>
    Task<SendResult> SendAsync(PreparedRequest request, SendOptions options, CancellationToken ct);
}

/// <summary>Time source and delays, so the engine can be tested without waiting.</summary>
public interface IClock
{
    DateTime UtcNow { get; }
    Task Delay(TimeSpan delay, CancellationToken ct);
}

/// <summary>Secret values by store name (see <see cref="SecretRefs"/>).</summary>
public interface ISecretStore
{
    string? Get(string name);
    bool Set(string name, string value);
    void Delete(string name);
}

/// <summary>Append-only crash-safe run journal (spec 5). Implemented by <see cref="RunJournal"/>.</summary>
public interface IRunJournal : IDisposable
{
    string Path { get; }
    /// <summary>
    /// Appends one JSONL record and flushes it to disk (fsync; F_FULLFSYNC on macOS) before returning.
    /// Throws (IOException etc.) when the record could not be made durable; the engine must then not send.
    /// </summary>
    void Append(JournalRecord record);
}
