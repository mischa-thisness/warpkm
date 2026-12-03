import XCTest
import Darwin
@testable import WarpKM

/// The CLI socket is per user, 0700/0600 and never in the shared /tmp (SEC-20).
final class ControlSocketTests: XCTestCase {
    func testPathIsPerUserAndFitsSockaddrUn() {
        let path = ControlSocket.path
        XCTAssertTrue(path.hasSuffix("/warpkm.sock"), path)
        XCTAssertLessThan(path.utf8.count, 104, path)
        XCTAssertFalse(path.hasPrefix("/tmp/"), path)
        XCTAssertNotEqual(path, ControlSocket.legacyPath)
    }

    func testPrepareDirectoryTightensPermissions() throws {
        let dir = NSTemporaryDirectory() + "warpkm-ctl-\(UUID().uuidString)"
        defer { try? FileManager.default.removeItem(atPath: dir) }
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o777])
        chmod(dir, 0o777)
        XCTAssertTrue(ControlSocket.prepareDirectory(for: dir + "/warpkm.sock"))
        var st = stat()
        XCTAssertEqual(lstat(dir, &st), 0)
        XCTAssertEqual(st.st_mode & 0o022, 0)
    }
}
