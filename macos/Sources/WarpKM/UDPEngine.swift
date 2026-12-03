import Foundation
import Darwin
import Network
import CoreGraphics

struct PeerPathInfo: Identifiable {
    let tag: TransportTag
    var ip: String
    var port: UInt16
    var addr: sockaddr_in
    /// Monotonic receive time (monotonicNowNs), 0 = never seen (COR-41).
    var lastSeenNs: UInt64
    var lastRttMs: Double?
    var screenW: Int
    var screenH: Int
    var osCode: UInt8
    var roleByte: UInt8
    var sessionID: UInt32
    /// HELLO / HELLO_ACK flags byte (WKMProto.helloFlag*): whether the peer takes control now.
    var flags: UInt8 = 0

    var id: UInt8 { tag.rawValue }

    var isAlive: Bool {
        monotonicSecondsSince(lastSeenNs) < 4.0
    }

    var osName: String {
        switch osCode {
        case 1: return "macOS"
        case 2: return "Windows 11"
        case 3: return "Linux"
        case 4: return "Android (Pixel)"
        default: return "Peer"
        }
    }
}

struct USB4Status: Equatable {
    var bridgeUp: Bool = false
    var localIP: String? = nil
    var interfaceName: String = "bridge0"
}

final class UDPEngine {
    private var sockFD: Int32 = -1
    private let ioQueue = DispatchQueue(label: "dev.warpkm.udp", qos: .userInteractive)
    private let recvQueue = DispatchQueue(label: "dev.warpkm.udp.rx", qos: .userInteractive)
    private let benchQueue = DispatchQueue(label: "dev.warpkm.bench", qos: .userInteractive)
    private let stateLock = NSLock()
    private let seqLock = NSLock()

    let sessionID: UInt32 = UInt32.random(in: 1...UInt32.max)
    private var seqCounter: UInt32 = 0
    private var txPacketsCount: Int64 = 0
    private var rxPacketsCount: Int64 = 0
    private var boundPortVal: UInt16 = WKMProto.defaultPort
    /// True only after bind() on boundPortVal succeeded (socketStats, warp_diagnostics).
    private var isBoundVal = false
    /// Why the last start() could not create or bind the socket; nil when bound or never started.
    private var bindErrorVal: String? = nil

    // Discovered / configured endpoints keyed by TransportTag
    private var paths: [TransportTag: PeerPathInfo] = [:]
    private var configuredIPs: [TransportTag: String] = [
        .usb4: "10.99.99.2",
        .lan: "",
        .tailscale: "",
    ]
    private var lastLegionSessionID: UInt32 = 0
    // Monotonic receive times (monotonicNowNs), 0 = never: a wall-clock step must not end or
    // stretch a session (COR-41).
    private var lastLegionRxNs: UInt64 = 0

    // Secondary peer (Android UHID cursor/keyboard client)
    private var pixelEnabled: Bool = true
    private var pixelPaths: [TransportTag: PeerPathInfo] = [:]
    private var pixelConfiguredIPs: [TransportTag: String] = [
        .lan: "",
        .tailscale: "",
    ]
    private var pixelActiveTag: TransportTag? = nil
    private var cachedPixelActiveAddr: sockaddr_in? = nil
    private var lastPixelSessionID: UInt32 = 0
    private var lastPixelRxNs: UInt64 = 0
    private var activeControlTarget: RemoteTarget = .legion

    private var preference: TransportPreference = .auto
    private var localRole: HostRole = .macHost
    private var activeTag: TransportTag? = nil
    private var cachedActiveAddr: sockaddr_in? = nil
    private var running = false

    // Sequence deduplication for redundant 3x Wi-Fi ENTER/LEAVE packets & monotonic MouseRel ordering
    private var lastEnterKey: (UInt32, UInt32) = (0, 0)
    private var lastLeaveLegionKey: (UInt32, UInt32) = (0, 0)
    private var lastLeavePixelKey: (UInt32, UInt32) = (0, 0)
    private var lastClientMouseSeq: UInt32 = 0
    private var lastClientSeqSessionID: UInt32 = 0
    private var hasClientMouseSeq: Bool = false

    // Live RTT probe tracking (benchID=1 for PC, benchID=2 for Pixel)
    private var probeTimer: DispatchSourceTimer?
    private var pendingProbes: [UInt32: (RemoteTarget, TransportTag, UInt64)] = [:]
    private let probeBenchID: UInt32 = 1
    private let pixelProbeBenchID: UInt32 = 2

    // Dedicated benchmark tracking
    private var activeBenchID: UInt32 = 0
    private var benchSentTimes: [UInt32: UInt64] = [:]
    private var benchSamples: [(Double, UInt32)] = []

    // Peer authentication (see WireAuth.swift): WKM1 is accepted only from configured peer addresses
    // and, with a PairingSecret, only when authenticated and not replayed. pairingKey and
    // allowedSourceAddrs are guarded by stateLock; replayGuard and the drop counters belong to the
    // receive loop.
    private var pairingKey: [UInt8]? = nil
    private var pairingSecretRaw: String? = nil
    private var allowedSourceAddrs: Set<in_addr_t> = []
    private let replayGuard = ReplayGuard()
    private var lastDropLog: Date = .distantPast
    private var droppedSinceLog = 0
    // WKM1 whose source is this machine (loopback or one of its own addresses) is dropped, because
    // any local process could have sent it (SEC-3). WARPKM_ALLOW_LOCAL_PEERS=1 lifts this for
    // development. localSourceAddrs is guarded by stateLock and refreshed on start, config and
    // network changes.
    private let allowLocalPeers = ProcessInfo.processInfo.environment["WARPKM_ALLOW_LOCAL_PEERS"]?
        .trimmingCharacters(in: .whitespacesAndNewlines) == "1"
    private var localSourceAddrs: Set<in_addr_t> = []

    // Serial USB-HID bridge FD (Phase 2)
    private var serialFD: Int32 = -1
    private var serialPath: String = ""

    // Callbacks
    var onPathsUpdated: (([TransportTag: PeerPathInfo], TransportTag?) -> Void)?
    var onPixelPathsUpdated: (([TransportTag: PeerPathInfo], TransportTag?) -> Void)?
    var onLeaveReceived: ((RemoteTarget, CrossingEdge, UInt16) -> Void)?
    var onClipboardReceived: ((RemoteTarget, String) -> Void)?
    var onClientEnter: ((CrossingEdge, UInt16) -> Void)?
    var onClientMouseRel: ((Int16, Int16) -> Void)?
    var onClientMouseBtn: ((UInt8, Bool) -> Void)?
    var onClientMouseWheel: ((Int16, Int16, UInt8) -> Void)?
    var onClientKey: ((UInt16, Bool) -> Void)?
    var onClientReleaseAll: (() -> Void)?
    var onRoleSyncReceived: ((HostRole, CrossingEdge) -> Void)?
    var onPeerRestarted: ((RemoteTarget) -> Void)?
    /// The size advertised in HELLO / HELLO_ACK screen_w/screen_h toward a peer: the local display
    /// adjoining the crossing edge toward it (spec/wkm1.md, COR-32). Set by InputController; the
    /// main display is used while it is nil.
    var screenSizeProvider: ((RemoteTarget) -> (UInt16, UInt16))?
    /// The peer we sent ENTER to accepted it (ENTER_ACK).
    var onEnterAcked: ((RemoteTarget) -> Void)?
    /// The peer we sent ENTER to refused it (LEAVE with leaveFlagRejected).
    var onEnterRejected: ((RemoteTarget, CrossingEdge, UInt16) -> Void)?
    /// Whether this Mac would accept an ENTER from the primary peer right now; advertised in the
    /// HELLO / HELLO_ACK flags byte (COR-1). Called from the heartbeat and receive queues.
    var acceptsControlProvider: (() -> Bool)?

    private var pathMonitor: NWPathMonitor?

    func start(port: UInt16 = WKMProto.defaultPort) {
        stateLock.lock()
        if running {
            stateLock.unlock()
            return
        }
        running = true
        stateLock.unlock()

        sockFD = Darwin.socket(AF_INET, SOCK_DGRAM, 0)
        guard sockFD >= 0 else {
            let err = errno
            WarpLog.write("Failed to create UDP socket: errno=\(err)")
            stateLock.lock()
            isBoundVal = false
            bindErrorVal = "The UDP socket could not be created (errno \(err))."
            stateLock.unlock()
            return
        }

        // No SO_REUSEADDR / SO_REUSEPORT: with them a second WarpKM, a Go peer or any other
        // same-user process could bind 48890 alongside this socket and receive an arbitrary share
        // of the unicast WKM1 datagrams. Without them the second bind fails with EADDRINUSE.

        var bufSize: Int32 = 1 << 20
        setsockopt(sockFD, SOL_SOCKET, SO_RCVBUF, &bufSize, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(sockFD, SOL_SOCKET, SO_SNDBUF, &bufSize, socklen_t(MemoryLayout<Int32>.size))

        // DSCP EF (0xB8) / Low-delay for Wi-Fi WMM priority queuing
        var tos: Int32 = 0xB8
        setsockopt(sockFD, IPPROTO_IP, IP_TOS, &tos, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr = in_addr(s_addr: INADDR_ANY)

        let bindRes = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(sockFD, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if bindRes != 0 {
            // Not fatal: sends still work from an ephemeral port and peers' replies reach it, but
            // unsolicited ENTER/LEAVE/HELLO to :port never arrive. Report it instead of claiming
            // to listen (menu bar status, warp_diagnostics).
            let err = errno
            let why = Self.describeBindFailure(port: port, errno: err)
            WarpLog.write("Failed to bind UDP :\(port) errno=\(err): \(why)")
            stateLock.lock(); boundPortVal = port; isBoundVal = false; bindErrorVal = why; stateLock.unlock()
        } else {
            stateLock.lock(); boundPortVal = port; isBoundVal = true; bindErrorVal = nil; stateLock.unlock()
            WarpLog.write(String(format: "UDP listening on 0.0.0.0:%d (session=%08x, DSCP EF, dual-peer)", port, sessionID))
        }
        refreshLocalSourceAddrs()
        if allowLocalPeers {
            WarpLog.write("[auth] WARPKM_ALLOW_LOCAL_PEERS=1: WKM1 from this machine's own addresses is accepted (development only)")
        }

        // Start receive loop on high-priority thread
        recvQueue.async { [weak self] in
            self?.receiveLoop()
        }

        // Start 1s keepalive + RTT probe timer
        let timer = DispatchSource.makeTimerSource(queue: ioQueue)
        timer.schedule(deadline: .now() + 0.2, repeating: 1.0)
        timer.setEventHandler { [weak self] in
            self?.tickHeartbeatAndProbe()
        }
        timer.resume()
        probeTimer = timer

        // Watch macOS network path changes (Wi-Fi bounce, TB4 cable plug/unplug)
        let mon = NWPathMonitor()
        mon.pathUpdateHandler = { [weak self] _ in
            self?.ioQueue.asyncAfter(deadline: .now() + 0.3) {
                self?.refreshLocalSourceAddrs()
                self?.tickHeartbeatAndProbe()
            }
        }
        mon.start(queue: ioQueue)
        pathMonitor = mon
    }

    func stop() {
        stateLock.lock()
        running = false
        isBoundVal = false
        let fd = sockFD
        sockFD = -1
        stateLock.unlock()
        probeTimer?.cancel()
        probeTimer = nil
        pathMonitor?.cancel()
        pathMonitor = nil
        if fd >= 0 {
            Darwin.close(fd)
        }
        closeSerial()
    }

    func updateConfig(
        preference: TransportPreference,
        role: HostRole,
        usb4IP: String,
        lanIP: String,
        tsIP: String,
        serialDevice: String,
        pixelEnabled: Bool = true,
        pixelLanIP: String = "",
        pixelTsIP: String = ""
    ) {
        stateLock.lock()
        self.preference = preference
        self.localRole = role
        self.configuredIPs[.usb4] = usb4IP
        self.configuredIPs[.lan] = lanIP
        self.configuredIPs[.tailscale] = tsIP
        self.pixelEnabled = pixelEnabled
        self.pixelConfiguredIPs[.lan] = pixelLanIP
        self.pixelConfiguredIPs[.tailscale] = pixelTsIP
        var allowed = Set<in_addr_t>()
        var candidates = [usb4IP, lanIP, tsIP]
        if pixelEnabled { candidates += [pixelLanIP, pixelTsIP] }
        for ip in candidates {
            let trimmed = ip.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.isEmpty, let a = makeSockAddr(ip: trimmed, port: WKMProto.defaultPort) {
                allowed.insert(a.sin_addr.s_addr)
            }
        }
        self.allowedSourceAddrs = allowed
        let needSerial = (preference == .usbHID && !serialDevice.isEmpty)
        stateLock.unlock()

        if needSerial {
            openSerial(path: serialDevice)
        } else {
            closeSerial()
        }

        refreshLocalSourceAddrs()
        recomputeActivePath()
        ioQueue.async { [weak self] in
            self?.tickHeartbeatAndProbe()
        }
    }

    /// Applies the PairingSecret from config.json. Empty keeps the unauthenticated version-1 protocol
    /// (still limited to the configured peer addresses); a malformed value disables WKM1 traffic.
    func setPairingSecret(_ secret: String) {
        let raw = secret.trimmingCharacters(in: .whitespacesAndNewlines)
        stateLock.lock()
        if raw == pairingSecretRaw && (pairingKey != nil || raw.isEmpty) {
            stateLock.unlock()
            return
        }
        pairingSecretRaw = raw
        let resolved = WireAuth.keyFromSecret(raw)
        pairingKey = resolved.key
        stateLock.unlock()
        if resolved.malformed {
            WarpLog.write("[auth] PairingSecret must be exactly 64 hexadecimal characters; WKM1 traffic is disabled until it is fixed")
        } else if resolved.key != nil {
            WarpLog.write("[auth] PairingSecret set: WKM1 datagrams are authenticated")
        } else {
            WarpLog.write("[auth] No PairingSecret: WKM1 is accepted from the configured peer addresses without authentication")
        }
    }

    func currentPairingKey() -> [UInt8]? {
        stateLock.lock()
        defer { stateLock.unlock() }
        return pairingKey
    }

    /// This machine's IPv4 interface addresses (network byte order), loopback included.
    static func localIPv4Addresses() -> Set<in_addr_t> {
        var out = Set<in_addr_t>()
        var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else { return out }
        defer { freeifaddrs(ifaddrPtr) }
        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = ptr {
            if let sa = cur.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) {
                let sin = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                out.insert(sin.sin_addr.s_addr)
            }
            ptr = cur.pointee.ifa_next
        }
        return out
    }

    /// True for 127.0.0.0/8 and 0.0.0.0; `s` is in network byte order.
    static func isLoopbackOrUnspecified(_ s: in_addr_t) -> Bool {
        let host = UInt32(bigEndian: s)
        return host == 0 || (host >> 24) == 127
    }

    private func refreshLocalSourceAddrs() {
        let addrs = Self.localIPv4Addresses()
        stateLock.lock()
        localSourceAddrs = addrs
        stateLock.unlock()
    }

    // Logs dropped datagrams at most every 10 s so a flood cannot fill the log. Receive loop only.
    private func noteDrop(_ src: sockaddr_in, reason: String) {
        droppedSinceLog += 1
        let now = Date()
        guard now.timeIntervalSince(lastDropLog) >= 10 else { return }
        WarpLog.write("[auth] dropped WKM1 datagram from \(ipString(from: src)): \(reason) (\(droppedSinceLog) dropped since last report)")
        lastDropLog = now
        droppedSinceLog = 0
    }

    func setActiveControlTarget(_ target: RemoteTarget) {
        stateLock.lock()
        activeControlTarget = target
        stateLock.unlock()
    }

    func isActiveControlTargetWired() -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        if activeControlTarget == .pixel { return false }
        return preference == .usbHID || activeTag == .usb4
    }

    func sendRoleSyncToPeer(peerRole: HostRole, peerEdge: CrossingEdge) {
        var pkt = [UInt8](repeating: 0, count: 22)
        encodeHeader(&pkt, type: WKMProto.msgRoleSync)
        pkt[20] = peerRole.wireByte
        pkt[21] = peerEdge.rawValue
        sendToAllAlive(pkt)
    }

    // MARK: - Input Packet Senders (Hot Path)

    @inline(__always)
    private func nextSeq() -> UInt32 {
        seqLock.lock()
        seqCounter &+= 1
        let v = seqCounter
        seqLock.unlock()
        return v
    }

    @inline(__always)
    private func storeU16LE(_ ptr: UnsafeMutablePointer<UInt8>, _ offset: Int, _ v: UInt16) {
        ptr[offset] = UInt8(v & 0xFF)
        ptr[offset + 1] = UInt8((v >> 8) & 0xFF)
    }

    @inline(__always)
    private func storeU32LE(_ ptr: UnsafeMutablePointer<UInt8>, _ offset: Int, _ v: UInt32) {
        ptr[offset] = UInt8(v & 0xFF)
        ptr[offset + 1] = UInt8((v >> 8) & 0xFF)
        ptr[offset + 2] = UInt8((v >> 16) & 0xFF)
        ptr[offset + 3] = UInt8((v >> 24) & 0xFF)
    }

    @inline(__always)
    private func storeU64LE(_ ptr: UnsafeMutablePointer<UInt8>, _ offset: Int, _ v: UInt64) {
        ptr[offset] = UInt8(v & 0xFF)
        ptr[offset + 1] = UInt8((v >> 8) & 0xFF)
        ptr[offset + 2] = UInt8((v >> 16) & 0xFF)
        ptr[offset + 3] = UInt8((v >> 24) & 0xFF)
        ptr[offset + 4] = UInt8((v >> 32) & 0xFF)
        ptr[offset + 5] = UInt8((v >> 40) & 0xFF)
        ptr[offset + 6] = UInt8((v >> 48) & 0xFF)
        ptr[offset + 7] = UInt8((v >> 56) & 0xFF)
    }

    @inline(__always)
    private func encodeHeaderPtr(_ ptr: UnsafeMutablePointer<UInt8>, type: UInt8, customSeq: UInt32? = nil) {
        storeU16LE(ptr, 0, WKMProto.magic)
        ptr[2] = WKMProto.version
        ptr[3] = type
        storeU32LE(ptr, 4, customSeq ?? nextSeq())
        storeU64LE(ptr, 8, monotonicNowNs())
        storeU32LE(ptr, 16, sessionID)
    }

    @inline(__always)
    private func encodeHeader(_ buf: inout [UInt8], type: UInt8, customSeq: UInt32? = nil) {
        writeU16LE(&buf, 0, WKMProto.magic)
        buf[2] = WKMProto.version
        buf[3] = type
        writeU32LE(&buf, 4, customSeq ?? nextSeq())
        writeU64LE(&buf, 8, monotonicNowNs())
        writeU32LE(&buf, 16, sessionID)
    }

    func sendEnter(target: RemoteTarget? = nil, edge: CrossingEdge, normPos: UInt16) {
        let resolvedTarget: RemoteTarget
        if let t = target {
            resolvedTarget = t
        } else {
            stateLock.lock(); resolvedTarget = activeControlTarget; stateLock.unlock()
        }
        var pkt = [UInt8](repeating: 0, count: 24)
        encodeHeader(&pkt, type: WKMProto.msgEnter)
        pkt[20] = edge.rawValue
        pkt[21] = 0
        writeU16LE(&pkt, 22, normPos)
        // Send 3 copies (0ms, 1ms, 3ms) pinned strictly to resolvedTarget so target switches never misroute retries
        sendToTarget(pkt, target: resolvedTarget)
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(1)) { [weak self] in self?.sendToTarget(pkt, target: resolvedTarget) }
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(3)) { [weak self] in self?.sendToTarget(pkt, target: resolvedTarget) }
    }

    func sendLeave(target: RemoteTarget? = nil, edge: CrossingEdge, normPos: UInt16) {
        let resolvedTarget: RemoteTarget
        if let t = target {
            resolvedTarget = t
        } else {
            stateLock.lock(); resolvedTarget = activeControlTarget; stateLock.unlock()
        }
        var pkt = [UInt8](repeating: 0, count: 24)
        encodeHeader(&pkt, type: WKMProto.msgLeave)
        pkt[20] = edge.rawValue
        pkt[21] = 0
        writeU16LE(&pkt, 22, normPos)
        sendToTarget(pkt, target: resolvedTarget)
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(1)) { [weak self] in self?.sendToTarget(pkt, target: resolvedTarget) }
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(3)) { [weak self] in self?.sendToTarget(pkt, target: resolvedTarget) }
    }

    /// Answers the last ENTER from the primary peer: accepted (COR-1).
    func sendEnterAck() {
        stateLock.lock(); let enterSeq = lastEnterKey.1; stateLock.unlock()
        var pkt = [UInt8](repeating: 0, count: 24)
        encodeHeader(&pkt, type: WKMProto.msgEnterAck)
        writeU32LE(&pkt, 20, enterSeq)
        sendToTarget(pkt, target: .legion)
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(1)) { [weak self] in self?.sendToTarget(pkt, target: .legion) }
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(3)) { [weak self] in self?.sendToTarget(pkt, target: .legion) }
    }

    /// Answers the last ENTER from the primary peer: refused, so the host releases at once (COR-1).
    /// ourEdge is the edge the host's cursor would have entered on, normPos the ENTER's position.
    func sendEnterReject(ourEdge: CrossingEdge, normPos: UInt16) {
        var pkt = [UInt8](repeating: 0, count: 24)
        encodeHeader(&pkt, type: WKMProto.msgLeave)
        pkt[20] = ourEdge.rawValue
        pkt[21] = WKMProto.leaveFlagRejected
        writeU16LE(&pkt, 22, normPos)
        sendToTarget(pkt, target: .legion)
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(1)) { [weak self] in self?.sendToTarget(pkt, target: .legion) }
        ioQueue.asyncAfter(deadline: .now() + .milliseconds(3)) { [weak self] in self?.sendToTarget(pkt, target: .legion) }
    }

    /// Flags byte from the target's current path (or its freshest live path), 0 when unknown.
    private func controlFlagsLocked(target: RemoteTarget) -> UInt8 {
        let table = target == .pixel ? pixelPaths : paths
        let active = target == .pixel ? pixelActiveTag : activeTag
        if let t = active, let p = table[t], p.isAlive { return p.flags }
        return table.values.filter { $0.isAlive }.max(by: { $0.lastSeenNs < $1.lastSeenNs })?.flags ?? 0
    }

    /// Whether the target says it would take an ENTER now (or does not say, as older peers).
    func peerAcceptsControl(target: RemoteTarget = .legion) -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        if target == .legion && preference == .usbHID { return true }
        return WKMProto.peerAcceptsControl(flags: controlFlagsLocked(target: target))
    }

    /// Whether the target answers ENTER with ENTER_ACK or a rejecting LEAVE.
    func peerAcksEnter(target: RemoteTarget = .legion) -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        if target == .legion && preference == .usbHID { return false }
        return WKMProto.peerAcksEnter(flags: controlFlagsLocked(target: target))
    }

    /// After a refused or unanswered ENTER, treat the target as not accepting until its next HELLO
    /// says otherwise, so the host does not cross straight back.
    func markNotAccepting(target: RemoteTarget) {
        stateLock.lock()
        markNotAcceptingLocked(target: target)
        stateLock.unlock()
    }

    private func markNotAcceptingLocked(target: RemoteTarget) {
        if target == .pixel {
            for k in Array(pixelPaths.keys) { pixelPaths[k]?.flags = WKMProto.helloFlagAdvertised }
        } else {
            for k in Array(paths.keys) { paths[k]?.flags = WKMProto.helloFlagAdvertised }
        }
    }

    func socketStats() -> (listening: Bool, port: UInt16, txPackets: Int64, rxPackets: Int64) {
        stateLock.lock()
        defer { stateLock.unlock() }
        return (sockFD >= 0 && running && isBoundVal, boundPortVal, txPacketsCount, rxPacketsCount)
    }

    /// Why UDP :48890 could not be bound at start; nil when it is bound.
    var bindError: String? {
        stateLock.lock()
        defer { stateLock.unlock() }
        return bindErrorVal
    }

    static func describeBindFailure(port: UInt16, errno err: Int32) -> String {
        switch err {
        case EADDRINUSE:
            return "UDP \(port) is already in use by another program (a second WarpKM or a warpkm-peer). Quit it and restart WarpKM."
        case EACCES:
            return "macOS refused UDP \(port) (permission denied)."
        default:
            return "UDP \(port) could not be bound: \(String(cString: strerror(err))) (errno \(err))."
        }
    }

    func sendMouseRel(dx: Int16, dy: Int16, buttons: UInt8 = 0, target: RemoteTarget? = nil) {
        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 26) { buf in
            guard let ptr = buf.baseAddress else { return }
            encodeHeaderPtr(ptr, type: WKMProto.msgMouseRel)
            storeU16LE(ptr, 20, UInt16(bitPattern: dx))
            storeU16LE(ptr, 22, UInt16(bitPattern: dy))
            ptr[24] = buttons
            ptr[25] = 0
            sendToTargetUnsafe(ptr, count: 26, targetOverride: target)
        }
    }

    func sendMouseBtn(button: UInt8, down: Bool, target: RemoteTarget? = nil) {
        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 22) { buf in
            guard let ptr = buf.baseAddress else { return }
            encodeHeaderPtr(ptr, type: WKMProto.msgMouseBtn)
            ptr[20] = button
            ptr[21] = down ? 1 : 0
            sendToTargetUnsafe(ptr, count: 22, targetOverride: target)
        }
    }

    func sendMouseWheel(dx: Int16, dy: Int16, isContinuous: Bool, target: RemoteTarget? = nil) {
        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 25) { buf in
            guard let ptr = buf.baseAddress else { return }
            encodeHeaderPtr(ptr, type: WKMProto.msgMouseWheel)
            storeU16LE(ptr, 20, UInt16(bitPattern: dx))
            storeU16LE(ptr, 22, UInt16(bitPattern: dy))
            ptr[24] = isContinuous ? 1 : 0
            sendToTargetUnsafe(ptr, count: 25, targetOverride: target)
        }
    }

    func sendKey(hidUsage: UInt16, down: Bool, mods: UInt8 = 0, target: RemoteTarget? = nil) {
        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 24) { buf in
            guard let ptr = buf.baseAddress else { return }
            encodeHeaderPtr(ptr, type: WKMProto.msgKey)
            storeU16LE(ptr, 20, hidUsage)
            ptr[22] = down ? 1 : 0
            ptr[23] = mods
            sendToTargetUnsafe(ptr, count: 24, targetOverride: target)
        }
    }

    func sendClipboardToIP(_ ip: String, port: UInt16 = WKMProto.defaultPort, text: String) {
        guard !ip.isEmpty, !text.isEmpty else { return }
        let utf8 = UDPEngine.utf8PrefixSafe(text, maxBytes: UDPEngine.maxClipboardBytes)
        guard !utf8.isEmpty, let addr = makeSockAddr(ip: ip, port: port) else { return }
        var pkt = [UInt8](repeating: 0, count: WKMProto.headerSize + utf8.count)
        encodeHeader(&pkt, type: WKMProto.msgClipboardText)
        for i in 0..<utf8.count { pkt[WKMProto.headerSize + i] = utf8[i] }
        rawSend(pkt, to: addr)
    }

    struct RouteProbeResult {
        let ip: String
        let port: UInt16
        let reachable: Bool
        let sent: Int
        let received: Int
        let minMs: Double?
        let p50Ms: Double?
        let maxMs: Double?
        let peerProcUs: Double?
        let lossPct: Double
    }

    static func probeUdpRoute(ip: String, port: UInt16 = WKMProto.defaultPort, samples: Int = 3, timeoutMs: Int = 400, key: [UInt8]? = nil) -> RouteProbeResult {
        let trimmed = ip.trimmingCharacters(in: .whitespacesAndNewlines)
        let nSamples = max(1, min(10, samples))
        let toMs = max(100, min(2000, timeoutMs))
        guard !trimmed.isEmpty else {
            return RouteProbeResult(ip: "", port: port, reachable: false, sent: 0, received: 0, minMs: nil, p50Ms: nil, maxMs: nil, peerProcUs: nil, lossPct: 100.0)
        }
        var dst = sockaddr_in()
        dst.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        dst.sin_family = sa_family_t(AF_INET)
        dst.sin_port = port.bigEndian
        guard inet_pton(AF_INET, trimmed, &dst.sin_addr) == 1 else {
            return RouteProbeResult(ip: trimmed, port: port, reachable: false, sent: 0, received: 0, minMs: nil, p50Ms: nil, maxMs: nil, peerProcUs: nil, lossPct: 100.0)
        }

        let fd = Darwin.socket(AF_INET, SOCK_DGRAM, 0)
        guard fd >= 0 else {
            return RouteProbeResult(ip: trimmed, port: port, reachable: false, sent: 0, received: 0, minMs: nil, p50Ms: nil, maxMs: nil, peerProcUs: nil, lossPct: 100.0)
        }
        defer { Darwin.close(fd) }

        var tv = timeval(tv_sec: toMs / 1000, tv_usec: __darwin_suseconds_t((toMs % 1000) * 1000))
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        let sid = UInt32.random(in: 1...UInt32.max)
        let benchID: UInt32 = 0x50524F42
        var rtts: [Double] = []
        var procs: [Double] = []
        var pkt = [UInt8](repeating: 0, count: 32)
        var rx = [UInt8](repeating: 0, count: 128)

        for i in 1...UInt32(nSamples) {
            let t0 = monotonicNowNs()
            writeU16LE(&pkt, 0, WKMProto.magic)
            pkt[2] = WKMProto.version
            pkt[3] = WKMProto.msgPing
            writeU32LE(&pkt, 4, i)
            writeU64LE(&pkt, 8, t0)
            writeU32LE(&pkt, 16, sid)
            writeU32LE(&pkt, 20, benchID)
            writeU64LE(&pkt, 24, t0)

            var dstCopy = dst
            let wire = WireAuth.seal(pkt, key: key)
            wire.withUnsafeBytes { raw in
                guard let base = raw.baseAddress else { return }
                withUnsafePointer(to: &dstCopy) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                        _ = Darwin.sendto(fd, base, wire.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
            }

            let received = rx.withUnsafeMutableBytes { raw -> Int in
                guard let base = raw.baseAddress else { return -1 }
                return Darwin.recv(fd, base, 128, 0)
            }
            let t1 = monotonicNowNs()
            var nr = -1
            if received > 0 {
                let opened = rx.withUnsafeMutableBufferPointer { bp -> WireAuth.OpenResult in
                    guard let p = bp.baseAddress else { return .truncated }
                    return WireAuth.open(p, count: received, key: key, nowMs: WireAuth.nowMs())
                }
                if case .ok(let plainLength) = opened { nr = plainLength }
            }
            if nr >= 36 {
                rx.withUnsafeBufferPointer { bp in
                    guard let p = bp.baseAddress else { return }
                    if readU16LE(p, 0) == WKMProto.magic && p[2] == WKMProto.version && p[3] == WKMProto.msgPong {
                        let sentNs = readU64LE(p, 24)
                        let procUs = readU32LE(p, 32)
                        let delta = t1 >= sentNs ? (t1 - sentNs) : (t1 - t0)
                        let ms = max(0.01, Double(delta) / 1_000_000.0)
                        rtts.append((ms * 1000.0).rounded() / 1000.0)
                        procs.append(Double(procUs))
                    }
                }
            }
        }

        guard !rtts.isEmpty else {
            return RouteProbeResult(ip: trimmed, port: port, reachable: false, sent: nSamples, received: 0, minMs: nil, p50Ms: nil, maxMs: nil, peerProcUs: nil, lossPct: 100.0)
        }
        rtts.sort()
        let p50 = rtts[rtts.count / 2]
        let avgProc = procs.isEmpty ? 0.0 : ((procs.reduce(0, +) / Double(procs.count)) * 10.0).rounded() / 10.0
        let loss = ((Double(nSamples - rtts.count) / Double(nSamples)) * 1000.0).rounded() / 10.0
        return RouteProbeResult(ip: trimmed, port: port, reachable: true, sent: nSamples, received: rtts.count, minMs: rtts.first, p50Ms: p50, maxMs: rtts.last, peerProcUs: avgProc, lossPct: loss)
    }

    func sendReleaseAll(target: RemoteTarget? = nil) {
        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 20) { buf in
            guard let ptr = buf.baseAddress else { return }
            encodeHeaderPtr(ptr, type: WKMProto.msgReleaseAll)
            sendToTargetUnsafe(ptr, count: 20, targetOverride: target)
        }
    }

    /// Longest UTF-8 prefix of `text` within `maxBytes` that does not split a character (spec/wkm1.md).
    static func utf8PrefixSafe(_ text: String, maxBytes: Int) -> [UInt8] {
        let bytes = Array(text.utf8)
        if bytes.count <= maxBytes { return bytes }
        var end = maxBytes
        while end > 0 && (bytes[end] & 0xC0) == 0x80 {
            end -= 1
        }
        return Array(bytes[0..<end])
    }

    static let maxClipboardBytes = 1350

    private func firstNonEmpty(_ candidates: String?...) -> String? {
        for c in candidates {
            if let s = c, !s.isEmpty { return s }
        }
        return nil
    }

    func sendClipboardText(_ text: String, target: RemoteTarget? = nil) {
        guard !text.isEmpty else { return }
        let utf8 = UDPEngine.utf8PrefixSafe(text, maxBytes: UDPEngine.maxClipboardBytes)
        guard !utf8.isEmpty else { return }
        var pkt = [UInt8](repeating: 0, count: WKMProto.headerSize + utf8.count)
        encodeHeader(&pkt, type: WKMProto.msgClipboardText)
        for i in 0..<utf8.count {
            pkt[WKMProto.headerSize + i] = utf8[i]
        }
        if let t = target {
            sendToTarget(pkt, target: t)
        } else {
            sendActive(pkt)
        }
    }

    private func sendToTarget(_ pkt: [UInt8], target: RemoteTarget) {
        pkt.withUnsafeBufferPointer { bp in
            guard let base = bp.baseAddress else { return }
            sendToTargetUnsafe(base, count: bp.count, targetOverride: target)
        }
    }

    private func sendActive(_ pkt: [UInt8]) {
        pkt.withUnsafeBufferPointer { bp in
            guard let base = bp.baseAddress else { return }
            sendToTargetUnsafe(base, count: bp.count, targetOverride: nil)
        }
    }

    @inline(__always)
    private func sendActiveUnsafe(_ base: UnsafePointer<UInt8>, count: Int) {
        sendToTargetUnsafe(base, count: count, targetOverride: nil)
    }

    @inline(__always)
    private func sendToTargetUnsafe(_ base: UnsafePointer<UInt8>, count: Int, targetOverride: RemoteTarget?) {
        stateLock.lock()
        let fd = sockFD
        let pref = preference
        let sfd = serialFD
        let target = targetOverride ?? activeControlTarget
        let activeAddr: sockaddr_in?
        var fallbackIP: String? = nil
        if target == .pixel {
            activeAddr = cachedPixelActiveAddr
            if activeAddr == nil {
                fallbackIP = firstNonEmpty(pixelConfiguredIPs[.lan], pixelConfiguredIPs[.tailscale])
            }
        } else {
            activeAddr = cachedActiveAddr
            if activeAddr == nil && pref != .usbHID {
                switch pref {
                case .usb4: fallbackIP = firstNonEmpty(configuredIPs[.usb4])
                case .lan: fallbackIP = firstNonEmpty(configuredIPs[.lan])
                case .tailscale: fallbackIP = firstNonEmpty(configuredIPs[.tailscale])
                case .auto: fallbackIP = firstNonEmpty(configuredIPs[.lan], configuredIPs[.tailscale], configuredIPs[.usb4])
                case .usbHID: break
                }
            }
        }
        stateLock.unlock()

        if target == .legion && pref == .usbHID && sfd >= 0 {
            writeSerialFramedUnsafe(fd: sfd, base: base, count: count)
            return
        }

        if let addr = activeAddr {
            rawSendUnsafe(base, count: count, fd: fd, to: addr)
        } else if let ip = fallbackIP, let addr = makeSockAddr(ip: ip, port: WKMProto.defaultPort) {
            rawSendUnsafe(base, count: count, fd: fd, to: addr)
        }
    }

    private func sendToAllAlive(_ pkt: [UInt8]) {
        stateLock.lock()
        let fd = sockFD
        var addrs = paths.values.filter { $0.isAlive }.map { $0.addr }
        if addrs.isEmpty {
            for ip in configuredIPs.values where !ip.isEmpty {
                if let a = makeSockAddr(ip: ip, port: WKMProto.defaultPort) {
                    addrs.append(a)
                }
            }
        }
        stateLock.unlock()
        pkt.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return }
            for a in addrs {
                rawSendUnsafe(base, count: pkt.count, fd: fd, to: a)
            }
        }
    }

    @inline(__always)
    private func rawSend(_ pkt: [UInt8], to addr: sockaddr_in) {
        stateLock.lock()
        let fd = sockFD
        stateLock.unlock()
        pkt.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return }
            rawSendUnsafe(base, count: pkt.count, fd: fd, to: addr)
        }
    }

    // Every datagram leaves through here: authenticated when a PairingSecret is set.
    @inline(__always)
    private func rawSendUnsafe(_ base: UnsafeRawPointer, count: Int, fd: Int32, to addr: sockaddr_in) {
        guard fd >= 0 else { return }
        stateLock.lock(); let key = pairingKey; stateLock.unlock()
        var dst = addr
        withUnsafePointer(to: &dst) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                if let key = key, count >= WKMProto.headerSize {
                    let sealed = WireAuth.seal(base, count: count, key: key, nowMs: WireAuth.nowMs())
                    sealed.withUnsafeBytes { raw in
                        _ = Darwin.sendto(fd, raw.baseAddress, sealed.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                } else {
                    _ = Darwin.sendto(fd, base, count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
        stateLock.lock(); txPacketsCount &+= 1; stateLock.unlock()
    }

    // MARK: - Heartbeat, Discovery & Live RTT Probes

    private func advertisedScreenSize(for target: RemoteTarget) -> (UInt16, UInt16) {
        if let provider = screenSizeProvider { return provider(target) }
        let main = CGMainDisplayID()
        return (UInt16(clamping: CGDisplayPixelsWide(main)), UInt16(clamping: CGDisplayPixelsHigh(main)))
    }

    func tickHeartbeatAndProbe() {
        let (screenW, screenH) = advertisedScreenSize(for: .legion)
        let (pixelScreenW, pixelScreenH) = advertisedScreenSize(for: .pixel)

        stateLock.lock()
        let fd = sockFD
        let role = localRole
        let currentPaths = paths
        let cfg = configuredIPs
        let pxEnabled = pixelEnabled
        let currentPixelPaths = pixelPaths
        let pxCfg = pixelConfiguredIPs
        stateLock.unlock()
        let legionFlags = primaryHelloFlags()

        // 1. Send HELLO to configured PC & Pixel IPs
        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 32) { buf in
            guard let ptr = buf.baseAddress else { return }
            for (tag, ip) in cfg {
                guard !ip.isEmpty, let addr = makeSockAddr(ip: ip, port: WKMProto.defaultPort) else { continue }
                buf.initialize(repeating: 0)
                encodeHeaderPtr(ptr, type: WKMProto.msgHello)
                ptr[20] = role.wireByte
                ptr[21] = tag.rawValue
                storeU16LE(ptr, 22, screenW)
                storeU16LE(ptr, 24, screenH)
                ptr[26] = 1 // macOS
                ptr[27] = legionFlags
                rawSendUnsafe(ptr, count: 32, fd: fd, to: addr)
            }
            if pxEnabled {
                for (tag, ip) in pxCfg {
                    guard !ip.isEmpty, let addr = makeSockAddr(ip: ip, port: WKMProto.defaultPort) else { continue }
                    buf.initialize(repeating: 0)
                    encodeHeaderPtr(ptr, type: WKMProto.msgHello)
                    ptr[20] = HostRole.macHost.wireByte
                    ptr[21] = tag.rawValue
                    storeU16LE(ptr, 22, pixelScreenW)
                    storeU16LE(ptr, 24, pixelScreenH)
                    ptr[26] = 1 // macOS
                    ptr[27] = WKMProto.helloFlagAdvertised // never takes control from the Android peer
                    rawSendUnsafe(ptr, count: 32, fd: fd, to: addr)
                }
            }

            // 2. Send a lightweight PING to every alive PC path
            for (tag, info) in currentPaths where info.isAlive {
                let seq = nextSeq()
                let now = monotonicNowNs()
                encodeHeaderPtr(ptr, type: WKMProto.msgPing, customSeq: seq)
                storeU32LE(ptr, 20, probeBenchID) // benchID=1 reserved for PC RTT probe
                storeU64LE(ptr, 24, now)

                stateLock.lock()
                pendingProbes[seq] = (.legion, tag, now)
                if pendingProbes.count > 96 {
                    pendingProbes.removeAll()
                }
                stateLock.unlock()

                rawSendUnsafe(ptr, count: 32, fd: fd, to: info.addr)
            }

            // 3. Send a lightweight PING to every alive Pixel path
            if pxEnabled {
                for (tag, info) in currentPixelPaths where info.isAlive {
                    let seq = nextSeq()
                    let now = monotonicNowNs()
                    encodeHeaderPtr(ptr, type: WKMProto.msgPing, customSeq: seq)
                    storeU32LE(ptr, 20, pixelProbeBenchID) // benchID=2 reserved for Pixel RTT probe
                    storeU64LE(ptr, 24, now)

                    stateLock.lock()
                    pendingProbes[seq] = (.pixel, tag, now)
                    if pendingProbes.count > 96 {
                        pendingProbes.removeAll()
                    }
                    stateLock.unlock()

                    rawSendUnsafe(ptr, count: 32, fd: fd, to: info.addr)
                }
            }
        }

        recomputeActivePath()
    }

    /// Flags byte for HELLO / HELLO_ACK sent to the primary peer. 0 (not advertised, as before
    /// COR-1) when no input controller is attached.
    private func primaryHelloFlags() -> UInt8 {
        guard let provider = acceptsControlProvider else { return 0 }
        return WKMProto.helloFlags(acceptsControl: provider())
    }

    func activePathSnapshot() -> (paths: [TransportTag: PeerPathInfo], active: TransportTag?) {
        stateLock.lock()
        defer { stateLock.unlock() }
        return (paths, activeTag)
    }

    func pixelPathSnapshot() -> (paths: [TransportTag: PeerPathInfo], active: TransportTag?) {
        stateLock.lock()
        defer { stateLock.unlock() }
        return (pixelPaths, pixelActiveTag)
    }

    func isPeerAlive(target: RemoteTarget = .legion) -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        if target == .pixel {
            guard pixelEnabled else { return false }
            if let t = pixelActiveTag, let p = pixelPaths[t], p.isAlive {
                return true
            }
            return pixelPaths.values.contains(where: { $0.isAlive })
        }
        if preference == .usbHID { return serialFD >= 0 }
        if let t = activeTag, let p = paths[t], p.isAlive {
            return true
        }
        return preference == .auto && paths.values.contains(where: { $0.isAlive })
    }

    func timeSinceLastPeerRx(target: RemoteTarget = .legion) -> TimeInterval {
        stateLock.lock()
        defer { stateLock.unlock() }
        if target == .pixel {
            return monotonicSecondsSince(lastPixelRxNs)
        }
        if preference == .usbHID && serialFD >= 0 {
            return 0
        }
        return monotonicSecondsSince(lastLegionRxNs)
    }

    /// Seconds since any packet from the primary peer, over any route and regardless of the
    /// transport preference: the client-side heartbeat (COR-10).
    func timeSinceLastPrimaryPacket() -> TimeInterval {
        stateLock.lock()
        defer { stateLock.unlock() }
        return monotonicSecondsSince(lastLegionRxNs)
    }

    private func recomputeActivePath() {
        stateLock.lock()
        let pref = preference
        var chosen: TransportTag? = nil
        switch pref {
        case .auto:
            for candidate in [TransportTag.usb4, .lan, .tailscale] {
                if let p = paths[candidate], p.isAlive {
                    chosen = candidate
                    break
                }
            }
        case .usb4:
            if let p = paths[.usb4], p.isAlive { chosen = .usb4 }
        case .lan:
            if let p = paths[.lan], p.isAlive { chosen = .lan }
        case .tailscale:
            if let p = paths[.tailscale], p.isAlive { chosen = .tailscale }
        case .usbHID:
            chosen = serialFD >= 0 ? .usbHID : nil
        }
        activeTag = chosen
        cachedActiveAddr = chosen.flatMap { paths[$0]?.addr }
        let snapPaths = paths

        var pxChosen: TransportTag? = nil
        if pixelEnabled {
            for candidate in [TransportTag.lan, .tailscale] {
                if let p = pixelPaths[candidate], p.isAlive {
                    pxChosen = candidate
                    break
                }
            }
        }
        pixelActiveTag = pxChosen
        cachedPixelActiveAddr = pxChosen.flatMap { pixelPaths[$0]?.addr }
        let snapPixelPaths = pixelPaths
        stateLock.unlock()

        onPathsUpdated?(snapPaths, chosen)
        onPixelPathsUpdated?(snapPixelPaths, pxChosen)
    }

    // MARK: - Receive Loop

    private func isPixelSenderLocked(srcAddr: sockaddr_in) -> Bool {
        let saddr = srcAddr.sin_addr.s_addr
        for p in pixelPaths.values where p.addr.sin_addr.s_addr == saddr {
            return true
        }
        for p in paths.values where p.addr.sin_addr.s_addr == saddr {
            return false
        }
        let ip = ipString(from: srcAddr)
        return !ip.isEmpty && (ip == pixelConfiguredIPs[.lan] || ip == pixelConfiguredIPs[.tailscale])
    }

    private func receiveLoop() {
        var buf = [UInt8](repeating: 0, count: 2048)
        var srcAddr = sockaddr_in()
        var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)

        while true {
            stateLock.lock()
            let stillRunning = running
            let fd = sockFD
            stateLock.unlock()
            if !stillRunning || fd < 0 { break }

            srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            var n = buf.withUnsafeMutableBytes { rawBuf -> Int in
                guard let base = rawBuf.baseAddress else { return -1 }
                return withUnsafeMutablePointer(to: &srcAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                        Darwin.recvfrom(fd, base, rawBuf.count, 0, sa, &srcLen)
                    }
                }
            }

            if n < WKMProto.headerSize { continue }
            let recvNs = monotonicNowNs()
            let senderAddr = srcAddr

            // Gate: configured peer address that is not this machine, then PairingSecret
            // authentication, then replay check.
            let srcS = senderAddr.sin_addr.s_addr
            stateLock.lock()
            let allowedSource = allowedSourceAddrs.contains(srcS)
            let localSource = !allowLocalPeers && (Self.isLoopbackOrUnspecified(srcS) || localSourceAddrs.contains(srcS))
            let key = pairingKey
            stateLock.unlock()
            if !allowedSource {
                noteDrop(senderAddr, reason: "source address is not a configured peer")
                continue
            }
            if localSource {
                noteDrop(senderAddr, reason: "source is this machine (loopback or a local address)")
                continue
            }
            let nowMs = WireAuth.nowMs()
            let received = n
            let opened = buf.withUnsafeMutableBufferPointer { bp -> WireAuth.OpenResult in
                guard let p = bp.baseAddress else { return .truncated }
                return WireAuth.open(p, count: received, key: key, nowMs: nowMs)
            }
            guard case .ok(let plainLength) = opened else {
                noteDrop(senderAddr, reason: WireAuth.describe(opened))
                continue
            }
            n = plainLength
            if key != nil {
                let session = UInt32(buf[16]) | (UInt32(buf[17]) << 8) | (UInt32(buf[18]) << 16) | (UInt32(buf[19]) << 24)
                // Every peer shares one key, so an authenticated datagram this engine sent could be
                // reflected back to it from a peer's address (e.g. its own ROLE_SYNC). Its session ID gives it away.
                if session == sessionID {
                    noteDrop(senderAddr, reason: "datagram carries this engine's own session (reflected)")
                    continue
                }
                // PONG echoes the PING's sequence number, so it is not part of the sender's sequence space.
                if buf[3] != WKMProto.msgPong {
                    let seqNo = UInt32(buf[4]) | (UInt32(buf[5]) << 8) | (UInt32(buf[6]) << 16) | (UInt32(buf[7]) << 24)
                    if !replayGuard.accept(session: session, seq: seqNo, nowMs: nowMs) { continue }
                }
            }
            let authenticated = key != nil

            buf.withUnsafeBufferPointer { bp in
                guard let ptr = bp.baseAddress else { return }
                let magic = readU16LE(ptr, 0)
                let ver = ptr[2]
                if magic != WKMProto.magic || ver != WKMProto.version { return }
                self.stateLock.lock(); self.rxPacketsCount &+= 1; self.stateLock.unlock()

                let msgType = ptr[3]
                let seq = readU32LE(ptr, 4)
                let peerSession = readU32LE(ptr, 16)

                // Fast path: PONG (bench or live RTT probe)
                if msgType == WKMProto.msgPong && n >= 36 {
                    let benchID = readU32LE(ptr, 20)
                    let clientSendNs = readU64LE(ptr, 24)
                    let peerProcUs = readU32LE(ptr, 32)
                    let rttMs = Double(recvNs &- clientSendNs) / 1_000_000.0
                    let now = monotonicNowNs()

                    if benchID == self.probeBenchID || benchID == self.pixelProbeBenchID {
                        self.stateLock.lock()
                        if let (target, tag, _) = self.pendingProbes.removeValue(forKey: seq) {
                            if target == .pixel {
                                self.lastPixelRxNs = now
                                if var info = self.pixelPaths[tag] {
                                    info.lastRttMs = rttMs
                                    info.lastSeenNs = now
                                    self.pixelPaths[tag] = info
                                }
                            } else {
                                self.lastLegionRxNs = now
                                if var info = self.paths[tag] {
                                    info.lastRttMs = rttMs
                                    info.lastSeenNs = now
                                    self.paths[tag] = info
                                }
                            }
                        }
                        self.stateLock.unlock()
                    } else {
                        self.stateLock.lock()
                        if self.isPixelSenderLocked(srcAddr: senderAddr) {
                            self.lastPixelRxNs = now
                        } else {
                            self.lastLegionRxNs = now
                        }
                        if benchID == self.activeBenchID, self.benchSentTimes.removeValue(forKey: seq) != nil {
                            self.benchSamples.append((rttMs, peerProcUs))
                        }
                        self.stateLock.unlock()
                    }
                    return
                }

                // Fast path: PING -> instant PONG
                if msgType == WKMProto.msgPing && n >= 32 {
                    let benchID = readU32LE(ptr, 20)
                    let sendNs = readU64LE(ptr, 24)
                    withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 36) { rbuf in
                        guard let rptr = rbuf.baseAddress else { return }
                        self.encodeHeaderPtr(rptr, type: WKMProto.msgPong, customSeq: seq)
                        self.storeU32LE(rptr, 20, benchID)
                        self.storeU64LE(rptr, 24, sendNs)
                        self.storeU32LE(rptr, 32, UInt32((monotonicNowNs() &- recvNs) / 1000))
                        self.rawSendUnsafe(rptr, count: 36, fd: fd, to: senderAddr)
                    }
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.lastPixelRxNs = now
                    } else {
                        self.lastLegionRxNs = now
                    }
                    self.stateLock.unlock()
                    return
                }

                switch msgType {
                case WKMProto.msgHello, WKMProto.msgHelloAck:
                    guard n >= 32 else { return }
                    let srcIP = ipString(from: senderAddr)
                    let srcPort = UInt16(bigEndian: senderAddr.sin_port)
                    let peerRole = ptr[20]
                    let wireTag = ptr[21]
                    let w = Int(readU16LE(ptr, 22))
                    let h = Int(readU16LE(ptr, 24))
                    let osCode = ptr[26]
                    let peerFlags = ptr[27]
                    let now = monotonicNowNs()

                    var restartedTarget: RemoteTarget? = nil
                    self.stateLock.lock()
                    // The sender's role in the mesh and the path's transport come from which configured
                    // address it matched; the OS and tag bytes in a HELLO are sender-controlled.
                    guard let route = self.classifyConfiguredSourceLocked(ip: srcIP) else {
                        self.stateLock.unlock()
                        WarpLog.write("[auth] ignoring HELLO from \(srcIP) (wire tag \(wireTag)): address matches no configured route")
                        return
                    }
                    let isPixel = route.isPixel
                    let tag = route.tag
                    if isPixel {
                        if self.lastPixelSessionID != 0 && peerSession != 0 && self.lastPixelSessionID != peerSession {
                            restartedTarget = .pixel
                        }
                        if peerSession != 0 { self.lastPixelSessionID = peerSession }
                        self.lastPixelRxNs = now
                        let existingRtt = self.pixelPaths[tag]?.lastRttMs
                        self.pixelPaths[tag] = PeerPathInfo(
                            tag: tag,
                            ip: srcIP,
                            port: srcPort,
                            addr: senderAddr,
                            lastSeenNs: now,
                            lastRttMs: existingRtt,
                            screenW: w,
                            screenH: h,
                            osCode: osCode,
                            roleByte: peerRole,
                            sessionID: peerSession,
                            flags: peerFlags
                        )
                    } else {
                        if self.lastLegionSessionID != 0 && peerSession != 0 && self.lastLegionSessionID != peerSession {
                            restartedTarget = .legion
                            self.hasClientMouseSeq = false
                            self.lastClientSeqSessionID = 0
                        }
                        if peerSession != 0 { self.lastLegionSessionID = peerSession }
                        self.lastLegionRxNs = now
                        let existingRtt = self.paths[tag]?.lastRttMs
                        self.paths[tag] = PeerPathInfo(
                            tag: tag,
                            ip: srcIP,
                            port: srcPort,
                            addr: senderAddr,
                            lastSeenNs: now,
                            lastRttMs: existingRtt,
                            screenW: w,
                            screenH: h,
                            osCode: osCode,
                            roleByte: peerRole,
                            sessionID: peerSession,
                            flags: peerFlags
                        )
                    }
                    let myRole = self.localRole
                    self.stateLock.unlock()

                    if let rt = restartedTarget {
                        WarpLog.write("\(rt.label) peer restarted (session=\(String(format: "%08x", peerSession))) — releasing active state")
                        self.onPeerRestarted?(rt)
                    }

                    if msgType == WKMProto.msgHello {
                        let (sw, sh) = self.advertisedScreenSize(for: isPixel ? .pixel : .legion)
                        let ackFlags = isPixel ? WKMProto.helloFlagAdvertised : self.primaryHelloFlags()
                        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 32) { abuf in
                            guard let aptr = abuf.baseAddress else { return }
                            abuf.initialize(repeating: 0)
                            self.encodeHeaderPtr(aptr, type: WKMProto.msgHelloAck)
                            aptr[20] = isPixel ? HostRole.macHost.wireByte : myRole.wireByte
                            aptr[21] = tag.rawValue
                            self.storeU16LE(aptr, 22, sw)
                            self.storeU16LE(aptr, 24, sh)
                            aptr[26] = 1
                            aptr[27] = ackFlags
                            self.rawSendUnsafe(aptr, count: 32, fd: fd, to: senderAddr)
                        }
                    }
                    self.recomputeActivePath()

                case WKMProto.msgLeave:
                    guard n >= 24 else { return }
                    guard let edge = CrossingEdge(rawValue: ptr[20]) else {
                        self.noteDrop(senderAddr, reason: "LEAVE ignored: invalid edge \(ptr[20])")
                        return
                    }
                    let norm = readU16LE(ptr, 22)
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    let fromPixel = self.isPixelSenderLocked(srcAddr: senderAddr)
                    let fromTarget: RemoteTarget = fromPixel ? .pixel : .legion
                    if fromPixel {
                        self.lastPixelRxNs = now
                    } else {
                        self.lastLegionRxNs = now
                    }
                    let key = (peerSession, seq)
                    let isDup: Bool
                    if fromTarget == .pixel {
                        isDup = (self.lastLeavePixelKey.0 == key.0 && self.lastLeavePixelKey.1 == key.1)
                        if !isDup { self.lastLeavePixelKey = key }
                    } else {
                        isDup = (self.lastLeaveLegionKey.0 == key.0 && self.lastLeaveLegionKey.1 == key.1)
                        if !isDup { self.lastLeaveLegionKey = key }
                    }
                    let rejected = (ptr[21] & WKMProto.leaveFlagRejected) != 0
                    if rejected && !isDup {
                        self.markNotAcceptingLocked(target: fromTarget)
                    }
                    self.stateLock.unlock()
                    if !isDup {
                        if rejected {
                            WarpLog.write("[host] \(fromTarget.label) refused ENTER (not accepting control)")
                            self.onEnterRejected?(fromTarget, edge, norm)
                        } else {
                            self.onLeaveReceived?(fromTarget, edge, norm)
                        }
                    }

                case WKMProto.msgEnterAck:
                    guard n >= 24 else { return }
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    let fromPixel = self.isPixelSenderLocked(srcAddr: senderAddr)
                    if fromPixel {
                        self.lastPixelRxNs = now
                    } else {
                        self.lastLegionRxNs = now
                    }
                    self.stateLock.unlock()
                    self.onEnterAcked?(fromPixel ? .pixel : .legion)

                case WKMProto.msgClipboardText:
                    if n > WKMProto.headerSize {
                        let now = monotonicNowNs()
                        self.stateLock.lock()
                        let fromPixel = self.isPixelSenderLocked(srcAddr: senderAddr)
                        if fromPixel {
                            self.lastPixelRxNs = now
                        } else {
                            self.lastLegionRxNs = now
                        }
                        self.stateLock.unlock()
                        let data = Data(bytes: ptr.advanced(by: WKMProto.headerSize), count: n - WKMProto.headerSize)
                        if let str = String(data: data, encoding: .utf8) {
                            self.onClipboardReceived?(fromPixel ? .pixel : .legion, str)
                        }
                    }

                case WKMProto.msgEnter:
                    guard n >= 24 else { return }
                    guard let edge = CrossingEdge(rawValue: ptr[20]) else {
                        self.noteDrop(senderAddr, reason: "ENTER ignored: invalid edge \(ptr[20])")
                        return
                    }
                    let norm = readU16LE(ptr, 22)
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.stateLock.unlock()
                        return
                    }
                    self.lastLegionRxNs = now
                    let dupEnter = (self.lastEnterKey.0 == peerSession && self.lastEnterKey.1 == seq)
                    if !dupEnter {
                        self.lastEnterKey = (peerSession, seq)
                        self.hasClientMouseSeq = false
                        self.lastClientSeqSessionID = peerSession
                    }
                    self.stateLock.unlock()
                    if !dupEnter {
                        WarpLog.write("[client] ENTER from \(ipString(from: senderAddr)) session=\(String(format: "%08x", peerSession)) edge=\(edge.rawValue)")
                        self.onClientEnter?(edge, norm)
                    }

                case WKMProto.msgMouseRel:
                    guard n >= 26 else { return }
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.stateLock.unlock()
                        return
                    }
                    if self.hasClientMouseSeq && self.lastClientSeqSessionID == peerSession {
                        let diff = Int32(bitPattern: seq &- self.lastClientMouseSeq)
                        if diff <= 0 && diff > -10_000 {
                            self.stateLock.unlock()
                            return
                        }
                    }
                    self.lastClientMouseSeq = seq
                    self.lastClientSeqSessionID = peerSession
                    self.hasClientMouseSeq = true
                    self.lastLegionRxNs = now
                    self.stateLock.unlock()
                    let dx = Int16(bitPattern: readU16LE(ptr, 20))
                    let dy = Int16(bitPattern: readU16LE(ptr, 22))
                    self.onClientMouseRel?(dx, dy)

                case WKMProto.msgMouseBtn:
                    guard n >= 22 else { return }
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.stateLock.unlock()
                        return
                    }
                    self.lastLegionRxNs = now
                    self.stateLock.unlock()
                    self.onClientMouseBtn?(ptr[20], ptr[21] != 0)

                case WKMProto.msgMouseWheel:
                    guard n >= 25 else { return }
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.stateLock.unlock()
                        return
                    }
                    self.lastLegionRxNs = now
                    self.stateLock.unlock()
                    let dx = Int16(bitPattern: readU16LE(ptr, 20))
                    let dy = Int16(bitPattern: readU16LE(ptr, 22))
                    self.onClientMouseWheel?(dx, dy, ptr[24])

                case WKMProto.msgKey:
                    guard n >= 24 else { return }
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.stateLock.unlock()
                        return
                    }
                    self.lastLegionRxNs = now
                    self.stateLock.unlock()
                    let hid = readU16LE(ptr, 20)
                    let down = ptr[22] != 0
                    self.onClientKey?(hid, down)

                case WKMProto.msgReleaseAll:
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.stateLock.unlock()
                        return
                    }
                    self.lastLegionRxNs = now
                    self.stateLock.unlock()
                    self.onClientReleaseAll?()

                case WKMProto.msgRoleSync:
                    guard n >= 22 else { return }
                    let now = monotonicNowNs()
                    self.stateLock.lock()
                    if self.isPixelSenderLocked(srcAddr: senderAddr) {
                        self.stateLock.unlock()
                        return
                    }
                    self.lastLegionRxNs = now
                    self.stateLock.unlock()
                    // A role change rewrites and persists local settings, so it is taken only from an
                    // authenticated primary peer (PairingSecret set) and only with valid values (SEC-7).
                    guard authenticated else {
                        self.noteDrop(senderAddr, reason: "ROLE_SYNC ignored: remote role changes need a PairingSecret")
                        return
                    }
                    guard ptr[20] <= HostRole.dual.wireByte, let e = CrossingEdge(rawValue: ptr[21]) else { return }
                    let r = HostRole.fromWire(ptr[20])
                    self.onRoleSyncReceived?(r, e)

                default:
                    break
                }
            }
        }
    }

    /// Locking wrapper around classifyConfiguredSourceLocked (used by tests).
    func classifyConfiguredSource(ip: String) -> (isPixel: Bool, tag: TransportTag)? {
        stateLock.lock()
        defer { stateLock.unlock() }
        return classifyConfiguredSourceLocked(ip: ip)
    }

    /// Which configured route an address belongs to: the Android peer's routes when it is enabled,
    /// then the primary peer's USB4, LAN and Tailscale routes. Caller holds stateLock.
    private func classifyConfiguredSourceLocked(ip: String) -> (isPixel: Bool, tag: TransportTag)? {
        guard !ip.isEmpty else { return nil }
        if pixelEnabled {
            if ip == pixelConfiguredIPs[.lan]?.trimmingCharacters(in: .whitespacesAndNewlines) { return (true, .lan) }
            if ip == pixelConfiguredIPs[.tailscale]?.trimmingCharacters(in: .whitespacesAndNewlines) { return (true, .tailscale) }
        }
        for tag in [TransportTag.usb4, .lan, .tailscale] {
            if ip == configuredIPs[tag]?.trimmingCharacters(in: .whitespacesAndNewlines) { return (false, tag) }
        }
        return nil
    }

    // MARK: - Precision Latency & Jitter Benchmark

    func runBenchmark(target: RemoteTarget = .legion, tag: TransportTag?, rateHz: Int, count: Int = 200, completion: @escaping (BenchmarkResult?) -> Void) {
        benchQueue.async { [weak self] in
            guard let self = self else { completion(nil); return }

            self.stateLock.lock()
            let chosenTag = tag ?? (target == .pixel ? self.pixelActiveTag : self.activeTag)
            let pathInfo = chosenTag.flatMap { target == .pixel ? self.pixelPaths[$0] : self.paths[$0] }
            guard let t = chosenTag, let info = pathInfo, info.isAlive else {
                self.stateLock.unlock()
                completion(nil)
                return
            }
            let benchID = UInt32.random(in: 100...UInt32.max)
            self.activeBenchID = benchID
            self.benchSentTimes.removeAll(keepingCapacity: true)
            self.benchSamples.removeAll(keepingCapacity: true)
            self.stateLock.unlock()

            let intervalNs = UInt64(1_000_000_000 / max(50, rateHz))
            let startNs = monotonicNowNs()
            self.stateLock.lock()
            let fd = self.sockFD
            self.stateLock.unlock()

            withUnsafeTemporaryAllocation(of: UInt8.self, capacity: 32) { buf in
                guard let ptr = buf.baseAddress else { return }
                for i in 0..<count {
                    let seq = self.nextSeq()
                    let sendNs = monotonicNowNs()
                    self.encodeHeaderPtr(ptr, type: WKMProto.msgPing, customSeq: seq)
                    self.storeU32LE(ptr, 20, benchID)
                    self.storeU64LE(ptr, 24, sendNs)

                    self.stateLock.lock()
                    self.benchSentTimes[seq] = sendNs
                    self.stateLock.unlock()

                    self.rawSendUnsafe(ptr, count: 32, fd: fd, to: info.addr)

                    let targetNs = startNs &+ UInt64(i + 1) &* intervalNs
                    let nowNs = monotonicNowNs()
                    if targetNs > nowNs {
                        let sleepUs = (targetNs - nowNs) / 1000
                        if sleepUs > 50 {
                            usleep(useconds_t(sleepUs))
                        }
                    }
                }
            }

            // Drain late packets (120 ms)
            usleep(120_000)

            self.stateLock.lock()
            let samples = self.benchSamples
            self.activeBenchID = 0
            self.benchSentTimes.removeAll()
            self.stateLock.unlock()

            guard !samples.isEmpty else {
                completion(BenchmarkResult(
                    targetLabel: target.label, transportLabel: t.label, peerIP: info.ip, rateHz: rateHz,
                    sent: count, received: 0, minMs: 0, p50Ms: 0, p95Ms: 0, p99Ms: 0,
                    maxMs: 0, jitterMs: 0, stddevMs: 0, peerProcUs: 0, samplesMs: []
                ))
                return
            }

            let rawRtts = samples.map { $0.0 }
            let sorted = rawRtts.sorted()
            let n = sorted.count
            let minMs = sorted[0]
            let maxMs = sorted[n - 1]
            let p50 = sorted[n / 2]
            let p95 = sorted[min(n - 1, Int(Double(n - 1) * 0.95))]
            let p99 = sorted[min(n - 1, Int(Double(n - 1) * 0.99))]
            let mean = rawRtts.reduce(0, +) / Double(n)
            let variance = rawRtts.reduce(0) { $0 + ($1 - mean) * ($1 - mean) } / Double(max(1, n - 1))
            let stddev = sqrt(variance)

            // RFC 3550 smoothed inter-packet RTT jitter
            var rfcJitter = 0.0
            for i in 1..<rawRtts.count {
                let d = abs(rawRtts[i] - rawRtts[i - 1])
                rfcJitter += (d - rfcJitter) / 16.0
            }

            let avgPeerUs = Double(samples.reduce(0) { $0 + UInt64($1.1) }) / Double(n)

            let result = BenchmarkResult(
                targetLabel: target.label,
                transportLabel: t.label,
                peerIP: info.ip,
                rateHz: rateHz,
                sent: count,
                received: n,
                minMs: minMs,
                p50Ms: p50,
                p95Ms: p95,
                p99Ms: p99,
                maxMs: maxMs,
                jitterMs: rfcJitter,
                stddevMs: stddev,
                peerProcUs: avgPeerUs,
                samplesMs: rawRtts
            )
            completion(result)
        }
    }

    // MARK: - USB4 / Thunderbolt Bridge, Local IP & USB-HID Serial Discovery

    private static func isPrivateLanIP(_ ip: String) -> Bool {
        if ip.hasPrefix("192.168.") { return true }
        if ip.hasPrefix("10.") && !ip.hasPrefix("10.99.99.") { return true }
        if ip.hasPrefix("172.") {
            let parts = ip.split(separator: ".")
            if parts.count == 4, let second = Int(parts[1]), (16...31).contains(second) {
                return true
            }
        }
        return false
    }

    private static func isTailscaleIP(_ ip: String) -> Bool {
        if !ip.hasPrefix("100.") { return false }
        let parts = ip.split(separator: ".")
        guard parts.count == 4, let second = Int(parts[1]) else { return false }
        return (64...127).contains(second)
    }

    static func detectUSB4Status() -> USB4Status {
        var status = USB4Status()
        var bestScore = 0
        var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else { return status }
        defer { freeifaddrs(ifaddrPtr) }

        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = ptr {
            let name = String(cString: cur.pointee.ifa_name)
            let flags = Int32(cur.pointee.ifa_flags)
            let isUp = (flags & IFF_UP) != 0 && (flags & IFF_RUNNING) != 0 && (flags & IFF_LOOPBACK) == 0
            if isUp, let sa = cur.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) {
                let sin = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                let ip = ipString(from: sin)
                if !ip.isEmpty {
                    var score = 0
                    if name.hasPrefix("bridge") {
                        if ip.hasPrefix("10.99.99.") { score = 4 }
                        else if ip.hasPrefix("169.254.") { score = 3 }
                        else { score = 2 }
                    } else if (name == "en1" || name == "en2" || name == "en3" || name == "en4")
                        && (ip.hasPrefix("10.99.99.") || ip.hasPrefix("169.254.")) {
                        score = 1
                    }
                    if score > bestScore {
                        bestScore = score
                        status.bridgeUp = true
                        status.localIP = ip
                        status.interfaceName = name
                    }
                }
            }
            ptr = cur.pointee.ifa_next
        }
        return status
    }

    static func detectLocalLanIP() -> String? {
        var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else { return nil }
        defer { freeifaddrs(ifaddrPtr) }

        var bestIP: String? = nil
        var bestScore = 0
        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = ptr {
            let name = String(cString: cur.pointee.ifa_name)
            let flags = Int32(cur.pointee.ifa_flags)
            let isUp = (flags & IFF_UP) != 0 && (flags & IFF_RUNNING) != 0 && (flags & IFF_LOOPBACK) == 0
            if isUp, let sa = cur.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) {
                let sin = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                let ip = ipString(from: sin)
                if isPrivateLanIP(ip) {
                    let score = (name == "en0") ? 3 : (name.hasPrefix("en") ? 2 : 1)
                    if score > bestScore {
                        bestScore = score
                        bestIP = ip
                    }
                }
            }
            ptr = cur.pointee.ifa_next
        }
        return bestIP
    }

    static func detectLocalTailscaleIP() -> String? {
        var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else { return nil }
        defer { freeifaddrs(ifaddrPtr) }

        var bestIP: String? = nil
        var bestScore = 0
        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = ptr {
            let name = String(cString: cur.pointee.ifa_name)
            let flags = Int32(cur.pointee.ifa_flags)
            let isUp = (flags & IFF_UP) != 0 && (flags & IFF_LOOPBACK) == 0
            if isUp, let sa = cur.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) {
                let sin = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
                let ip = ipString(from: sin)
                if isTailscaleIP(ip) {
                    let score = name.hasPrefix("utun") ? 2 : 1
                    if score > bestScore {
                        bestScore = score
                        bestIP = ip
                    }
                }
            }
            ptr = cur.pointee.ifa_next
        }
        return bestIP
    }

    static func scanSerialHIDBridges() -> [String] {
        let fm = FileManager.default
        guard let items = try? fm.contentsOfDirectory(atPath: "/dev") else { return [] }
        return items
            .filter { $0.hasPrefix("cu.usbmodem") || $0.hasPrefix("cu.usbserial") }
            .sorted()
            .map { "/dev/\($0)" }
    }

    private func openSerial(path: String) {
        stateLock.lock()
        if serialFD >= 0 && serialPath == path {
            stateLock.unlock()
            return
        }
        stateLock.unlock()
        closeSerial()

        let fd = Darwin.open(path, O_RDWR | O_NOCTTY | O_NONBLOCK)
        guard fd >= 0 else { return }
        var tio = termios()
        tcgetattr(fd, &tio)
        cfmakeraw(&tio)
        cfsetspeed(&tio, speed_t(B230400))
        tcsetattr(fd, TCSANOW, &tio)

        stateLock.lock()
        serialFD = fd
        serialPath = path
        stateLock.unlock()
    }

    private func closeSerial() {
        stateLock.lock()
        let fd = serialFD
        serialFD = -1
        serialPath = ""
        stateLock.unlock()
        if fd >= 0 { Darwin.close(fd) }
    }

    // COBS framing for Phase 2 RP2040 / Teensy USB-HID bridge (stack-allocated hot path)
    private func writeSerialFramedUnsafe(fd: Int32, base: UnsafePointer<UInt8>, count: Int) {
        let cap = count + (count / 254) + 3
        withUnsafeTemporaryAllocation(of: UInt8.self, capacity: cap) { outBuf in
            guard let out = outBuf.baseAddress else { return }
            var codeIndex = 0
            var writeIdx = 1
            var code: UInt8 = 1
            for i in 0..<count {
                let byte = base[i]
                if byte == 0 {
                    out[codeIndex] = code
                    codeIndex = writeIdx
                    writeIdx += 1
                    code = 1
                } else {
                    out[writeIdx] = byte
                    writeIdx += 1
                    code &+= 1
                    if code == 0xFF {
                        out[codeIndex] = code
                        codeIndex = writeIdx
                        writeIdx += 1
                        code = 1
                    }
                }
            }
            out[codeIndex] = code
            out[writeIdx] = 0x00 // packet delimiter
            writeIdx += 1
            _ = Darwin.write(fd, out, writeIdx)
        }
    }
}

// MARK: - Socket Address Helpers

private func makeSockAddr(ip: String, port: UInt16) -> sockaddr_in? {
    var addr = sockaddr_in()
    addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
    addr.sin_family = sa_family_t(AF_INET)
    addr.sin_port = port.bigEndian
    let res = ip.withCString { Darwin.inet_pton(AF_INET, $0, &addr.sin_addr) }
    return res == 1 ? addr : nil
}

private func ipString(from addr: sockaddr_in) -> String {
    var copy = addr.sin_addr
    var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
    Darwin.inet_ntop(AF_INET, &copy, &buf, socklen_t(INET_ADDRSTRLEN))
    return String(cString: buf)
}
