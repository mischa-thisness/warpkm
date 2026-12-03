import XCTest
@testable import WarpKM

/// A UDP port that cannot be bound is reported, not claimed as listening (ENG-V1, COR-42). Only
/// the failure text is checked: starting the engine would send heartbeats to the default peers.
final class UDPBindTests: XCTestCase {
    func testAddressInUseIsExplained() {
        let text = UDPEngine.describeBindFailure(port: 48890, errno: EADDRINUSE)
        XCTAssertTrue(text.contains("already in use"), text)
        XCTAssertTrue(text.contains("48890"), text)
    }

    func testOtherErrorsNameTheErrno() {
        let text = UDPEngine.describeBindFailure(port: 48890, errno: EADDRNOTAVAIL)
        XCTAssertTrue(text.contains("errno \(EADDRNOTAVAIL)"), text)
    }

    func testAFreshEngineIsNotListening() {
        let engine = UDPEngine()
        XCTAssertFalse(engine.socketStats().listening)
        XCTAssertNil(engine.bindError)
    }
}
