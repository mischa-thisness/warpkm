using System.Text.Json.Nodes;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The `WarpKMWin.exe --mcp` stdio bridge: what it writes to stdout for each answer of the live
/// app (spec/mcp.md section 3), so a refusal never reaches the client as a bare {"ok":false} line.
/// </summary>
public sealed class McpBridgeTests
{
    [Theory]
    [InlineData(503, "agent_mcp_disabled")]
    [InlineData(403, "invalid_token")]
    [InlineData(403, "loopback_or_token_required")]
    public void RefusalBodyBecomesJsonRpcErrorWithRequestId(int status, string code)
    {
        string? line = WarpKMAgentServer.BridgeReply(
            """{"jsonrpc":"2.0","id":"req-1","method":"tools/list"}""", status, $$"""{"ok":false,"error":"{{code}}"}""");
        var reply = JsonNode.Parse(line!)!.AsObject();
        Assert.Equal("2.0", reply["jsonrpc"]!.GetValue<string>());
        Assert.Equal("req-1", reply["id"]!.GetValue<string>());
        Assert.Equal(-32000, reply["error"]!["code"]!.GetValue<int>());
        Assert.Contains(code, reply["error"]!["message"]!.GetValue<string>());
        Assert.Equal(status, reply["error"]!["data"]!["http_status"]!.GetValue<int>());
        Assert.Equal(code, reply["error"]!["data"]!["body"]!["error"]!.GetValue<string>());
    }

    [Fact]
    public void JsonRpcResponsesPassThroughUnchanged()
    {
        const string ok = """{"jsonrpc":"2.0","id":3,"result":{}}""";
        const string parseError = """{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"bad"}}""";
        Assert.Equal(ok, WarpKMAgentServer.BridgeReply("""{"jsonrpc":"2.0","id":3,"method":"ping"}""", 200, ok));
        Assert.Equal(parseError, WarpKMAgentServer.BridgeReply("{", 400, parseError));
    }

    [Fact]
    public void NotificationsGetNoLine()
    {
        Assert.Null(WarpKMAgentServer.BridgeReply("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", 202, ""));
        Assert.Null(WarpKMAgentServer.BridgeReply("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", 503, """{"ok":false,"error":"agent_mcp_disabled"}"""));
    }

    [Fact]
    public void EmptyOrNonJsonAnswerToARequestIsAnError()
    {
        var empty = JsonNode.Parse(WarpKMAgentServer.BridgeReply("""{"jsonrpc":"2.0","id":8,"method":"ping"}""", 200, "")!)!;
        Assert.Equal(8, empty["id"]!.GetValue<int>());
        Assert.NotNull(empty["error"]);
        var html = JsonNode.Parse(WarpKMAgentServer.BridgeReply("""{"jsonrpc":"2.0","id":9,"method":"ping"}""", 404, "<html>not found</html>")!)!;
        Assert.Equal("<html>not found</html>", html["error"]!["data"]!["body"]!.GetValue<string>());
    }
}
