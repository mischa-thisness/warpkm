import Foundation
import Darwin

/// Strict checks for values that end up on an adb command line or in the shell command adb runs on
/// the phone (SEC-5). Peer IP fields must be plain IP literals; anything else is refused when it is
/// written and again just before adb is launched. Same rules as PeerAddress.cs on Windows,
/// peer/peeraddr.go and peer_ip_or_none() in mcp/warpkm_mcp.py.
enum PeerAddress {
    private static let ipChars = Set("0123456789abcdefABCDEF.:")
    private static let peersArgChars = Set("0123456789abcdefghijklmnopqrstuvwxyz.:,")

    /// The canonical text of an IPv4 or IPv6 literal, "" for blank input, or nil when the value is
    /// not an IP literal. IPv4 must round-trip exactly (no "010.1.1.1" shorthand); IPv6 may not
    /// carry a scope id.
    static func normalize(_ value: String?) -> String? {
        let v = (value ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if v.isEmpty { return "" }
        guard v.count <= 45, v.allSatisfy({ ipChars.contains($0) }) else { return nil }
        var v4 = in_addr()
        if inet_pton(AF_INET, v, &v4) == 1 {
            var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            guard inet_ntop(AF_INET, &v4, &buf, socklen_t(buf.count)) != nil else { return nil }
            return String(cString: buf) == v ? v : nil
        }
        var v6 = in6_addr()
        if inet_pton(AF_INET6, v, &v6) == 1 {
            var buf = [CChar](repeating: 0, count: Int(INET6_ADDRSTRLEN))
            guard inet_ntop(AF_INET6, &v6, &buf, socklen_t(buf.count)) != nil else { return nil }
            return String(cString: buf)
        }
        return nil
    }

    /// True for "" (route not set) and for a valid IP literal.
    static func isValidOrEmpty(_ value: String?) -> Bool { normalize(value) != nil }

    /// The -peers value passed to warpkm-android: "lan:1.2.3.4:48890,ts:...".
    static func isSafePeersArg(_ value: String) -> Bool {
        value.count <= 1024 && value.allSatisfy { peersArgChars.contains($0) }
    }
}
