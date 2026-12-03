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

    func testTurningAGuardrailFlagOnIsRefused() {
        for key in WarpKMAgentServer.guardrailFlags {
            let refused = WarpKMAgentServer.refuseGuardrailEnable(["action": "set", key: true])
            XCTAssertEqual(refused?["error"] as? String, "file_only_setting", key)
            XCTAssertEqual(refused?["setting"] as? String, key)
            XCTAssertNil(WarpKMAgentServer.refuseGuardrailEnable(["action": "set", key: false]), key)
        }
    }
}
