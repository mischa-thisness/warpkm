import XCTest
import Darwin
@testable import WarpKM

/// Peer liveness runs on the monotonic clock, not the wall clock (COR-41). Twin of
/// windows/WarpKMWin.Tests/MonotonicLivenessTests.cs.
final class MonotonicLivenessTests: XCTestCase {
    private func path(lastSeenNs: UInt64) -> PeerPathInfo {
        PeerPathInfo(tag: .lan, ip: "192.0.2.10", port: 48890, addr: sockaddr_in(),
                     lastSeenNs: lastSeenNs, lastRttMs: nil, screenW: 0, screenH: 0,
                     osCode: 2, roleByte: 0, sessionID: 1)
    }

    func testNeverSeenIsInfinitelyOld() {
        XCTAssertEqual(monotonicSecondsSince(0, now: 5_000_000_000), .infinity)
        XCTAssertFalse(path(lastSeenNs: 0).isAlive)
    }

    func testElapsedIsTheMonotonicDifference() {
        XCTAssertEqual(monotonicSecondsSince(1_000_000_000, now: 3_500_000_000), 2.5, accuracy: 1e-9)
        XCTAssertEqual(monotonicSecondsSince(3_500_000_000, now: 1_000_000_000), 0)
    }

    func testPathAliveFollowsTheMonotonicStamp() {
        let now = monotonicNowNs()
        XCTAssertTrue(path(lastSeenNs: now).isAlive)
        if now > 5_000_000_000 {
            XCTAssertFalse(path(lastSeenNs: now - 5_000_000_000).isAlive)
        }
    }
}
