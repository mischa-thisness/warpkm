import Foundation
import CryptoKit

/// Sealed (encrypted and authenticated) WKM1 framing, byte-for-byte identical to peer/wireauth.go,
/// WireAuth.cs on Windows and mcp/warpkm_mcp.py. With a PairingSecret configured every datagram is
/// sent as the WKM1 header with version byte 3, the version-1 payload XORed with an HMAC-SHA256
/// keystream, 8 random nonce bytes, the sender wall clock (u64 LE, Unix ms) and the first 16 bytes of
/// HMAC-SHA256(secret, every preceding byte). Keystream block i is HMAC-SHA256(secret, "WKM1-ENC" ||
/// nonce || wall clock || u32 LE i). Receivers with a secret drop anything else, including stale
/// clocks and replays, before decrypting; receivers without one accept version 1 only. The header
/// and the datagram length stay visible.
enum WireAuth {
    static let versionAuth: UInt8 = 3
    static let nonceSize = 8
    static let tagSize = 16
    static let trailerSize = nonceSize + 8 + tagSize
    private static let keystreamLabel: [UInt8] = Array("WKM1-ENC".utf8)
    static let maxSkewMs: Int64 = 30_000
    static let configKey = "PairingSecret"

    enum OpenResult: Equatable {
        case ok(plainLength: Int)
        case badMagic
        case wrongVersion
        case truncated
        case badTag
        case clockSkew
    }

    /// Parses a PairingSecret: nil key when unset, `malformed` when it is not 64 hex digits.
    static func parseSecret(_ raw: String?) -> (key: [UInt8]?, malformed: Bool) {
        let s = (raw ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if s.isEmpty { return (nil, false) }
        let isHex = s.utf8.allSatisfy { (48...57).contains($0) || (65...70).contains($0) || (97...102).contains($0) }
        guard s.utf8.count == 64, isHex else { return (nil, true) }
        var key = [UInt8]()
        key.reserveCapacity(32)
        var idx = s.startIndex
        while idx < s.endIndex {
            let next = s.index(idx, offsetBy: 2)
            guard let byte = UInt8(s[idx..<next], radix: 16) else { return (nil, true) }
            key.append(byte)
            idx = next
        }
        return (key, false)
    }

    /// The key to use for a PairingSecret value. A malformed value fails closed: a random key that
    /// no peer shares, so nothing is accepted until it is fixed.
    static func keyFromSecret(_ raw: String?) -> (key: [UInt8]?, malformed: Bool) {
        let parsed = parseSecret(raw)
        if parsed.malformed {
            return ((0..<32).map { _ in UInt8.random(in: 0...UInt8.max) }, true)
        }
        return parsed
    }

    static func nowMs() -> Int64 {
        Int64((Date().timeIntervalSince1970 * 1000.0).rounded(.down))
    }

    private static func tag(_ body: UnsafeRawBufferPointer, key: [UInt8]) -> [UInt8] {
        let mac = HMAC<SHA256>.authenticationCode(for: body, using: SymmetricKey(data: key))
        return Array(Array(mac).prefix(tagSize))
    }

    /// XORs the `count` bytes at `data` with the keystream for `nonceAndClock` (the 16 trailer
    /// bytes before the tag). The same call encrypts and decrypts.
    private static func xorKeystream(key: [UInt8], nonceAndClock: [UInt8], data: UnsafeMutablePointer<UInt8>, count: Int) {
        let symmetricKey = SymmetricKey(data: key)
        var input = keystreamLabel + nonceAndClock + [0, 0, 0, 0]
        var block = 0
        while block * 32 < count {
            let b = UInt32(truncatingIfNeeded: block)
            input[input.count - 4] = UInt8(truncatingIfNeeded: b)
            input[input.count - 3] = UInt8(truncatingIfNeeded: b >> 8)
            input[input.count - 2] = UInt8(truncatingIfNeeded: b >> 16)
            input[input.count - 1] = UInt8(truncatingIfNeeded: b >> 24)
            let stream = Array(HMAC<SHA256>.authenticationCode(for: input, using: symmetricKey))
            let base = block * 32
            for i in 0..<min(32, count - base) {
                data[base + i] ^= stream[i]
            }
            block += 1
        }
    }

    private static func randomNonce() -> [UInt8] {
        (0..<nonceSize).map { _ in UInt8.random(in: 0...UInt8.max) }
    }

    /// Returns the sealed form of the `count` bytes at `base`. `nonce` defaults to fresh random
    /// bytes; pass one only for test vectors (reusing a nonce with the same clock for different
    /// payloads reveals their XOR).
    static func seal(_ base: UnsafeRawPointer, count: Int, key: [UInt8], nowMs: Int64, nonce: [UInt8]? = nil) -> [UInt8] {
        var out = [UInt8](repeating: 0, count: count + trailerSize)
        out.withUnsafeMutableBytes { dst in
            dst.baseAddress?.copyMemory(from: base, byteCount: count)
        }
        out[2] = versionAuth
        let n = nonce ?? randomNonce()
        for i in 0..<nonceSize {
            out[count + i] = n[i]
        }
        writeU64LE(&out, count + nonceSize, UInt64(bitPattern: nowMs))
        let nonceAndClock = Array(out[count..<(count + nonceSize + 8)])
        out.withUnsafeMutableBufferPointer { bp in
            xorKeystream(key: key, nonceAndClock: nonceAndClock,
                         data: bp.baseAddress! + WKMProto.headerSize, count: count - WKMProto.headerSize)
        }
        let bodyLen = count + nonceSize + 8
        let mac = out.withUnsafeBytes { raw in
            tag(UnsafeRawBufferPointer(rebasing: raw[0..<bodyLen]), key: key)
        }
        for i in 0..<tagSize {
            out[bodyLen + i] = mac[i]
        }
        return out
    }

    /// Returns the datagram to put on the wire: `pkt` itself without a key.
    static func seal(_ pkt: [UInt8], key: [UInt8]?, nowMs: Int64 = WireAuth.nowMs(), nonce: [UInt8]? = nil) -> [UInt8] {
        guard let key = key, pkt.count >= WKMProto.headerSize else { return pkt }
        return pkt.withUnsafeBytes { raw in
            seal(raw.baseAddress!, count: pkt.count, key: key, nowMs: nowMs, nonce: nonce)
        }
    }

    /// Verifies and decrypts the `count` received bytes at `ptr`. On success the version byte and
    /// payload are rewritten in place and the result carries the length of the version-1 datagram
    /// (trailer removed).
    static func open(_ ptr: UnsafeMutablePointer<UInt8>, count: Int, key: [UInt8]?, nowMs: Int64) -> OpenResult {
        if count < WKMProto.headerSize { return .truncated }
        if readU16LE(UnsafePointer(ptr), 0) != WKMProto.magic { return .badMagic }
        guard let key = key else {
            return ptr[2] == WKMProto.version ? .ok(plainLength: count) : .wrongVersion
        }
        if ptr[2] != versionAuth { return .wrongVersion }
        if count < WKMProto.headerSize + trailerSize { return .truncated }

        let bodyLen = count - tagSize
        let expected = tag(UnsafeRawBufferPointer(start: ptr, count: bodyLen), key: key)
        var diff: UInt8 = 0
        for i in 0..<tagSize {
            diff |= expected[i] ^ ptr[bodyLen + i]
        }
        if diff != 0 { return .badTag }

        let wallMs = Int64(bitPattern: readU64LE(UnsafePointer(ptr), bodyLen - 8))
        let skew = nowMs &- wallMs
        if skew > maxSkewMs || skew < -maxSkewMs { return .clockSkew }

        let plainLen = bodyLen - 8 - nonceSize
        let nonceAndClock = Array(UnsafeBufferPointer(start: UnsafePointer(ptr + plainLen), count: nonceSize + 8))
        xorKeystream(key: key, nonceAndClock: nonceAndClock,
                     data: ptr + WKMProto.headerSize, count: plainLen - WKMProto.headerSize)
        ptr[2] = WKMProto.version
        return .ok(plainLength: plainLen)
    }

    static func describe(_ result: OpenResult) -> String {
        switch result {
        case .ok: return "ok"
        case .badMagic: return "not a WKM1 datagram"
        case .wrongVersion: return "protocol version does not match the pairing mode (PairingSecret set on one side only?)"
        case .truncated: return "truncated datagram"
        case .badTag: return "authentication tag mismatch (different PairingSecret?)"
        case .clockSkew: return "sender clock differs by more than 30 s (check time sync)"
        }
    }
}

/// Remembers the last 64 sequence numbers of each sender session and rejects any (session, seq)
/// pair already accepted or older than that window. Not thread-safe: used by the receive loop only.
final class ReplayGuard {
    static let windowBits: Int64 = 64
    static let maxSessions = 256

    private struct Entry {
        var maxSeq: UInt32
        var bitmap: UInt64
        var lastSeenMs: Int64
    }

    private var entries: [UInt32: Entry] = [:]

    var sessionCount: Int { entries.count }

    func accept(session: UInt32, seq: UInt32, nowMs: Int64) -> Bool {
        guard var e = entries[session] else {
            if entries.count >= Self.maxSessions { prune(nowMs: nowMs) }
            entries[session] = Entry(maxSeq: seq, bitmap: 1, lastSeenMs: nowMs)
            return true
        }
        let diff = Int64(Int32(bitPattern: seq &- e.maxSeq))
        if diff > 0 {
            e.bitmap = diff >= Self.windowBits ? 1 : (e.bitmap << UInt64(diff)) | 1
            e.maxSeq = seq
            e.lastSeenMs = nowMs
            entries[session] = e
            return true
        }
        let off = -diff
        if off >= Self.windowBits { return false }
        let bit = UInt64(1) << UInt64(off)
        if e.bitmap & bit != 0 { return false }
        e.bitmap |= bit
        e.lastSeenMs = nowMs
        entries[session] = e
        return true
    }

    // Forgets sessions idle for longer than any accepted clock skew allows a replay, then the least
    // recently seen session if the table is still full.
    private func prune(nowMs: Int64) {
        entries = entries.filter { nowMs - $0.value.lastSeenMs <= 2 * WireAuth.maxSkewMs }
        if entries.count >= Self.maxSessions,
           let oldest = entries.min(by: { $0.value.lastSeenMs < $1.value.lastSeenMs })?.key {
            entries.removeValue(forKey: oldest)
        }
    }
}
