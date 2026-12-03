import Foundation
import CoreGraphics
import AppKit
import Darwin

final class InputController {
    private static let injectedEventTag: Int64 = 0x574B4D31 // "WKM1"

    private let udp: UDPEngine
    private let lock = NSLock()

    // Configuration (updated from main thread)
    private var enabled: Bool = true
    private var role: HostRole = .dual
    private var edge: CrossingEdge = .left
    private var legionPortal: EdgePortal = .defaultLegion
    private var pixelEnabled: Bool = true
    private var pixelEdge: OptionalCrossingEdge = .bottom
    private var pixelPortal: EdgePortal = .defaultPixel
    private var pollingRate: PollingRate = .hz500
    private var sensitivity: Double = 1.0
    private var barrierMs: Int = 40
    private var swapCmdCtrl: Bool = true
    private var clipboardSync: Bool = true
    private var lockToCurrent: Bool = false
    private var bindings: KeyBindingsConfig = KeyBindingsConfig()
    private var inspectMode: Bool = false
    private var activeMouseComboKeys: [Int64: [UInt16]] = [:]

    // Cached multi-monitor geometry (updated on display reconfiguration, zero IPC on hot path)
    private var cachedDisplaysUnion: CGRect = CGRect(x: 0, y: 0, width: 1920, height: 1080)
    private var cachedDisplayRects: [CGRect] = [CGRect(x: 0, y: 0, width: 1920, height: 1080)]
    private var cachedDisplayMetrics: [HostDisplayMetrics] = [HostDisplayMetrics()]
    private var displayCallbackRegistered: Bool = false

    // Live Host capture state (Mac controlling PC or Pixel)
    private let cursorShield = CursorShieldController()
    private var hiddenDisplayIDs: [CGDirectDisplayID] = []
    private var controllingRemote: Bool = false
    private var activeRemoteTarget: RemoteTarget = .legion
    private var activeRemoteEdge: CrossingEdge = .left
    private var pendingEdgeTarget: RemoteTarget = .legion
    private var cursorHidden: Bool = false
    private var anchorPoint: CGPoint = CGPoint(x: 400, y: 400)
    private var edgeHoverStartNs: UInt64 = 0
    private var edgePushAccum: Double = 0
    private var enteredRemoteNs: UInt64 = 0
    private var releasedLocalNs: UInt64 = 0
    private var lastRelockNs: UInt64 = 0
    private var lastWarpNs: UInt64 = 0
    private var warpExpectedDX: Double = 0
    private var warpExpectedDY: Double = 0
    private var warpSpikeConsumed: Bool = true
    // ENTER hand-off (COR-1): a peer that advertises control flags must answer ENTER with
    // ENTER_ACK within enterAckTimeout, or the Mac takes its input back. enterGeneration ties a
    // timeout check to the crossing that scheduled it.
    private static let enterAckTimeout: DispatchTimeInterval = .milliseconds(300)
    private var awaitingEnterAck: Bool = false
    private var enterGeneration: UInt64 = 0
    private var lastClipSentByTarget: [RemoteTarget: String] = [:]
    // Remote clipboard text (SEC-8) is accepted only from the peer of a current control session, or
    // of one that ended less than clipboardSessionGraceNs ago, at most once per
    // clipboardMinIntervalNs, with at most one pasteboard write pending on the main thread.
    private static let clipboardSessionGraceNs: UInt64 = 3_000_000_000
    private static let clipboardMinIntervalNs: UInt64 = 200_000_000
    private var hostSessionEndNs: UInt64 = 0
    private var lastRemoteClipNs: UInt64 = 0
    private var pendingRemoteClip: String? = nil
    private var heldModifiers: Set<UInt16> = []
    private var heldPhysicalMacModifiers: Set<UInt16> = []
    // Keys already down locally when capture began, and the releases of those keys that the
    // capture tap swallowed. Those key-ups are posted locally on return (COR-9).
    private var localKeysHeldAtEnter: Set<UInt16> = []
    private var localKeyUpsOwed: Set<UInt16> = []

    // On-demand delta coalescing (zero wakeups when idle)
    private var accumDX: Double = 0
    private var accumDY: Double = 0
    private var lastMouseSendNs: UInt64 = 0
    private var flushScheduled: Bool = false
    private let flushQueue = DispatchQueue(label: "dev.warpkm.coalesce", qos: .userInteractive)

    // Client mode state (Mac receiving input from PC Host)
    private var clientControlled: Bool = false
    private var clientReturnEdge: CrossingEdge = .left
    private var clientEdgeHoverStartNs: UInt64 = 0
    private var clientEdgeAccum: Double = 0
    private var clientEnteredNs: UInt64 = 0
    private var clientCursor: CGPoint = CGPoint(x: 500, y: 500)
    private var clientHeldButtons: Set<UInt8> = []
    private var clientHeldMacKeys: Set<UInt16> = []
    private var clientModifierFlags: CGEventFlags = []
    private var lastClickNs: UInt64 = 0
    private var lastClickPos: CGPoint = .zero
    private var lastClickBtn: UInt8 = 255
    private var clickCount: Int64 = 1

    // CGEventTap thread (guarded by lock)
    // Two-tap zero-blocking architecture:
    //  - eventTap:   .listenOnly on mouseMoved/dragged ONLY (zero blocking on local Mac input!)
    //  - captureTap: .defaultTap on all 14 event types, ENABLED ONLY while controllingRemote == true
    //  - inspectTap: .listenOnly on keys/otherMouse, ENABLED ONLY while inspectMode == true
    private var eventTap: CFMachPort?
    private var captureTap: CFMachPort?
    private var inspectTap: CFMachPort?
    private var tapRunLoop: CFRunLoop?
    private var tapThread: Thread?
    private var hadEdgeHover: Bool = false

    // Safety monitor
    private var safetyTimer: DispatchSourceTimer?
    private var safetyFastMode: Bool = false
    private var lastAxCheckNs: UInt64 = 0
    // Last known Accessibility trust. Without it CGEvent.post drops injected input silently, so the
    // Mac neither advertises nor accepts client control (COR-29). Guarded by lock.
    private var axTrusted: Bool = false

    // Callbacks to UI
    var onControlStateChanged: ((Bool, RemoteTarget) -> Void)?
    var onClientStateChanged: ((Bool) -> Void)?
    var onAccessibilityChanged: ((Bool) -> Void)?
    var onPacketStats: ((Int) -> Void)?
    var onInputInspected: ((InspectedInputEvent) -> Void)?
    var onDisplaysChanged: (() -> Void)?

    private var packetsSentThisSec: Int = 0
    private var lastEmittedPacketHz: Int = -1
    private var lastStatTick: UInt64 = monotonicNowNs()

    private static let displayReconfigCallback: CGDisplayReconfigurationCallBack = { _, flags, userInfo in
        guard let userInfo = userInfo else { return }
        if !flags.contains(.beginConfigurationFlag) {
            let ctrl = Unmanaged<InputController>.fromOpaque(userInfo).takeUnretainedValue()
            ctrl.refreshDisplayBounds()
        }
    }

    init(udp: UDPEngine) {
        self.udp = udp
        refreshDisplayBounds()

        udp.screenSizeProvider = { [weak self] target in
            guard let self = self else {
                let main = CGMainDisplayID()
                return (UInt16(clamping: CGDisplayPixelsWide(main)), UInt16(clamping: CGDisplayPixelsHigh(main)))
            }
            return self.advertisedScreenSize(for: target)
        }

        udp.onLeaveReceived = { [weak self] fromTarget, remoteEdge, normPos in
            self?.handleRemoteLeave(from: fromTarget, remoteEdge: remoteEdge, normPos: normPos)
        }
        udp.onClipboardReceived = { [weak self] fromTarget, text in
            self?.handleRemoteClipboard(from: fromTarget, text: text)
        }
        udp.onPeerRestarted = { [weak self] target in
            self?.handlePeerRestarted(target)
        }
        udp.onClientEnter = { [weak self] hostEdge, normPos in
            self?.handleClientEnter(hostEdge: hostEdge, normPos: normPos)
        }
        udp.onClientMouseRel = { [weak self] dx, dy in
            self?.handleClientMouseRel(dx: dx, dy: dy)
        }
        udp.onClientMouseBtn = { [weak self] btn, down in
            self?.handleClientMouseBtn(btn: btn, down: down)
        }
        udp.onClientMouseWheel = { [weak self] dx, dy, flags in
            self?.handleClientMouseWheel(dx: dx, dy: dy, flags: flags)
        }
        udp.onClientKey = { [weak self] hid, down in
            self?.handleClientKey(hid: hid, down: down)
        }
        udp.onClientReleaseAll = { [weak self] in
            self?.handleClientReleaseAll()
        }
        udp.onEnterAcked = { [weak self] target in
            self?.handleEnterAcked(from: target)
        }
        udp.onEnterRejected = { [weak self] target, remoteEdge, normPos in
            self?.handleRemoteLeave(from: target, remoteEdge: remoteEdge, normPos: normPos, rejected: true)
        }
        udp.acceptsControlProvider = { [weak self] in
            self?.acceptsControlNow() ?? false
        }
    }

    /// Whether this Mac would take an ENTER from the primary peer now; advertised in HELLO flags
    /// so the peer never crosses onto a Mac that would throw its input away (COR-1).
    private func acceptsControlNow() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return enabled && (role == .macClient || role == .dual) && !controllingRemote && axTrusted
    }

    private func setAxTrusted(_ trusted: Bool) {
        lock.lock()
        axTrusted = trusted
        lock.unlock()
    }

    private func handleEnterAcked(from target: RemoteTarget) {
        lock.lock()
        if controllingRemote && activeRemoteTarget == target {
            awaitingEnterAck = false
        }
        lock.unlock()
    }

    private func handlePeerRestarted(_ target: RemoteTarget) {
        lock.lock()
        let wasCtrl = controllingRemote && activeRemoteTarget == target
        let wasClient = clientControlled && target == .legion
        lock.unlock()
        if wasCtrl {
            WarpLog.write("Peer \(target.label) restarted while controlling — releasing cursor to Mac")
            forceReleaseToLocal()
        }
        if wasClient {
            WarpLog.write("PC host restarted while controlled — releasing injected inputs")
            handleClientReleaseAll()
        }
    }

    /// Required on macOS so an accessory/background app can hide and dissociate the cursor globally.
    private static func enableBackgroundCursorControl() {
        guard let handle = dlopen("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", RTLD_LAZY),
              let connSym = dlsym(handle, "CGSMainConnectionID") ?? dlsym(handle, "_CGSDefaultConnection"),
              let setSym = dlsym(handle, "CGSSetConnectionProperty")
        else {
            WarpLog.write("Warning: CGS background cursor symbols unavailable")
            return
        }
        typealias ConnFn = @convention(c) () -> Int32
        typealias SetPropFn = @convention(c) (Int32, Int32, CFString, CFTypeRef) -> Int32
        let cid = unsafeBitCast(connSym, to: ConnFn.self)()
        let err = unsafeBitCast(setSym, to: SetPropFn.self)(cid, cid, "SetsCursorInBackground" as CFString, kCFBooleanTrue)
        if err != 0 {
            WarpLog.write("Warning: SetsCursorInBackground returned \(err)")
        }
    }

    func updateSettings(
        enabled: Bool,
        role: HostRole,
        edge: CrossingEdge,
        legionPortal: EdgePortal = .defaultLegion,
        pixelEnabled: Bool = true,
        pixelEdge: OptionalCrossingEdge = .bottom,
        pixelPortal: EdgePortal = .defaultPixel,
        pollingRate: PollingRate,
        sensitivity: Double,
        barrierMs: Int,
        swapCmdCtrl: Bool,
        clipboardSync: Bool,
        lockToCurrent: Bool = false,
        bindings: KeyBindingsConfig
    ) {
        lock.lock()
        let wasControlling = controllingRemote
        let wasTarget = activeRemoteTarget
        let wasClient = clientControlled
        let clientEdge = clientReturnEdge
        self.enabled = enabled
        self.role = role
        self.edge = edge
        self.legionPortal = legionPortal
        self.pixelEnabled = pixelEnabled
        self.pixelEdge = pixelEdge
        self.pixelPortal = pixelPortal
        self.pollingRate = pollingRate
        self.sensitivity = sensitivity
        self.barrierMs = barrierMs
        self.swapCmdCtrl = swapCmdCtrl
        self.clipboardSync = clipboardSync
        self.lockToCurrent = lockToCurrent
        self.bindings = bindings
        lock.unlock()

        let canHost = enabled && (role == .macHost || role == .dual)
        let canClient = enabled && (role == .macClient || role == .dual)
        if (!canHost || (wasTarget == .pixel && !pixelEnabled)) && wasControlling {
            forceReleaseToLocal()
        }
        if !canClient && wasClient {
            // Paused or switched to Host while controlled: hand control back so the host stops
            // capturing instead of sending input that is now ignored (COR-1).
            handleClientReleaseAll()
            udp.sendLeave(target: .legion, edge: clientEdge, normPos: 32768)
        }
    }

    func setInspectMode(_ on: Bool) {
        lock.lock()
        inspectMode = on
        let itap = inspectTap
        lock.unlock()
        if let itap = itap {
            CGEvent.tapEnable(tap: itap, enable: on)
        }
    }

    static func hasAccessibilityPermission(prompt: Bool = false) -> Bool {
        let key = kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String
        let opts = [key: prompt] as CFDictionary
        return AXIsProcessTrustedWithOptions(opts)
    }

    func start() {
        Self.enableBackgroundCursorControl()
        refreshDisplayBounds()

        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        if CGDisplayRegisterReconfigurationCallback(Self.displayReconfigCallback, selfPtr) == .success {
            displayCallbackRegistered = true
        }

        let trusted = Self.hasAccessibilityPermission(prompt: false)
        setAxTrusted(trusted)
        onAccessibilityChanged?(trusted)
        if trusted {
            installEventTap()
        }

        let startFast = !trusted
        lock.lock()
        safetyFastMode = startFast
        lastAxCheckNs = monotonicNowNs()
        lock.unlock()

        let st = DispatchSource.makeTimerSource(queue: flushQueue)
        let initInterval: Double = startFast ? 0.5 : 2.0
        let initLeeway: DispatchTimeInterval = startFast ? .milliseconds(50) : .milliseconds(200)
        st.schedule(deadline: .now() + initInterval, repeating: initInterval, leeway: initLeeway)
        st.setEventHandler { [weak self] in
            self?.safetyTick()
        }
        st.resume()
        safetyTimer = st

        let nc = NSWorkspace.shared.notificationCenter
        nc.addObserver(forName: NSWorkspace.willSleepNotification, object: nil, queue: .main) { [weak self] _ in
            self?.forceReleaseToLocal()
            self?.handleClientReleaseAll()
        }
        nc.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak self] _ in
            Self.enableBackgroundCursorControl()
            self?.refreshDisplayBounds()
            self?.ensureTapEnabled()
            self?.udp.tickHeartbeatAndProbe()
        }
    }

    func stop() {
        safetyTimer?.cancel()
        safetyTimer = nil
        if displayCallbackRegistered {
            let selfPtr = Unmanaged.passUnretained(self).toOpaque()
            CGDisplayRemoveReconfigurationCallback(Self.displayReconfigCallback, selfPtr)
            displayCallbackRegistered = false
        }
        handleClientReleaseAll()
        uninstallEventTap()
    }

    func retryInstallTapIfTrusted() -> Bool {
        let trusted = Self.hasAccessibilityPermission(prompt: false)
        setAxTrusted(trusted)
        onAccessibilityChanged?(trusted)
        lock.lock()
        let tap = eventTap
        lock.unlock()
        if trusted {
            if let tap = tap {
                CGEvent.tapEnable(tap: tap, enable: true)
            } else {
                installEventTap()
            }
        } else if tap != nil {
            uninstallEventTap()
        }
        return trusted
    }

    func jumpToRemoteNow(target: RemoteTarget = .legion) {
        guard udp.isPeerAlive(target: target), udp.peerAcceptsControl(target: target) else { return }
        lock.lock()
        let isEnabled = enabled
        let curRole = role
        let curEdge = edge
        let pxEdge = pixelEdge
        let pxEnabled = pixelEnabled
        let already = controllingRemote
        let isClient = clientControlled
        let hasTap = (eventTap != nil)
        lock.unlock()
        guard isEnabled && (curRole == .macHost || curRole == .dual) && !already && !isClient && hasTap else { return }
        if Self.anyMouseButtonDown() {
            // Warping the cursor mid-drag would carry the drag along and strand the button (COR-9).
            WarpLog.write("[host] jump to \(target.label) skipped: a mouse button is held")
            return
        }
        if target == .pixel {
            guard pxEnabled else { return }
            let cross = pxEdge.crossingEdge ?? curEdge.opposite
            enterRemote(target: .pixel, edge: cross, normPos: 32768)
        } else {
            enterRemote(target: .legion, edge: curEdge, normPos: 32768)
        }
    }

    func forceReleaseToLocal(restorePoint: CGPoint? = nil) {
        lock.lock()
        let wasControlling = controllingRemote
        let wasTarget = activeRemoteTarget
        let wasHidden = cursorHidden
        let wasClient = clientControlled
        controllingRemote = false
        awaitingEnterAck = false
        cursorHidden = false
        accumDX = 0
        accumDY = 0
        flushScheduled = false
        edgeHoverStartNs = 0
        edgePushAccum = 0
        releasedLocalNs = monotonicNowNs()
        if wasControlling { hostSessionEndNs = releasedLocalNs }
        heldModifiers.removeAll()
        heldPhysicalMacModifiers.removeAll()
        activeMouseComboKeys.removeAll()
        let owedKeyUps = Array(localKeyUpsOwed)
        localKeyUpsOwed.removeAll()
        localKeysHeldAtEnter.removeAll()
        packetsSentThisSec = 0
        var emitZeroHz = false
        if wasControlling && lastEmittedPacketHz != 0 {
            lastEmittedPacketHz = 0
            emitZeroHz = true
        }
        let needFast = (eventTap == nil) || clientControlled
        let capTap = captureTap
        hadEdgeHover = false
        lock.unlock()

        if let capTap = capTap {
            CGEvent.tapEnable(tap: capTap, enable: false)
        }
        postLocalKeyUps(owedKeyUps)

        if wasControlling || wasHidden {
            udp.sendReleaseAll(target: wasTarget)
            // Warp while still hidden & dissociated so cursor NEVER flashes at center screen!
            if let pt = restorePoint {
                CGWarpMouseCursorPosition(pt)
            }
            CGAssociateMouseAndMouseCursorPosition(1)
            if wasHidden {
                showCursorOnAllHiddenDisplays()
            }
            cursorShield.deactivate()
            if emitZeroHz {
                onPacketStats?(0)
            }
            if wasControlling {
                onControlStateChanged?(false, wasTarget)
            }
        }
        if wasClient {
            handleClientReleaseAll()
        } else {
            updateSafetyTimerCadence(fast: needFast)
        }
    }

    private func updateSafetyTimerCadence(fast: Bool) {
        lock.lock()
        if fast == safetyFastMode {
            lock.unlock()
            return
        }
        safetyFastMode = fast
        let st = safetyTimer
        lock.unlock()

        if let st = st {
            let interval: Double = fast ? 0.5 : 2.0
            let leeway: DispatchTimeInterval = fast ? .milliseconds(50) : .milliseconds(200)
            st.schedule(deadline: .now() + interval, repeating: interval, leeway: leeway)
        }
    }

    private func ensureTapEnabled() {
        lock.lock()
        let tap = eventTap
        let cap = captureTap
        let ctrl = controllingRemote
        let insp = inspectTap
        let isInsp = inspectMode
        lock.unlock()
        if let tap = tap {
            CGEvent.tapEnable(tap: tap, enable: true)
        }
        if let cap = cap {
            CGEvent.tapEnable(tap: cap, enable: ctrl)
        }
        if let insp = insp {
            CGEvent.tapEnable(tap: insp, enable: isInsp)
        }
    }

    private func safetyTick() {
        let now = monotonicNowNs()
        lock.lock()
        let hasTap = (eventTap != nil)
        let ctrlPre = controllingRemote
        let cliPre = clientControlled
        // Poll TCC every 0.5s while awaiting grant or actively controlling; throttle to 2.0s when idle & trusted.
        let shouldCheckAx = !hasTap || ctrlPre || cliPre || (now &- lastAxCheckNs >= 2_000_000_000)
        if shouldCheckAx {
            lastAxCheckNs = now
        }
        lock.unlock()

        if shouldCheckAx {
            let trusted = Self.hasAccessibilityPermission(prompt: false)
            setAxTrusted(trusted)
            if trusted && !hasTap {
                installEventTap()
                onAccessibilityChanged?(true)
            } else if !trusted {
                if hasTap {
                    WarpLog.write("Accessibility permission revoked — tearing down CGEventTap and releasing local input")
                    uninstallEventTap()
                }
                if cliPre {
                    // Injected input would now be dropped silently: hand control back (COR-29).
                    WarpLog.write("Accessibility permission missing while controlled — handing control back to the host")
                    lock.lock()
                    let rEdge = clientReturnEdge
                    lock.unlock()
                    handleClientReleaseAll()
                    udp.sendLeave(target: .legion, edge: rEdge, normPos: 32768)
                }
                onAccessibilityChanged?(false)
            }
        }

        lock.lock()
        let hasTapNow = (eventTap != nil)
        let ctrl = controllingRemote
        let ctrlTarget = activeRemoteTarget
        let cli = clientControlled
        let dt = now &- lastStatTick
        var hzOut: Int? = nil
        if dt >= 1_000_000_000 {
            let cur = packetsSentThisSec
            packetsSentThisSec = 0
            lastStatTick = now
            if cur != lastEmittedPacketHz {
                lastEmittedPacketHz = cur
                hzOut = cur
            }
        }
        lock.unlock()

        if let hz = hzOut {
            onPacketStats?(hz)
        }

        if ctrl && (!udp.isPeerAlive(target: ctrlTarget) || udp.timeSinceLastPeerRx(target: ctrlTarget) > 2.5) {
            WarpLog.write("Peer heartbeat lost while controlling \(ctrlTarget.label) — auto-releasing to Mac")
            forceReleaseToLocal()
        }
        // Client side: only silence from the host counts. isPeerAlive follows the transport
        // preference, so a pinned USB4/LAN path that is down released control every tick while
        // the host kept reaching us over another route (COR-10).
        if cli && udp.timeSinceLastPrimaryPacket() > 2.5 {
            WarpLog.write("Remote host heartbeat lost while controlled — releasing injected inputs")
            lock.lock()
            let rEdge = clientReturnEdge
            lock.unlock()
            handleClientReleaseAll()
            // Tell the host, in case only its packets to us are lost, so it stops capturing too.
            udp.sendLeave(target: .legion, edge: rEdge, normPos: 32768)
        }

        updateSafetyTimerCadence(fast: !hasTapNow || ctrl || cli)
    }

    // MARK: - On-Demand Delta Coalescing (Zero Wakeups When Idle)

    private func flushPendingMouseDelta() {
        lock.lock()
        flushScheduled = false
        guard controllingRemote else {
            accumDX = 0
            accumDY = 0
            lock.unlock()
            return
        }
        let ix = Int16(clamping: Int(accumDX.rounded(.towardZero)))
        let iy = Int16(clamping: Int(accumDY.rounded(.towardZero)))
        if ix == 0 && iy == 0 {
            lock.unlock()
            return
        }
        accumDX -= Double(ix)
        accumDY -= Double(iy)
        lastMouseSendNs = monotonicNowNs()
        packetsSentThisSec += 1
        lock.unlock()

        udp.sendMouseRel(dx: ix, dy: iy)
    }

    // MARK: - Cached Multi-Monitor Geometry

    private func refreshDisplayBounds() {
        var count: UInt32 = 0
        CGGetActiveDisplayList(0, nil, &count)
        let union: CGRect
        let rects: [CGRect]
        let metrics: [HostDisplayMetrics]
        let mainId = CGMainDisplayID()
        if count > 0 {
            var ids = [CGDirectDisplayID](repeating: 0, count: Int(count))
            CGGetActiveDisplayList(count, &ids, &count)
            let activeIds = Array(ids.prefix(Int(count)))
            let list = activeIds.map { CGDisplayBounds($0) }
            let mList = activeIds.map { id -> HostDisplayMetrics in
                let r = CGDisplayBounds(id)
                let mm = CGDisplayScreenSize(id)
                let safeMm = (mm.width > 50 && mm.height > 50) ? mm : CGSize(width: 699, height: 400)
                return HostDisplayMetrics(displayID: id, rect: r, physicalMm: safeMm, isMain: id == mainId)
            }
            var u = list[0]
            for r in list.dropFirst() {
                u = u.union(r)
            }
            union = u
            rects = list
            metrics = mList
        } else {
            let r = CGDisplayBounds(mainId)
            let mm = CGDisplayScreenSize(mainId)
            let safeMm = (mm.width > 50 && mm.height > 50) ? mm : CGSize(width: 699, height: 400)
            union = r
            rects = [r]
            metrics = [HostDisplayMetrics(displayID: mainId, rect: r, physicalMm: safeMm, isMain: true)]
        }

        lock.lock()
        cachedDisplaysUnion = union
        cachedDisplayRects = rects
        cachedDisplayMetrics = metrics
        lock.unlock()

        onDisplaysChanged?()
    }

    func outerDisplayMetrics(for edge: CrossingEdge) -> HostDisplayMetrics {
        lock.lock()
        let list = cachedDisplayMetrics
        lock.unlock()
        let fallback = list.first ?? HostDisplayMetrics()
        switch edge {
        case .left:   return list.min(by: { $0.rect.minX < $1.rect.minX }) ?? fallback
        case .right:  return list.max(by: { $0.rect.maxX < $1.rect.maxX }) ?? fallback
        case .top:    return list.min(by: { $0.rect.minY < $1.rect.minY }) ?? fallback
        case .bottom: return list.max(by: { $0.rect.maxY < $1.rect.maxY }) ?? fallback
        }
    }

    /// HELLO screen_w/screen_h toward `target`: the display adjoining the crossing edge toward that
    /// peer (the one ENTER lands on), not the main display, so a multi-monitor peer's physical
    /// portal presets see the right aspect (COR-32).
    func advertisedScreenSize(for target: RemoteTarget) -> (UInt16, UInt16) {
        lock.lock()
        let crossing: CrossingEdge = target == .pixel ? (pixelEdge.crossingEdge ?? edge.opposite) : edge
        lock.unlock()
        let d = outerDisplayMetrics(for: crossing)
        if d.displayID != 0 {
            return (UInt16(clamping: CGDisplayPixelsWide(d.displayID)), UInt16(clamping: CGDisplayPixelsHigh(d.displayID)))
        }
        return (UInt16(clamping: Int(d.rect.width)), UInt16(clamping: Int(d.rect.height)))
    }

    func mainDisplayMetrics() -> HostDisplayMetrics {
        lock.lock()
        let list = cachedDisplayMetrics
        lock.unlock()
        return list.first(where: { $0.isMain }) ?? list.first ?? HostDisplayMetrics()
    }

    func allDisplaysMetrics() -> [HostDisplayMetrics] {
        lock.lock()
        let list = cachedDisplayMetrics
        lock.unlock()
        return list
    }

    private func allDisplaysBounds() -> (union: CGRect, rects: [CGRect]) {
        lock.lock()
        let u = cachedDisplaysUnion
        let r = cachedDisplayRects
        lock.unlock()
        return (u, r)
    }

    private func displayContaining(_ pt: CGPoint, in rects: [CGRect]) -> CGRect {
        for r in rects where r.contains(pt) { return r }
        return rects.min { a, b in
            let da = hypot(pt.x - a.midX, pt.y - a.midY)
            let db = hypot(pt.x - b.midX, pt.y - b.midY)
            return da < db
        } ?? rects.first ?? CGDisplayBounds(CGMainDisplayID())
    }

    /// Clamps `pt` into the nearest active display rectangle (inclusive of the
    /// last pixel row/column). Clamping to the union bounding box instead would
    /// let the virtual client cursor drift into the empty gaps between offset or
    /// mixed-size monitors, where the WindowServer pins the real cursor to a
    /// display edge and the two positions diverge.
    static func clampToDisplays(_ pt: CGPoint, rects: [CGRect], union: CGRect) -> CGPoint {
        func clamp(_ p: CGPoint, into r: CGRect) -> CGPoint {
            CGPoint(x: min(max(p.x, r.minX), r.maxX - 1),
                    y: min(max(p.y, r.minY), r.maxY - 1))
        }
        guard !rects.isEmpty else { return clamp(pt, into: union) }
        var best = pt
        var bestDist = Double.greatestFiniteMagnitude
        for r in rects {
            let c = clamp(pt, into: r)
            if c == pt { return pt }
            let dist = hypot(Double(c.x - pt.x), Double(c.y - pt.y))
            if dist < bestDist {
                bestDist = dist
                best = c
            }
        }
        return best
    }

    private func hideCursorOnAllDisplays() {
        var count: UInt32 = 0
        CGGetActiveDisplayList(0, nil, &count)
        var ids: [CGDirectDisplayID] = []
        if count > 0 {
            ids = [CGDirectDisplayID](repeating: 0, count: Int(count))
            CGGetActiveDisplayList(count, &ids, &count)
            ids = Array(ids.prefix(Int(count)))
        } else {
            ids = [CGMainDisplayID()]
        }
        lock.lock()
        guard hiddenDisplayIDs.isEmpty else {
            lock.unlock()
            return
        }
        hiddenDisplayIDs = ids
        lock.unlock()

        for id in ids {
            let err = CGDisplayHideCursor(id)
            if err != .success {
                WarpLog.write("Warning: CGDisplayHideCursor(\(id)) returned \(err.rawValue)")
            }
        }
    }

    private func showCursorOnAllHiddenDisplays() {
        lock.lock()
        let ids = hiddenDisplayIDs
        hiddenDisplayIDs.removeAll()
        lock.unlock()
        if ids.isEmpty {
            CGDisplayShowCursor(CGMainDisplayID())
        } else {
            for id in ids {
                CGDisplayShowCursor(id)
            }
        }
    }

    // MARK: - Enter / Leave Transitions

    private func enterRemote(target: RemoteTarget, edge: CrossingEdge, normPos: UInt16, crossingLocation: CGPoint? = nil) {
        let mainRect = CGDisplayBounds(CGMainDisplayID())
        let safeAnchor = CGPoint(x: mainRect.midX, y: mainRect.midY)
        let preWarpLoc = crossingLocation ?? CGEvent(source: nil)?.location ?? safeAnchor
        let needAck = udp.peerAcksEnter(target: target)
        // Keys held right now lose their key-up to the capture tap; remember them (COR-9).
        let heldAtEnter = Self.locallyHeldKeyCodes()

        lock.lock()
        if controllingRemote || clientControlled {
            lock.unlock()
            return
        }
        let needHide = !cursorHidden
        lock.unlock()

        // Step 1: Hide cursor on ALL displays, warp to safeAnchor FIRST, THEN dissociate!
        // (Warping before dissociating prevents CGWarpMouseCursorPosition from disturbing dissociation.)
        Self.enableBackgroundCursorControl()
        if needHide {
            hideCursorOnAllDisplays()
        }
        CGWarpMouseCursorPosition(safeAnchor)
        let assocErr = CGAssociateMouseAndMouseCursorPosition(0)
        if assocErr != .success {
            WarpLog.write("Warning: CGAssociateMouseAndMouseCursorPosition(0) returned \(assocErr.rawValue)")
        }

        let now = monotonicNowNs()
        lock.lock()
        if controllingRemote || clientControlled {
            lock.unlock()
            CGAssociateMouseAndMouseCursorPosition(1)
            if needHide { showCursorOnAllHiddenDisplays() }
            return
        }
        controllingRemote = true
        enterGeneration &+= 1
        let generation = enterGeneration
        awaitingEnterAck = needAck
        activeRemoteTarget = target
        activeRemoteEdge = edge
        cursorHidden = true
        anchorPoint = safeAnchor
        accumDX = 0
        accumDY = 0
        flushScheduled = false
        lastMouseSendNs = 0
        edgeHoverStartNs = 0
        edgePushAccum = 0
        enteredRemoteNs = now
        lastRelockNs = now
        lastWarpNs = now
        warpExpectedDX = Double(safeAnchor.x - preWarpLoc.x)
        warpExpectedDY = Double(safeAnchor.y - preWarpLoc.y)
        warpSpikeConsumed = false
        heldModifiers.removeAll()
        heldPhysicalMacModifiers.removeAll()
        localKeysHeldAtEnter = heldAtEnter
        localKeyUpsOwed.removeAll()
        let syncClip = clipboardSync
        let capTap = captureTap
        hadEdgeHover = false
        lock.unlock()

        if let capTap = capTap {
            CGEvent.tapEnable(tap: capTap, enable: true)
        }

        // Activate full-screen transparent .screenSaver cursor shield with 1x1 invisible NSCursor
        // so macOS WindowServer / Bottom Dock / Chrome can NEVER unhide or move the local cursor!
        cursorShield.activate(anchor: safeAnchor)

        udp.setActiveControlTarget(target)
        udp.sendEnter(target: target, edge: edge, normPos: normPos)
        if needAck {
            flushQueue.asyncAfter(deadline: .now() + Self.enterAckTimeout) { [weak self] in
                self?.checkEnterAck(generation: generation, target: target, restorePoint: preWarpLoc)
            }
        }
        updateSafetyTimerCadence(fast: true)

        if syncClip {
            pushLocalClipboard(target: target)
        }

        onControlStateChanged?(true, target)
    }

    /// No ENTER_ACK (and no rejection) arrived for this crossing: the ENTER was lost or the peer
    /// is not taking input, so give the Mac its cursor back instead of capturing into the void.
    private func checkEnterAck(generation: UInt64, target: RemoteTarget, restorePoint: CGPoint) {
        lock.lock()
        let unanswered = controllingRemote && awaitingEnterAck && enterGeneration == generation && activeRemoteTarget == target
        lock.unlock()
        guard unanswered else { return }
        WarpLog.write("[host] \(target.label) did not acknowledge ENTER — releasing to Mac")
        udp.markNotAccepting(target: target)
        forceReleaseToLocal(restorePoint: restorePoint)
    }

    static func readLocalClipboardText() -> String {
        if Thread.isMainThread {
            return NSPasteboard.general.string(forType: .string) ?? ""
        }
        var out = ""
        DispatchQueue.main.sync {
            out = NSPasteboard.general.string(forType: .string) ?? ""
        }
        return out
    }

    static func writeLocalClipboardText(_ text: String) {
        let block = {
            let pb = NSPasteboard.general
            pb.clearContents()
            pb.setString(text, forType: .string)
        }
        if Thread.isMainThread { block() } else { DispatchQueue.main.sync { block() } }
    }

    private func pushLocalClipboard(target: RemoteTarget? = nil) {
        lock.lock()
        let resolvedTarget = target ?? activeRemoteTarget
        lock.unlock()
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            let pb = NSPasteboard.general
            guard let str = pb.string(forType: .string), !str.isEmpty else { return }
            self.lock.lock()
            let alreadySent = (self.lastClipSentByTarget[resolvedTarget] == str)
            if !alreadySent {
                self.lastClipSentByTarget[resolvedTarget] = str
            }
            self.lock.unlock()
            guard !alreadySent else { return }
            // Never replace the peer's clipboard with a cut-off copy (COR-18): text over the
            // CLIPBOARD_TEXT limit is not synced automatically, as on the Go peer.
            let size = str.utf8.count
            if size > UDPEngine.maxClipboardBytes {
                WarpLog.write("[clipboard] not synced to \(resolvedTarget.label): \(size) bytes exceeds the \(UDPEngine.maxClipboardBytes)-byte limit")
                return
            }
            self.udp.sendClipboardText(str, target: resolvedTarget)
        }
    }

    /// rejected: the peer refused our ENTER (COR-1); that answer comes back within one round trip,
    /// so the 80 ms bounce guard for ordinary LEAVEs does not apply.
    private func handleRemoteLeave(from target: RemoteTarget, remoteEdge: CrossingEdge, normPos: UInt16, rejected: Bool = false) {
        lock.lock()
        guard controllingRemote && activeRemoteTarget == target else {
            lock.unlock()
            return
        }
        if !rejected && monotonicNowNs() &- enteredRemoteNs < 80_000_000 {
            lock.unlock()
            return
        }
        let hostEdge = activeRemoteEdge
        let portal = (target == .pixel) ? pixelPortal : legionPortal
        lock.unlock()

        let (union, rects) = allDisplaysBounds()
        let frac = portal.remoteToHostFrac(normPos)
        var pt: CGPoint
        switch hostEdge {
        case .left:
            let leftDisp = rects.min(by: { $0.minX < $1.minX }) ?? union
            pt = CGPoint(x: leftDisp.minX + 20, y: leftDisp.minY + frac * (leftDisp.height - 1))
        case .right:
            let rightDisp = rects.max(by: { $0.maxX < $1.maxX }) ?? union
            pt = CGPoint(x: rightDisp.maxX - 21, y: rightDisp.minY + frac * (rightDisp.height - 1))
        case .top:
            let topDisp = rects.min(by: { $0.minY < $1.minY }) ?? union
            pt = CGPoint(x: topDisp.minX + frac * (topDisp.width - 1), y: topDisp.minY + 20)
        case .bottom:
            let botDisp = rects.max(by: { $0.maxY < $1.maxY }) ?? union
            pt = CGPoint(x: botDisp.minX + frac * (botDisp.width - 1), y: botDisp.maxY - 21)
        }

        forceReleaseToLocal(restorePoint: pt)
    }

    private func handleRemoteClipboard(from sourceTarget: RemoteTarget, text: String) {
        guard !text.isEmpty else { return }
        let now = monotonicNowNs()
        lock.lock()
        // The host pushes its clipboard right after ENTER and the client right before LEAVE, so only
        // the peer we control or are controlled by (or were, a moment ago) may set ours (SEC-8).
        let hostSession = activeRemoteTarget == sourceTarget
            && (controllingRemote || (hostSessionEndNs != 0 && now &- hostSessionEndNs < Self.clipboardSessionGraceNs))
        let clientSession = sourceTarget == .legion
            && (clientControlled || (clientEnteredNs != 0 && now &- clientEnteredNs < Self.clipboardSessionGraceNs))
        let tooSoon = lastRemoteClipNs != 0 && now &- lastRemoteClipNs < Self.clipboardMinIntervalNs
        guard clipboardSync, enabled, hostSession || clientSession, !tooSoon else {
            lock.unlock()
            return
        }
        lastRemoteClipNs = now
        lastClipSentByTarget[sourceTarget] = text
        let needsDispatch = pendingRemoteClip == nil
        pendingRemoteClip = text
        lock.unlock()
        guard needsDispatch else { return }
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.lock.lock()
            let latest = self.pendingRemoteClip
            self.pendingRemoteClip = nil
            self.lock.unlock()
            guard let latest = latest else { return }
            let pb = NSPasteboard.general
            pb.clearContents()
            pb.setString(latest, forType: .string)
        }
    }

    // MARK: - CGEventTap Installation, Teardown & Callback

    private func installEventTap() {
        lock.lock()
        if eventTap != nil {
            lock.unlock()
            return
        }
        lock.unlock()

        let localMoveMask: CGEventMask =
            (1 << CGEventType.mouseMoved.rawValue)
            | (1 << CGEventType.leftMouseDragged.rawValue)
            | (1 << CGEventType.rightMouseDragged.rawValue)

        let fullCaptureMask: CGEventMask =
            localMoveMask
            | (1 << CGEventType.leftMouseDown.rawValue)
            | (1 << CGEventType.leftMouseUp.rawValue)
            | (1 << CGEventType.rightMouseDown.rawValue)
            | (1 << CGEventType.rightMouseUp.rawValue)
            | (1 << CGEventType.otherMouseDown.rawValue)
            | (1 << CGEventType.otherMouseUp.rawValue)
            | (1 << CGEventType.otherMouseDragged.rawValue)
            | (1 << CGEventType.scrollWheel.rawValue)
            | (1 << CGEventType.keyDown.rawValue)
            | (1 << CGEventType.keyUp.rawValue)
            | (1 << CGEventType.flagsChanged.rawValue)

        let inspectMask: CGEventMask =
            (1 << CGEventType.keyDown.rawValue)
            | (1 << CGEventType.flagsChanged.rawValue)
            | (1 << CGEventType.otherMouseDown.rawValue)

        let selfPtr = Unmanaged.passUnretained(self).toOpaque()

        let localCallback: CGEventTapCallBack = { _, type, event, userInfo in
            guard let userInfo = userInfo else { return Unmanaged.passUnretained(event) }
            let ctrl = Unmanaged<InputController>.fromOpaque(userInfo).takeUnretainedValue()
            return ctrl.handleLocalEdgeEvent(type: type, event: event)
        }
        let captureCallback: CGEventTapCallBack = { _, type, event, userInfo in
            guard let userInfo = userInfo else { return Unmanaged.passUnretained(event) }
            let ctrl = Unmanaged<InputController>.fromOpaque(userInfo).takeUnretainedValue()
            return ctrl.handleCGEvent(type: type, event: event)
        }
        let inspectCallback: CGEventTapCallBack = { _, type, event, userInfo in
            guard let userInfo = userInfo else { return Unmanaged.passUnretained(event) }
            let ctrl = Unmanaged<InputController>.fromOpaque(userInfo).takeUnretainedValue()
            return ctrl.handleInspectEvent(type: type, event: event)
        }

        // 1. Passive listenOnly tap for local screen-edge crossing (ZERO blocking of local input!)
        guard let localTap = CGEvent.tapCreate(
            tap: .cghidEventTap,
            place: .tailAppendEventTap,
            options: .listenOnly,
            eventsOfInterest: localMoveMask,
            callback: localCallback,
            userInfo: selfPtr
        ) else {
            WarpLog.write("Failed to create local listenOnly CGEventTap (Accessibility required)")
            onAccessibilityChanged?(false)
            return
        }

        // 2. Active capture tap (CREATED DISABLED — only enabled while controlling PC/Pixel!)
        guard let capTap = CGEvent.tapCreate(
            tap: .cghidEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: fullCaptureMask,
            callback: captureCallback,
            userInfo: selfPtr
        ) else {
            CGEvent.tapEnable(tap: localTap, enable: false)
            CFMachPortInvalidate(localTap)
            WarpLog.write("Failed to create capture CGEventTap (Accessibility required)")
            onAccessibilityChanged?(false)
            return
        }

        // 3. Optional listenOnly inspector tap (CREATED DISABLED — only enabled in Bindings Inspect tab)
        let inspTap = CGEvent.tapCreate(
            tap: .cghidEventTap,
            place: .tailAppendEventTap,
            options: .listenOnly,
            eventsOfInterest: inspectMask,
            callback: inspectCallback,
            userInfo: selfPtr
        )

        lock.lock()
        if eventTap != nil {
            lock.unlock()
            CGEvent.tapEnable(tap: localTap, enable: false); CFMachPortInvalidate(localTap)
            CGEvent.tapEnable(tap: capTap, enable: false); CFMachPortInvalidate(capTap)
            if let inspTap = inspTap { CGEvent.tapEnable(tap: inspTap, enable: false); CFMachPortInvalidate(inspTap) }
            return
        }
        eventTap = localTap
        captureTap = capTap
        inspectTap = inspTap
        let initCtrl = controllingRemote
        let initInsp = inspectMode
        let t = Thread { [weak self] in
            guard let self = self else { return }
            let localSrc = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, localTap, 0)
            let capSrc = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, capTap, 0)
            let inspSrc = inspTap.map { CFMachPortCreateRunLoopSource(kCFAllocatorDefault, $0, 0) }
            let rl = CFRunLoopGetCurrent()
            self.lock.lock()
            let stillCurrent = (self.eventTap === localTap)
            if stillCurrent {
                self.tapRunLoop = rl
            }
            self.lock.unlock()
            guard stillCurrent else { return }

            CFRunLoopAddSource(rl, localSrc, .commonModes)
            CFRunLoopAddSource(rl, capSrc, .commonModes)
            if let inspSrc = inspSrc { CFRunLoopAddSource(rl, inspSrc, .commonModes) }
            CGEvent.tapEnable(tap: localTap, enable: true)
            CGEvent.tapEnable(tap: capTap, enable: initCtrl)
            if let inspTap = inspTap { CGEvent.tapEnable(tap: inspTap, enable: initInsp) }
            WarpLog.write("Two-tap zero-blocking engine active (local=listenOnly, remoteCapture=on-demand)")
            CFRunLoopRun()
            CFRunLoopRemoveSource(rl, localSrc, .commonModes)
            CFRunLoopRemoveSource(rl, capSrc, .commonModes)
            if let inspSrc = inspSrc { CFRunLoopRemoveSource(rl, inspSrc, .commonModes) }
        }
        t.qualityOfService = .userInteractive
        t.name = "WarpKM-EventTap"
        tapThread = t
        lock.unlock()

        t.start()
    }

    private func uninstallEventTap() {
        forceReleaseToLocal()
        lock.lock()
        let tap = eventTap
        let cap = captureTap
        let insp = inspectTap
        let rl = tapRunLoop
        eventTap = nil
        captureTap = nil
        inspectTap = nil
        tapRunLoop = nil
        tapThread = nil
        lock.unlock()

        if let tap = tap {
            CGEvent.tapEnable(tap: tap, enable: false)
            CFMachPortInvalidate(tap)
        }
        if let cap = cap {
            CGEvent.tapEnable(tap: cap, enable: false)
            CFMachPortInvalidate(cap)
        }
        if let insp = insp {
            CGEvent.tapEnable(tap: insp, enable: false)
            CFMachPortInvalidate(insp)
        }
        if let rl = rl {
            CFRunLoopStop(rl)
        }
    }

    /// Ultra-light passive listenOnly handler for local screen-edge detection (never blocks macOS input!)
    private func handleLocalEdgeEvent(type: CGEventType, event: CGEvent) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            lock.lock()
            let tap = eventTap
            lock.unlock()
            if let tap = tap { CGEvent.tapEnable(tap: tap, enable: true) }
            return Unmanaged.passUnretained(event)
        }

        if event.getIntegerValueField(.eventSourceUserData) == Self.injectedEventTag {
            return Unmanaged.passUnretained(event)
        }

        // Fast scalar-only read (zero KeyBindingsConfig dictionary copies!)
        lock.lock()
        let skip = !enabled || lockToCurrent || controllingRemote || clientControlled || !(role == .macHost || role == .dual)
        if skip {
            lock.unlock()
            return Unmanaged.passUnretained(event)
        }
        let union = cachedDisplaysUnion
        let hadHover = hadEdgeHover
        let curEdge = edge
        let curLegionPortal = legionPortal
        let pxEnabled = pixelEnabled
        let pxEdge = pixelEdge.crossingEdge
        let curPixelPortal = pixelPortal
        let barrier = barrierMs
        let relNs = releasedLocalNs
        lock.unlock()

        let loc = event.location
        // 99.9% fast-path: pointer is away from outer screen edges -> return immediately with zero allocations!
        let nearAnyEdge = (loc.x <= union.minX + 2.0) || (loc.x >= union.maxX - 3.0) || (loc.y <= union.minY + 2.0) || (loc.y >= union.maxY - 3.0)
        if !nearAnyEdge {
            if hadHover {
                lock.lock()
                edgeHoverStartNs = 0
                edgePushAccum = 0
                hadEdgeHover = false
                lock.unlock()
            }
            return Unmanaged.passUnretained(event)
        }

        let now = monotonicNowNs()
        if now &- relNs < 250_000_000 {
            return Unmanaged.passUnretained(event)
        }

        // Never cross mid-drag: the capture tap would swallow the button-up and the warp would
        // carry the drag along (COR-9). Drag events mean a button is down.
        if type == .leftMouseDragged || type == .rightMouseDragged || type == .otherMouseDragged {
            if hadHover {
                lock.lock()
                edgeHoverStartNs = 0
                edgePushAccum = 0
                hadEdgeHover = false
                lock.unlock()
            }
            return Unmanaged.passUnretained(event)
        }

        let dx = event.getDoubleValueField(.mouseEventDeltaX)
        let dy = event.getDoubleValueField(.mouseEventDeltaY)

        func checkEdge(_ e: CrossingEdge, portal: EdgePortal) -> (hit: Bool, push: Double, norm: UInt16) {
            switch e {
            case .left:
                if loc.x <= union.minX + 1.0 && dx < 0 {
                    lock.lock(); let d = displayContaining(loc, in: cachedDisplayRects); lock.unlock()
                    if abs(d.minX - union.minX) < 2.0 {
                        let hostFrac = min(max((loc.y - d.minY) / max(1.0, d.height - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            return (true, -dx, portal.hostToRemoteNormU16(hostFrac))
                        }
                    }
                }
            case .right:
                if loc.x >= union.maxX - 2.0 && dx > 0 {
                    lock.lock(); let d = displayContaining(loc, in: cachedDisplayRects); lock.unlock()
                    if abs(d.maxX - union.maxX) < 2.0 {
                        let hostFrac = min(max((loc.y - d.minY) / max(1.0, d.height - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            return (true, dx, portal.hostToRemoteNormU16(hostFrac))
                        }
                    }
                }
            case .top:
                if loc.y <= union.minY + 1.0 && dy < 0 {
                    lock.lock(); let d = displayContaining(loc, in: cachedDisplayRects); lock.unlock()
                    if abs(d.minY - union.minY) < 2.0 {
                        let hostFrac = min(max((loc.x - d.minX) / max(1.0, d.width - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            return (true, -dy, portal.hostToRemoteNormU16(hostFrac))
                        }
                    }
                }
            case .bottom:
                if loc.y >= union.maxY - 2.0 && dy > 0 {
                    lock.lock(); let d = displayContaining(loc, in: cachedDisplayRects); lock.unlock()
                    if abs(d.maxY - union.maxY) < 2.0 {
                        let hostFrac = min(max((loc.x - d.minX) / max(1.0, d.width - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            return (true, dy, portal.hostToRemoteNormU16(hostFrac))
                        }
                    }
                }
            }
            return (false, 0.0, 32768)
        }

        var matchedTarget: RemoteTarget? = nil
        var matchedEdge: CrossingEdge = curEdge
        var pushAmt = 0.0
        var norm: UInt16 = 32768

        // Cross only to a peer that is alive and says it takes control (COR-1).
        let legionCheck = checkEdge(curEdge, portal: curLegionPortal)
        if legionCheck.hit && udp.isPeerAlive(target: .legion) && udp.peerAcceptsControl(target: .legion) {
            matchedTarget = .legion; matchedEdge = curEdge; pushAmt = legionCheck.push; norm = legionCheck.norm
        } else if pxEnabled, let pEdge = pxEdge {
            // Works on any distinct edge, AND even on a shared edge when portals don't overlap!
            let pixelCheck = checkEdge(pEdge, portal: curPixelPortal)
            if pixelCheck.hit && udp.isPeerAlive(target: .pixel) && udp.peerAcceptsControl(target: .pixel) {
                matchedTarget = .pixel; matchedEdge = pEdge; pushAmt = pixelCheck.push; norm = pixelCheck.norm
            }
        }

        if let target = matchedTarget {
            lock.lock()
            hadEdgeHover = true
            if pendingEdgeTarget != target {
                pendingEdgeTarget = target
                edgeHoverStartNs = 0
                edgePushAccum = 0
            }
            if barrier > 0 && edgeHoverStartNs == 0 {
                edgeHoverStartNs = now
            }
            edgePushAccum += pushAmt
            let crossed: Bool
            if barrier <= 0 {
                crossed = edgePushAccum >= 10.0
            } else {
                let elapsedMs = Int((now &- edgeHoverStartNs) / 1_000_000)
                crossed = elapsedMs >= barrier && edgePushAccum >= 4.0
            }
            if crossed {
                edgeHoverStartNs = 0
                edgePushAccum = 0
                hadEdgeHover = false
            }
            lock.unlock()
            if crossed {
                enterRemote(target: target, edge: matchedEdge, normPos: norm, crossingLocation: loc)
            }
        } else if hadHover {
            lock.lock()
            edgeHoverStartNs = 0
            edgePushAccum = 0
            hadEdgeHover = false
            lock.unlock()
        }
        return Unmanaged.passUnretained(event)
    }

    private func handleInspectEvent(type: CGEventType, event: CGEvent) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            lock.lock()
            let insp = inspectTap; let on = inspectMode
            lock.unlock()
            if let insp = insp, on { CGEvent.tapEnable(tap: insp, enable: true) }
            return Unmanaged.passUnretained(event)
        }
        lock.lock()
        let active = inspectMode && !controllingRemote && !clientControlled
        let cfgBindings = bindings
        lock.unlock()
        guard active else { return Unmanaged.passUnretained(event) }

        if type == .keyDown {
            if event.getIntegerValueField(.keyboardEventAutorepeat) != 0 {
                return Unmanaged.passUnretained(event)
            }
            let kc = UInt16(event.getIntegerValueField(.keyboardEventKeycode))
            let info = cfgBindings.describeMacKeyMapping(kc)
            onInputInspected?(InspectedInputEvent(
                timestamp: Date(), kind: "KEY", sourceText: info.source, targetText: info.output,
                highlightedModSlot: info.modSlot, highlightedMouseSlot: nil
            ))
        } else if type == .flagsChanged {
            let kc = UInt16(event.getIntegerValueField(.keyboardEventKeycode))
            if isMacModifierDown(kc: kc, flags: event.flags) {
                let info = cfgBindings.describeMacKeyMapping(kc)
                onInputInspected?(InspectedInputEvent(
                    timestamp: Date(), kind: "MOD", sourceText: info.source, targetText: info.output,
                    highlightedModSlot: info.modSlot, highlightedMouseSlot: nil
                ))
            }
        } else if type == .otherMouseDown {
            let btnNum = event.getIntegerValueField(.mouseEventButtonNumber)
            let info = cfgBindings.describeMouseButtonMapping(btnNum)
            onInputInspected?(InspectedInputEvent(
                timestamp: Date(), kind: "MOUSE", sourceText: info.source, targetText: info.output,
                highlightedModSlot: nil, highlightedMouseSlot: info.mouseSlot
            ))
        }
        return Unmanaged.passUnretained(event)
    }

    private func handleCGEvent(type: CGEventType, event: CGEvent) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            lock.lock()
            let cap = captureTap; let ctrl = controllingRemote
            lock.unlock()
            if let cap = cap, ctrl {
                CGEvent.tapEnable(tap: cap, enable: true)
            }
            return Unmanaged.passUnretained(event)
        }

        // Never intercept events that WarpKM itself injected as Client!
        if event.getIntegerValueField(.eventSourceUserData) == Self.injectedEventTag {
            return Unmanaged.passUnretained(event)
        }

        lock.lock()
        let isCtrl = controllingRemote
        let isClient = clientControlled
        let isEnabled = enabled
        let curRole = role
        guard isCtrl && isEnabled && !isClient && (curRole == .macHost || curRole == .dual) else {
            let cap = captureTap
            lock.unlock()
            if let cap = cap { CGEvent.tapEnable(tap: cap, enable: false) }
            return Unmanaged.passUnretained(event)
        }
        let rate = pollingRate
        let sens = sensitivity
        let anchor = anchorPoint
        let ctrlTarget = activeRemoteTarget
        let spikeConsumed = warpSpikeConsumed
        let warpNs = lastWarpNs
        let expDX = warpExpectedDX
        let expDY = warpExpectedDY
        lock.unlock()

        // MARK: Controlling Remote Mode — Capture & Forward Everything!
        switch type {
        case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
            let rawDX = event.getDoubleValueField(.mouseEventDeltaX)
            let rawDY = event.getDoubleValueField(.mouseEventDeltaY)
            let loc = event.location
            let now = monotonicNowNs()

            // Warp-spike shield: drop synthetic (anchor - preWarpPos) delta emitted by macOS CGWarpMouseCursorPosition!
            if !spikeConsumed {
                let warpAge = now &- warpNs
                if warpAge < 500_000_000 {
                    let mag = max(abs(rawDX), abs(rawDY))
                    let matchesExpX = abs(expDX) > 80.0 && (rawDX * expDX > 0) && abs(rawDX - expDX) < max(80.0, abs(expDX) * 0.45)
                    let matchesExpY = abs(expDY) > 80.0 && (rawDY * expDY > 0) && abs(rawDY - expDY) < max(80.0, abs(expDY) * 0.45)
                    if mag > 120.0 || matchesExpX || matchesExpY || (warpAge < 25_000_000 && mag > 45.0) {
                        if mag > 80.0 || matchesExpX || matchesExpY {
                            lock.lock()
                            warpSpikeConsumed = true
                            lock.unlock()
                        }
                        return nil
                    }
                    if warpAge >= 25_000_000 && abs(loc.x - anchor.x) < 30.0 && abs(loc.y - anchor.y) < 30.0 {
                        lock.lock()
                        warpSpikeConsumed = true
                        lock.unlock()
                    }
                } else {
                    lock.lock()
                    warpSpikeConsumed = true
                    lock.unlock()
                }
            }

            // Strict zero-drift cursor lock: if macOS ever lets the hardware cursor slip off
            // anchor (>12px), immediately re-lock dissociation, re-anchor, and reinforce invisible cursor.
            if abs(loc.x - anchor.x) > 12.0 || abs(loc.y - anchor.y) > 12.0 {
                lock.lock()
                let shouldRelock = (now &- lastRelockNs) > 60_000_000
                if shouldRelock {
                    lastRelockNs = now
                    lastWarpNs = now
                    warpExpectedDX = Double(anchor.x - loc.x)
                    warpExpectedDY = Double(anchor.y - loc.y)
                    warpSpikeConsumed = false
                }
                lock.unlock()
                if shouldRelock {
                    Self.enableBackgroundCursorControl()
                    CGWarpMouseCursorPosition(anchor)
                    CGAssociateMouseAndMouseCursorPosition(0)
                    cursorShield.reinforceHiddenCursor()
                }
            }

            let dx = rawDX * sens
            let dy = rawDY * sens

            if dx != 0 || dy != 0 {
                // Keep true uncoalesced Raw on USB4/TB4 wired links; over Wi-Fi/Tailscale, coalesce
                // 8K mouse reports (500Hz PC / 250Hz Pixel) to eliminate A-MPDU burst jitter & UHID stalls.
                let effectiveHz: Int
                if rate == .raw {
                    effectiveHz = udp.isActiveControlTargetWired() ? 0 : (ctrlTarget == .pixel ? 250 : 500)
                } else if ctrlTarget == .pixel && rate.rawValue > 500 {
                    effectiveHz = 500
                } else {
                    effectiveHz = rate.rawValue
                }

                if effectiveHz <= 0 {
                    let ix = Int16(clamping: Int(dx.rounded()))
                    let iy = Int16(clamping: Int(dy.rounded()))
                    if ix != 0 || iy != 0 {
                        lock.lock()
                        packetsSentThisSec += 1
                        lock.unlock()
                        udp.sendMouseRel(dx: ix, dy: iy)
                    }
                } else {
                    let intervalNs = UInt64(1_000_000_000 / max(100, effectiveHz))
                    var sendNow: (Int16, Int16)? = nil
                    var scheduleDelayNs: UInt64? = nil

                    lock.lock()
                    accumDX += dx
                    accumDY += dy
                    let elapsed = now &- lastMouseSendNs
                    if elapsed >= intervalNs {
                        let ix = Int16(clamping: Int(accumDX.rounded(.towardZero)))
                        let iy = Int16(clamping: Int(accumDY.rounded(.towardZero)))
                        if ix != 0 || iy != 0 {
                            accumDX -= Double(ix)
                            accumDY -= Double(iy)
                            lastMouseSendNs = now
                            packetsSentThisSec += 1
                            sendNow = (ix, iy)
                        }
                    } else if !flushScheduled {
                        flushScheduled = true
                        scheduleDelayNs = intervalNs - elapsed
                    }
                    lock.unlock()

                    if let (ix, iy) = sendNow {
                        udp.sendMouseRel(dx: ix, dy: iy)
                    } else if let waitNs = scheduleDelayNs {
                        flushQueue.asyncAfter(deadline: .now() + .nanoseconds(Int(waitNs))) { [weak self] in
                            self?.flushPendingMouseDelta()
                        }
                    }
                }
            }
            return nil

        case .leftMouseDown:
            udp.sendMouseBtn(button: 0, down: true)
            return nil
        case .leftMouseUp:
            udp.sendMouseBtn(button: 0, down: false)
            return nil
        case .rightMouseDown:
            udp.sendMouseBtn(button: 1, down: true)
            return nil
        case .rightMouseUp:
            udp.sendMouseBtn(button: 1, down: false)
            return nil
        case .otherMouseDown, .otherMouseUp:
            let btnNum = event.getIntegerValueField(.mouseEventButtonNumber)
            let isDown = (type == .otherMouseDown)
            if ctrlTarget == .pixel {
                // Pixel uses native Android Back/Forward/Middle mouse buttons rather than Windows macros.
                let nativeBtn: UInt8 = btnNum == 2 ? 2 : (btnNum == 3 ? 3 : 4)
                udp.sendMouseBtn(button: nativeBtn, down: isDown)
                return nil
            }
            lock.lock(); let cfgBindings = bindings; lock.unlock()
            if let slot = MouseButtonSlot.from(cgButtonNumber: btnNum) {
                let act = cfgBindings.action(for: slot)
                if let nativeBtn = act.nativeMouseBtn {
                    udp.sendMouseBtn(button: nativeBtn, down: isDown)
                } else if let combo = act.keyComboHID {
                    if isDown {
                        lock.lock()
                        activeMouseComboKeys[btnNum] = combo
                        lock.unlock()
                        for hid in combo {
                            udp.sendKey(hidUsage: hid, down: true)
                        }
                    } else {
                        lock.lock()
                        let toRelease = activeMouseComboKeys.removeValue(forKey: btnNum) ?? combo
                        lock.unlock()
                        for hid in toRelease.reversed() {
                            udp.sendKey(hidUsage: hid, down: false)
                        }
                    }
                }
                // .disabled -> swallow without forwarding
            } else {
                let fallback: UInt8 = btnNum == 2 ? 2 : (btnNum == 3 ? 3 : 4)
                udp.sendMouseBtn(button: fallback, down: isDown)
            }
            return nil

        case .scrollWheel:
            let isCont = event.getIntegerValueField(.scrollWheelEventIsContinuous) != 0
            let dy: Int16
            let dx: Int16
            if isCont {
                dy = Int16(clamping: Int(event.getIntegerValueField(.scrollWheelEventPointDeltaAxis1)))
                dx = Int16(clamping: Int(event.getIntegerValueField(.scrollWheelEventPointDeltaAxis2)))
            } else {
                dy = Int16(clamping: Int(event.getIntegerValueField(.scrollWheelEventDeltaAxis1)))
                dx = Int16(clamping: Int(event.getIntegerValueField(.scrollWheelEventDeltaAxis2)))
            }
            if dx != 0 || dy != 0 {
                udp.sendMouseWheel(dx: dx, dy: dy, isContinuous: isCont)
            }
            return nil

        case .keyDown, .keyUp:
            let kc = UInt16(event.getIntegerValueField(.keyboardEventKeycode))
            let flags = event.flags
            if type == .keyUp {
                lock.lock()
                if localKeysHeldAtEnter.remove(kc) != nil { localKeyUpsOwed.insert(kc) }
                lock.unlock()
            }
            if type == .keyDown && kc == 0x35 {
                lock.lock()
                let phys = heldPhysicalMacModifiers
                lock.unlock()
                let hasCtrl = flags.contains(.maskControl) || phys.contains(0x3B) || phys.contains(0x3E)
                let hasOpt  = flags.contains(.maskAlternate) || phys.contains(0x3A) || phys.contains(0x3D)
                let hasCmd  = flags.contains(.maskCommand) || phys.contains(0x37) || phys.contains(0x36)
                if hasCtrl && hasOpt && hasCmd {
                    forceReleaseToLocal()
                    return nil
                }
            }
            if ctrlTarget == .pixel {
                lock.lock(); let swapCC = swapCmdCtrl; lock.unlock()
                if let hid = KeyCodeMapper.toHID(macKeyCode: kc, swapCmdCtrl: swapCC) {
                    udp.sendKey(hidUsage: hid, down: type == .keyDown)
                }
            } else {
                lock.lock(); let cfgBindings = bindings; lock.unlock()
                if let hid = cfgBindings.mapMacKeyToHID(kc) {
                    udp.sendKey(hidUsage: hid, down: type == .keyDown)
                }
            }
            return nil

        case .flagsChanged:
            let kc = UInt16(event.getIntegerValueField(.keyboardEventKeycode))
            let flags = event.flags
            let isDown = isMacModifierDown(kc: kc, flags: flags)

            lock.lock()
            if isDown {
                heldPhysicalMacModifiers.insert(kc)
            } else {
                heldPhysicalMacModifiers.remove(kc)
                if localKeysHeldAtEnter.remove(kc) != nil { localKeyUpsOwed.insert(kc) }
            }
            let cfgBindings = bindings
            let swapCC = swapCmdCtrl
            lock.unlock()

            let mappedHid: UInt16? = (ctrlTarget == .pixel)
                ? KeyCodeMapper.toHID(macKeyCode: kc, swapCmdCtrl: swapCC)
                : cfgBindings.mapMacKeyToHID(kc)

            if let hid = mappedHid {
                if kc == 0x39 {
                    // macOS emits a single .flagsChanged toggle per CapsLock press; send a clean tap so
                    // Windows/Android toggle CapsLock properly instead of sticking DOWN until the next press.
                    udp.sendKey(hidUsage: hid, down: true)
                    udp.sendKey(hidUsage: hid, down: false)
                    return nil
                }
                lock.lock()
                let wasDown = heldModifiers.contains(hid)
                if isDown { heldModifiers.insert(hid) } else { heldModifiers.remove(hid) }
                lock.unlock()
                if isDown != wasDown {
                    udp.sendKey(hidUsage: hid, down: isDown)
                }
            }
            return nil

        default:
            return Unmanaged.passUnretained(event)
        }
    }

    // MARK: - Client Mode (Mac Receiving Input from PC Host)

    private func handleClientEnter(hostEdge: CrossingEdge, normPos: UInt16) {
        let now = monotonicNowNs()
        // Without Accessibility trust (reset by every ad hoc rebuild) CGEvent.post drops injected
        // events silently, so the Mac must not take control (COR-29). Checked live, once per ENTER.
        let trusted = Self.hasAccessibilityPermission(prompt: false)
        lock.lock()
        axTrusted = trusted
        let canClient = enabled && (role == .macClient || role == .dual) && !controllingRemote && trusted
        let ourEdge = hostEdge.opposite
        guard canClient else {
            lock.unlock()
            // Refuse out loud so the host releases at once instead of capturing into the void (COR-1).
            if trusted {
                WarpLog.write("[client] ENTER refused: paused, Host-only role, or controlling another peer")
            } else {
                WarpLog.write("[client] ENTER refused: WarpKM has no Accessibility permission, so injected input would be dropped")
            }
            udp.sendEnterReject(ourEdge: ourEdge, normPos: normPos)
            return
        }

        // Deduplicate 3x redundant Wi-Fi ENTER copies
        if clientControlled && clientReturnEdge == ourEdge && (now &- clientEnteredNs) < 120_000_000 {
            lock.unlock()
            udp.sendEnterAck() // already controlled by this host: the session stands
            return
        }

        let union = cachedDisplaysUnion
        let rects = cachedDisplayRects
        let frac = legionPortal.remoteToHostFrac(normPos)
        var pt: CGPoint
        switch ourEdge {
        case .left:
            let d = rects.min(by: { $0.minX < $1.minX }) ?? union
            pt = CGPoint(x: d.minX + 14, y: d.minY + frac * (d.height - 1))
        case .right:
            let d = rects.max(by: { $0.maxX < $1.maxX }) ?? union
            pt = CGPoint(x: d.maxX - 15, y: d.minY + frac * (d.height - 1))
        case .top:
            let d = rects.min(by: { $0.minY < $1.minY }) ?? union
            pt = CGPoint(x: d.minX + frac * (d.width - 1), y: d.minY + 14)
        case .bottom:
            let d = rects.max(by: { $0.maxY < $1.maxY }) ?? union
            pt = CGPoint(x: d.minX + frac * (d.width - 1), y: d.maxY - 15)
        }
        clientControlled = true
        clientReturnEdge = ourEdge
        clientEdgeHoverStartNs = 0
        clientEdgeAccum = 0
        clientEnteredNs = now
        clientCursor = pt
        clientHeldButtons.removeAll()
        clientHeldMacKeys.removeAll()
        clientModifierFlags = []
        lock.unlock()

        udp.sendEnterAck()
        CGAssociateMouseAndMouseCursorPosition(1)
        CGWarpMouseCursorPosition(pt)
        CGDisplayShowCursor(CGMainDisplayID())
        updateSafetyTimerCadence(fast: true)
        onClientStateChanged?(true)
    }

    private func handleClientMouseRel(dx: Int16, dy: Int16) {
        lock.lock()
        let canClient = enabled && (role == .macClient || role == .dual) && clientControlled && !controllingRemote
        guard canClient else { lock.unlock(); return }
        let sens = sensitivity
        let rEdge = clientReturnEdge
        let entered = clientEnteredNs
        let barrier = barrierMs
        let union = cachedDisplaysUnion
        let mods = clientModifierFlags
        let syncClip = clipboardSync

        let moveType: CGEventType
        let moveBtn: CGMouseButton
        let heldOtherBtn: UInt8?
        if clientHeldButtons.contains(0) {
            moveType = .leftMouseDragged; moveBtn = .left; heldOtherBtn = nil
        } else if clientHeldButtons.contains(1) {
            moveType = .rightMouseDragged; moveBtn = .right; heldOtherBtn = nil
        } else if !clientHeldButtons.isEmpty {
            moveType = .otherMouseDragged; moveBtn = .center
            heldOtherBtn = clientHeldButtons.first(where: { $0 >= 2 })
        } else {
            moveType = .mouseMoved; moveBtn = .left; heldOtherBtn = nil
        }

        let nowNs = monotonicNowNs()
        // Defense-in-depth: drop any giant host warp-jump spike right after ENTER
        if (nowNs &- entered) < 80_000_000 && (abs(Int(dx)) > 400 || abs(Int(dy)) > 400) {
            lock.unlock()
            return
        }

        let scaledDX = Double(dx) * sens
        let scaledDY = Double(dy) * sens
        let next = Self.clampToDisplays(CGPoint(x: clientCursor.x + scaledDX, y: clientCursor.y + scaledDY),
                                        rects: cachedDisplayRects, union: union)
        clientCursor = next

        var shouldLeave = false
        var leaveNorm: UInt16 = 32768
        if nowNs &- entered > 120_000_000 {
            var pushing = false
            var pushAmt = 0.0
            let portal = legionPortal
            switch rEdge {
            case .left:
                if next.x <= union.minX + 0.5 && dx < 0 {
                    let d = displayContaining(next, in: cachedDisplayRects)
                    if abs(d.minX - union.minX) < 2.0 {
                        let hostFrac = min(max((next.y - d.minY) / max(1.0, d.height - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            pushing = true; pushAmt = Double(-dx)
                            leaveNorm = portal.hostToRemoteNormU16(hostFrac)
                        }
                    }
                }
            case .right:
                if next.x >= union.maxX - 1.5 && dx > 0 {
                    let d = displayContaining(next, in: cachedDisplayRects)
                    if abs(d.maxX - union.maxX) < 2.0 {
                        let hostFrac = min(max((next.y - d.minY) / max(1.0, d.height - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            pushing = true; pushAmt = Double(dx)
                            leaveNorm = portal.hostToRemoteNormU16(hostFrac)
                        }
                    }
                }
            case .top:
                if next.y <= union.minY + 0.5 && dy < 0 {
                    let d = displayContaining(next, in: cachedDisplayRects)
                    if abs(d.minY - union.minY) < 2.0 {
                        let hostFrac = min(max((next.x - d.minX) / max(1.0, d.width - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            pushing = true; pushAmt = Double(-dy)
                            leaveNorm = portal.hostToRemoteNormU16(hostFrac)
                        }
                    }
                }
            case .bottom:
                if next.y >= union.maxY - 1.5 && dy > 0 {
                    let d = displayContaining(next, in: cachedDisplayRects)
                    if abs(d.maxY - union.maxY) < 2.0 {
                        let hostFrac = min(max((next.x - d.minX) / max(1.0, d.width - 1.0), 0.0), 1.0)
                        if portal.contains(hostFrac) {
                            pushing = true; pushAmt = Double(dy)
                            leaveNorm = portal.hostToRemoteNormU16(hostFrac)
                        }
                    }
                }
            }
            if pushing {
                if barrier > 0 && clientEdgeHoverStartNs == 0 {
                    clientEdgeHoverStartNs = nowNs
                }
                clientEdgeAccum += pushAmt
                if barrier <= 0 {
                    if clientEdgeAccum >= 12.0 {
                        shouldLeave = true
                        clientEdgeAccum = 0
                        clientEdgeHoverStartNs = 0
                    }
                } else {
                    let elapsedMs = Int((nowNs &- clientEdgeHoverStartNs) / 1_000_000)
                    if elapsedMs >= barrier && clientEdgeAccum >= 8.0 {
                        shouldLeave = true
                        clientEdgeAccum = 0
                        clientEdgeHoverStartNs = 0
                    }
                }
            } else {
                clientEdgeAccum = 0
                clientEdgeHoverStartNs = 0
            }
        }
        lock.unlock()

        if shouldLeave {
            releaseAllClientInjected()
            if syncClip { pushLocalClipboard(target: .legion) }
            udp.sendLeave(target: .legion, edge: rEdge, normPos: leaveNorm)
            onClientStateChanged?(false)
            return
        }

        if let ev = CGEvent(mouseEventSource: nil, mouseType: moveType, mouseCursorPosition: next, mouseButton: moveBtn) {
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
            ev.setIntegerValueField(.mouseEventDeltaX, value: Int64(scaledDX.rounded()))
            ev.setIntegerValueField(.mouseEventDeltaY, value: Int64(scaledDY.rounded()))
            if let btnNum = heldOtherBtn {
                ev.setIntegerValueField(.mouseEventButtonNumber, value: Int64(btnNum))
            }
            ev.flags = mods
            ev.post(tap: .cghidEventTap)
        }
    }

    private func handleClientMouseBtn(btn: UInt8, down: Bool) {
        let now = monotonicNowNs()
        lock.lock()
        let canClient = enabled && (role == .macClient || role == .dual) && (clientControlled || (!down && clientHeldButtons.contains(btn))) && !controllingRemote
        guard canClient else { lock.unlock(); return }
        let pt = clientCursor
        let mods = clientModifierFlags
        if down {
            clientHeldButtons.insert(btn)
            if btn == lastClickBtn && (now &- lastClickNs) < 500_000_000 && hypot(pt.x - lastClickPos.x, pt.y - lastClickPos.y) <= 5.0 {
                clickCount = min(clickCount + 1, 3)
            } else {
                clickCount = 1
            }
            lastClickNs = now
            lastClickPos = pt
            lastClickBtn = btn
        } else {
            clientHeldButtons.remove(btn)
        }
        let cc = clickCount
        lock.unlock()

        let mType: CGEventType
        let mBtn: CGMouseButton
        switch btn {
        case 0: mType = down ? .leftMouseDown : .leftMouseUp; mBtn = .left
        case 1: mType = down ? .rightMouseDown : .rightMouseUp; mBtn = .right
        default: mType = down ? .otherMouseDown : .otherMouseUp; mBtn = .center
        }
        if let ev = CGEvent(mouseEventSource: nil, mouseType: mType, mouseCursorPosition: pt, mouseButton: mBtn) {
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
            ev.setIntegerValueField(.mouseEventClickState, value: cc)
            if btn >= 2 {
                ev.setIntegerValueField(.mouseEventButtonNumber, value: Int64(btn))
            }
            ev.flags = mods
            ev.post(tap: .cghidEventTap)
        }
    }

    private func handleClientMouseWheel(dx: Int16, dy: Int16, flags: UInt8) {
        lock.lock()
        let canClient = enabled && (role == .macClient || role == .dual) && clientControlled && !controllingRemote
        let mods = clientModifierFlags
        lock.unlock()
        guard canClient else { return }

        let units: CGScrollEventUnit = (flags & 1) != 0 ? .pixel : .line
        if let ev = CGEvent(scrollWheelEvent2Source: nil, units: units, wheelCount: 2, wheel1: Int32(dy), wheel2: Int32(dx), wheel3: 0) {
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
            ev.flags = mods
            ev.post(tap: .cghidEventTap)
        }
    }

    // Apple IOLLEvent.h device-dependent left/right modifier masks + NX_NONCOALESCEDMASK.
    // macOS apps with side-specific modifier hotkeys (e.g. Hex bound to Right Option) inspect
    // these low 16 bits on .flagsChanged CGEvents in addition to the generic .maskAlternate bit.
    private static let nxDeviceLCtlMask: UInt64   = 0x0000_0001 // NX_DEVICELCTLKEYMASK
    private static let nxDeviceLShiftMask: UInt64 = 0x0000_0002 // NX_DEVICELSHIFTKEYMASK
    private static let nxDeviceRShiftMask: UInt64 = 0x0000_0004 // NX_DEVICERSHIFTKEYMASK
    private static let nxDeviceLCmdMask: UInt64   = 0x0000_0008 // NX_DEVICELCMDKEYMASK
    private static let nxDeviceRCmdMask: UInt64   = 0x0000_0010 // NX_DEVICERCMDKEYMASK
    private static let nxDeviceLAltMask: UInt64   = 0x0000_0020 // NX_DEVICELALTKEYMASK
    private static let nxDeviceRAltMask: UInt64   = 0x0000_0040 // NX_DEVICERALTKEYMASK
    private static let nxDeviceRCtlMask: UInt64   = 0x0000_2000 // NX_DEVICERCTLKEYMASK
    private static let nxNonCoalescedMask: UInt64 = 0x0000_0100 // NX_NONCOALESCEDMASK

    private func deviceModifierMask(forMacKeyCode kc: UInt16) -> UInt64 {
        switch kc {
        case 0x3B: return Self.nxDeviceLCtlMask
        case 0x3E: return Self.nxDeviceRCtlMask
        case 0x38: return Self.nxDeviceLShiftMask
        case 0x3C: return Self.nxDeviceRShiftMask
        case 0x37: return Self.nxDeviceLCmdMask
        case 0x36: return Self.nxDeviceRCmdMask
        case 0x3A: return Self.nxDeviceLAltMask
        case 0x3D: return Self.nxDeviceRAltMask
        default:   return 0
        }
    }

    private static func anyMouseButtonDown() -> Bool {
        let state = CGEventSourceStateID.combinedSessionState
        return CGEventSource.buttonState(state, button: .left)
            || CGEventSource.buttonState(state, button: .right)
            || CGEventSource.buttonState(state, button: .center)
    }

    /// Virtual key codes (0-127) that are down right now, excluding CapsLock, whose state is a toggle.
    private static func locallyHeldKeyCodes() -> Set<UInt16> {
        var held: Set<UInt16> = []
        for kc: UInt16 in 0..<128 where kc != 0x39 {
            if CGEventSource.keyState(.combinedSessionState, key: CGKeyCode(kc)) {
                held.insert(kc)
            }
        }
        return held
    }

    /// Posts the key-ups the capture tap swallowed for keys that were down when capture began, so
    /// the Mac does not keep them (or their modifier flags) logically down after return (COR-9).
    private func postLocalKeyUps(_ keys: [UInt16]) {
        guard !keys.isEmpty else { return }
        for kc in keys {
            if let ev = CGEvent(keyboardEventSource: nil, virtualKey: kc, keyDown: false) {
                ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
                if modifierFlag(forMacKeyCode: kc) != nil {
                    ev.type = .flagsChanged
                    ev.flags = CGEventFlags(rawValue: Self.nxNonCoalescedMask)
                }
                ev.post(tap: .cghidEventTap)
            }
        }
        WarpLog.write("[host] released \(keys.count) key(s) held across the crossing")
    }

    private func isMacModifierDown(kc: UInt16, flags: CGEventFlags) -> Bool {
        let raw = flags.rawValue
        let devMask = deviceModifierMask(forMacKeyCode: kc)
        switch kc {
        case 0x38, 0x3C:
            let both = Self.nxDeviceLShiftMask | Self.nxDeviceRShiftMask
            return (raw & both) != 0 ? (raw & devMask) != 0 : flags.contains(.maskShift)
        case 0x3B, 0x3E:
            let both = Self.nxDeviceLCtlMask | Self.nxDeviceRCtlMask
            return (raw & both) != 0 ? (raw & devMask) != 0 : flags.contains(.maskControl)
        case 0x3A, 0x3D:
            let both = Self.nxDeviceLAltMask | Self.nxDeviceRAltMask
            return (raw & both) != 0 ? (raw & devMask) != 0 : flags.contains(.maskAlternate)
        case 0x37, 0x36:
            let both = Self.nxDeviceLCmdMask | Self.nxDeviceRCmdMask
            return (raw & both) != 0 ? (raw & devMask) != 0 : flags.contains(.maskCommand)
        case 0x39:       return flags.contains(.maskAlphaShift)
        case 0x3F:       return flags.contains(.maskSecondaryFn)
        default:         return false
        }
    }

    private func modifierFlag(forMacKeyCode kc: UInt16) -> CGEventFlags? {
        switch kc {
        case 0x38, 0x3C: return .maskShift
        case 0x3B, 0x3E: return .maskControl
        case 0x3A, 0x3D: return .maskAlternate
        case 0x37, 0x36: return .maskCommand
        case 0x39: return .maskAlphaShift
        case 0x3F: return .maskSecondaryFn
        default: return nil
        }
    }

    private func rebuildClientModifierFlagsLocked() {
        var raw: UInt64 = 0
        if clientModifierFlags.contains(.maskAlphaShift) {
            raw |= CGEventFlags.maskAlphaShift.rawValue
        }
        for kc in clientHeldMacKeys {
            if let f = modifierFlag(forMacKeyCode: kc), kc != 0x39 {
                raw |= f.rawValue
            }
            raw |= deviceModifierMask(forMacKeyCode: kc)
        }
        clientModifierFlags = CGEventFlags(rawValue: raw)
    }

    private func handleClientKey(hid: UInt16, down: Bool) {
        if let nxKey = KeyCodeMapper.mediaNXKeyType(forHID: hid) {
            lock.lock()
            let canClient = enabled && (role == .macClient || role == .dual) && clientControlled && !controllingRemote
            lock.unlock()
            guard canClient else { return }
            let flagsRaw: UInt = down ? 0x0A00 : 0x0B00
            let data1 = (Int(nxKey) << 16) | ((down ? 0x0A : 0x0B) << 8)
            if let nsEv = NSEvent.otherEvent(
                with: .systemDefined,
                location: .zero,
                modifierFlags: NSEvent.ModifierFlags(rawValue: flagsRaw),
                timestamp: 0,
                windowNumber: 0,
                context: nil,
                subtype: 8,
                data1: data1,
                data2: -1
            ), let cgEv = nsEv.cgEvent {
                cgEv.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
                cgEv.post(tap: .cghidEventTap)
            }
            return
        }

        lock.lock()
        // Host owns outbound remapping; Client injects the received HID usage verbatim (1:1).
        guard let macKC = KeyCodeMapper.toMac(hidUsage: hid) else {
            lock.unlock()
            return
        }
        let canClient = enabled && (role == .macClient || role == .dual) && (clientControlled || (!down && clientHeldMacKeys.contains(macKC))) && !controllingRemote
        guard canClient else { lock.unlock(); return }

        let modFlag = modifierFlag(forMacKeyCode: macKC)
        if modFlag != nil && macKC != 0x39 {
            // Deduplicate repeated modifier down/up packets (e.g. Windows key-repeat on held Right Alt)
            // so macOS hold/double-tap shortcut listeners like Hex see exact single transitions.
            if down {
                if clientHeldMacKeys.contains(macKC) {
                    lock.unlock()
                    return
                }
                clientHeldMacKeys.insert(macKC)
            } else {
                if !clientHeldMacKeys.contains(macKC) {
                    lock.unlock()
                    return
                }
                clientHeldMacKeys.remove(macKC)
            }
            rebuildClientModifierFlagsLocked()
        } else if macKC == 0x39 {
            if down {
                if clientHeldMacKeys.contains(macKC) {
                    lock.unlock()
                    return
                }
                clientHeldMacKeys.insert(macKC)
                if clientModifierFlags.contains(.maskAlphaShift) {
                    clientModifierFlags.remove(.maskAlphaShift)
                } else {
                    clientModifierFlags.insert(.maskAlphaShift)
                }
            } else {
                clientHeldMacKeys.remove(macKC)
            }
        } else {
            if down {
                clientHeldMacKeys.insert(macKC)
            } else {
                clientHeldMacKeys.remove(macKC)
            }
        }
        let flagsNow = clientModifierFlags
        lock.unlock()

        if let ev = CGEvent(keyboardEventSource: nil, virtualKey: macKC, keyDown: down) {
            ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
            if modFlag != nil {
                ev.type = .flagsChanged
                ev.flags = CGEventFlags(rawValue: flagsNow.rawValue | Self.nxNonCoalescedMask)
            } else {
                ev.flags = flagsNow
            }
            ev.post(tap: .cghidEventTap)
        }
    }

    private func releaseAllClientInjected() {
        lock.lock()
        let pt = clientCursor
        let btns = Array(clientHeldButtons)
        let keys = Array(clientHeldMacKeys)
        let hadMods = !clientModifierFlags.isEmpty
        clientControlled = false
        clientEdgeHoverStartNs = 0
        clientEdgeAccum = 0
        clientHeldButtons.removeAll()
        clientHeldMacKeys.removeAll()
        clientModifierFlags = []
        lock.unlock()

        for b in btns {
            let mType: CGEventType = b == 0 ? .leftMouseUp : (b == 1 ? .rightMouseUp : .otherMouseUp)
            let mBtn: CGMouseButton = b == 0 ? .left : (b == 1 ? .right : .center)
            if let ev = CGEvent(mouseEventSource: nil, mouseType: mType, mouseCursorPosition: pt, mouseButton: mBtn) {
                ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
                if b >= 2 {
                    ev.setIntegerValueField(.mouseEventButtonNumber, value: Int64(b))
                }
                ev.post(tap: .cghidEventTap)
            }
        }
        for kc in keys {
            if let ev = CGEvent(keyboardEventSource: nil, virtualKey: kc, keyDown: false) {
                ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
                if modifierFlag(forMacKeyCode: kc) != nil {
                    ev.type = .flagsChanged
                    ev.flags = CGEventFlags(rawValue: Self.nxNonCoalescedMask)
                }
                ev.post(tap: .cghidEventTap)
            }
        }
        if hadMods && keys.isEmpty {
            if let ev = CGEvent(keyboardEventSource: nil, virtualKey: 0x37, keyDown: false) {
                ev.setIntegerValueField(.eventSourceUserData, value: Self.injectedEventTag)
                ev.type = .flagsChanged
                ev.flags = CGEventFlags(rawValue: Self.nxNonCoalescedMask)
                ev.post(tap: .cghidEventTap)
            }
        }
    }

    private func handleClientReleaseAll() {
        lock.lock()
        let wasClient = clientControlled || !clientHeldButtons.isEmpty || !clientHeldMacKeys.isEmpty
        let needFast = (eventTap == nil) || controllingRemote
        lock.unlock()
        if wasClient {
            releaseAllClientInjected()
            onClientStateChanged?(false)
        }
        updateSafetyTimerCadence(fast: needFast)
    }
}
