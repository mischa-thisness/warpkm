import Foundation
import Darwin

/// Location and checks for the CLI control socket (SEC-20). The socket lives in a per-user 0700
/// directory, ~/Library/Application Support/WarpKM/warpkm.sock, instead of the shared /tmp, is
/// chmod 0600, and both ends check with getpeereid that the other side runs as the same user.
/// WarpKMCLI/main.swift computes the same path.
enum ControlSocket {
    /// Where WarpKM.app 0.5 and older listened. Only removed when it belongs to this user.
    static let legacyPath = "/tmp/warpkm.sock"

    /// The socket path; falls back to the per-user temporary directory if the home path is too
    /// long for sockaddr_un (104 bytes including the terminator).
    static var path: String {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let preferred = home + "/Library/Application Support/WarpKM/warpkm.sock"
        if preferred.utf8.count < 104 { return preferred }
        var buf = [CChar](repeating: 0, count: Int(PATH_MAX))
        let n = confstr(_CS_DARWIN_USER_TEMP_DIR, &buf, buf.count)
        let tmp = n > 0 ? String(cString: buf) : NSTemporaryDirectory()
        return (tmp as NSString).appendingPathComponent("warpkm.sock")
    }

    /// Creates the socket's directory as 0700 and checks that it is a real directory owned by this
    /// user that nobody else can write. Returns false (and the socket is not created) otherwise.
    static func prepareDirectory(for socketPath: String) -> Bool {
        let dir = (socketPath as NSString).deletingLastPathComponent
        do {
            try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true,
                                                    attributes: [.posixPermissions: 0o700])
        } catch {
            WarpLog.write("Control socket: cannot create \(dir): \(error.localizedDescription)")
            return false
        }
        var st = stat()
        guard lstat(dir, &st) == 0, (st.st_mode & S_IFMT) == S_IFDIR, st.st_uid == geteuid() else {
            WarpLog.write("Control socket: \(dir) is not a directory owned by this user; CLI disabled")
            return false
        }
        if st.st_mode & 0o022 != 0 && chmod(dir, 0o700) != 0 {
            WarpLog.write("Control socket: \(dir) is writable by others and could not be fixed; CLI disabled")
            return false
        }
        return true
    }

    /// True when the connected peer runs as this process's user.
    static func peerIsSameUser(_ fd: Int32) -> Bool {
        var uid: uid_t = 0
        var gid: gid_t = 0
        return getpeereid(fd, &uid, &gid) == 0 && uid == geteuid()
    }

    /// Removes a socket left at the old shared /tmp path, but only one this user owns.
    static func removeLegacySocket() {
        var st = stat()
        if lstat(legacyPath, &st) == 0, (st.st_mode & S_IFMT) == S_IFSOCK, st.st_uid == geteuid() {
            unlink(legacyPath)
        }
    }
}
