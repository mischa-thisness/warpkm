import XCTest
@testable import WarpKM

/// Peer IP fields reach adb and the phone's shell, so only IP literals pass (SEC-5). Same cases as
/// windows/WarpKMWin.Tests/PeerAddressTests.cs.
final class PeerAddressTests: XCTestCase {
    func testAcceptsIpLiterals() {
        XCTAssertEqual(PeerAddress.normalize("192.0.2.10"), "192.0.2.10")
        XCTAssertEqual(PeerAddress.normalize("  198.51.100.7 "), "198.51.100.7")
        XCTAssertEqual(PeerAddress.normalize("2001:DB8::1"), "2001:db8::1")
        XCTAssertEqual(PeerAddress.normalize(""), "")
        XCTAssertEqual(PeerAddress.normalize(nil), "")
    }

    func testRefusesAnythingElse() {
        for bad in ["192.0.2.10'; reboot; echo '", "192.0.2.10\" & calc & \"", "192.0.2.10;id", "$(id)",
                    "192.0.2.10 192.0.2.11", "phone.local", "010.0.0.1", "1", "192.0.2", "256.1.1.1", "fe80::1%12"] {
            XCTAssertNil(PeerAddress.normalize(bad), bad)
            XCTAssertFalse(PeerAddress.isValidOrEmpty(bad), bad)
        }
    }

    func testPeersArgAllowlist() {
        XCTAssertTrue(PeerAddress.isSafePeersArg("lan:192.0.2.10:48890,ts:100.64.0.30:48890"))
        XCTAssertFalse(PeerAddress.isSafePeersArg("lan:192.0.2.10:48890 -role host"))
        XCTAssertFalse(PeerAddress.isSafePeersArg("lan:'x'"))
    }

    /// AndroidSerial and AndroidBinarySha256 reach the phone's shell too (SEC-16). Same cases as
    /// windows/WarpKMWin.Tests/AndroidBootstrapTests.cs.
    func testAdbSerialAllowlist() {
        for good in ["R5CT1234ABC", "192.0.2.10:37123", "adb-R5CT1234-AbCdEf._adb-tls-connect._tcp"] {
            XCTAssertTrue(PeerAddress.isSafeAdbSerial(good), good)
        }
        for bad in ["", "x;reboot", "x y", "$(id)", "a'b"] {
            XCTAssertFalse(PeerAddress.isSafeAdbSerial(bad), bad)
        }
    }

    func testSha256Normalization() {
        let hash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"
        XCTAssertEqual(PeerAddress.normalizeSha256(hash), hash)
        XCTAssertEqual(PeerAddress.normalizeSha256("  " + hash.uppercased() + " "), hash)
        XCTAssertNil(PeerAddress.normalizeSha256(""))
        XCTAssertNil(PeerAddress.normalizeSha256(nil))
        XCTAssertNil(PeerAddress.normalizeSha256("9f86d081"))
        XCTAssertNil(PeerAddress.normalizeSha256(String(hash.dropLast()) + "g"))
        XCTAssertNil(PeerAddress.normalizeSha256(hash + ";"))
    }
}
