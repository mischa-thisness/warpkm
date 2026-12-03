using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The `WarpKMWin.exe --mcp` bridge's connection handling against loopback fake servers: a slow
/// app is never re-run locally (COR-33), lines share a keep-alive connection and an unreachable
/// app is remembered (PERF-16).
/// </summary>
public sealed class StdioLiveBridgeTests
{
    private const string Ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";

    /// <summary>A minimal HTTP/1.1 keep-alive server answering every POST with a JSON-RPC result.</summary>
    private sealed class FakeMcpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _accepted;

        private readonly bool _notFound;

        public FakeMcpServer(TimeSpan delay, bool notFound = false)
        {
            _notFound = notFound;
            _listener.Start();
            _ = Task.Run(() => AcceptLoopAsync(delay));
        }

        public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        public int Accepted => Volatile.Read(ref _accepted);

        private async Task AcceptLoopAsync(TimeSpan delay)
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }
                Interlocked.Increment(ref _accepted);
                _ = Task.Run(() => ServeAsync(client, delay));
            }
        }

        private async Task ServeAsync(TcpClient client, TimeSpan delay)
        {
            using (client)
            {
                var stream = client.GetStream();
                var buf = new List<byte>();
                var chunk = new byte[4096];
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        int headerEnd;
                        while ((headerEnd = IndexOfHeaderEnd(buf)) < 0)
                        {
                            int n = await stream.ReadAsync(chunk, _stop.Token);
                            if (n == 0) return;
                            buf.AddRange(chunk.AsSpan(0, n).ToArray());
                        }
                        string head = Encoding.ASCII.GetString(buf.GetRange(0, headerEnd).ToArray());
                        int length = 0;
                        foreach (var h in head.Split("\r\n"))
                            if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = int.Parse(h["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                        while (buf.Count < headerEnd + 4 + length)
                        {
                            int n = await stream.ReadAsync(chunk, _stop.Token);
                            if (n == 0) return;
                            buf.AddRange(chunk.AsSpan(0, n).ToArray());
                        }
                        var req = JsonNode.Parse(Encoding.UTF8.GetString(buf.GetRange(headerEnd + 4, length).ToArray()))!;
                        buf.RemoveRange(0, headerEnd + 4 + length);
                        await Task.Delay(delay, _stop.Token);
                        string body = _notFound ? "" : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = req["id"]?.DeepClone(), ["result"] = new JsonObject { ["live"] = true } }.ToJsonString();
                        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                        string statusLine = _notFound ? "404 Not Found" : "200 OK";
                        byte[] resp = Encoding.ASCII.GetBytes($"HTTP/1.1 {statusLine}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\n\r\n");
                        await stream.WriteAsync(resp, _stop.Token);
                        await stream.WriteAsync(bodyBytes, _stop.Token);
                    }
                }
                catch (Exception) when (_stop.IsCancellationRequested) { }
                catch (IOException) { }
            }
        }

        private static int IndexOfHeaderEnd(List<byte> buf)
        {
            for (int i = 0; i + 3 < buf.Count; i++)
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n') return i;
            return -1;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    private static int ClosedLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task LinesShareOneKeepAliveConnection()
    {
        using var server = new FakeMcpServer(TimeSpan.Zero);
        using var bridge = new StdioLiveBridge(server.BaseUrl, "");
        for (int i = 0; i < 3; i++)
        {
            var (answered, line) = await bridge.TryProxyAsync($$"""{"jsonrpc":"2.0","id":{{i}},"method":"ping"}""");
            Assert.True(answered);
            var reply = JsonNode.Parse(line!)!;
            Assert.Equal(i, reply["id"]!.GetValue<int>());
            Assert.True(reply["result"]!["live"]!.GetValue<bool>());
        }
        Assert.Equal(1, bridge.Connects);
        Assert.Equal(1, server.Accepted);
    }

    [Fact]
    public async Task SlowAnswerIsAnErrorNotALocalRerun()
    {
        using var server = new FakeMcpServer(TimeSpan.FromSeconds(2));
        using var bridge = new StdioLiveBridge(server.BaseUrl, "", readTimeout: TimeSpan.FromMilliseconds(300));
        var (answered, line) = await bridge.TryProxyAsync(Ping);
        Assert.True(answered); // answered means: do not fall back to the standalone engine
        var reply = JsonNode.Parse(line!)!;
        Assert.Equal(1, reply["id"]!.GetValue<int>());
        Assert.Equal("no_answer", reply["error"]!["data"]!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnreachableAppIsTriedOnceThenRemembered()
    {
        using var bridge = new StdioLiveBridge($"http://127.0.0.1:{ClosedLoopbackPort()}", "", downRetry: TimeSpan.FromMinutes(1));
        for (int i = 0; i < 3; i++)
        {
            var (answered, _) = await bridge.TryProxyAsync(Ping);
            Assert.False(answered);
        }
        Assert.Equal(1, bridge.ConnectAttempts);
    }

    [Fact]
    public async Task NotFoundMeansNoAppAndFallsBack()
    {
        // Something else listens on the port and has no /mcp: nothing ran, answer locally.
        using var server = new FakeMcpServer(TimeSpan.Zero, notFound: true);
        using var bridge = new StdioLiveBridge(server.BaseUrl, "");
        var (answered, line) = await bridge.TryProxyAsync(Ping);
        Assert.False(answered);
        Assert.Null(line);
    }

    [Fact]
    public async Task InvalidUrlFallsBackWithoutConnecting()
    {
        using var bridge = new StdioLiveBridge("ftp://127.0.0.1:21", "");
        var (answered, _) = await bridge.TryProxyAsync(Ping);
        Assert.False(answered);
        Assert.Equal(0, bridge.ConnectAttempts);
    }

    [Fact]
    public void ReadTimeoutCoversLongProbes()
    {
        Assert.Equal(StdioLiveBridge.DefaultReadTimeout, StdioLiveBridge.ReadTimeoutFor(Ping));
        Assert.Equal(StdioLiveBridge.MaxReadTimeout, StdioLiveBridge.ReadTimeoutFor(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"warp_probe_routes","arguments":{"samples":10,"timeout_ms":2000}}}"""));
        Assert.Equal(StdioLiveBridge.DefaultReadTimeout, StdioLiveBridge.ReadTimeoutFor("not json"));
    }

    [Fact]
    public void NotificationWithoutAnswerWritesNothing()
    {
        Assert.Null(StdioLiveBridge.NoAnswerReply("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", "timeout"));
    }
}
