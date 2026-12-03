import CoreGraphics
import XCTest
@testable import WarpKM

/// Pure-logic tests for the pieces of Protocol.swift that need no UI, sockets or
/// Accessibility permission. Run with `cd macos && swift test`.
final class ProtocolTests: XCTestCase {
    func testWireConstants() {
        XCTAssertEqual(WKMProto.magic, 0x574B)
        XCTAssertEqual(WKMProto.version, 1)
        XCTAssertEqual(WKMProto.headerSize, 20)
        XCTAssertEqual(WKMProto.defaultPort, 48890)
    }

    func testLittleEndianHelpersRoundTrip() {
        var buf = [UInt8](repeating: 0, count: 14)
        writeU16LE(&buf, 0, 0x574B)
        writeU32LE(&buf, 2, 0xDEADBEEF)
        writeU64LE(&buf, 6, 0x0102030405060708)

        XCTAssertEqual(Array(buf[0..<2]), [0x4B, 0x57])
        XCTAssertEqual(Array(buf[2..<6]), [0xEF, 0xBE, 0xAD, 0xDE])
        XCTAssertEqual(Array(buf[6..<14]), [0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01])

        buf.withUnsafeBufferPointer { ptr in
            guard let base = ptr.baseAddress else {
                XCTFail("empty buffer")
                return
            }
            XCTAssertEqual(readU16LE(base, 0), 0x574B)
            XCTAssertEqual(readU32LE(base, 2), 0xDEADBEEF)
            XCTAssertEqual(readU64LE(base, 6), 0x0102030405060708)
        }
    }

    func testHostRoleFromWire() {
        XCTAssertEqual(HostRole.fromWire(0), .macClient)
        XCTAssertEqual(HostRole.fromWire(1), .macHost)
        XCTAssertEqual(HostRole.fromWire(7), .dual)
    }

    func testCrossingEdge() {
        for edge in CrossingEdge.allCases {
            XCTAssertEqual(edge.opposite.opposite, edge)
            XCTAssertNotEqual(edge.opposite, edge)
        }
        XCTAssertEqual(CrossingEdge.fromCLI("LEFT"), .left)
        XCTAssertEqual(CrossingEdge.fromCLI("bottom"), .bottom)
        XCTAssertNil(CrossingEdge.fromCLI("diagonal"))
    }

    func testEdgePortalMapping() {
        let portal = EdgePortal(position: 0.5, span: 0.5, physicalInches: 0)
        XCTAssertEqual(portal.start, 0.25, accuracy: 1e-9)
        XCTAssertEqual(portal.end, 0.75, accuracy: 1e-9)
        XCTAssertTrue(portal.contains(0.5))
        XCTAssertFalse(portal.contains(0.1))

        XCTAssertEqual(portal.hostToRemoteNormU16(0.25), 0)
        XCTAssertEqual(portal.hostToRemoteNormU16(0.75), 65535)
        // Positions outside the portal clamp to its ends.
        XCTAssertEqual(portal.hostToRemoteNormU16(0.0), 0)
        XCTAssertEqual(portal.hostToRemoteNormU16(1.0), 65535)

        XCTAssertEqual(portal.remoteToHostFrac(0), 0.25, accuracy: 1e-9)
        XCTAssertEqual(portal.remoteToHostFrac(65535), 0.75, accuracy: 1e-9)

        // A remote position survives the round trip to the host edge and back.
        let norm: UInt16 = 20000
        XCTAssertEqual(portal.hostToRemoteNormU16(portal.remoteToHostFrac(norm)), norm)
    }

    func testEdgePortalClampingAndOverlap() {
        let wild = EdgePortal(position: 2.0, span: 0.01, physicalInches: 0)
        XCTAssertEqual(wild.clampedSpan, 0.06, accuracy: 1e-9)
        XCTAssertEqual(wild.clampedPosition, 1.0, accuracy: 1e-9)

        let low = EdgePortal(position: 0.0, span: 0.3, physicalInches: 0)
        let high = EdgePortal(position: 1.0, span: 0.3, physicalInches: 0)
        XCTAssertTrue(low.overlaps(low))
        XCTAssertFalse(low.overlaps(high))
        XCTAssertFalse(high.overlaps(low))
    }

    /// Same table as EdgePortalTests.StartAndEnd in windows/WarpKMWin.Tests: keep them in step.
    func testEdgePortalStartEndTable() {
        let cases: [(position: Double, span: Double, start: Double, end: Double)] = [
            (0.5, 0.54, 0.23, 0.77),
            (0.0, 0.54, 0.0, 0.54),
            (1.0, 0.54, 0.46, 1.0),
            (0.5, 1.0, 0.0, 1.0),
            (0.5, 0.01, 0.47, 0.53),  // span clamps to 0.06
            (0.5, 2.0, 0.0, 1.0),  // span clamps to 1.0
            (-1.0, 0.5, 0.0, 0.5),  // position clamps to 0
            (7.0, 0.5, 0.5, 1.0),  // position clamps to 1
        ]
        for c in cases {
            let p = EdgePortal(position: c.position, span: c.span, physicalInches: 16)
            XCTAssertEqual(p.start, c.start, accuracy: 1e-9, "position \(c.position) span \(c.span)")
            XCTAssertEqual(p.end, c.end, accuracy: 1e-9, "position \(c.position) span \(c.span)")
            XCTAssertTrue(p.contains(c.start) && p.contains(c.end) && p.contains((c.start + c.end) / 2))
        }
    }

    /// Every host fraction inside a portal maps to the remote edge and back within one norm step.
    func testEdgePortalRoundTripAcrossThePortal() {
        for (position, span) in [(0.5, 0.54), (0.0, 0.11), (1.0, 0.3), (0.25, 1.0)] {
            let p = EdgePortal(position: position, span: span, physicalInches: 16)
            for i in 0...20 {
                let frac = p.start + (p.end - p.start) * Double(i) / 20.0
                let back = p.remoteToHostFrac(p.hostToRemoteNormU16(frac))
                XCTAssertEqual(back, frac, accuracy: p.clampedSpan / 65535.0 + 1e-9, "portal (\(position), \(span)) at \(frac)")
            }
        }
    }

    /// Same table as EdgePortalTests.PhysicalSpan in windows/WarpKMWin.Tests (host sizes above the
    /// 50 mm fallback threshold, whose defaults differ: 699 mm here, 700 mm in C#).
    func testPhysicalSpanTable() {
        let cases: [(inches: Double, w: Int, h: Int, edge: CrossingEdge, hostW: Double, hostH: Double, want: Double)] = [
            (16.0, 2560, 1600, .right, 600, 340, 215.3929 / 340.0),
            (16.0, 2560, 1600, .bottom, 600, 340, 344.6286 / 600.0),
            (2.0, 1080, 2400, .top, 1200, 700, 0.06),
            (32.0, 3840, 2160, .left, 300, 200, 1.0),
            (0.0, 2560, 1600, .right, 600, 340, 1.0),
            (16.0, 0, 1600, .right, 600, 340, 1.0),
        ]
        for c in cases {
            let got = EdgePortal.physicalSpan(
                diagonalInches: c.inches, remoteW: c.w, remoteH: c.h, hostEdge: c.edge,
                hostPhysicalMm: CGSize(width: c.hostW, height: c.hostH))
            XCTAssertEqual(got, c.want, accuracy: 1e-4, "\(c)")
        }
    }

    func testKeyCodeMapper() {
        for (mac, hid) in KeyCodeMapper.macToHID {
            XCTAssertEqual(KeyCodeMapper.toHID(macKeyCode: mac, swapCmdCtrl: false), hid)
            XCTAssertNotNil(KeyCodeMapper.toMac(hidUsage: hid))
        }
        // Right Command (0x36) is HID 0xE7 and becomes Right Control (0xE4) when swapped.
        XCTAssertEqual(KeyCodeMapper.toHID(macKeyCode: 0x36, swapCmdCtrl: false), 0xE7)
        XCTAssertEqual(KeyCodeMapper.toHID(macKeyCode: 0x36, swapCmdCtrl: true), 0xE4)
        XCTAssertNil(KeyCodeMapper.toHID(macKeyCode: 0xFFFF, swapCmdCtrl: false))
    }

    /// Control hand-off flags (COR-1); the same table is in peer/protocol_test.go.
    func testControlHandOffFlags() {
        XCTAssertEqual(WKMProto.msgEnterAck, 0x0E)
        XCTAssertEqual(WKMProto.leaveFlagRejected, 0x01)
        XCTAssertEqual(WKMProto.helloFlags(acceptsControl: true), 0x81)
        XCTAssertEqual(WKMProto.helloFlags(acceptsControl: false), 0x80)
        let cases: [(flags: UInt8, accepts: Bool, acks: Bool)] = [
            (0x00, true, false), // peer from before COR-1
            (0x80, false, true), // advertises, not accepting
            (0x81, true, true),  // advertises and accepts
            (0x01, true, false), // accept bit without the advertised bit: legacy
        ]
        for c in cases {
            XCTAssertEqual(WKMProto.peerAcceptsControl(flags: c.flags), c.accepts, "flags \(c.flags)")
            XCTAssertEqual(WKMProto.peerAcksEnter(flags: c.flags), c.acks, "flags \(c.flags)")
        }
    }
}
