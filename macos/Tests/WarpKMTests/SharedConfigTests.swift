import XCTest
@testable import WarpKM

/// The shared config.json rules from docs/config.md, as implemented by WarpKMAgentServer.
/// Each test points WARPKM_CONFIG_PATH at a temporary file, never at the user's config.
final class SharedConfigTests: XCTestCase {
    private var dir: URL!
    private var path: String { dir.appendingPathComponent("config.json").path }
    private var savedEnv: String?

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("warpkm-cfg-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        savedEnv = ProcessInfo.processInfo.environment["WARPKM_CONFIG_PATH"]
        setenv("WARPKM_CONFIG_PATH", path, 1)
    }

    override func tearDownWithError() throws {
        if let savedEnv = savedEnv { setenv("WARPKM_CONFIG_PATH", savedEnv, 1) } else { unsetenv("WARPKM_CONFIG_PATH") }
        try? FileManager.default.removeItem(at: dir)
    }

    private func readObject() throws -> [String: Any] {
        let data = try Data(contentsOf: URL(fileURLWithPath: path))
        return try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
    }

    func testSaveKeepsUnknownKeysAndWritesBackup() throws {
        let original = #"{"Bindings": {"LeftCtrl": "LeftCmd"}, "FutureKey": [1, 2], "role": "client"}"#
        try original.write(toFile: path, atomically: true, encoding: .utf8)
        XCTAssertTrue(WarpKMAgentServer.saveSharedConfig(["Role": "Host", "LanPeerIp": "192.0.2.10"]))
        let obj = try readObject()
        XCTAssertEqual((obj["Bindings"] as? [String: Any])?["LeftCtrl"] as? String, "LeftCmd")
        XCTAssertEqual((obj["FutureKey"] as? [Int]) ?? [], [1, 2])
        XCTAssertEqual(obj["Role"] as? String, "Host")
        XCTAssertNil(obj["role"], "a differently cased duplicate must not be left behind")
        XCTAssertEqual(obj["config_version"] as? Int, WarpKMAgentServer.configVersion)
        XCTAssertEqual(try String(contentsOfFile: path + ".bak", encoding: .utf8), original)
        XCTAssertFalse(FileManager.default.fileExists(atPath: path + ".lock"))
    }

    func testUnreadableFileIsNeverOverwritten() throws {
        let broken = #"{"LanPeerIp": "192.0.2.10",}"#
        try broken.write(toFile: path, atomically: true, encoding: .utf8)
        XCTAssertTrue(WarpKMAgentServer.loadSharedConfig().isEmpty)
        XCTAssertNotNil(WarpKMAgentServer.configProblem())
        XCTAssertFalse(WarpKMAgentServer.updateSharedConfig { $0["LanPeerIp"] = "192.0.2.99" })
        XCTAssertEqual(try String(contentsOfFile: path, encoding: .utf8), broken)
    }

    func testStaleLockIsBroken() throws {
        let lock = path + ".lock"
        FileManager.default.createFile(atPath: lock, contents: Data("1\n".utf8))
        try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -60)], ofItemAtPath: lock)
        XCTAssertTrue(WarpKMAgentServer.saveSharedConfig(["Enabled": true]))
        XCTAssertFalse(FileManager.default.fileExists(atPath: lock))
    }

    func testConfigNamesMatchSchema() {
        XCTAssertEqual(HostRole.allCases.map(\.configName), ["Dual", "Host", "Client"])
        XCTAssertEqual(TransportPreference.allCases.map(\.configName), ["Auto", "Usb4", "Lan", "Tailscale", "UsbHid"])
        XCTAssertEqual(HostRole(configName: "dual"), .dual)
        XCTAssertEqual(TransportPreference(configName: "usbhid"), .usbHID)
        XCTAssertEqual(CrossingEdge(configName: "RIGHT"), .right)
        XCTAssertNil(CrossingEdge(configName: "Off"))
        XCTAssertEqual(OptionalCrossingEdge(configName: "off"), .off)
        XCTAssertNil(TransportPreference(configName: "wifi"))
        XCTAssertNil(HostRole(configName: 1))
    }

    func testPortalRoundTripsThroughConfigObject() throws {
        let portal = EdgePortal(position: 0.25, span: 0.5, physicalInches: 16)
        let data = try JSONSerialization.data(withJSONObject: portal.configObject)
        let back = EdgePortal(configObject: try JSONSerialization.jsonObject(with: data))
        XCTAssertEqual(back, portal)
        XCTAssertEqual(EdgePortal(configObject: ["Position": 2, "Span": 0.01])?.position, 1)
        XCTAssertNil(EdgePortal(configObject: ["Span": 0.5]))
    }
}
