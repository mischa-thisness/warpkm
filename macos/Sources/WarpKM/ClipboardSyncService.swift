import AppKit
import CommonCrypto
import Darwin
import Foundation

/// WKC1 — WarpKM Reliable Real-Time Clipboard Wire Protocol (TCP :48891)
/// Byte-for-byte compatible with WarpKMWin (C#), warpkm-peer/warpkm-android (Go), and warpkm_clipd.py.
enum WkcProto {
    static let magic: [UInt8] = [0x57, 0x4B, 0x43, 0x31] // "WKC1"
    static let version: UInt8 = 1
    static let defaultPort: UInt16 = 48891
    static let headerSize = 64
    static let ackSize = 20

    static let msgPush: UInt8 = 1
    static let msgAck: UInt8 = 2
    static let msgPing: UInt8 = 3
    static let msgPong: UInt8 = 4

    static let mimeTextUtf8: UInt8 = 1
    static let mimeImagePng: UInt8 = 2

    static let flagAuthenticated: UInt8 = 0x01
    static let flagForceApply: UInt8 = 0x02

    static let ackApplied: UInt8 = 0
    static let ackDuplicate: UInt8 = 1
    static let ackRejectedAuth: UInt8 = 2
    static let ackRejectedDisabled: UInt8 = 3
    static let ackError: UInt8 = 4

    static let maxTextBytes = 4 * 1024 * 1024
    static let maxImageBytes = 16 * 1024 * 1024
    static let maxClockSkewMs: Int64 = 60_000

    static func computeHash(mimeType: UInt8, payload: Data) -> UInt64 {
        var h: UInt64 = 0xcbf29ce484222325
        let prime: UInt64 = 0x100000001b3
        h ^= UInt64(mimeType)
        h &*= prime
        payload.withUnsafeBytes { raw in
            for b in raw {
                h ^= UInt64(b)
                h &*= prime
            }
        }
        return h
    }

    static func computeAuthTag(token: String, header32: [UInt8], payload: Data) -> [UInt8] {
        var ctx = CCHmacContext()
        let keyBytes = Array(token.utf8)
        CCHmacInit(&ctx, CCHmacAlgorithm(kCCHmacAlgSHA256), keyBytes, keyBytes.count)
        CCHmacUpdate(&ctx, header32, header32.count)
        if !payload.isEmpty {
            payload.withUnsafeBytes { raw in
                if let base = raw.baseAddress {
                    CCHmacUpdate(&ctx, base, raw.count)
                }
            }
        }
        var out = [UInt8](repeating: 0, count: Int(CC_SHA256_DIGEST_LENGTH))
        CCHmacFinal(&ctx, &out)
        return out
    }

    static func constantTimeEquals(_ a: [UInt8], _ b: [UInt8]) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<a.count { diff |= a[i] ^ b[i] }
        return diff == 0
    }

    static func buildPushHeader(
        msgType: UInt8,
        mimeType: UInt8,
        flags: UInt8,
        contentHash: UInt64,
        senderID: UInt32,
        timestampMs: Int64,
        payload: Data,
        token: String
    ) -> [UInt8] {
        var hdr = [UInt8](repeating: 0, count: headerSize)
        for i in 0..<4 { hdr[i] = magic[i] }
        hdr[4] = version
        hdr[5] = msgType
        hdr[6] = mimeType
        let hasTok = !token.isEmpty
        hdr[7] = hasTok ? (flags | flagAuthenticated) : (flags & ~flagAuthenticated)
        var hLE = contentHash.littleEndian
        withUnsafeBytes(of: &hLE) { for i in 0..<8 { hdr[8 + i] = $0[i] } }
        var sLE = senderID.littleEndian
        withUnsafeBytes(of: &sLE) { for i in 0..<4 { hdr[16 + i] = $0[i] } }
        var tLE = timestampMs.littleEndian
        withUnsafeBytes(of: &tLE) { for i in 0..<8 { hdr[20 + i] = $0[i] } }
        var lLE = UInt32(payload.count).littleEndian
        withUnsafeBytes(of: &lLE) { for i in 0..<4 { hdr[28 + i] = $0[i] } }
        if hasTok {
            let tag = computeAuthTag(token: token, header32: Array(hdr[0..<32]), payload: payload)
            for i in 0..<32 { hdr[32 + i] = tag[i] }
        }
        return hdr
    }

    static func buildAck(msgType: UInt8, status: UInt8, contentHash: UInt64, payloadLen: UInt32) -> [UInt8] {
        var ack = [UInt8](repeating: 0, count: ackSize)
        for i in 0..<4 { ack[i] = magic[i] }
        ack[4] = version
        ack[5] = msgType
        ack[6] = status
        ack[7] = 0
        var hLE = contentHash.littleEndian
        withUnsafeBytes(of: &hLE) { for i in 0..<8 { ack[8 + i] = $0[i] } }
        var lLE = payloadLen.littleEndian
        withUnsafeBytes(of: &lLE) { for i in 0..<4 { ack[16 + i] = $0[i] } }
        return ack
    }

    static func ackStatusName(_ status: UInt8) -> String {
        switch status {
        case ackApplied: return "applied"
        case ackDuplicate: return "duplicate"
        case ackRejectedAuth: return "rejected_auth"
        case ackRejectedDisabled: return "rejected_disabled"
        default: return "error"
        }
    }
}

struct ClipPushResult {
    let ok: Bool
    let peerKey: String
    let peerName: String
    let ip: String
    let transport: String
    let ackStatus: String
    let bytes: Int
    let elapsedMs: Double
    let error: String?
}

final class ClipboardSyncService {
    private let udp: UDPEngine
    private let senderID: UInt32 = UInt32.random(in: 1...UInt32.max)
    private let cfgLock = NSLock()
    private let stateLock = NSLock()
    private let netQueue = DispatchQueue(label: "dev.warpkm.clip.net", qos: .userInitiated, attributes: .concurrent)

    private var enabled: Bool = true
    private var port: UInt16 = WkcProto.defaultPort
    private var token: String = ""
    private var primaryName: String = "desk-pc"
    private var pixelName: String = "phone-peer"
    private var usb4IP: String = ""
    private var lanIP: String = ""
    private var tsIP: String = ""
    private var pixelEnabled: Bool = true
    private var pixelLanIP: String = ""
    private var pixelTsIP: String = ""

    private var listenFD: Int32 = -1
    private var running: Bool = false
    private var watchTimer: DispatchSourceTimer?

    private var lastObservedChangeCount: Int = -1
    private var lastLocalHash: UInt64 = 0
    private var lastLocalMime: UInt8 = 0
    private var lastLocalData: Data = Data()
    private var lastAppliedRemoteHash: UInt64 = 0
    private var lastAppliedRemoteAt: Date = .distantPast
    private var lastAckedHashByPeer: [String: UInt64] = [:]
    private var lastWkc1ActivityByPeer: [String: Date] = [:]
    private var lastGoodIPByPeer: [String: String] = [:]

    init(udp: UDPEngine) {
        self.udp = udp
    }

    func updateConfig(
        enabled: Bool,
        clipboardSync: Bool,
        port: UInt16,
        token: String,
        primaryName: String,
        pixelName: String,
        usb4IP: String,
        lanIP: String,
        tsIP: String,
        pixelEnabled: Bool,
        pixelLanIP: String,
        pixelTsIP: String
    ) {
        cfgLock.lock()
        let oldPort = self.port
        let wasRunning = self.running
        self.enabled = enabled && clipboardSync
        self.port = port > 0 ? port : WkcProto.defaultPort
        self.token = token.trimmingCharacters(in: .whitespacesAndNewlines)
        self.primaryName = primaryName
        self.pixelName = pixelName
        self.usb4IP = usb4IP.trimmingCharacters(in: .whitespacesAndNewlines)
        self.lanIP = lanIP.trimmingCharacters(in: .whitespacesAndNewlines)
        self.tsIP = tsIP.trimmingCharacters(in: .whitespacesAndNewlines)
        self.pixelEnabled = pixelEnabled
        self.pixelLanIP = pixelLanIP.trimmingCharacters(in: .whitespacesAndNewlines)
        self.pixelTsIP = pixelTsIP.trimmingCharacters(in: .whitespacesAndNewlines)
        cfgLock.unlock()

        if wasRunning && oldPort != self.port {
            stopListener()
            _ = startListener()
        }
    }

    func start() {
        cfgLock.lock()
        if running {
            cfgLock.unlock()
            return
        }
        running = true
        cfgLock.unlock()

        if startListener() {
            startPasteboardWatcher()
        } else {
            WarpLog.write("[clip] TCP :\(port) already bound (external WKC1 daemon active) — skipping duplicate pasteboard watcher")
        }
    }

    func stop() {
        cfgLock.lock()
        running = false
        cfgLock.unlock()
        watchTimer?.cancel()
        watchTimer = nil
        stopListener()
    }

    func hasRecentWkc1Peer(_ target: RemoteTarget, withinSeconds: TimeInterval = 180) -> Bool {
        let key = (target == .pixel) ? "pixel" : "legion"
        stateLock.lock()
        let ts = lastWkc1ActivityByPeer[key]
        stateLock.unlock()
        guard let t = ts else { return false }
        return Date().timeIntervalSince(t) <= withinSeconds
    }

    func matchesCurrentOrPrefixText(_ candidate: String) -> Bool {
        guard !candidate.isEmpty else { return true }
        stateLock.lock()
        let mime = lastLocalMime
        let data = lastLocalData
        stateLock.unlock()
        if mime == WkcProto.mimeTextUtf8, let cur = String(data: data, encoding: .utf8) {
            return cur == candidate || (cur.count > candidate.count && cur.hasPrefix(candidate))
        }
        return false
    }

    func ensureSyncedOnCross(target: RemoteTarget) {
        cfgLock.lock()
        let en = enabled
        cfgLock.unlock()
        guard en else { return }

        DispatchQueue.main.async { [weak self] in
            guard let self = self, let snap = self.readPasteboardSnapshotOnMain() else { return }
            let key = (target == .pixel) ? "pixel" : "legion"
            self.stateLock.lock()
            let acked = self.lastAckedHashByPeer[key]
            self.stateLock.unlock()
            if acked == snap.hash { return }

            self.netQueue.async {
                let res = self.pushPayloadSync(target: target, mimeType: snap.mime, payload: snap.data, contentHash: snap.hash, force: false)
                if !res.ok && snap.mime == WkcProto.mimeTextUtf8, let txt = String(data: snap.data, encoding: .utf8) {
                    self.sendLegacyUdpRedundant(txt, target: target)
                }
            }
        }
    }

    func pushTextToPeerSync(peerQuery: String, text: String, setLocal: Bool, force: Bool) -> ClipPushResult {
        guard let utf8 = text.data(using: .utf8), !utf8.isEmpty else {
            return ClipPushResult(ok: false, peerKey: peerQuery, peerName: peerQuery, ip: "", transport: "none", ackStatus: "error", bytes: 0, elapsedMs: 0, error: "empty_clipboard_text")
        }
        let hash = WkcProto.computeHash(mimeType: WkcProto.mimeTextUtf8, payload: utf8)
        if setLocal {
            _ = applyRemoteClipboardLocal(mimeType: WkcProto.mimeTextUtf8, payload: utf8, contentHash: hash, sourcePeerKey: nil)
        }
        cfgLock.lock()
        let pxName = pixelName.lowercased()
        cfgLock.unlock()
        let q = peerQuery.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let target: RemoteTarget = (q == "pixel" || q == "android" || q == "phone" || q == pxName) ? .pixel : .legion
        let res = pushPayloadSync(target: target, mimeType: WkcProto.mimeTextUtf8, payload: utf8, contentHash: hash, force: force)
        if !res.ok {
            sendLegacyUdpRedundant(text, target: target)
        }
        return res
    }

    func syncTextAllSync(text: String, setLocal: Bool, force: Bool) -> [ClipPushResult] {
        guard let utf8 = text.data(using: .utf8), !utf8.isEmpty else { return [] }
        let hash = WkcProto.computeHash(mimeType: WkcProto.mimeTextUtf8, payload: utf8)
        if setLocal {
            _ = applyRemoteClipboardLocal(mimeType: WkcProto.mimeTextUtf8, payload: utf8, contentHash: hash, sourcePeerKey: nil)
        }
        cfgLock.lock()
        let pxEn = pixelEnabled
        cfgLock.unlock()
        var targets: [RemoteTarget] = [.legion]
        if pxEn { targets.append(.pixel) }

        let group = DispatchGroup()
        let lock = NSLock()
        var results: [ClipPushResult] = []
        for t in targets {
            group.enter()
            netQueue.async {
                let r = self.pushPayloadSync(target: t, mimeType: WkcProto.mimeTextUtf8, payload: utf8, contentHash: hash, force: force)
                if !r.ok { self.sendLegacyUdpRedundant(text, target: t) }
                lock.lock()
                results.append(r)
                lock.unlock()
                group.leave()
            }
        }
        group.wait()
        return results
    }

    private func sendLegacyUdpRedundant(_ text: String, target: RemoteTarget) {
        udp.sendClipboardText(text, target: target)
        netQueue.asyncAfter(deadline: .now() + .milliseconds(2)) { [weak self] in
            self?.udp.sendClipboardText(text, target: target)
        }
        netQueue.asyncAfter(deadline: .now() + .milliseconds(6)) { [weak self] in
            self?.udp.sendClipboardText(text, target: target)
        }
    }

    // MARK: - Live NSPasteboard Watcher (150ms changeCount polling, zero idle CPU)

    private func startPasteboardWatcher() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            let pb = NSPasteboard.general
            self.lastObservedChangeCount = pb.changeCount
            if let snap = self.readPasteboardSnapshotOnMain() {
                self.stateLock.lock()
                self.lastLocalMime = snap.mime
                self.lastLocalData = snap.data
                self.lastLocalHash = snap.hash
                self.stateLock.unlock()
            }
            let timer = DispatchSource.makeTimerSource(queue: .main)
            timer.schedule(deadline: .now() + .milliseconds(150), repeating: .milliseconds(150), leeway: .milliseconds(30))
            timer.setEventHandler { [weak self] in
                self?.pollPasteboardOnMain()
            }
            timer.resume()
            self.watchTimer = timer
        }
    }

    private func pollPasteboardOnMain() {
        let pb = NSPasteboard.general
        let cc = pb.changeCount
        guard cc != lastObservedChangeCount else { return }
        lastObservedChangeCount = cc

        cfgLock.lock()
        let en = enabled
        let pxEn = pixelEnabled
        cfgLock.unlock()
        guard en else { return }

        guard let snap = readPasteboardSnapshotOnMain() else { return }
        stateLock.lock()
        if snap.hash == lastAppliedRemoteHash && Date().timeIntervalSince(lastAppliedRemoteAt) < 4.0 {
            lastLocalMime = snap.mime
            lastLocalData = snap.data
            lastLocalHash = snap.hash
            stateLock.unlock()
            return
        }
        if snap.hash == lastLocalHash && snap.mime == lastLocalMime {
            stateLock.unlock()
            return
        }
        lastLocalMime = snap.mime
        lastLocalData = snap.data
        lastLocalHash = snap.hash
        stateLock.unlock()

        var targets: [RemoteTarget] = [.legion]
        if pxEn && snap.mime == WkcProto.mimeTextUtf8 {
            targets.append(.pixel)
        }
        for target in targets {
            let tgt = target
            netQueue.async { [weak self] in
                guard let self = self else { return }
                var res = self.pushPayloadSync(target: tgt, mimeType: snap.mime, payload: snap.data, contentHash: snap.hash, force: false)
                if !res.ok && res.ackStatus != "rejected_auth" && res.ackStatus != "rejected_disabled" {
                    usleep(650_000)
                    let key = (tgt == .pixel) ? "pixel" : "legion"
                    self.stateLock.lock()
                    let stillSame = (self.lastLocalHash == snap.hash)
                    let acked = (self.lastAckedHashByPeer[key] == snap.hash)
                    self.stateLock.unlock()
                    if stillSame && !acked {
                        res = self.pushPayloadSync(target: tgt, mimeType: snap.mime, payload: snap.data, contentHash: snap.hash, force: false)
                    }
                }
                if !res.ok && snap.mime == WkcProto.mimeTextUtf8, let txt = String(data: snap.data, encoding: .utf8) {
                    self.sendLegacyUdpRedundant(txt, target: tgt)
                }
            }
        }
    }

    private func readPasteboardSnapshotOnMain() -> (mime: UInt8, data: Data, hash: UInt64)? {
        let pb = NSPasteboard.general
        if let str = pb.string(forType: .string), !str.isEmpty, let utf8 = str.data(using: .utf8), utf8.count <= WkcProto.maxTextBytes {
            return (WkcProto.mimeTextUtf8, utf8, WkcProto.computeHash(mimeType: WkcProto.mimeTextUtf8, payload: utf8))
        }
        if let png = pb.data(forType: .png), png.count > 8, png.count <= WkcProto.maxImageBytes {
            return (WkcProto.mimeImagePng, png, WkcProto.computeHash(mimeType: WkcProto.mimeImagePng, payload: png))
        }
        if let tiff = pb.data(forType: .tiff), let rep = NSBitmapImageRep(data: tiff),
           let png = rep.representation(using: .png, properties: [:]),
           png.count > 8, png.count <= WkcProto.maxImageBytes {
            return (WkcProto.mimeImagePng, png, WkcProto.computeHash(mimeType: WkcProto.mimeImagePng, payload: png))
        }
        return nil
    }

    private func applyRemoteClipboardLocal(mimeType: UInt8, payload: Data, contentHash: UInt64, sourcePeerKey: String?) -> Bool {
        stateLock.lock()
        lastAppliedRemoteHash = contentHash
        lastAppliedRemoteAt = Date()
        lastLocalMime = mimeType
        lastLocalData = payload
        lastLocalHash = contentHash
        if let k = sourcePeerKey { lastAckedHashByPeer[k] = contentHash }
        stateLock.unlock()

        var ok = false
        let block = {
            let pb = NSPasteboard.general
            pb.clearContents()
            if mimeType == WkcProto.mimeTextUtf8, let str = String(data: payload, encoding: .utf8) {
                ok = pb.setString(str, forType: .string)
            } else if mimeType == WkcProto.mimeImagePng {
                ok = pb.setData(payload, forType: .png)
                if let img = NSImage(data: payload), let tiff = img.tiffRepresentation {
                    pb.setData(tiff, forType: .tiff)
                }
            }
            self.lastObservedChangeCount = pb.changeCount
        }
        if Thread.isMainThread { block() } else { DispatchQueue.main.sync(execute: block) }
        return ok
    }

    // MARK: - POSIX TCP Server (WKC1 Listener)

    @discardableResult
    private func startListener() -> Bool {
        cfgLock.lock()
        let p = port
        cfgLock.unlock()

        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return false }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = p.bigEndian
        addr.sin_addr = in_addr(s_addr: INADDR_ANY)

        let bound = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bound == 0, Darwin.listen(fd, 16) == 0 else {
            Darwin.close(fd)
            return false
        }

        cfgLock.lock()
        listenFD = fd
        cfgLock.unlock()

        netQueue.async { [weak self] in
            while let self = self {
                var caddr = sockaddr_in()
                var clen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let cfd = withUnsafeMutablePointer(to: &caddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        Darwin.accept(fd, $0, &clen)
                    }
                }
                if cfd < 0 {
                    if errno == EINTR { continue }
                    break
                }
                var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                var sinAddr = caddr.sin_addr
                inet_ntop(AF_INET, &sinAddr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
                let remoteIP = String(cString: ipBuf)
                self.netQueue.async {
                    self.handleClient(fd: cfd, remoteIP: remoteIP)
                }
            }
        }
        return true
    }

    private func stopListener() {
        cfgLock.lock()
        let fd = listenFD
        listenFD = -1
        cfgLock.unlock()
        if fd >= 0 {
            Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
    }

    private func isConfiguredPeerIP(_ ip: String) -> Bool {
        if ip == "127.0.0.1" { return true }
        cfgLock.lock()
        let allowed = [usb4IP, lanIP, tsIP, pixelLanIP, pixelTsIP]
        cfgLock.unlock()
        return allowed.contains(ip)
    }

    private func peerKeyForIP(_ ip: String) -> String? {
        cfgLock.lock()
        defer { cfgLock.unlock() }
        if ip == usb4IP || ip == lanIP || ip == tsIP { return "legion" }
        if ip == pixelLanIP || ip == pixelTsIP { return "pixel" }
        return nil
    }

    private func handleClient(fd: Int32, remoteIP: String) {
        defer { Darwin.close(fd) }
        var tv = timeval(tv_sec: 10, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        var one: Int32 = 1
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, socklen_t(MemoryLayout<Int32>.size))

        cfgLock.lock()
        let tok = token
        let en = enabled
        cfgLock.unlock()

        guard isConfiguredPeerIP(remoteIP) else { return }

        guard let hdr = readExact(fd: fd, count: WkcProto.headerSize) else { return }
        guard hdr[0] == WkcProto.magic[0], hdr[1] == WkcProto.magic[1],
              hdr[2] == WkcProto.magic[2], hdr[3] == WkcProto.magic[3],
              hdr[4] == WkcProto.version else { return }

        let msgType = hdr[5]
        let mimeType = hdr[6]
        let flags = hdr[7]
        let contentHash = hdr.withUnsafeBytes { $0.loadUnaligned(fromByteOffset: 8, as: UInt64.self).littleEndian }
        let remoteSenderID = hdr.withUnsafeBytes { $0.loadUnaligned(fromByteOffset: 16, as: UInt32.self).littleEndian }
        let timestampMs = hdr.withUnsafeBytes { $0.loadUnaligned(fromByteOffset: 20, as: Int64.self).littleEndian }
        let payloadLen = Int(hdr.withUnsafeBytes { $0.loadUnaligned(fromByteOffset: 28, as: UInt32.self).littleEndian })

        let maxLen = (mimeType == WkcProto.mimeImagePng) ? WkcProto.maxImageBytes : WkcProto.maxTextBytes
        if payloadLen > maxLen {
            let ack = WkcProto.buildAck(msgType: WkcProto.msgAck, status: WkcProto.ackError, contentHash: contentHash, payloadLen: UInt32(payloadLen))
            _ = writeAll(fd: fd, bytes: ack)
            return
        }

        let payload: Data
        if payloadLen > 0 {
            guard let raw = readExact(fd: fd, count: payloadLen) else { return }
            payload = Data(raw)
        } else {
            payload = Data()
        }

        if !tok.isEmpty {
            let hasAuth = (flags & WkcProto.flagAuthenticated) != 0
            let expected = WkcProto.computeAuthTag(token: tok, header32: Array(hdr[0..<32]), payload: payload)
            let nowMs = Int64(Date().timeIntervalSince1970 * 1000.0)
            let skewMs = timestampMs > 0 ? abs(nowMs - timestampMs) : Int64.max
            if !hasAuth || skewMs > WkcProto.maxClockSkewMs || !WkcProto.constantTimeEquals(expected, Array(hdr[32..<64])) {
                let respType = (msgType == WkcProto.msgPing) ? WkcProto.msgPong : WkcProto.msgAck
                let rej = WkcProto.buildAck(msgType: respType, status: WkcProto.ackRejectedAuth, contentHash: contentHash, payloadLen: UInt32(payloadLen))
                _ = writeAll(fd: fd, bytes: rej)
                return
            }
        }

        let pKey = peerKeyForIP(remoteIP)
        if let pk = pKey {
            stateLock.lock()
            lastWkc1ActivityByPeer[pk] = Date()
            stateLock.unlock()
        }

        if msgType == WkcProto.msgPing {
            let pong = WkcProto.buildAck(msgType: WkcProto.msgPong, status: WkcProto.ackApplied, contentHash: contentHash, payloadLen: 0)
            _ = writeAll(fd: fd, bytes: pong)
            return
        }
        guard msgType == WkcProto.msgPush else { return }

        if !en {
            let ack = WkcProto.buildAck(msgType: WkcProto.msgAck, status: WkcProto.ackRejectedDisabled, contentHash: contentHash, payloadLen: UInt32(payloadLen))
            _ = writeAll(fd: fd, bytes: ack)
            return
        }
        if remoteSenderID == senderID || payload.isEmpty {
            let ack = WkcProto.buildAck(msgType: WkcProto.msgAck, status: WkcProto.ackDuplicate, contentHash: contentHash, payloadLen: UInt32(payloadLen))
            _ = writeAll(fd: fd, bytes: ack)
            return
        }

        let computed = WkcProto.computeHash(mimeType: mimeType, payload: payload)
        if contentHash != 0 && computed != contentHash {
            let ack = WkcProto.buildAck(msgType: WkcProto.msgAck, status: WkcProto.ackError, contentHash: computed, payloadLen: UInt32(payloadLen))
            _ = writeAll(fd: fd, bytes: ack)
            return
        }

        let force = (flags & WkcProto.flagForceApply) != 0
        stateLock.lock()
        let isDup = !force && lastLocalHash == computed && lastLocalMime == mimeType
        if let pk = pKey { lastAckedHashByPeer[pk] = computed }
        stateLock.unlock()

        let status: UInt8
        if isDup {
            status = WkcProto.ackDuplicate
        } else {
            let ok = applyRemoteClipboardLocal(mimeType: mimeType, payload: payload, contentHash: computed, sourcePeerKey: pKey)
            status = ok ? WkcProto.ackApplied : WkcProto.ackError
        }
        let ack = WkcProto.buildAck(msgType: WkcProto.msgAck, status: status, contentHash: computed, payloadLen: UInt32(payloadLen))
        _ = writeAll(fd: fd, bytes: ack)
    }

    // MARK: - Multi-Route TCP Client

    private func pushPayloadSync(target: RemoteTarget, mimeType: UInt8, payload: Data, contentHash: UInt64, force: Bool) -> ClipPushResult {
        cfgLock.lock()
        let p = port
        let tok = token
        let peerKey = (target == .pixel) ? "pixel" : "legion"
        let peerName = (target == .pixel) ? pixelName : primaryName
        var candidates: [(String, String)] = []
        if target == .pixel {
            if !pixelLanIP.isEmpty { candidates.append(("lan", pixelLanIP)) }
            if !pixelTsIP.isEmpty { candidates.append(("tailscale", pixelTsIP)) }
        } else {
            if !usb4IP.isEmpty { candidates.append(("usb4", usb4IP)) }
            if !lanIP.isEmpty { candidates.append(("lan", lanIP)) }
            if !tsIP.isEmpty { candidates.append(("tailscale", tsIP)) }
        }
        cfgLock.unlock()

        guard !candidates.isEmpty else {
            return ClipPushResult(ok: false, peerKey: peerKey, peerName: peerName, ip: "", transport: "none", ackStatus: "error", bytes: payload.count, elapsedMs: 0, error: "no_routes")
        }

        let flags: UInt8 = force ? WkcProto.flagForceApply : 0
        let tsMs = Int64(Date().timeIntervalSince1970 * 1000.0)
        let hdr = WkcProto.buildPushHeader(msgType: WkcProto.msgPush, mimeType: mimeType, flags: flags, contentHash: contentHash, senderID: senderID, timestampMs: tsMs, payload: payload, token: tok)

        stateLock.lock()
        let stickyIP = lastGoodIPByPeer[peerKey]
        stateLock.unlock()
        if let sticky = stickyIP, let idx = candidates.firstIndex(where: { $0.1 == sticky }), idx > 0 {
            let item = candidates.remove(at: idx)
            candidates.insert(item, at: 0)
        }

        var lastErr = "unreachable"
        for (transport, ip) in candidates {
            let t0 = Date()
            let timeoutMs = (transport == "tailscale") ? 1300 : 500
            guard let fd = connectWithTimeout(ip: ip, port: p, timeoutMs: timeoutMs) else {
                lastErr = "connect_failed"
                continue
            }
            defer { Darwin.close(fd) }

            var one: Int32 = 1
            setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, socklen_t(MemoryLayout<Int32>.size))
            let ioSec = payload.count > 262_144 ? 8 : 3
            var tv = timeval(tv_sec: ioSec, tv_usec: 0)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
            setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

            guard writeAll(fd: fd, bytes: hdr),
                  writeAll(fd: fd, data: payload),
                  let ack = readExact(fd: fd, count: WkcProto.ackSize) else {
                lastErr = "io_error"
                continue
            }
            guard ack[0] == WkcProto.magic[0], ack[1] == WkcProto.magic[1],
                  ack[2] == WkcProto.magic[2], ack[3] == WkcProto.magic[3],
                  ack[5] == WkcProto.msgAck else {
                lastErr = "invalid_ack"
                continue
            }

            let status = ack[6]
            let statusName = WkcProto.ackStatusName(status)
            let elapsed = (Date().timeIntervalSince(t0) * 1000.0 * 10.0).rounded() / 10.0

            stateLock.lock()
            lastWkc1ActivityByPeer[peerKey] = Date()
            if status == WkcProto.ackApplied || status == WkcProto.ackDuplicate {
                lastAckedHashByPeer[peerKey] = contentHash
                lastGoodIPByPeer[peerKey] = ip
            }
            stateLock.unlock()

            if status == WkcProto.ackApplied || status == WkcProto.ackDuplicate {
                return ClipPushResult(ok: true, peerKey: peerKey, peerName: peerName, ip: ip, transport: transport, ackStatus: statusName, bytes: payload.count, elapsedMs: elapsed, error: nil)
            }
            lastErr = statusName
            if status == WkcProto.ackRejectedAuth || status == WkcProto.ackRejectedDisabled {
                return ClipPushResult(ok: false, peerKey: peerKey, peerName: peerName, ip: ip, transport: transport, ackStatus: statusName, bytes: payload.count, elapsedMs: elapsed, error: statusName)
            }
        }

        return ClipPushResult(ok: false, peerKey: peerKey, peerName: peerName, ip: candidates[0].1, transport: candidates[0].0, ackStatus: "error", bytes: payload.count, elapsedMs: 0, error: lastErr)
    }

    private func connectWithTimeout(ip: String, port: UInt16, timeoutMs: Int) -> Int32? {
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }
        var nosig: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &nosig, socklen_t(MemoryLayout<Int32>.size))

        let flags = fcntl(fd, F_GETFL, 0)
        _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        guard inet_pton(AF_INET, ip, &addr.sin_addr) == 1 else {
            Darwin.close(fd)
            return nil
        }

        let res = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if res != 0 && errno != EINPROGRESS {
            Darwin.close(fd)
            return nil
        }
        if res != 0 {
            var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
            let pr = Darwin.poll(&pfd, 1, Int32(timeoutMs))
            if pr <= 0 {
                Darwin.close(fd)
                return nil
            }
            var soErr: Int32 = 0
            var errLen = socklen_t(MemoryLayout<Int32>.size)
            getsockopt(fd, SOL_SOCKET, SO_ERROR, &soErr, &errLen)
            if soErr != 0 {
                Darwin.close(fd)
                return nil
            }
        }
        _ = fcntl(fd, F_SETFL, flags)
        return fd
    }

    private func readExact(fd: Int32, count: Int) -> [UInt8]? {
        var buf = [UInt8](repeating: 0, count: count)
        var offset = 0
        while offset < count {
            let n = buf.withUnsafeMutableBytes { raw -> Int in
                guard let base = raw.baseAddress else { return -1 }
                return Darwin.recv(fd, base.advanced(by: offset), count - offset, 0)
            }
            if n <= 0 { return nil }
            offset += n
        }
        return buf
    }

    private func writeAll(fd: Int32, bytes: [UInt8]) -> Bool {
        var offset = 0
        while offset < bytes.count {
            let n = bytes.withUnsafeBytes { raw -> Int in
                guard let base = raw.baseAddress else { return -1 }
                return Darwin.send(fd, base.advanced(by: offset), bytes.count - offset, 0)
            }
            if n <= 0 { return false }
            offset += n
        }
        return true
    }

    private func writeAll(fd: Int32, data: Data) -> Bool {
        if data.isEmpty { return true }
        return data.withUnsafeBytes { raw -> Bool in
            guard let base = raw.baseAddress else { return false }
            var offset = 0
            while offset < raw.count {
                let n = Darwin.send(fd, base.advanced(by: offset), raw.count - offset, 0)
                if n <= 0 { return false }
                offset += n
            }
            return true
        }
    }
}
