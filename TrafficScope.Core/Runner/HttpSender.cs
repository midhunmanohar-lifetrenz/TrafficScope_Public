using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace TrafficScope.Core.Runner;

// Owner group: send. Spec sections 0.8, 0.9 and 4.

/// <summary>
/// Sends one PreparedRequest exactly once. UseProxy=false, no redirects, no cookie container unless SendOptions opt in.
/// Writes (HttpMethods.IsWrite) go on a fresh connection (e.g. a handler per write or PooledConnectionLifetime=Zero plus
/// Connection: close) so SocketsHttpHandler can never silently re-send on a reused pooled connection (spec 0.9).
/// Classification: DNS failure / connection refused / connect timeout / TLS failure before any request byte = NotSent
/// (FailedAt Dns/Connect/Tls); anything later without a full response (timeout, reset, truncated) = Unknown; any
/// exception that cannot be classified = Unknown. A full response = Responded (rule evaluation is the caller's job).
/// Body stored up to MaxStoredBodyBytes (rest read and hashed, BodyTruncated=true). Never throws for network errors;
/// a request with Problems or a null Uri is refused as NotSent/BeforeSend without touching the network.
/// </summary>
/// <remarks>
/// Implementation notes (why a request can never be transmitted twice):
/// <list type="bullet">
/// <item>Every send uses a brand-new <see cref="SocketsHttpHandler"/> (empty connection pool) that is disposed afterwards,
/// so the request always goes on a connection that has never carried another request. SocketsHttpHandler only
/// re-sends a request transparently when it failed on a <i>reused</i> pooled HTTP/1.1 connection
/// (RequestRetryType.RetryOnConnectionFailure); a fresh connection is never retried. HTTP/1.1 is forced
/// (RequestVersionExact), so no HTTP/2 GOAWAY/REFUSED_STREAM retries either. Writes also carry Connection: close.</item>
/// <item>"No request byte written" is proven, not guessed: <see cref="SocketsHttpHandler.PlaintextStreamFilter"/> wraps
/// the plaintext stream (after TLS) in a stream that records any write attempt <i>before</i> it reaches the socket.
/// If no write was attempted the outcome is NotSent; otherwise any failure is Unknown.</item>
/// </list>
/// </remarks>
public sealed class HttpSender : IRequestSender, IDisposable
{
    readonly CookieContainer _cookies = new();
    int _disposed;

    public HttpSender() { }

    public async Task<SendResult> SendAsync(PreparedRequest request, SendOptions options, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (Volatile.Read(ref _disposed) != 0) return Refused("the sender was disposed", sw);
        if (request is null) return Refused("no request", sw);
        options ??= new SendOptions();

        // ── Refusals before touching the network ──
        if (request.Problems.Count > 0)
            return Refused("the request has problems and was not sent: " + string.Join("; ", request.Problems.Select(p => p.Message)), sw);
        if (request.Uri is null || !request.Uri.IsAbsoluteUri || (request.Uri.Scheme != Uri.UriSchemeHttp && request.Uri.Scheme != Uri.UriSchemeHttps))
            return Refused("the URL is not an absolute http(s) URL", sw);
        if (options.Timeout <= TimeSpan.Zero || options.ConnectTimeout <= TimeSpan.Zero)
            return Refused("Timeout and ConnectTimeout must be positive", sw);
        if (options.MaxStoredBodyBytes < 0)
            return Refused("MaxStoredBodyBytes must not be negative", sw);
        if (options.UseProxy && options.Proxy is not null && options.Proxy.IsLoopback && options.Proxy.Port == request.Uri.Port && request.Uri.IsLoopback)
            return Refused("the proxy points at the target itself", sw);
        if (ct.IsCancellationRequested)
            return Refused("cancelled before sending", sw);

        HttpMethod method;
        try { method = new HttpMethod((request.Method ?? "").Trim()); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { return Refused($"invalid HTTP method '{request.Method}'", sw); }
        if (method.Method.Length == 0) return Refused("empty HTTP method", sw);
        bool isWrite = HttpMethods.IsWrite(method.Method);

        var state = new SendState(request.Uri.Scheme == Uri.UriSchemeHttps);

        HttpRequestMessage msg;
        try { msg = BuildMessage(request, method, isWrite, state, out var buildError) ?? throw new BuildException(buildError!); }
        catch (BuildException be) { return Refused(be.Message, sw); }

        using var _msg = msg;
        using var handler = CreateHandler(options, state);
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        using var timeoutCts = new CancellationTokenSource(options.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        HttpResponseMessage? response = null;
        try
        {
            try
            {
                response = await invoker.SendAsync(msg, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Classify(ex, state, ct, timeoutCts, options, sw, afterHeaders: false, response: null);
            }

            state.HeadersReceived = true;
            var result = new SendResult
            {
                Status = (int)response.StatusCode,
                ReasonPhrase = response.ReasonPhrase,
                Headers = ReadHeaders(response),
                ContentType = RawHeader(response.Content.Headers, "Content-Type"),
            };

            try
            {
                await ReadBodyAsync(response, options, result, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var failed = Classify(ex, state, ct, timeoutCts, options, sw, afterHeaders: true, response: result);
                return failed;
            }

            result.Transport = TransportOutcome.Responded;
            result.FailedAt = SendPhase.None;
            result.Duration = sw.Elapsed;
            return result;
        }
        finally
        {
            response?.Dispose();
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    // ───────────────────────── request building ─────────────────────────

    sealed class BuildException(string message) : Exception(message);

    static HttpRequestMessage? BuildMessage(PreparedRequest request, HttpMethod method, bool isWrite, SendState state, out string? error)
    {
        error = null;
        var msg = new HttpRequestMessage(method, request.Uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        bool hasContentHeader = request.Headers.Any(h => IsContentHeader(h.Key));
        TrackingContent? content = null;
        if (request.Body is not null || hasContentHeader)
        {
            content = new TrackingContent(request.Body ?? Array.Empty<byte>(), state);
            msg.Content = content;
        }

        foreach (var (name, value) in request.Headers)
        {
            if (string.IsNullOrEmpty(name)) { error = "a header has an empty name"; msg.Dispose(); return null; }
            if (value is null || value.IndexOfAny(['\r', '\n', '\0']) >= 0) { error = $"header '{name}' has an invalid value"; msg.Dispose(); return null; }
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                // The contract says these are never present; refuse rather than send something other than what was previewed.
                error = $"header '{name}' is managed by the transport and must not be set";
                msg.Dispose(); return null;
            }
            if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase))
                continue; // hop-by-hop, never reaches the application; connection reuse is decided by the sender (writes: close)
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Expect", StringComparison.OrdinalIgnoreCase) || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase))
            {
                // Hop-by-hop / framing headers change how the bytes go on the wire (or can make the server answer twice).
                error = $"header '{name}' is not allowed in a runner request";
                msg.Dispose(); return null;
            }
            bool added = IsContentHeader(name)
                ? content!.Headers.TryAddWithoutValidation(name, value)
                : msg.Headers.TryAddWithoutValidation(name, value);
            if (!added)
            {
                // Never drop a header silently: what is sent must be what was previewed.
                error = $"header '{name}' could not be added (invalid name)";
                msg.Dispose(); return null;
            }
        }

        if (isWrite) msg.Headers.ConnectionClose = true;
        return msg;
    }

    static bool IsContentHeader(string name) =>
        name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Allow", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Expires", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Last-Modified", StringComparison.OrdinalIgnoreCase);

    SocketsHttpHandler CreateHandler(SendOptions options, SendState state)
    {
        var h = new SocketsHttpHandler
        {
            UseProxy = options.UseProxy,
            AllowAutoRedirect = options.FollowRedirects,
            UseCookies = options.UseCookies,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.ConnectTimeout, // also bounds the TLS handshake
            PooledConnectionLifetime = TimeSpan.Zero,
            PooledConnectionIdleTimeout = TimeSpan.Zero,
            MaxConnectionsPerServer = 1,
            Expect100ContinueTimeout = TimeSpan.Zero,
            EnableMultipleHttp2Connections = false,
            MaxAutomaticRedirections = 10,
        };
        if (options.UseProxy && options.Proxy is not null) h.Proxy = new WebProxy(options.Proxy);
        if (options.UseCookies) h.CookieContainer = _cookies;

        var connectTimeout = options.ConnectTimeout;
        bool allowRedirectConnections = options.FollowRedirects;
        h.ConnectCallback = async (ctx, token) =>
        {
            int attempt = Interlocked.Increment(ref state.ConnectAttempts);
            if (attempt > 1)
            {
                // A second connection for the same send can only be SocketsHttpHandler's hidden retry
                // (it re-sends body-less requests that died before any response byte, even on fresh connections),
                // unless an opted-in redirect is being followed after a real response. Refuse it: one send = at most one transmission.
                bool redirectAfterResponse = allowRedirectConnections && Volatile.Read(ref state.LastConnectionGotBytes);
                if (!redirectAfterResponse)
                {
                    state.HiddenRetryBlocked = true;
                    throw new HttpRequestException(HttpRequestError.ConnectionError,
                        "blocked a second connection for the same request (transport retry); the request is sent at most once");
                }
            }
            Volatile.Write(ref state.LastConnectionGotBytes, false);
            var ep = ctx.DnsEndPoint;
            using var cto = CancellationTokenSource.CreateLinkedTokenSource(token);
            cto.CancelAfter(connectTimeout);
            IPAddress[] addrs;
            if (IPAddress.TryParse(ep.Host.Trim('[', ']'), out var ip)) addrs = [ip];
            else
            {
                state.Phase = SendPhase.Dns;
                try { addrs = await Dns.GetHostAddressesAsync(ep.Host, cto.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    state.DnsFailed = true;
                    throw new HttpRequestException(HttpRequestError.NameResolutionError, $"DNS lookup failed for {ep.Host}: {ex.Message}", ex);
                }
                if (addrs.Length == 0)
                {
                    state.DnsFailed = true;
                    throw new HttpRequestException(HttpRequestError.NameResolutionError, $"DNS lookup returned no address for {ep.Host}");
                }
            }
            state.Phase = SendPhase.Connect;
            Exception? last = null;
            foreach (var a in addrs)
            {
                var s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await s.ConnectAsync(new IPEndPoint(a, ep.Port), cto.Token).ConfigureAwait(false);
                    state.Phase = state.Https ? SendPhase.Tls : SendPhase.SendingRequest;
                    state.Connected = true;
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch (Exception ex)
                {
                    s.Dispose();
                    last = ex;
                    if (token.IsCancellationRequested) throw;
                    if (cto.IsCancellationRequested) break; // connect timeout: do not try more addresses
                }
            }
            throw new HttpRequestException(HttpRequestError.ConnectionError,
                cto.IsCancellationRequested ? $"connect to {ep.Host}:{ep.Port} timed out" : $"could not connect to {ep.Host}:{ep.Port}: {last?.Message}", last);
        };
        h.PlaintextStreamFilter = (ctx, token) =>
        {
            // Called once the connection (and TLS, for https) is established; every request byte goes through here.
            state.TlsDone = true;
            state.Phase = SendPhase.SendingRequest;
            return ValueTask.FromResult<Stream>(new WriteTrackingStream(ctx.PlaintextStream, state));
        };
        return h;
    }

    // ───────────────────────── classification ─────────────────────────

    SendResult Classify(Exception ex, SendState state, CancellationToken userCt, CancellationTokenSource timeoutCts,
        SendOptions options, Stopwatch sw, bool afterHeaders, SendResult? response)
    {
        var r = response ?? new SendResult();
        r.Duration = sw.Elapsed;
        bool userAbort = userCt.IsCancellationRequested;
        bool timedOut = !userAbort && timeoutCts.IsCancellationRequested;
        string why = userAbort ? "aborted" : timedOut ? $"timed out after {options.Timeout.TotalSeconds:0.###} s" : Describe(ex);

        if (!afterHeaders && !Volatile.Read(ref state.WriteAttempted) && Volatile.Read(ref state.ConnectAttempts) <= 1)
        {
            // Proven: not one byte of the request reached the plaintext stream (the only path to the socket).
            r.Transport = TransportOutcome.NotSent;
            r.FailedAt = state.DnsFailed ? SendPhase.Dns
                : !state.Connected ? (state.Phase == SendPhase.Dns ? SendPhase.Dns : SendPhase.Connect)
                : state.Https && !state.TlsDone ? SendPhase.Tls
                : SendPhase.Connect;
            var what = r.FailedAt switch
            {
                SendPhase.Dns => "DNS lookup failed",
                SendPhase.Tls => "TLS handshake failed",
                _ => "connection failed",
            };
            r.Error = $"{what} before any request byte was sent: {why}";
            return r;
        }

        r.Transport = TransportOutcome.Unknown;
        r.FailedAt = afterHeaders ? SendPhase.ReadingResponse
            : state.ContentWritten || !state.HasContent ? SendPhase.AwaitingResponse
            : SendPhase.SendingRequest;
        var phaseText = r.FailedAt switch
        {
            SendPhase.ReadingResponse => "while reading the response",
            SendPhase.AwaitingResponse => "after the request was sent, before a response",
            _ => "while sending the request",
        };
        r.Error = $"{(userAbort ? "aborted" : timedOut ? "timed out" : "connection failed")} {phaseText}; the server may have received it ({why})"
            + (state.HiddenRetryBlocked ? " [a transport retry was blocked; the request was sent once]" : "");
        return r;
    }

    static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 4; e = e.InnerException)
            if (!string.IsNullOrWhiteSpace(e.Message) && !parts.Contains(e.Message)) parts.Add(e.Message);
        return parts.Count == 0 ? ex.GetType().Name : string.Join(" → ", parts);
    }

    static SendResult Refused(string error, Stopwatch sw) => new()
    {
        Transport = TransportOutcome.NotSent,
        FailedAt = SendPhase.BeforeSend,
        Error = error,
        Duration = sw.Elapsed,
        BodySha256 = Hashing.Sha256Hex(ReadOnlySpan<byte>.Empty),
    };

    // ───────────────────────── response ─────────────────────────

    static List<KeyValuePair<string, string>> ReadHeaders(HttpResponseMessage response)
    {
        var list = new List<KeyValuePair<string, string>>();
        foreach (var h in response.Headers.NonValidated)
            foreach (var v in h.Value) list.Add(new(h.Key, v));
        foreach (var h in response.Content.Headers.NonValidated)
            foreach (var v in h.Value) list.Add(new(h.Key, v));
        return list;
    }

    static string? RawHeader(HttpHeaders headers, string name)
    {
        if (headers.NonValidated.TryGetValues(name, out var values))
            foreach (var v in values) return v;
        return null;
    }

    static async Task ReadBodyAsync(HttpResponseMessage response, SendOptions options, SendResult result, CancellationToken ct)
    {
        var encoding = RawHeader(response.Content.Headers, "Content-Encoding")?.Trim().ToLowerInvariant();
        await using var wire = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        // Read every wire byte first (so a truncated/reset response is detected as Unknown), keeping the
        // decoded body capped. Compressed bodies are decoded so rules can read them; hash and length are of the decoded body.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var stored = new MemoryStream();
        long total = 0;
        var buf = new byte[81920];

        if (encoding is "gzip" or "x-gzip" or "deflate" or "br")
        {
            var raw = new MemoryStream();
            int n;
            while ((n = await wire.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                raw.Write(buf, 0, n);
                if (raw.Length > 256L * 1024 * 1024) throw new IOException("compressed response larger than 256 MB");
            }
            raw.Position = 0;
            Stream dec = encoding switch
            {
                "br" => new BrotliStream(raw, CompressionMode.Decompress),
                "deflate" => new ZLibStream(raw, CompressionMode.Decompress),
                _ => new GZipStream(raw, CompressionMode.Decompress),
            };
            try
            {
                using (dec)
                    while ((n = dec.Read(buf, 0, buf.Length)) > 0) Take(buf, n);
            }
            catch (InvalidDataException)
            {
                // Full response received but it does not decode: keep the raw bytes (rules will fail on it).
                hash.Dispose();
                using var h2 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                stored.SetLength(0); total = 0;
                var bytes = raw.ToArray();
                h2.AppendData(bytes);
                stored.Write(bytes, 0, (int)Math.Min(bytes.Length, options.MaxStoredBodyBytes));
                result.Body = stored.ToArray();
                result.BodyLength = bytes.Length;
                result.BodyTruncated = bytes.Length > options.MaxStoredBodyBytes;
                result.BodySha256 = Convert.ToHexStringLower(h2.GetHashAndReset());
                return;
            }
        }
        else
        {
            int n;
            while ((n = await wire.ReadAsync(buf, ct).ConfigureAwait(false)) > 0) Take(buf, n);
        }

        result.Body = stored.ToArray();
        result.BodyLength = total;
        result.BodyTruncated = total > result.Body.Length;
        result.BodySha256 = Convert.ToHexStringLower(hash.GetHashAndReset());

        void Take(byte[] b, int n)
        {
            hash.AppendData(b, 0, n);
            total += n;
            long room = options.MaxStoredBodyBytes - stored.Length;
            if (room > 0) stored.Write(b, 0, (int)Math.Min(room, n));
        }
    }

    // ───────────────────────── tracking helpers ─────────────────────────

    sealed class SendState(bool https)
    {
        public readonly bool Https = https;
        public int ConnectAttempts;
        public volatile bool DnsFailed;
        public volatile bool Connected;
        public volatile bool TlsDone;
        public bool WriteAttempted;
        public bool LastConnectionGotBytes;
        public volatile bool HiddenRetryBlocked;
        public volatile bool HasContent;
        public volatile bool ContentWritten;
        public volatile bool HeadersReceived;
        public SendPhase Phase = SendPhase.BeforeSend;
    }

    /// <summary>Records that a write was attempted before handing bytes to the real stream.</summary>
    sealed class WriteTrackingStream(Stream inner, SendState state) : Stream
    {
        void Mark() => Volatile.Write(ref state.WriteAttempted, true);
        int Got(int n) { if (n > 0) Volatile.Write(ref state.LastConnectionGotBytes, true); return n; }
        async ValueTask<int> GotAsync(ValueTask<int> t) => Got(await t.ConfigureAwait(false));
        async Task<int> GotAsync(Task<int> t) => Got(await t.ConfigureAwait(false));
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { Mark(); inner.Flush(); }
        public override Task FlushAsync(CancellationToken ct) { Mark(); return inner.FlushAsync(ct); }
        public override int Read(byte[] buffer, int offset, int count) => Got(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Got(inner.Read(buffer));
        public override int ReadByte() { int b = inner.ReadByte(); if (b >= 0) Got(1); return b; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => GotAsync(inner.ReadAsync(buffer, offset, count, ct));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => GotAsync(inner.ReadAsync(buffer, ct));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { Mark(); inner.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Mark(); inner.Write(buffer); }
        public override void WriteByte(byte value) { Mark(); inner.WriteByte(value); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Mark(); return inner.WriteAsync(buffer, offset, count, ct); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Mark(); return inner.WriteAsync(buffer, ct); }
        public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback? callback, object? st) { Mark(); return inner.BeginWrite(buffer, offset, count, callback, st); }
        public override void EndWrite(IAsyncResult asyncResult) => inner.EndWrite(asyncResult);
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>Byte content that records when the body has been fully handed to the connection.</summary>
    sealed class TrackingContent : HttpContent
    {
        readonly byte[] _bytes;
        readonly SendState _state;
        public TrackingContent(byte[] bytes, SendState state)
        {
            _bytes = bytes; _state = state;
            state.HasContent = true;
        }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await SerializeToStreamAsync(stream, context, default).ConfigureAwait(false);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            await stream.WriteAsync(_bytes, ct).ConfigureAwait(false);
            _state.ContentWritten = true;
        }
        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken ct)
        {
            stream.Write(_bytes);
            _state.ContentWritten = true;
        }
        protected override bool TryComputeLength(out long length) { length = _bytes.Length; return true; }
    }
}
