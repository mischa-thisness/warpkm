import XCTest
@testable import WarpKM

/// Authenticated WKM1 framing. The vector is shared with peer/wireauth_test.go and
/// `python3 mcp/warpkm_mcp.py --self-test`, so the four implementations stay wire compatible.
final class WireAuthTests: XCTestCase {
    private let wallMs: Int64 = 1_767_225_600_000
    private let sealedHex = "4b570203070000000807060504030201bebafeca0100008000a8da769b01000005b20fcd9172eda01f6b34faf33e89aa"
    private let plainHex = "4b570103070000000807060504030201bebafeca01000080"

    private var key: [UInt8] { (0..<32).map { UInt8($0) } }

    private func bytes(_ hex: String) -> [UInt8] {
        var out: [UInt8] = []
        var idx = hex.startIndex
        while idx < hex.endIndex {
            let next = hex.index(idx, offsetBy: 2)
            out.append(UInt8(hex[idx..<next], radix: 16)!)
            idx = next
        }
        return out
    }

    private func hex(_ b: [UInt8]) -> String {
        b.map { String(format: "%02x", $0) }.joined()
    }

    private func open(_ data: [UInt8], key: [UInt8]?, now: Int64) -> (WireAuth.OpenResult, [UInt8]) {
        var buf = data
        let res = buf.withUnsafeMutableBufferPointer { bp in
            WireAuth.open(bp.baseAddress!, count: bp.count, key: key, nowMs: now)
        }
        if case .ok(let len) = res { return (res, Array(buf[0..<len])) }
        return (res, [])
    }

    func testSealMatchesSharedVector() {
        let plain = bytes(plainHex)
        XCTAssertEqual(hex(WireAuth.seal(plain, key: key, nowMs: wallMs)), sealedHex)
        XCTAssertEqual(WireAuth.seal(plain, key: nil, nowMs: wallMs), plain)

        let (res, opened) = open(bytes(sealedHex), key: key, now: wallMs + WireAuth.maxSkewMs)
        XCTAssertEqual(res, .ok(plainLength: plain.count))
        XCTAssertEqual(opened, plain)
    }

    func testOpenRejectsTamperingClockSkewAndModeMismatch() {
        var tampered = bytes(sealedHex)
        tampered[22] ^= 1
        XCTAssertEqual(open(tampered, key: key, now: wallMs).0, .badTag)
        XCTAssertEqual(open(bytes(sealedHex), key: key, now: wallMs + WireAuth.maxSkewMs + 1).0, .clockSkew)
        XCTAssertEqual(open(bytes(sealedHex), key: key, now: wallMs - WireAuth.maxSkewMs - 1).0, .clockSkew)
        XCTAssertEqual(open(bytes(sealedHex), key: [UInt8](repeating: 0, count: 32), now: wallMs).0, .badTag)
        XCTAssertEqual(open(bytes(plainHex), key: key, now: wallMs).0, .wrongVersion)
        XCTAssertEqual(open(bytes(sealedHex), key: nil, now: wallMs).0, .wrongVersion)
        XCTAssertEqual(open(Array(bytes(sealedHex).prefix(43)), key: key, now: wallMs).0, .truncated)
        XCTAssertEqual(open(bytes(plainHex), key: nil, now: 0).1, bytes(plainHex))
    }

    func testParseSecret() {
        XCTAssertNil(WireAuth.parseSecret("").key)
        XCTAssertFalse(WireAuth.parseSecret("  ").malformed)
        XCTAssertEqual(WireAuth.parseSecret(hex(key).uppercased()).key, key)
        XCTAssertTrue(WireAuth.parseSecret("abc").malformed)
        XCTAssertTrue(WireAuth.parseSecret("+" + String(hex(key).dropFirst())).malformed)
        let failClosed = WireAuth.keyFromSecret("not-hex")
        XCTAssertTrue(failClosed.malformed)
        XCTAssertEqual(failClosed.key?.count, 32)
    }

    func testReplayGuard() {
        let g = ReplayGuard()
        let steps: [(UInt32, UInt32, Bool)] = [
            (1, 100, true), (1, 100, false), (1, 101, true), (1, 99, true), (1, 99, false),
            (1, 165, true), (1, 101, false), (2, 101, true), (1, UInt32.max, false),
        ]
        for (i, s) in steps.enumerated() {
            XCTAssertEqual(g.accept(session: s.0, seq: s.1, nowMs: 1000), s.2, "step \(i)")
        }
        let w = ReplayGuard()
        XCTAssertTrue(w.accept(session: 9, seq: UInt32.max, nowMs: 0))
        XCTAssertTrue(w.accept(session: 9, seq: 0, nowMs: 0))
        XCTAssertFalse(w.accept(session: 9, seq: UInt32.max, nowMs: 0))

        let p = ReplayGuard()
        for s in 0..<UInt32(ReplayGuard.maxSessions) { _ = p.accept(session: s, seq: 1, nowMs: 0) }
        XCTAssertTrue(p.accept(session: UInt32(ReplayGuard.maxSessions), seq: 1, nowMs: 1))
        XCTAssertEqual(p.sessionCount, ReplayGuard.maxSessions)
    }

    func testLocalSourceDetection() {
        XCTAssertTrue(UDPEngine.isLoopbackOrUnspecified(inet_addr("127.0.0.1")))
        XCTAssertTrue(UDPEngine.isLoopbackOrUnspecified(inet_addr("127.20.0.3")))
        XCTAssertTrue(UDPEngine.isLoopbackOrUnspecified(0))
        XCTAssertFalse(UDPEngine.isLoopbackOrUnspecified(inet_addr("192.0.2.10")))
        XCTAssertFalse(UDPEngine.isLoopbackOrUnspecified(inet_addr("10.127.0.1")))
        XCTAssertTrue(UDPEngine.localIPv4Addresses().contains(inet_addr("127.0.0.1")))
    }

    func testPathRoutesComeFromConfiguredAddressesOnly() {
        let engine = UDPEngine()
        engine.updateConfig(preference: .auto, role: .dual, usb4IP: "198.51.100.1", lanIP: "192.0.2.20",
                            tsIP: "100.64.0.20", serialDevice: "", pixelEnabled: true,
                            pixelLanIP: "192.0.2.30", pixelTsIP: "")
        XCTAssertEqual(engine.classifyConfiguredSource(ip: "198.51.100.1")?.tag, .usb4)
        XCTAssertEqual(engine.classifyConfiguredSource(ip: "192.0.2.20")?.tag, .lan)
        XCTAssertEqual(engine.classifyConfiguredSource(ip: "192.0.2.20")?.isPixel, false)
        XCTAssertEqual(engine.classifyConfiguredSource(ip: "100.64.0.20")?.tag, .tailscale)
        XCTAssertEqual(engine.classifyConfiguredSource(ip: "192.0.2.30")?.isPixel, true)
        XCTAssertNil(engine.classifyConfiguredSource(ip: "192.0.2.99"))
        XCTAssertNil(engine.classifyConfiguredSource(ip: "100.64.0.99"))

        engine.updateConfig(preference: .auto, role: .dual, usb4IP: "198.51.100.1", lanIP: "192.0.2.20",
                            tsIP: "100.64.0.20", serialDevice: "", pixelEnabled: false,
                            pixelLanIP: "192.0.2.30", pixelTsIP: "")
        XCTAssertNil(engine.classifyConfiguredSource(ip: "192.0.2.30"))
    }
}
