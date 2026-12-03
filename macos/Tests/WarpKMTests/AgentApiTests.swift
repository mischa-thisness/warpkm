import XCTest
@testable import WarpKM

/// The MCP/REST control API of WarpKMAgentServer against spec/mcp.md and spec/mcp-tools.json:
/// the parts that run without the app (tool contract and guardrail rules). The Go and Python
/// servers replay spec/mcp-conformance.json; windows/WarpKMWin.Tests/AgentApiTests.cs is the twin.
final class AgentApiTests: XCTestCase {
    private func loadContract() throws -> [[String: Any]] {
        // macos/Tests/WarpKMTests/AgentApiTests.swift -> repository root
        let root = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
        let data = try Data(contentsOf: root.appendingPathComponent("spec/mcp-tools.json"))
        let obj = try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
        return try XCTUnwrap(obj["tools"] as? [[String: Any]])
    }

    func testToolAnnotationsMatchContract() throws {
        let contract = try loadContract()
        var byName: [String: [String: Any]] = [:]
        for tool in WarpKMAgentServer.toolsSpec {
            if let name = tool["name"] as? String { byName[name] = tool["annotations"] as? [String: Any] }
        }
        XCTAssertEqual(byName.count, contract.count)
        for c in contract {
            let name = try XCTUnwrap(c["name"] as? String)
            let ann = try XCTUnwrap(byName[name], name)
            for hint in ["readOnlyHint", "destructiveHint", "idempotentHint"] {
                XCTAssertEqual(ann[hint] as? Bool, c[hint] as? Bool, "\(name).\(hint)")
            }
        }
    }

    func testConfiguredTokenIsRequiredFromEveryCaller() throws {
        if let env = ProcessInfo.processInfo.environment["WARPKM_MCP_TOKEN"], !env.isEmpty {
            throw XCTSkip("WARPKM_MCP_TOKEN is set in this environment")
        }
        let cfg: [String: Any] = ["agent_remote_token": "placeholder-token-for-tests"]
        XCTAssertEqual(WarpKMAgentServer.authorize(remoteIP: "127.0.0.1", providedToken: nil, cfg: cfg), "token_required")
        XCTAssertEqual(WarpKMAgentServer.authorize(remoteIP: "127.0.0.1", providedToken: "wrong-placeholder", cfg: cfg), "invalid_token")
        XCTAssertNil(WarpKMAgentServer.authorize(remoteIP: "127.0.0.1", providedToken: "placeholder-token-for-tests", cfg: cfg))
        XCTAssertNil(WarpKMAgentServer.authorize(remoteIP: "192.0.2.7", providedToken: "placeholder-token-for-tests", cfg: cfg))
        let open: [String: Any] = [:]
        XCTAssertNil(WarpKMAgentServer.authorize(remoteIP: "127.0.0.1", providedToken: nil, cfg: open))
        XCTAssertEqual(WarpKMAgentServer.authorize(remoteIP: "192.0.2.7", providedToken: nil, cfg: open), "loopback_or_token_required")
    }

    func testAuthFailureLockout() {
        let limiter = WarpKMAgentServer.AuthFailureLimiter()
        for _ in 0..<WarpKMAgentServer.authFailLimit {
            XCTAssertFalse(limiter.blocked("192.0.2.7", now: 100))
            limiter.fail("192.0.2.7", now: 100)
        }
        XCTAssertTrue(limiter.blocked("192.0.2.7", now: 101))
        XCTAssertFalse(limiter.blocked("192.0.2.8", now: 101))
        XCTAssertFalse(limiter.blocked("192.0.2.7", now: 100 + WarpKMAgentServer.authFailWindow))
    }

    func testHostHeaderAllowlist() {
        for host in ["", "127.0.0.1:18433", "127.0.0.1", "localhost:18433", "LOCALHOST.:18433", "[::1]:18433", "::1"] {
            XCTAssertTrue(WarpKMAgentServer.hostHeaderAllowed(host), host)
        }
        for host in ["rebind.example:18433", "rebind.example", "192.0.2.7:18433", "localhost.example", "127.0.0.1.example:80"] {
            XCTAssertFalse(WarpKMAgentServer.hostHeaderAllowed(host), host)
        }
    }

    func testRemoteBindNeedsALongToken() {
        XCTAssertNotNil(WarpKMAgentServer.remoteBindRefusal(token: ""))
        XCTAssertNotNil(WarpKMAgentServer.remoteBindRefusal(token: String(repeating: "x", count: WarpKMAgentServer.minRemoteTokenLength - 1)))
        XCTAssertNil(WarpKMAgentServer.remoteBindRefusal(token: String(repeating: "x", count: WarpKMAgentServer.minRemoteTokenLength)))
    }

    func testTurningAGuardrailFlagOnIsRefused() {
        for key in WarpKMAgentServer.guardrailFlags {
            let refused = WarpKMAgentServer.refuseGuardrailEnable(["action": "set", key: true])
            XCTAssertEqual(refused?["error"] as? String, "file_only_setting", key)
            XCTAssertEqual(refused?["setting"] as? String, key)
            XCTAssertNil(WarpKMAgentServer.refuseGuardrailEnable(["action": "set", key: false]), key)
        }
    }

    func testSocketTimeoutsAreNeverZero() {
        // A zero timeval disables SO_RCVTIMEO/SO_SNDTIMEO, so a spent deadline must still time out.
        for seconds in [-1.0, 0.0, 0.0000001] {
            let tv = WarpKMAgentServer.makeTimeval(seconds)
            XCTAssertTrue(tv.tv_sec > 0 || tv.tv_usec > 0, "\(seconds)")
        }
        let tv = WarpKMAgentServer.makeTimeval(2.5)
        XCTAssertEqual(tv.tv_sec, 2)
        XCTAssertEqual(tv.tv_usec, 500_000)
    }

    func testConnectionLimitAnswerIsAWellFormed503() throws {
        let text = try XCTUnwrap(String(data: WarpKMAgentServer.tooManyConnectionsResponse, encoding: .utf8))
        XCTAssertTrue(text.hasPrefix("HTTP/1.1 503 "))
        let parts = text.components(separatedBy: "\r\n\r\n")
        XCTAssertEqual(parts.count, 2)
        XCTAssertTrue(parts[0].contains("Content-Length: \(parts[1].utf8.count)\r\n"))
        XCTAssertTrue(parts[1].contains("\"too_many_connections\""))
        XCTAssertGreaterThan(WarpKMAgentServer.maxConnections, WarpKMAgentServer.maxSseClients)
    }
}
