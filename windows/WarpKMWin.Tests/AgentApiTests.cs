using System.Text.Json;
using System.Text.Json.Nodes;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The MCP/REST control API of WarpKMAgentServer.cs against spec/mcp.md and spec/mcp-tools.json.
/// The Go and Python servers replay spec/mcp-conformance.json; this checks the parts of the
/// Windows server that can run without the app (tool contract and guardrail rules).
/// </summary>
public sealed class AgentApiTests
{
    private static readonly JsonElement Contract = JsonDocument.Parse(RepoFiles.ReadText("spec", "mcp-tools.json")).RootElement;

    [Fact]
    public void ToolAnnotationsMatchContract()
    {
        var tools = WarpKMAgentServer.BuildToolsSpec().Select(t => t!.AsObject()).ToDictionary(t => t["name"]!.GetValue<string>());
        var expected = Contract.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(expected.Count, tools.Count);
        foreach (var c in expected)
        {
            string name = c.GetProperty("name").GetString()!;
            Assert.True(tools.ContainsKey(name), name);
            var ann = tools[name]["annotations"]!.AsObject();
            foreach (string hint in new[] { "readOnlyHint", "destructiveHint", "idempotentHint" })
                Assert.True(c.GetProperty(hint).GetBoolean() == ann[hint]!.GetValue<bool>(), $"{name}.{hint}");
        }
    }

    [Theory]
    [InlineData("127.0.0.1", null, "token_required")]
    [InlineData("::1", "", "token_required")]
    [InlineData("127.0.0.1", "wrong-placeholder", "invalid_token")]
    [InlineData("127.0.0.1", "placeholder-token-for-tests", null)]
    [InlineData("192.0.2.7", "placeholder-token-for-tests", null)]
    [InlineData("192.0.2.7", null, "token_required")]
    public void ConfiguredTokenIsRequiredFromEveryCaller(string ip, string? token, string? expected)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WARPKM_MCP_TOKEN"))) return;
        var cfg = new WarpConfig { AgentRemoteToken = "placeholder-token-for-tests" };
        Assert.Equal(expected, WarpKMAgentServer.AuthorizeRequest(System.Net.IPAddress.Parse(ip), token, cfg));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("127.0.0.1:18433", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost:18433", true)]
    [InlineData("LOCALHOST.:18433", true)]
    [InlineData("[::1]:18433", true)]
    [InlineData("::1", true)]
    [InlineData("rebind.example:18433", false)]
    [InlineData("rebind.example", false)]
    [InlineData("192.0.2.7:18433", false)]
    [InlineData("localhost.example", false)]
    [InlineData("127.0.0.1.example:80", false)]
    public void WithoutATokenOnlyLoopbackHostNamesAreServed(string host, bool expected)
    {
        Assert.Equal(expected, WarpKMAgentServer.HostHeaderAllowed(host));
    }

    [Fact]
    public void RemoteBindNeedsALongToken()
    {
        Assert.NotNull(WarpKMAgentServer.RemoteBindRefusal(""));
        Assert.NotNull(WarpKMAgentServer.RemoteBindRefusal(new string('x', WarpKMAgentServer.MinRemoteTokenLength - 1)));
        Assert.Null(WarpKMAgentServer.RemoteBindRefusal(new string('x', WarpKMAgentServer.MinRemoteTokenLength)));
    }

    [Fact]
    public void RepeatedWrongTokensLockOneAddressOut()
    {
        var limiter = new WarpKMAgentServer.AuthFailureLimiter();
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < WarpKMAgentServer.AuthFailLimit; i++)
        {
            Assert.False(limiter.Blocked("192.0.2.7", t0));
            limiter.Fail("192.0.2.7", t0);
        }
        Assert.True(limiter.Blocked("192.0.2.7", t0.AddSeconds(1)));
        Assert.False(limiter.Blocked("192.0.2.8", t0.AddSeconds(1)));
        Assert.False(limiter.Blocked("192.0.2.7", t0 + WarpKMAgentServer.AuthFailWindow));
    }

    [Theory]
    [InlineData("http://127.0.0.1:18433", null, true)]
    [InlineData("http://localhost:18433", null, true)]
    [InlineData("http://[::1]:18433", null, true)]
    [InlineData("http://192.0.2.7:18433", null, false)]
    [InlineData("http://agent.example:18433", null, false)]
    [InlineData("http://agent.example:18433", "other.example, agent.example", true)]
    [InlineData("not a url", null, false)]
    public void StdioBridgeSendsTheTokenOnlyToTrustedHosts(string url, string? allowed, bool expected)
    {
        Assert.Equal(expected, WarpKMAgentServer.TokenMayBeSentTo(url, allowed));
    }

    [Theory]
    [InlineData("127.0.0.1", null)]
    [InlineData("::1", null)]
    [InlineData("::ffff:127.0.0.1", null)]
    [InlineData("192.0.2.7", "loopback_or_token_required")]
    public void WithoutATokenOnlyLoopbackIsServed(string ip, string? expected)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WARPKM_MCP_TOKEN"))) return;
        var cfg = new WarpConfig { AgentRemoteToken = "" };
        Assert.Equal(expected, WarpKMAgentServer.AuthorizeRequest(System.Net.IPAddress.Parse(ip), null, cfg));
    }

    [Theory]
    [InlineData("agent_allow_input_injection", "true")]
    [InlineData("agent_allow_input_injection", "\"true\"")]
    [InlineData("agent_mcp_enabled", "true")]
    public void TurningAGuardrailFlagOnIsRefused(string key, string json)
    {
        var args = new JsonObject { ["action"] = "set", [key] = JsonNode.Parse(json) };
        var refused = WarpKMAgentServer.RefuseGuardrailEnable(args);
        Assert.NotNull(refused);
        var doc = JsonSerializer.SerializeToElement(refused);
        Assert.Equal("file_only_setting", doc.GetProperty("error").GetString());
        Assert.Equal(key, doc.GetProperty("setting").GetString());
    }

    [Theory]
    [InlineData("agent_allow_input_injection", "false")]
    [InlineData("agent_mcp_enabled", "false")]
    [InlineData("agent_mcp_enabled", "\"yes\"")]
    public void LoweringOrIgnoredValuesAreNotRefused(string key, string json)
    {
        var args = new JsonObject { ["action"] = "set", [key] = JsonNode.Parse(json) };
        Assert.Null(WarpKMAgentServer.RefuseGuardrailEnable(args));
    }
    [Fact]
    public void ConnectionLimitAnswerIsAWellFormed503()
    {
        string text = System.Text.Encoding.ASCII.GetString(WarpKMAgentServer.TooManyConnectionsResponse);
        Assert.StartsWith("HTTP/1.1 503 ", text);
        var parts = text.Split("\r\n\r\n");
        Assert.Equal(2, parts.Length);
        Assert.Contains($"Content-Length: {parts[1].Length}\r\n", parts[0]);
        Assert.Contains("\"too_many_connections\"", parts[1]);
        Assert.True(WarpKMAgentServer.MaxConnections > WarpKMAgentServer.MaxSseClients);
    }

    [Fact]
    public async Task EventStreamWriteToAClientThatStopsReadingFailsInsteadOfHanging()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var reader = new System.Net.Sockets.TcpClient();
            await reader.ConnectAsync(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await listener.AcceptTcpClientAsync();
            using var stream = server.GetStream();
            using var wlock = new SemaphoreSlim(1, 1);
            var payload = new byte[1 << 20];
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool failed = false;
            // The reader never reads, so the socket buffers fill and a write must time out.
            for (int i = 0; i < 256 && !failed; i++)
                failed = !await WarpKMAgentServer.TryWriteSseAsync(stream, wlock, payload, CancellationToken.None);
            Assert.True(failed, "writes to a stalled subscriber never failed");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"took {sw.Elapsed}");
        }
        finally
        {
            listener.Stop();
        }
    }
}
