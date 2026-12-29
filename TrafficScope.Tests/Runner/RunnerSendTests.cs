using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TrafficScope.Core.Runner;

namespace TrafficScope.Tests.Runner;

// Tests for the "send" group: HttpSender, SuccessRuleEvaluator, JsonPathLite (spec 0.4, 0.5, 0.8, 0.9, 4).
// Every server here is a raw TcpListener on 127.0.0.1 so the tests see exactly which bytes arrived.

/// <summary>One HTTP/1.1 request as read off the wire by <see cref="RawServer"/>.</summary>
sealed record RawRequest(string RequestLine, List<KeyValuePair<string, string>> Headers, byte[] Body, int ConnectionId, int IndexOnConnection)
{
    public string Method => RequestLine.Split(' ')[0];
    public string Target => RequestLine.Split(' ')[1];
    public string BodyText => Encoding.UTF8.GetString(Body);
    public string? Header(string name) => Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>Raw TCP HTTP server. The handler gets each accepted connection and decides what to do with it.</summary>
sealed class RawServer : IDisposable
{
    readonly TcpListener _l;
    readonly CancellationTokenSource _cts = new();
    readonly Func<RawConnection, Task> _handler;
    int _connections;
    public readonly ConcurrentQueue<RawRequest> Requests = new();
    public readonly ConcurrentQueue<byte[]> RawFirstBytes = new();
    public int Port { get; }
    public int Connections => Volatile.Read(ref _connections);

    public RawServer(Func<RawConnection, Task> handler)
    {
        _handler = handler;
        _l = new TcpListener(IPAddress.Loopback, 0);
        _l.Start();
        Port = ((IPEndPoint)_l.LocalEndpoint).Port;
        _ = AcceptLoop();
    }

    public string Url(string path = "/") => $"http://127.0.0.1:{Port}{path}";

    async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _l.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            int id = Interlocked.Increment(ref _connections);
            _ = Task.Run(async () =>
            {
                var conn = new RawConnection(c, id, this);
                try { await _handler(conn); }
                catch { /* client went away */ }
                finally { conn.Dispose(); }
            });
        }
    }

    public void Dispose() { _cts.Cancel(); try { _l.Stop(); } catch { } }
}

sealed class RawConnection : IDisposable
{
    public readonly TcpClient Client;
    public readonly NetworkStream Stream;
    public readonly int Id;
    readonly RawServer _server;
    int _index;
    readonly List<byte> _pending = new();

    public RawConnection(TcpClient c, int id, RawServer server) { Client = c; Stream = c.GetStream(); Id = id; _server = server; }

    async Task<int> FillAsync(CancellationToken ct)
    {
        var buf = new byte[8192];
        int n = await Stream.ReadAsync(buf, ct);
        if (n > 0) _pending.AddRange(buf.AsSpan(0, n).ToArray());
        return n;
    }

    /// <summary>Reads one full request (headers + Content-Length body). Null on EOF before a request line.</summary>
    public async Task<RawRequest?> ReadRequestAsync(CancellationToken ct = default)
    {
        int headerEnd;
        while ((headerEnd = IndexOf(_pending, "\r\n\r\n"u8.ToArray())) < 0)
            if (await FillAsync(ct) == 0) return null;
        var head = Encoding.ASCII.GetString(_pending.GetRange(0, headerEnd).ToArray());
        _pending.RemoveRange(0, headerEnd + 4);
        var lines = head.Split("\r\n");
        var headers = lines.Skip(1).Select(l => { int i = l.IndexOf(':'); return new KeyValuePair<string, string>(l[..i], l[(i + 1)..].Trim()); }).ToList();
        int len = int.Parse(headers.FirstOrDefault(h => h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Value ?? "0");
        while (_pending.Count < len)
            if (await FillAsync(ct) == 0) break;
        var body = _pending.GetRange(0, Math.Min(len, _pending.Count)).ToArray();
        _pending.RemoveRange(0, body.Length);
        var r = new RawRequest(lines[0], headers, body, Id, _index++);
        _server.Requests.Enqueue(r);
        return r;
    }

    public Task WriteAsync(string s) => Stream.WriteAsync(Encoding.UTF8.GetBytes(s)).AsTask();
    public Task WriteAsync(byte[] b) => Stream.WriteAsync(b).AsTask();

    public Task RespondAsync(int status, string body, string contentType = "application/json", bool keepAlive = true, params string[] extraHeaders)
        => RespondAsync(status, Encoding.UTF8.GetBytes(body), contentType, keepAlive, extraHeaders);

    public async Task RespondAsync(int status, byte[] body, string contentType = "application/json", bool keepAlive = true, params string[] extraHeaders)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status} {Reason(status)}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n");
        foreach (var h in extraHeaders) sb.Append(h).Append("\r\n");
        sb.Append("\r\n");
        await WriteAsync(sb.ToString());
        await WriteAsync(body);
        await Stream.FlushAsync();
    }

    /// <summary>Close with RST (SO_LINGER 0) instead of FIN.</summary>
    public void Reset()
    {
        Client.Client.LingerState = new LingerOption(true, 0);
        Client.Client.Close();
    }

    static string Reason(int s) => s switch { 200 => "OK", 302 => "Found", 401 => "Unauthorized", 403 => "Forbidden", 409 => "Conflict", 429 => "Too Many Requests", 500 => "Internal Server Error", 502 => "Bad Gateway", _ => "Status" };

    static int IndexOf(List<byte> hay, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= hay.Count; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++) if (hay[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    public void Dispose() { try { Client.Dispose(); } catch { } }
}

static class SendTestUtil
{
    public static PreparedRequest Req(string method, string url, string? body = null, params (string, string)[] headers)
    {
        var r = new PreparedRequest
        {
            Method = method,
            Url = url,
            Uri = new Uri(url),
            Body = body is null ? null : Encoding.UTF8.GetBytes(body),
        };
        foreach (var (k, v) in headers) r.Headers.Add(new(k, v));
        if (body is not null && !headers.Any(h => h.Item1.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            r.Headers.Add(new("Content-Type", "application/json; charset=utf-8"));
        return r;
    }

    public static SendOptions Fast(double timeoutSec = 5) => new() { Timeout = TimeSpan.FromSeconds(timeoutSec), ConnectTimeout = TimeSpan.FromSeconds(3) };

    public static int ClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public static SendResult Responded(int status, string body, params (string, string)[] headers) => new()
    {
        Transport = TransportOutcome.Responded,
        Status = status,
        Body = Encoding.UTF8.GetBytes(body),
        BodyLength = Encoding.UTF8.GetByteCount(body),
        Headers = headers.Select(h => new KeyValuePair<string, string>(h.Item1, h.Item2)).ToList(),
        BodySha256 = Hashing.Sha256Hex(body),
    };
}

public class RunnerSendTests
{
    static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);

    // ───────────────────────── exactly-once delivery (spec 0.9) ─────────────────────────

    /// <summary>
    /// The server answers the first request on a connection with "Connection: keep-alive" and then, for any further request on
    /// that same connection, reads it (counts it: the server "processed" it) and closes without answering — the classic
    /// keep-alive race. A pooled client would re-send such a request on a new connection (duplicate). HttpSender must not.
    /// </summary>
    static RawServer KeepAliveRaceServer() => new(async c =>
    {
        while (true)
        {
            var r = await c.ReadRequestAsync();
            if (r is null) return;
            if (r.IndexOnConnection == 0) await c.RespondAsync(200, "{\"status\":\"OK\",\"id\":" + c.Id + "}");
            else return; // processed, then the connection dies before the answer
        }
    });

    [Fact]
    public async Task Writes_arrive_exactly_once_on_a_server_that_closes_kept_alive_connections()
    {
        using var srv = KeepAliveRaceServer();
        using var sender = new HttpSender();
        var results = new List<SendResult>();
        for (int i = 1; i <= 6; i++)
        {
            var method = i % 3 == 0 ? "PUT" : i % 3 == 1 ? "POST" : "PATCH";
            results.Add(await sender.SendAsync(SendTestUtil.Req(method, srv.Url("/items"), $"{{\"row\":{i}}}"), SendTestUtil.Fast(), default));
        }
        // Body-less writes are the ones SocketsHttpHandler is willing to retry: include them.
        results.Add(await sender.SendAsync(SendTestUtil.Req("DELETE", srv.Url("/items/7")), SendTestUtil.Fast(), default));
        results.Add(await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/items/8/approve")), SendTestUtil.Fast(), default));
        await Task.Delay(300); // give any hidden retry a chance to show up

        var got = srv.Requests.ToList();
        Assert.Equal(8, got.Count);
        for (int i = 1; i <= 6; i++) Assert.Single(got, r => r.BodyText == $"{{\"row\":{i}}}");
        Assert.Single(got, r => r.Target == "/items/7");
        Assert.Single(got, r => r.Target == "/items/8/approve");
        Assert.All(got, r => Assert.Equal(0, r.IndexOnConnection)); // every write on a fresh connection
        Assert.All(got, r => Assert.Equal("close", r.Header("Connection")));
        Assert.Equal(8, srv.Connections);
        Assert.All(results, r => { Assert.Equal(TransportOutcome.Responded, r.Transport); Assert.Equal(200, r.Status); });
    }

    [Fact]
    public async Task Control_a_pooled_HttpClient_does_resend_on_this_server_so_the_test_above_is_meaningful()
    {
        // Proves the race server really provokes SocketsHttpHandler's hidden retry on a reused connection.
        // A plain pooled client sending body-less DELETEs: the 2nd DELETE goes on the reused connection, the server
        // processes it and hangs up, and SocketsHttpHandler silently sends it again.
        using var srv = KeepAliveRaceServer();
        using var handler = new SocketsHttpHandler { UseProxy = false, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1) };
        using var client = new HttpClient(handler);
        for (int i = 1; i <= 3; i++)
        {
            try { using var resp = await client.DeleteAsync(srv.Url($"/items/{i}")); }
            catch (HttpRequestException) { }
            await Task.Delay(50);
        }
        await Task.Delay(200);
        var got = srv.Requests.ToList();
        Assert.True(got.Count > 3, $"expected the pooled client to duplicate at least one DELETE; server saw {got.Count}");
        Assert.Contains(got.GroupBy(r => r.Target), g => g.Count() > 1);
    }

    [Fact]
    public async Task Fresh_connection_that_dies_after_the_request_is_Unknown_and_never_retried()
    {
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); /* processed, then hang up */ });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/orders"), "{\"a\":1}"), SendTestUtil.Fast(), default);
        await Task.Delay(300);
        Assert.Equal(TransportOutcome.Unknown, r.Transport);
        Assert.Equal(Outcome.Unknown, r.Outcome);
        Assert.Single(srv.Requests);
        Assert.Equal(1, srv.Connections);
        Assert.Equal(Outcome.Unknown, SuccessRuleEvaluator.Evaluate(r, new SuccessRule(), "POST", Now).Outcome);
    }

    [Fact]
    public async Task Bodyless_requests_go_once_and_get_no_hidden_retry()
    {
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); });
        using var sender = new HttpSender();
        // Without the sender's guard SocketsHttpHandler sends a body-less request up to 4 times here, even from a brand-new handler.
        foreach (var m in new[] { "GET", "DELETE", "POST", "HEAD" })
        {
            int before = srv.Requests.Count;
            var r = await sender.SendAsync(SendTestUtil.Req(m, srv.Url("/x")), SendTestUtil.Fast(), default);
            await Task.Delay(300);
            Assert.Equal(TransportOutcome.Unknown, r.Transport);
            Assert.Equal(before + 1, srv.Requests.Count);
        }
    }

    // ───────────────────────── transport classification (spec 4) ─────────────────────────

    [Fact]
    public async Task Closed_port_is_NotSent_at_connect()
    {
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", $"http://127.0.0.1:{SendTestUtil.ClosedPort()}/x", "{}"), SendTestUtil.Fast(), default);
        Assert.Equal(TransportOutcome.NotSent, r.Transport);
        Assert.Equal(SendPhase.Connect, r.FailedAt);
        Assert.Contains("before any request byte", r.Error);
        Assert.Equal(Outcome.NotSent, SuccessRuleEvaluator.Evaluate(r, new SuccessRule(), "POST", Now).Outcome);
    }

    [Fact]
    public async Task Unresolvable_host_is_NotSent_at_dns()
    {
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", "http://no-such-host.invalid/x", "{}"), SendTestUtil.Fast(), default);
        Assert.Equal(TransportOutcome.NotSent, r.Transport);
        Assert.Equal(SendPhase.Dns, r.FailedAt);
    }

    [Fact]
    public async Task Server_that_reads_and_never_answers_is_Unknown_after_timeout()
    {
        var release = new TaskCompletionSource();
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await release.Task; });
        using var sender = new HttpSender();
        var opts = SendTestUtil.Fast(); opts.Timeout = TimeSpan.FromMilliseconds(600);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/slow"), "{\"a\":1}"), opts, default);
        release.TrySetResult();
        Assert.Equal(TransportOutcome.Unknown, r.Transport);
        Assert.Equal(SendPhase.AwaitingResponse, r.FailedAt);
        Assert.Contains("timed out", r.Error);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Single(srv.Requests);
    }

    [Fact]
    public async Task Server_that_accepts_but_never_reads_is_Unknown_not_NotSent()
    {
        // The bytes sit in the server's socket buffer: they may have been delivered. Claiming NotSent here would invite a duplicate.
        var release = new TaskCompletionSource();
        using var srv = new RawServer(async c => { await release.Task; });
        using var sender = new HttpSender();
        var opts = SendTestUtil.Fast(); opts.Timeout = TimeSpan.FromMilliseconds(500);
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/x"), "{\"a\":1}"), opts, default);
        release.TrySetResult();
        Assert.Equal(TransportOutcome.Unknown, r.Transport);
    }

    [Fact]
    public async Task Server_that_closes_right_after_accept_is_Unknown_not_NotSent()
    {
        using var srv = new RawServer(c => { c.Reset(); return Task.CompletedTask; });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/x"), "{\"a\":1}"), SendTestUtil.Fast(), default);
        // The connect succeeded; whether a byte was written before the RST arrived is a race we cannot see: never NotSent
        // unless the sender proved no write was attempted.
        Assert.NotEqual(TransportOutcome.Responded, r.Transport);
        if (r.Transport == TransportOutcome.NotSent) Assert.Equal(SendPhase.Connect, r.FailedAt);
        else Assert.Equal(TransportOutcome.Unknown, r.Transport);
    }

    [Fact]
    public async Task Reset_in_the_middle_of_the_response_is_Unknown()
    {
        using var srv = new RawServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{\"status\":");
            await c.Stream.FlushAsync();
            await Task.Delay(100);
            c.Reset();
        });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/x"), "{\"a\":1}"), SendTestUtil.Fast(), default);
        Assert.Equal(TransportOutcome.Unknown, r.Transport);
        Assert.Equal(SendPhase.ReadingResponse, r.FailedAt);
        Assert.Equal(200, r.Status); // kept for the record, but the outcome is Unknown
        Assert.Equal(Outcome.Unknown, SuccessRuleEvaluator.Evaluate(r, new SuccessRule(), "POST", Now).Outcome);
        Assert.Single(srv.Requests);
    }

    [Fact]
    public async Task Response_shorter_than_its_content_length_is_Unknown()
    {
        using var srv = new RawServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 50\r\nConnection: close\r\n\r\n{\"ok\":true}");
            await c.Stream.FlushAsync();
            c.Client.Client.Shutdown(SocketShutdown.Send);
            await Task.Delay(200);
        });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/x"), "{}"), SendTestUtil.Fast(), default);
        Assert.Equal(TransportOutcome.Unknown, r.Transport);
        Assert.Equal(SendPhase.ReadingResponse, r.FailedAt);
    }

    [Fact]
    public async Task Tls_failure_before_any_request_byte_is_NotSent_and_server_never_sees_the_request()
    {
        var firstBytes = new ConcurrentQueue<string>();
        using var srv = new RawServer(async c =>
        {
            var buf = new byte[4096];
            int n = await c.Stream.ReadAsync(buf);
            firstBytes.Enqueue(Encoding.Latin1.GetString(buf, 0, n));
            await c.WriteAsync("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"); // plaintext answer to a ClientHello
            await Task.Delay(100);
        });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", $"https://127.0.0.1:{srv.Port}/x", "{\"secret\":\"payload\"}"), SendTestUtil.Fast(), default);
        Assert.Equal(TransportOutcome.NotSent, r.Transport);
        Assert.Equal(SendPhase.Tls, r.FailedAt);
        Assert.DoesNotContain(firstBytes, s => s.Contains("POST") || s.Contains("payload"));
    }

    [Fact]
    public async Task Cancelled_before_sending_is_NotSent_and_no_connection_is_made()
    {
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(200, "{}"); });
        using var sender = new HttpSender();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/x"), "{}"), SendTestUtil.Fast(), cts.Token);
        Assert.Equal(TransportOutcome.NotSent, r.Transport);
        await Task.Delay(100);
        Assert.Equal(0, srv.Connections);
    }

    [Fact]
    public async Task Hard_abort_while_waiting_for_the_response_is_Unknown()
    {
        var release = new TaskCompletionSource();
        var received = new TaskCompletionSource();
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); received.TrySetResult(); await release.Task; });
        using var sender = new HttpSender();
        using var cts = new CancellationTokenSource();
        var task = sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/x"), "{}"), SendTestUtil.Fast(30), cts.Token);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        var r = await task.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        Assert.Equal(TransportOutcome.Unknown, r.Transport);
        Assert.Contains("aborted", r.Error);
    }

    // ───────────────────────── refusals before the network ─────────────────────────

    [Fact]
    public async Task Requests_with_problems_or_bad_urls_or_bad_headers_are_refused_without_a_connection()
    {
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(200, "{}"); });
        using var sender = new HttpSender();

        var withProblem = SendTestUtil.Req("POST", srv.Url("/x"), "{}");
        withProblem.Problems.Add(new Problem(ProblemCode.UnresolvedVariable, ProblemPart.Body, "{{code}} is not set", "code"));
        var noUri = SendTestUtil.Req("POST", srv.Url("/x"), "{}"); noUri.Uri = null;
        var ftp = SendTestUtil.Req("POST", srv.Url("/x"), "{}"); ftp.Uri = new Uri("ftp://127.0.0.1/x");
        var relative = SendTestUtil.Req("POST", srv.Url("/x"), "{}"); relative.Uri = new Uri("/x", UriKind.Relative);
        var crlf = SendTestUtil.Req("POST", srv.Url("/x"), "{}", ("X-Note", "a\r\nX-Injected: 1"));
        var badName = SendTestUtil.Req("POST", srv.Url("/x"), "{}", ("Bad Name", "v"));
        var host = SendTestUtil.Req("POST", srv.Url("/x"), "{}", ("Host", "api.shop.test"));
        var te = SendTestUtil.Req("POST", srv.Url("/x"), "{}", ("Transfer-Encoding", "chunked"));
        var expect = SendTestUtil.Req("POST", srv.Url("/x"), "{}", ("Expect", "100-continue"));
        var badMethod = SendTestUtil.Req("PO ST", srv.Url("/x"), "{}");
        var emptyMethod = SendTestUtil.Req("", srv.Url("/x"), "{}");

        foreach (var req in new[] { withProblem, noUri, ftp, relative, crlf, badName, host, te, expect, badMethod, emptyMethod })
        {
            var r = await sender.SendAsync(req, SendTestUtil.Fast(), default);
            Assert.Equal(TransportOutcome.NotSent, r.Transport);
            Assert.Equal(SendPhase.BeforeSend, r.FailedAt);
            Assert.False(string.IsNullOrEmpty(r.Error));
        }
        await Task.Delay(100);
        Assert.Equal(0, srv.Connections);
    }

    // ───────────────────────── wire fidelity ─────────────────────────

    [Fact]
    public async Task Sends_exactly_the_prepared_method_target_headers_and_body()
    {
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(201, "{\"id\":\"A-1\"}", keepAlive: false); });
        using var sender = new HttpSender();
        var body = "{\"code\":\"007731\",\"price\":1.50,\"big\":12345678901234567890,\"name\":\"Zoë\u200D\"}";
        var req = SendTestUtil.Req("POST", srv.Url("/api/items?x=1%202&y=%C3%A9"), body,
            ("Content-Type", "application/json; charset=UTF-8"), ("Authorization", "Bearer t0k"), ("X-Trace", "  spaced  "), ("Accept", "application/json"));
        var r = await sender.SendAsync(req, SendTestUtil.Fast(), default);
        Assert.Equal(TransportOutcome.Responded, r.Transport);
        Assert.Equal(201, r.Status);

        var got = Assert.Single(srv.Requests);
        Assert.Equal("POST /api/items?x=1%202&y=%C3%A9 HTTP/1.1", got.RequestLine);
        Assert.Equal(Encoding.UTF8.GetBytes(body), got.Body);
        Assert.Equal("application/json; charset=UTF-8", got.Header("Content-Type"));
        Assert.Equal("Bearer t0k", got.Header("Authorization"));
        Assert.Equal("spaced", got.Header("X-Trace")); // the test parser trims around the value
        Assert.Equal(Encoding.UTF8.GetByteCount(body).ToString(), got.Header("Content-Length"));
        Assert.Null(got.Header("User-Agent"));
        Assert.Null(got.Header("Accept-Encoding"));
        Assert.Null(got.Header("Cookie"));
        Assert.Null(got.Header("Expect"));
        Assert.Equal($"127.0.0.1:{srv.Port}", got.Header("Host"));
    }

    [Fact]
    public async Task Unknown_methods_are_treated_as_writes_and_use_Connection_close()
    {
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(502, "<html>bad gateway</html>", "text/html"); });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("PURGE", srv.Url("/x")), SendTestUtil.Fast(), default);
        Assert.Equal("close", Assert.Single(srv.Requests).Header("Connection"));
        Assert.Equal(Outcome.Unknown, SuccessRuleEvaluator.Evaluate(r, new SuccessRule(), "PURGE", Now).Outcome);
    }

    [Fact]
    public async Task Response_headers_keep_every_value_and_content_type()
    {
        using var srv = new RawServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.RespondAsync(200, "{}", "application/json; charset=utf-8", false, "Set-Cookie: a=1", "Set-Cookie: b=2", "X-Request-Id: r-9");
        });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("GET", srv.Url("/")), SendTestUtil.Fast(), default);
        Assert.True(2 == r.Headers.Count(h => h.Key == "Set-Cookie"), string.Join(" | ", r.Headers.Select(h => h.Key + "=" + h.Value)));
        Assert.Contains(r.Headers, h => h.Key.Equals("X-Request-Id", StringComparison.OrdinalIgnoreCase) && h.Value == "r-9");
        Assert.Equal("application/json; charset=utf-8", r.ContentType);
        Assert.Equal("OK", r.ReasonPhrase);
    }

    [Fact]
    public async Task Body_is_capped_but_length_and_sha256_cover_the_full_body()
    {
        var big = new byte[300_000];
        new Random(7).NextBytes(big);
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(200, big, "application/octet-stream", false); });
        using var sender = new HttpSender();
        var opts = SendTestUtil.Fast(); opts.MaxStoredBodyBytes = 1000;
        var r = await sender.SendAsync(SendTestUtil.Req("GET", srv.Url("/")), opts, default);
        Assert.Equal(TransportOutcome.Responded, r.Transport);
        Assert.Equal(1000, r.Body.Length);
        Assert.Equal(big.AsSpan(0, 1000).ToArray(), r.Body);
        Assert.Equal(big.Length, r.BodyLength);
        Assert.True(r.BodyTruncated);
        Assert.Equal(Hashing.Sha256Hex(big), r.BodySha256);

        var full = await sender.SendAsync(SendTestUtil.Req("GET", srv.Url("/")), SendTestUtil.Fast(), default);
        Assert.False(full.BodyTruncated);
        Assert.Equal(big, full.Body);
    }

    [Fact]
    public async Task A_truncated_body_never_counts_as_success()
    {
        var json = "{\"status\":\"OK\",\"pad\":\"" + new string('x', 5000) + "\",\"status2\":\"ERROR\"}";
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(200, json, keepAlive: false); });
        using var sender = new HttpSender();
        var opts = SendTestUtil.Fast(); opts.MaxStoredBodyBytes = 100;
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/"), "{}"), opts, default);
        Assert.True(r.BodyTruncated);
        var json1 = SuccessRuleEvaluator.Evaluate(r, new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } }, "POST", Now);
        // 2xx that could not be judged: Unknown (never Failed, which a re-run of failed rows would post again)
        Assert.Equal(Outcome.Unknown, json1.Outcome);
        Assert.Contains("too large", json1.Reason);
        var notContains = SuccessRuleEvaluator.Evaluate(r, new SuccessRule { All = { Condition.BodyNotContains("ERROR") } }, "POST", Now);
        Assert.Equal(Outcome.Unknown, notContains.Outcome);
        // a condition that can be judged and fails still gives Failed
        var header = SuccessRuleEvaluator.Evaluate(r, new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK"), Condition.HeaderEquals("X-Nope", "1") } }, "POST", Now);
        Assert.Equal(Outcome.Failed, header.Outcome);
    }

    [Fact]
    public async Task Gzip_response_is_decoded_for_rules()
    {
        var json = Encoding.UTF8.GetBytes("{\"head\":{\"StatusValue\":200}}");
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(json);
        using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(200, ms.ToArray(), "application/json", false, "Content-Encoding: gzip"); });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/"), "{}", ("Accept-Encoding", "gzip")), SendTestUtil.Fast(), default);
        Assert.Equal(json, r.Body);
        Assert.Equal(Hashing.Sha256Hex(json), r.BodySha256);
        Assert.Equal(Outcome.Success, SuccessRuleEvaluator.Evaluate(r, new SuccessRule { All = { Condition.JsonEquals("$.head.StatusValue", "200") } }, "POST", Now).Outcome);
    }

    [Fact]
    public async Task Redirects_are_not_followed_and_the_reason_names_the_location()
    {
        using var srv = new RawServer(async c =>
        {
            var r = await c.ReadRequestAsync();
            if (r!.Target == "/start") await c.RespondAsync(302, "", "text/plain", false, "Location: /target");
            else await c.RespondAsync(200, "{\"status\":\"OK\"}", keepAlive: false);
        });
        using var sender = new HttpSender();
        var res = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/start"), "{}"), SendTestUtil.Fast(), default);
        await Task.Delay(100);
        Assert.Equal(302, res.Status);
        Assert.Single(srv.Requests);
        var ev = SuccessRuleEvaluator.Evaluate(res, new SuccessRule(), "POST", Now);
        Assert.Equal(Outcome.Failed, ev.Outcome);
        Assert.Contains("/target", ev.Reason);
        Assert.Contains("302", ev.Reason);
    }

    [Fact]
    public async Task Opted_in_redirects_are_followed_without_weakening_the_retry_guard()
    {
        using var srv = new RawServer(async c =>
        {
            var r = await c.ReadRequestAsync();
            if (r!.Target == "/start") await c.RespondAsync(302, "", "text/plain", false, "Location: /target");
            else await c.RespondAsync(200, "{\"status\":\"OK\"}", keepAlive: false);
        });
        using var sender = new HttpSender();
        var opts = SendTestUtil.Fast(); opts.FollowRedirects = true;
        var res = await sender.SendAsync(SendTestUtil.Req("GET", srv.Url("/start")), opts, default);
        Assert.Equal(TransportOutcome.Responded, res.Transport);
        Assert.Equal(200, res.Status);
        Assert.Equal(new[] { "/start", "/target" }, srv.Requests.Select(r => r.Target).ToArray());

        // Even with redirects on, a request that dies before any response byte is not re-sent.
        using var dead = new RawServer(async c => { await c.ReadRequestAsync(); });
        var d = await sender.SendAsync(SendTestUtil.Req("DELETE", dead.Url("/items/1")), opts, default);
        await Task.Delay(300);
        Assert.Equal(TransportOutcome.Unknown, d.Transport);
        Assert.Single(dead.Requests);
    }

    [Fact]
    public async Task Untrusted_certificate_is_NotSent_at_tls_and_no_request_is_decrypted()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=127.0.0.1", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var tmp = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            tmp.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "t"), "t");
        var decrypted = new ConcurrentQueue<string>();
        using var srv = new RawServer(async c =>
        {
            using var ssl = new System.Net.Security.SslStream(c.Stream);
            try
            {
                await ssl.AuthenticateAsServerAsync(cert);
                var buf = new byte[4096];
                int n = await ssl.ReadAsync(buf);
                decrypted.Enqueue(Encoding.UTF8.GetString(buf, 0, n));
            }
            catch { }
        });
        using var sender = new HttpSender();
        var r = await sender.SendAsync(SendTestUtil.Req("POST", $"https://127.0.0.1:{srv.Port}/x", "{\"a\":1}"), SendTestUtil.Fast(), default);
        await Task.Delay(100);
        Assert.Equal(TransportOutcome.NotSent, r.Transport);
        Assert.Equal(SendPhase.Tls, r.FailedAt);
        Assert.DoesNotContain(decrypted, t => t.Length > 0);
    }

    [Fact]
    public async Task No_cookie_container_by_default()
    {
        using var srv = new RawServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.RespondAsync(200, "{}", "application/json", false, "Set-Cookie: sid=abc; Path=/");
        });
        using var sender = new HttpSender();
        await sender.SendAsync(SendTestUtil.Req("GET", srv.Url("/a")), SendTestUtil.Fast(), default);
        await sender.SendAsync(SendTestUtil.Req("GET", srv.Url("/b")), SendTestUtil.Fast(), default);
        Assert.All(srv.Requests, r => Assert.Null(r.Header("Cookie")));

        // Opted in: the cookie comes back on the next request.
        using var srv2 = new RawServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.RespondAsync(200, "{}", "application/json", false, "Set-Cookie: sid=abc; Path=/");
        });
        var opts = SendTestUtil.Fast(); opts.UseCookies = true;
        await sender.SendAsync(SendTestUtil.Req("GET", srv2.Url("/a")), opts, default);
        await sender.SendAsync(SendTestUtil.Req("GET", srv2.Url("/b")), opts, default);
        Assert.Equal("sid=abc", srv2.Requests.Last().Header("Cookie"));
    }

    [Fact]
    public async Task End_to_end_classification_against_a_real_server()
    {
        using var srv = new RawServer(async c =>
        {
            var r = await c.ReadRequestAsync();
            switch (r!.Target)
            {
                case "/502": await c.RespondAsync(502, "<html><body>Bad Gateway</body></html>", "text/html", false); break;
                case "/401": await c.RespondAsync(401, "{\"message\":\"token expired\"}", keepAlive: false); break;
                case "/500": await c.RespondAsync(500, "<html><body><h1>Internal Server Error</h1></body></html>", "text/html", false); break;
                case "/dup": await c.RespondAsync(409, "{\"error\":\"DUPLICATE\"}", keepAlive: false); break;
                default: await c.RespondAsync(200, "{\"head\":{\"StatusValue\":400,\"Message\":\"Patient id is invalid\"}}", keepAlive: false); break;
            }
        });
        using var sender = new HttpSender();
        var rule = new SuccessRule
        {
            All = { Condition.JsonEquals("$.head.StatusValue", "200") },
            AlreadyExists = Condition.JsonEqualsText("$.error", "DUPLICATE"),
            ErrorMessagePath = "$.head.Message",
        };
        async Task<RuleEvaluation> Ev(string method, string path)
        {
            var res = await sender.SendAsync(SendTestUtil.Req(method, srv.Url(path), method == "GET" ? null : "{}"), SendTestUtil.Fast(), default);
            return SuccessRuleEvaluator.Evaluate(res, rule, method, Now);
        }
        Assert.Equal(Outcome.Unknown, (await Ev("POST", "/502")).Outcome);
        Assert.Equal(Outcome.Failed, (await Ev("GET", "/502")).Outcome);
        var auth = await Ev("POST", "/401");
        Assert.Equal(Outcome.Failed, auth.Outcome);
        Assert.True(auth.AuthFailure);
        var html = await Ev("POST", "/500");
        Assert.Equal(Outcome.Failed, html.Outcome);
        Assert.Contains("HTTP 500", html.Reason);
        Assert.Equal(Outcome.AlreadyExists, (await Ev("POST", "/dup")).Outcome);
        var bodyErr = await Ev("POST", "/ok");
        Assert.Equal(Outcome.Failed, bodyErr.Outcome);
        Assert.Contains("Patient id is invalid", bodyErr.Reason);
    }

    // ───────────────────────── success rule evaluation (spec 4) ─────────────────────────

    [Theory]
    [InlineData(502)]
    [InlineData(504)]
    [InlineData(408)]
    public void Gateway_and_timeout_statuses_are_Unknown_on_writes_and_Failed_on_reads(int status)
    {
        var res = SendTestUtil.Responded(status, "<html>gateway</html>");
        foreach (var m in new[] { "POST", "PUT", "PATCH", "DELETE", "post", "MERGE" })
            Assert.Equal(Outcome.Unknown, SuccessRuleEvaluator.Evaluate(res, new SuccessRule(), m, Now).Outcome);
        foreach (var m in new[] { "GET", "HEAD", "OPTIONS" })
            Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(res, new SuccessRule(), m, Now).Outcome);
    }

    [Fact]
    public void Gateway_statuses_beat_an_already_exists_match_and_a_wide_status_range()
    {
        var rule = new SuccessRule { StatusMin = 200, StatusMax = 599, AlreadyExists = Condition.JsonContains("$.e", "DUP") };
        var res = SendTestUtil.Responded(502, "{\"e\":\"DUP\"}");
        Assert.Equal(Outcome.Unknown, SuccessRuleEvaluator.Evaluate(res, rule, "POST", Now).Outcome);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public void Auth_statuses_are_Failed_with_the_auth_flag_even_if_the_rule_would_accept_them(int status)
    {
        var rule = new SuccessRule { StatusMin = 200, StatusMax = 499 };
        var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(status, "{\"status\":\"OK\"}"), rule, "POST", Now);
        Assert.Equal(Outcome.Failed, ev.Outcome);
        Assert.True(ev.AuthFailure);
        Assert.Contains(status.ToString(), ev.Reason);
    }

    [Fact]
    public void Html_500_is_Failed_with_status_and_a_short_snippet()
    {
        var html = "<html>\n<body>\n<h1>Server Error</h1>" + new string('z', 1000) + "</body></html>";
        var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(500, html), new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } }, "POST", Now);
        Assert.Equal(Outcome.Failed, ev.Outcome);
        Assert.StartsWith("HTTP 500", ev.Reason);
        Assert.Contains("<html> <body> <h1>Server Error</h1>", ev.Reason);
        Assert.True(ev.Reason!.Length < 300);
    }

    [Fact]
    public void Ok_status_with_an_error_body_is_Failed_with_the_server_message()
    {
        var rule = new SuccessRule { All = { Condition.JsonEquals("$.head.StatusValue", "200") }, ErrorMessagePath = "$.head.Message" };
        var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(200, "{\"head\":{\"StatusValue\":400,\"Message\":\"Duplicate MRN\"}}"), rule, "POST", Now);
        Assert.Equal(Outcome.Failed, ev.Outcome);
        Assert.StartsWith("Duplicate MRN", ev.Reason);
        Assert.Contains("HTTP 200", ev.Reason);
        Assert.Contains("actual 400", ev.Reason);
        Assert.Contains(ev.Details, d => !d.Passed && d.Actual == "400");

        var ok = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(200, "{\"head\":{\"StatusValue\":200.0}}"), rule, "POST", Now);
        Assert.Equal(Outcome.Success, ok.Outcome);
    }

    [Fact]
    public void Error_reason_without_message_path_is_status_plus_first_200_chars()
    {
        var body = "{\"error\":\"" + new string('e', 500) + "\"}";
        var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(400, body), new SuccessRule(), "POST", Now);
        Assert.Equal(Outcome.Failed, ev.Outcome);
        Assert.StartsWith("HTTP 400: {\"error\":\"eee", ev.Reason);
        Assert.True(ev.Reason!.Length <= "HTTP 400: ".Length + 201);
    }

    [Fact]
    public void Already_exists_condition_gives_AlreadyExists_and_keeps_the_id()
    {
        var rule = new SuccessRule
        {
            All = { Condition.JsonEqualsText("$.status", "OK") },
            AlreadyExists = Condition.JsonContains("$.message", "already exists"),
            CreatedIdPath = "$.id",
        };
        var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(409, "{\"message\":\"Patient already exists\",\"id\":\"P-77\"}"), rule, "POST", Now);
        Assert.Equal(Outcome.AlreadyExists, ev.Outcome);
        Assert.Equal("P-77", ev.CreatedId);

        var miss = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(409, "{\"message\":\"conflict\"}"), rule, "POST", Now);
        Assert.Equal(Outcome.Failed, miss.Outcome);
    }

    [Fact]
    public void Success_records_the_created_id_exactly()
    {
        var rule = new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") }, CreatedIdPath = "$.data['new id']" };
        var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(201, "{\"status\":\"OK\",\"data\":{\"new id\":12345678901234567890}}"), rule, "POST", Now);
        Assert.Equal(Outcome.Success, ev.Outcome);
        Assert.Equal("12345678901234567890", ev.CreatedId); // raw text, no double rounding
        Assert.Null(ev.Reason);
    }

    [Fact]
    public void Rate_limits_with_Retry_After_give_a_pause_hint_and_Failed()
    {
        var r429 = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(429, "slow down", ("Retry-After", "30")), new SuccessRule(), "POST", Now);
        Assert.Equal(Outcome.Failed, r429.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(30), r429.PauseFor);

        var date = Now.AddMinutes(2).ToString("r");
        var r503 = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(503, "", ("retry-after", date)), new SuccessRule(), "POST", Now);
        Assert.Equal(Outcome.Failed, r503.Outcome);
        Assert.Equal(TimeSpan.FromMinutes(2), r503.PauseFor);

        var none = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(429, "slow down"), new SuccessRule(), "POST", Now);
        Assert.Equal(Outcome.Failed, none.Outcome);
        Assert.Null(none.PauseFor);
    }

    [Fact]
    public void ParseRetryAfter_handles_seconds_dates_and_junk()
    {
        KeyValuePair<string, string>[] H(string v) => [new("Retry-After", v)];
        Assert.Equal(TimeSpan.FromSeconds(120), SuccessRuleEvaluator.ParseRetryAfter(H("120"), Now));
        Assert.Equal(TimeSpan.Zero, SuccessRuleEvaluator.ParseRetryAfter(H("0"), Now));
        Assert.Equal(TimeSpan.FromSeconds(90), SuccessRuleEvaluator.ParseRetryAfter(H(Now.AddSeconds(90).ToString("r")), Now));
        Assert.Equal(TimeSpan.Zero, SuccessRuleEvaluator.ParseRetryAfter(H(Now.AddSeconds(-90).ToString("r")), Now));
        Assert.Null(SuccessRuleEvaluator.ParseRetryAfter(H("-5"), Now));
        Assert.Null(SuccessRuleEvaluator.ParseRetryAfter(H("1.5"), Now));
        Assert.Null(SuccessRuleEvaluator.ParseRetryAfter(H("soon"), Now));
        Assert.Null(SuccessRuleEvaluator.ParseRetryAfter(H(""), Now));
        Assert.Null(SuccessRuleEvaluator.ParseRetryAfter(H("99999999999999999999"), Now));
        Assert.Null(SuccessRuleEvaluator.ParseRetryAfter([], Now));
    }

    [Fact]
    public void Transport_outcomes_pass_through_unchanged()
    {
        var notSent = new SendResult { Transport = TransportOutcome.NotSent, Error = "refused", FailedAt = SendPhase.Connect };
        var unknown = new SendResult { Transport = TransportOutcome.Unknown, Error = "timed out", FailedAt = SendPhase.AwaitingResponse, Status = 200 };
        var e1 = SuccessRuleEvaluator.Evaluate(notSent, new SuccessRule(), "POST", Now);
        var e2 = SuccessRuleEvaluator.Evaluate(unknown, new SuccessRule(), "POST", Now);
        Assert.Equal((Outcome.NotSent, "refused"), (e1.Outcome, e1.Reason));
        Assert.Equal((Outcome.Unknown, "timed out"), (e2.Outcome, e2.Reason));
        // A "responded" result with no status cannot be judged.
        Assert.Equal(Outcome.Unknown, SuccessRuleEvaluator.Evaluate(new SendResult { Transport = TransportOutcome.Responded }, new SuccessRule(), "POST", Now).Outcome);
    }

    [Fact]
    public void Invalid_rule_with_a_response_is_Unknown_never_Success_or_Failed()
    {
        var rule = new SuccessRule { All = { Condition.JsonEquals("$.status", "OK") } }; // unquoted: not a JSON literal
        var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(200, "{\"status\":\"OK\"}"), rule, "POST", Now);
        Assert.Equal(Outcome.Unknown, ev.Outcome);
        Assert.Contains("rule is invalid", ev.Reason);
    }

    [Fact]
    public void Json_conditions_on_non_json_or_empty_bodies_fail_with_a_clear_reason()
    {
        var rule = new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } };
        foreach (var body in new[] { "", "<html>OK</html>", "status: OK", "{\"status\":\"OK\",}", "{\"status\":\"OK\"} trailing" })
        {
            var ev = SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(200, body), rule, "POST", Now);
            Assert.Equal(Outcome.Failed, ev.Outcome);
            Assert.Contains("response was not JSON", ev.Reason);
        }
        // Status-only rule: a 2xx with an empty body is fine.
        Assert.Equal(Outcome.Success, SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(204, ""), new SuccessRule(), "DELETE", Now).Outcome);
    }

    [Fact]
    public void Duplicate_keys_in_a_response_make_it_ambiguous_and_never_Success()
    {
        var rule = new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } };
        foreach (var body in new[] { "{\"status\":\"ERROR\",\"status\":\"OK\"}", "{\"status\":\"OK\",\"status\":\"ERROR\"}" })
            Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(200, body), rule, "POST", Now).Outcome);
    }

    [Fact]
    public void Status_outside_the_range_fails_even_when_conditions_pass()
    {
        var rule = new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } };
        Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(400, "{\"status\":\"OK\"}"), rule, "POST", Now).Outcome);
        Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(300, "{\"status\":\"OK\"}"), rule, "POST", Now).Outcome);
        Assert.Equal(Outcome.Success, SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(299, "{\"status\":\"OK\"}"), rule, "POST", Now).Outcome);
    }

    [Fact]
    public void Every_condition_must_pass()
    {
        var rule = new SuccessRule
        {
            All =
            {
                Condition.JsonEqualsText("$.status", "OK"),
                Condition.BodyNotContains("\"errors\""),
                Condition.HeaderEquals("x-result", "created"),
                Condition.JsonContains("$.msg", "saved"),
            },
        };
        var good = SendTestUtil.Responded(200, "{\"status\":\"OK\",\"msg\":\"Record saved\"}", ("X-Result", "created"));
        Assert.Equal(Outcome.Success, SuccessRuleEvaluator.Evaluate(good, rule, "POST", Now).Outcome);
        var withErrors = SendTestUtil.Responded(200, "{\"status\":\"OK\",\"msg\":\"Record saved\",\"errors\":[1]}", ("X-Result", "created"));
        Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(withErrors, rule, "POST", Now).Outcome);
        var wrongHeader = SendTestUtil.Responded(200, "{\"status\":\"OK\",\"msg\":\"Record saved\"}", ("X-Result", "Created"));
        Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(wrongHeader, rule, "POST", Now).Outcome);
        var noHeader = SendTestUtil.Responded(200, "{\"status\":\"OK\",\"msg\":\"Record saved\"}");
        Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(noHeader, rule, "POST", Now).Outcome);
        var ok2 = SendTestUtil.Responded(200, "{\"status\":\"ok\",\"msg\":\"Record saved\"}", ("X-Result", "created"));
        Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(ok2, rule, "POST", Now).Outcome); // strings are case-sensitive
    }

    [Fact]
    public void Missing_path_is_a_failed_condition_not_a_match()
    {
        var rule = new SuccessRule { All = { Condition.JsonEquals("$.status", "null") } };
        Assert.Equal(Outcome.Failed, SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(200, "{}"), rule, "POST", Now).Outcome);
        Assert.Equal(Outcome.Success, SuccessRuleEvaluator.Evaluate(SendTestUtil.Responded(200, "{\"status\":null}"), rule, "POST", Now).Outcome);
    }

    [Fact]
    public void Utf8_bom_in_a_json_response_is_accepted()
    {
        var res = SendTestUtil.Responded(200, "{\"status\":\"OK\"}");
        res.Body = [0xEF, 0xBB, 0xBF, .. res.Body];
        Assert.Equal(Outcome.Success, SuccessRuleEvaluator.Evaluate(res, new SuccessRule { All = { Condition.JsonEqualsText("$.status", "OK") } }, "POST", Now).Outcome);
    }

    // ───────────────────────── JSON value equality ─────────────────────────

    static bool Eq(string actualJson, string expected)
    {
        using var d = JsonDocument.Parse(actualJson);
        return SuccessRuleEvaluator.JsonValueEquals(d.RootElement, expected);
    }

    [Theory]
    [InlineData("200", "200", true)]
    [InlineData("200", "200.0", true)]
    [InlineData("200.0", "200", true)]
    [InlineData("200", "2e2", true)]
    [InlineData("200", "2.00E+2", true)]
    [InlineData("0", "-0", true)]
    [InlineData("0.0", "0e10", true)]
    [InlineData("1.50", "1.5", true)]
    [InlineData("200", "200.00000000000000000001", false)]
    [InlineData("12345678901234567890", "12345678901234567891", false)] // equal as double
    [InlineData("9007199254740993", "9007199254740992", false)]
    [InlineData("0.1", "0.10000000000000001", false)]
    [InlineData("-1", "1", false)]
    [InlineData("1e400", "10e399", true)] // beyond double range
    [InlineData("200", "\"200\"", false)]
    [InlineData("\"200\"", "200", false)]
    [InlineData("\"OK\"", "\"OK\"", true)]
    [InlineData("\"OK\"", "\"ok\"", false)]
    [InlineData("\"caf\\u00e9\"", "\"café\"", true)]
    [InlineData("\"OK \"", "\"OK\"", false)]
    [InlineData("true", "true", true)]
    [InlineData("true", "\"true\"", false)]
    [InlineData("false", "0", false)]
    [InlineData("null", "null", true)]
    [InlineData("null", "\"\"", false)]
    [InlineData("\"\"", "null", false)]
    [InlineData("[1,2]", "[1, 2.0]", true)]
    [InlineData("[1,2]", "[2,1]", false)]
    [InlineData("{\"a\":1,\"b\":[true]}", "{ \"b\": [true], \"a\": 1.0 }", true)]
    [InlineData("{\"a\":1}", "{\"a\":1,\"b\":2}", false)]
    [InlineData("200", "OK", false)] // not a JSON literal
    [InlineData("200", "", false)]
    public void JsonValueEquals_compares_exactly(string actual, string expected, bool equal)
        => Assert.Equal(equal, Eq(actual, expected));

    // ───────────────────────── JSON path ─────────────────────────

    const string Doc = "{\"a\":{\"b\":[{\"c\":1},{\"c\":2}]},\"a b\":\"space\",\"x.y\":\"dot\",\"it's\":\"quote\",\"q\\\"d\":\"dq\",\"Status\":\"upper\",\"status\":\"lower\",\"arr\":[[10,20],[30]],\"0\":\"zero-key\"}";

    [Theory]
    [InlineData("$.a.b[0].c", "1")]
    [InlineData("$.a.b[1].c", "2")]
    [InlineData("$['a b']", "\"space\"")]
    [InlineData("$[\"a b\"]", "\"space\"")]
    [InlineData("$['x.y']", "\"dot\"")]
    [InlineData("$['it\\'s']", "\"quote\"")]
    [InlineData("$[\"it's\"]", "\"quote\"")]
    [InlineData("$['q\"d']", "\"dq\"")]
    [InlineData("$[\"q\\\"d\"]", "\"dq\"")]
    [InlineData("$['a']['b'][0]['c']", "1")]
    [InlineData("$.a['b'][1].c", "2")]
    [InlineData("$.Status", "\"upper\"")]
    [InlineData("$.status", "\"lower\"")]
    [InlineData("$.arr[0][1]", "20")]
    [InlineData("$.0", "\"zero-key\"")]
    [InlineData("$['0']", "\"zero-key\"")]
    public void JsonPath_selects(string path, string expectedRaw)
    {
        using var d = JsonDocument.Parse(Doc);
        var s = JsonPathLite.Select(d.RootElement, path);
        Assert.Null(s.Error);
        Assert.True(s.Found, path);
        Assert.Equal(expectedRaw, s.Value.GetRawText());
    }

    [Theory]
    [InlineData("$.a.b[2].c")]
    [InlineData("$.A")]
    [InlineData("$.STATUS")]
    [InlineData("$.a.b.c")]
    [InlineData("$.arr[0][5]")]
    [InlineData("$[0]")] // index on an object is not a property lookup
    [InlineData("$.a.b[0].c.d")]
    public void JsonPath_missing_is_not_found_without_error(string path)
    {
        using var d = JsonDocument.Parse(Doc);
        var s = JsonPathLite.Select(d.RootElement, path);
        Assert.Null(s.Error);
        Assert.False(s.Found);
        Assert.False(JsonPathLite.TrySelect(d.RootElement, path, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a.b")]
    [InlineData("status")]
    [InlineData(" $.a")]
    [InlineData("$.")]
    [InlineData("$..a")]
    [InlineData("$.a.")]
    [InlineData("$[*]")]
    [InlineData("$.*")]
    [InlineData("$[-1]")]
    [InlineData("$[01]")]
    [InlineData("$[1.5]")]
    [InlineData("$[abc]")]
    [InlineData("$['a")]
    [InlineData("$['a'")]
    [InlineData("$[")]
    [InlineData("$a")]
    [InlineData("$.a b")]
    [InlineData("$.a[?(@.c==1)]")]
    [InlineData("$[99999999999]")]
    [InlineData("$['a\\x']")]
    public void JsonPath_rejects_invalid_syntax(string path)
    {
        Assert.False(JsonPathLite.TryParse(path, out _, out var err));
        Assert.False(string.IsNullOrEmpty(err));
        using var d = JsonDocument.Parse(Doc);
        var s = JsonPathLite.Select(d.RootElement, path);
        Assert.False(s.Found);
        Assert.NotNull(s.Error);
    }

    [Fact]
    public void JsonPath_parses_segments()
    {
        Assert.True(JsonPathLite.TryParse("$.a['b c'][3]", out var segs, out var err));
        Assert.Null(err);
        Assert.Equal(new[] { new JsonPathSegment("a", null), new JsonPathSegment("b c", null), new JsonPathSegment(null, 3) }, segs);
        Assert.True(JsonPathLite.TryParse("$", out var root, out _));
        Assert.Empty(root);
        using var d = JsonDocument.Parse("[1]");
        Assert.True(JsonPathLite.TrySelect(d.RootElement, "$", out var v));
        Assert.Equal("[1]", v.GetRawText());
    }

    [Fact]
    public void JsonPath_property_duplicated_in_the_object_is_not_found()
    {
        using var d = JsonDocument.Parse("{\"s\":1,\"s\":2}");
        Assert.False(JsonPathLite.TrySelect(d.RootElement, "$.s", out _));
    }

    // ───────────────────────── rule validation ─────────────────────────

    [Fact]
    public void Validate_accepts_a_good_rule()
    {
        var rule = new SuccessRule
        {
            All = { Condition.JsonEqualsText("$.status", "OK"), Condition.JsonEquals("$.head['code']", "200"), Condition.BodyNotContains("error"), Condition.HeaderEquals("X-Ok", "1") },
            AlreadyExists = Condition.JsonContains("$.message", "exists"),
            ErrorMessagePath = "$.message",
            CreatedIdPath = "$.data.id",
        };
        Assert.Empty(SuccessRuleEvaluator.Validate(rule));
        Assert.Empty(SuccessRuleEvaluator.Validate(new SuccessRule()));
    }

    [Fact]
    public void Validate_reports_every_kind_of_bad_rule()
    {
        static List<string> V(SuccessRule r) => SuccessRuleEvaluator.Validate(r);
        Assert.NotEmpty(V(new SuccessRule { StatusMin = 300, StatusMax = 200 }));
        Assert.NotEmpty(V(new SuccessRule { StatusMin = 0 }));
        Assert.NotEmpty(V(new SuccessRule { StatusMax = 700 }));
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.JsonEquals("$.status", "OK") } }));     // unquoted text
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.JsonEquals("$.status", "") } }));
        Assert.NotEmpty(V(new SuccessRule { All = { new Condition { Kind = ConditionKind.JsonEquals, Path = "$.a" } } }));
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.JsonEquals("status", "1") } }));        // no $
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.JsonEquals("$..x", "1") } }));
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.JsonContains("$.m", "") } }));
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.BodyNotContains("") } }));
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.HeaderEquals("", "x") } }));
        Assert.NotEmpty(V(new SuccessRule { All = { Condition.HeaderEquals("Bad Header", "x") } }));
        Assert.NotEmpty(V(new SuccessRule { AlreadyExists = Condition.BodyNotContains("x") }));       // would match almost everything
        Assert.NotEmpty(V(new SuccessRule { AlreadyExists = Condition.JsonEquals("$.e", "DUP") }));
        Assert.NotEmpty(V(new SuccessRule { ErrorMessagePath = "message" }));
        Assert.NotEmpty(V(new SuccessRule { CreatedIdPath = "$[" }));
    }

    [Fact]
    public void Conditions_report_what_was_found()
    {
        var res = SendTestUtil.Responded(200, "{\"status\":\"FAIL\"}", ("X-A", "1"));
        using var d = JsonDocument.Parse(res.Body);
        var c1 = SuccessRuleEvaluator.EvaluateCondition(Condition.JsonEqualsText("$.status", "OK"), res, d);
        Assert.False(c1.Passed); Assert.Equal("\"FAIL\"", c1.Actual);
        var c2 = SuccessRuleEvaluator.EvaluateCondition(Condition.JsonEqualsText("$.missing", "OK"), res, d);
        Assert.False(c2.Passed); Assert.Equal("missing", c2.Actual);
        var c3 = SuccessRuleEvaluator.EvaluateCondition(Condition.JsonEqualsText("$.status", "OK"), res, null);
        Assert.False(c3.Passed); Assert.Equal("response was not JSON", c3.Actual);
        var c4 = SuccessRuleEvaluator.EvaluateCondition(Condition.HeaderEquals("x-a", "1"), res, d);
        Assert.True(c4.Passed);
        var c5 = SuccessRuleEvaluator.EvaluateCondition(Condition.JsonContains("$.status", "AI"), res, d);
        Assert.True(c5.Passed);
    }
}

// ───────────────────────── proxy isolation (spec 0.8) ─────────────────────────

[CollectionDefinition("runner-send-process-env", DisableParallelization = true)]
public class RunnerSendProcessEnvCollection { }

/// <summary>Changes process-wide proxy settings, so it runs alone.</summary>
[Collection("runner-send-process-env")]
public class RunnerSendProxyTests
{
    [Fact]
    public async Task Runner_traffic_ignores_proxy_environment_and_the_default_proxy()
    {
        int dead = SendTestUtil.ClosedPort();
        var deadProxy = $"http://127.0.0.1:{dead}";
        string[] vars = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy", "NO_PROXY", "no_proxy"];
        var saved = vars.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        var savedDefault = HttpClient.DefaultProxy;
        try
        {
            foreach (var v in vars) Environment.SetEnvironmentVariable(v, v.Contains("no", StringComparison.OrdinalIgnoreCase) ? null : deadProxy);
            HttpClient.DefaultProxy = new WebProxy(deadProxy) { BypassProxyOnLocal = false };

            using var srv = new RawServer(async c => { await c.ReadRequestAsync(); await c.RespondAsync(200, "{\"status\":\"OK\"}", keepAlive: false); });
            using var sender = new HttpSender();
            var r = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/direct"), "{}"), SendTestUtil.Fast(), default);
            Assert.Equal(TransportOutcome.Responded, r.Transport);
            Assert.Equal(200, r.Status);
            var got = Assert.Single(srv.Requests);
            Assert.Equal("POST /direct HTTP/1.1", got.RequestLine); // origin-form: not a proxy-style absolute URL

            // Opting in to a proxy really uses it (here: the dead one), proving the flag is what decides.
            var viaProxy = SendTestUtil.Fast(); viaProxy.UseProxy = true; viaProxy.Proxy = new Uri(deadProxy);
            var p = await sender.SendAsync(SendTestUtil.Req("POST", srv.Url("/proxied"), "{}"), viaProxy, default);
            Assert.Equal(TransportOutcome.NotSent, p.Transport);
            Assert.Single(srv.Requests);
        }
        finally
        {
            foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v);
            HttpClient.DefaultProxy = savedDefault;
        }
    }
}
