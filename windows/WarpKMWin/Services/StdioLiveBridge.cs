using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WarpKMWin.Services;

/// <summary>
/// The `WarpKMWin.exe --mcp` stdio bridge's connection to the live app's /mcp endpoint.
///
/// A line is answered locally by the standalone engine only when the app cannot be reached: the
/// TCP connect failed within <see cref="ConnectTimeout"/>, so nothing was sent. Once a request has
/// gone out the app may already have acted on it, so a slow or broken answer becomes a JSON-RPC
/// error and is never re-run locally (COR-33). An unreachable app is remembered for
/// <see cref="DownRetry"/>, so the following lines go straight to the standalone engine, and the
/// pooled HttpClient reuses one keep-alive connection across lines (PERF-16).
/// </summary>
internal sealed class StdioLiveBridge : IDisposable
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1.5);
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxReadTimeout = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan DefaultDownRetry = TimeSpan.FromSeconds(15);
    private const int ProbeRoutesEstimate = 16; // routes a probe may walk one after another (5 per peer, 3 peers)

    private readonly Uri? _mcpUri;
    private readonly string _token;
    private readonly HttpClient _http;
    private readonly TimeSpan? _fixedReadTimeout;
    private long _downUntilMs;
    private int _connectAttempts;
    private int _connects;

    /// <param name="baseUrl">WARPKM_URL or the loopback default, without the /mcp suffix.</param>
    /// <param name="token">Bearer token to send, already cleared when the host may not receive it.</param>
    /// <param name="downRetry">How long an unreachable app is remembered; defaults to 15 s.</param>
    /// <param name="readTimeout">Fixed read timeout (tests); null derives it per request.</param>
    public StdioLiveBridge(string baseUrl, string token, TimeSpan? downRetry = null, TimeSpan? readTimeout = null)
    {
        _token = token;
        DownRetry = downRetry ?? DefaultDownRetry;
        _fixedReadTimeout = readTimeout;
        if (Uri.TryCreate($"{baseUrl.TrimEnd('/')}/mcp", UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            _mcpUri = uri;
        else
            Console.Error.WriteLine($"[warpkm-mcp] WARPKM_URL is not an http(s) URL; answering from the standalone engine");

        // The token goes to the WARPKM_URL host only: never through a system or HTTP_PROXY proxy,
        // and redirects are not followed.
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
            ConnectCallback = ConnectAsync
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public TimeSpan DownRetry { get; }

    /// <summary>TCP connects started (test hook).</summary>
    public int ConnectAttempts => Volatile.Read(ref _connectAttempts);

    /// <summary>TCP connections opened (test hook).</summary>
    public int Connects => Volatile.Read(ref _connects);

    public void Dispose() => _http.Dispose();

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        Interlocked.Increment(ref _connectAttempts);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(ctx.DnsEndPoint, connectCts.Token).ConfigureAwait(false);
            Interlocked.Increment(ref _connects);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new LiveServerUnreachableException(ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends one stdin line to the app. Answered=false means the app could not be reached and the
    /// standalone engine should answer; otherwise Line is what to write (null: nothing is due).
    /// </summary>
    public async Task<(bool Answered, string? Line)> TryProxyAsync(string requestLine)
    {
        if (_mcpUri == null) return (false, null);
        if (Environment.TickCount64 < Interlocked.Read(ref _downUntilMs)) return (false, null);

        TimeSpan readTimeout = _fixedReadTimeout ?? ReadTimeoutFor(requestLine);
        using var cts = new CancellationTokenSource(readTimeout);
        try
        {
            using var reqMsg = new HttpRequestMessage(HttpMethod.Post, _mcpUri)
            {
                Content = new StringContent(requestLine, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrEmpty(_token))
                reqMsg.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_token}");
            using var respMsg = await _http.SendAsync(reqMsg, cts.Token).ConfigureAwait(false);
            string body = await respMsg.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            // No /mcp there, so not a WarpKM app and nothing ran: answer locally.
            if ((int)respMsg.StatusCode == 404) return (false, null);
            // Any other HTTP answer counts as answered: a refusal (403 token, 503 kill switch, ...)
            // reaches the client as a JSON-RPC error with its id and is not re-run locally.
            return (true, WarpKMAgentServer.BridgeReply(requestLine, (int)respMsg.StatusCode, body));
        }
        catch (Exception ex) when (IsUnreachable(ex))
        {
            long previous = Interlocked.Exchange(ref _downUntilMs, Environment.TickCount64 + (long)DownRetry.TotalMilliseconds);
            if (previous == 0 || Environment.TickCount64 >= previous)
                Console.Error.WriteLine($"[warpkm-mcp] WarpKM app not reachable at {_mcpUri.Authority}; answering from the standalone engine, retrying in {DownRetry.TotalSeconds:0} s");
            return (false, null);
        }
        catch (Exception ex)
        {
            string detail = ex is OperationCanceledException
                ? $"no answer within {readTimeout.TotalSeconds:0.#} s"
                : $"{ex.GetType().Name}: {ex.Message}";
            return (true, NoAnswerReply(requestLine, detail));
        }
    }

    internal static bool IsUnreachable(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
            if (ex is LiveServerUnreachableException) return true;
        return false;
    }

    /// <summary>
    /// How long to wait for the app's answer. warp_probe_routes gets samples x timeout_ms for every
    /// route it may probe sequentially, so a long probe is waited for rather than cut off.
    /// </summary>
    internal static TimeSpan ReadTimeoutFor(string requestLine)
    {
        try
        {
            if (JsonNode.Parse(requestLine) is not JsonObject msg
                || msg["method"] is not JsonValue mv || !mv.TryGetValue<string>(out var method) || method != "tools/call"
                || msg["params"] is not JsonObject prm
                || prm["name"] is not JsonValue nv || !nv.TryGetValue<string>(out var name) || name != "warp_probe_routes")
                return DefaultReadTimeout;
            var args = prm["arguments"] as JsonObject;
            int samples = Math.Clamp(IntArg(args, "samples", 3), 1, 10);
            int timeoutMs = Math.Clamp(IntArg(args, "timeout_ms", 400), 100, 2000);
            double probeS = samples * timeoutMs / 1000.0 * ProbeRoutesEstimate + 5.0;
            return TimeSpan.FromSeconds(Math.Clamp(probeS, DefaultReadTimeout.TotalSeconds, MaxReadTimeout.TotalSeconds));
        }
        catch (JsonException)
        {
            return DefaultReadTimeout;
        }
    }

    private static int IntArg(JsonObject? args, string key, int fallback)
    {
        if (args?[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)Math.Clamp(d, int.MinValue, int.MaxValue);
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) && double.IsFinite(p))
            return (int)Math.Clamp(p, int.MinValue, int.MaxValue);
        return fallback;
    }

    /// <summary>The JSON-RPC error for a request that went out without a complete answer.</summary>
    internal static string? NoAnswerReply(string requestLine, string detail)
    {
        var (expectsReply, id) = WarpKMAgentServer.BridgeRequestId(requestLine);
        if (!expectsReply)
        {
            Console.Error.WriteLine($"[warpkm-mcp] WarpKM app did not answer a notification: {detail}");
            return null;
        }
        var err = new JsonObject
        {
            ["code"] = -32000,
            ["message"] = $"WarpKM app did not answer ({detail}); the request was not run locally because the app may already have acted on it",
            ["data"] = new JsonObject { ["reason"] = "no_answer" }
        };
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = err }.ToJsonString();
    }
}

/// <summary>The bridge's TCP connect to the live app failed, so nothing was sent.</summary>
internal sealed class LiveServerUnreachableException : Exception
{
    public LiveServerUnreachableException(Exception inner) : base(inner.Message, inner) { }
}
