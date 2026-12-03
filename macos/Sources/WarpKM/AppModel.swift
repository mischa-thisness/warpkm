import Foundation
import Combine
import AppKit

final class AppModel: ObservableObject {
    @Published var enabled: Bool {
        didSet { saveAndApply() }
    }
    @Published var role: HostRole {
        didSet { saveAndApply(); if !applyingRemoteRoleSync { syncPeerRole() } }
    }
    @Published var transportPreference: TransportPreference {
        didSet { saveAndApply() }
    }
    @Published var crossingEdge: CrossingEdge {
        didSet {
            if !suppressPortalRecalc && legionPortal.physicalInches > 0 {
                recalcLegionPhysicalSpan()
            }
            saveAndApply()
            if !applyingRemoteRoleSync { syncPeerRole() }
        }
    }
    @Published var legionPortal: EdgePortal {
        didSet { saveAndApply() }
    }
    @Published var pollingRate: PollingRate {
        didSet { saveAndApply() }
    }
    @Published var sensitivity: Double {
        didSet { saveAndApply() }
    }
    @Published var barrierMs: Int {
        didSet { saveAndApply() }
    }
    @Published var swapCmdCtrl: Bool {
        didSet {
            // One apply for the toggle and the four bindings it rewrites (PERF-2).
            batchUpdate {
                if !syncingBindingsFromSwap {
                    syncingBindingsFromSwap = true
                    var kb = keyBindings
                    if swapCmdCtrl {
                        kb.leftCommand = .leftCtrl
                        kb.leftControl = .leftWin
                        kb.rightCommand = .rightCtrl
                        kb.rightControl = .rightWin
                    } else {
                        kb.leftCommand = .leftWin
                        kb.leftControl = .leftCtrl
                        kb.rightCommand = .rightWin
                        kb.rightControl = .rightCtrl
                    }
                    keyBindings = kb
                    syncingBindingsFromSwap = false
                }
                saveAndApply()
            }
        }
    }
    @Published var keyBindings: KeyBindingsConfig {
        didSet {
            batchUpdate {
                if !syncingBindingsFromSwap {
                    syncingBindingsFromSwap = true
                    swapCmdCtrl = (keyBindings.leftCommand == .leftCtrl)
                    syncingBindingsFromSwap = false
                }
                saveAndApply()
            }
        }
    }
    @Published var clipboardSync: Bool {
        didSet { saveAndApply() }
    }
    @Published var lockToCurrent: Bool {
        didSet { saveAndApply() }
    }
    @Published var localName: String {
        didSet { saveAndApply() }
    }
    @Published var primaryPeerName: String {
        didSet { saveAndApply() }
    }
    @Published var pixelPeerName: String {
        didSet { saveAndApply() }
    }
    @Published var showRttInMenuBar: Bool {
        didSet { saveAndApply(); onMenuBarNeedsUpdate?() }
    }
    @Published var startAtLogin: Bool {
        didSet { applyStartAtLogin(startAtLogin) }
    }

    // Editable peer endpoints
    @Published var usb4PeerIP: String {
        didSet { saveAndApply() }
    }
    @Published var lanPeerIP: String {
        didSet { saveAndApply() }
    }
    @Published var tailscalePeerIP: String {
        didSet { saveAndApply() }
    }
    @Published var selectedSerialDevice: String {
        didSet { saveAndApply() }
    }

    // Secondary peer: Android phone (UHID)
    @Published var pixelEnabled: Bool {
        didSet { saveAndApply() }
    }
    @Published var pixelEdge: OptionalCrossingEdge {
        didSet {
            if !suppressPortalRecalc && pixelPortal.physicalInches > 0 {
                recalcPixelPhysicalSpan(landscapeOverride: nil)
            }
            saveAndApply()
        }
    }
    @Published var pixelPortal: EdgePortal {
        didSet { saveAndApply() }
    }
    @Published var pixelLanIP: String {
        didSet { saveAndApply() }
    }
    @Published var pixelTailscaleIP: String {
        didSet { saveAndApply() }
    }
    @Published var pixelPaths: [TransportTag: PeerPathInfo] = [:]
    @Published var pixelActiveTransport: TransportTag? = nil
    @Published var pixelDaemonBusy: Bool = false

    // Live runtime state
    @Published var paths: [TransportTag: PeerPathInfo] = [:]
    @Published var activeTransport: TransportTag? = nil
    @Published var controllingRemote: Bool = false
    @Published var activeRemoteTarget: RemoteTarget = .legion
    @Published var controlledByRemote: Bool = false
    @Published var hasAccessibility: Bool = false
    /// Why UDP :48890 could not be bound at startup; nil while the engine listens (menu bar status).
    @Published var udpBindError: String? = nil
    @Published var livePacketsPerSec: Int = 0
    @Published var usb4Status: USB4Status = USB4Status()
    @Published var availableSerialDevices: [String] = []
    @Published var connectedKeychronDevices: [String] = []
    @Published var displayConfigVersion: Int = 0

    // Live Key / Mouse Inspector state
    @Published var inspectInputEnabled: Bool = false {
        didSet { input.setInspectMode(inspectInputEnabled) }
    }
    @Published var inspectedEvents: [InspectedInputEvent] = []
    @Published var highlightedModSlot: ModifierSlot? = nil
    @Published var highlightedMouseSlot: MouseButtonSlot? = nil

    // Benchmark state
    @Published var benchTarget: RemoteTarget = .legion
    @Published var benchRateHz: Int = 500
    @Published var benchRunning: Bool = false
    @Published var latestBench: BenchmarkResult? = nil
    @Published var compareResults: [BenchmarkResult] = []

    // UI navigation state (avoids SwiftUIMacros @State dependency under CLT)
    @Published var uiSelectedTab: Int = 0
    @Published var uiSelectedPlacementTarget: RemoteTarget = .legion
    @Published var uiShowEndpointsEditor: Bool = false
    @Published var uiShowUSB4Help: Bool = false

    let udp: UDPEngine
    let input: InputController
    private(set) var agentServer: WarpKMAgentServer?
    var onMenuBarNeedsUpdate: (() -> Void)?

    private var controlServerFD: Int32 = -1
    private let controlQueue = DispatchQueue(label: "dev.warpkm.ctl", qos: .utility)
    private var uiRefreshTimer: Timer?
    private var latestPaths: [TransportTag: PeerPathInfo] = [:]
    private var latestPixelPaths: [TransportTag: PeerPathInfo] = [:]
    private var lastPublishedBandKey: String = ""
    private var lastPixelBandKey: String = ""
    private var isPopoverVisible: Bool = false
    private var applyingRemoteRoleSync: Bool = false
    private var syncingBindingsFromSwap: Bool = false
    private var suppressPortalRecalc: Bool = false

    // Settings edits reach UDPEngine and InputController at once. UserDefaults and config.json
    // are written once the edits stop for persistDelay, and on popover close, drag end, agent
    // edits and quit, so slider ticks, drags and typing do not each write the file (PERF-2).
    private static let persistDelay: TimeInterval = 0.4
    private var pendingPersist: DispatchWorkItem?
    private let persistQueue = DispatchQueue(label: "dev.warpkm.persist", qos: .utility)
    private var batchDepth = 0
    private var batchNeedsApply = false
    /// The route settings UDPEngine was last configured with; updateConfig (and its HELLO/PING
    /// burst) runs only when they change.
    private var appliedRoutes: UDPRouteSettings?

    /// Peer IP text being typed in the popover, not yet committed (Return or focus loss).
    @Published var endpointDrafts: [PeerRouteField: String] = [:]

    private let defaults = UserDefaults.standard

    /// Set once the UserDefaults copy of the shared settings has been written to config.json.
    private static let sharedConfigMigratedKey = "sharedConfigMigratedV1"
    private static let fnGlobeMigratedKey = "fnGlobeDefaultMigratedV1"

    init() {
        // config.json is the source of truth for the settings it shares with the other components
        // (docs/config.md). UserDefaults is consulted first only until it has been written to
        // config.json once (installs from before the shared file); after that it is a fallback for
        // keys the file does not have.
        let sharedCfg = WarpKMAgentServer.loadSharedConfig()
        let fileFirst = defaults.bool(forKey: Self.sharedConfigMigratedKey)
        func pick<T>(_ file: T?, _ saved: T?) -> T? { fileFirst ? (file ?? saved) : (saved ?? file) }
        func fileName(_ key: String) -> String? {
            guard let v = sharedCfg[key] as? String, !v.trimmingCharacters(in: .whitespaces).isEmpty else { return nil }
            return v
        }
        let ud = defaults
        func savedPortal(_ key: String) -> EdgePortal? {
            guard let raw = ud.data(forKey: key) else { return nil }
            return try? JSONDecoder().decode(EdgePortal.self, from: raw)
        }

        self.enabled = pick(sharedCfg["Enabled"] as? Bool, defaults.object(forKey: "enabled") as? Bool) ?? true
        self.role = pick(HostRole(configName: sharedCfg["Role"]), defaults.string(forKey: "role").flatMap { HostRole(rawValue: $0) }) ?? .dual
        self.transportPreference = pick(TransportPreference(configName: sharedCfg["Transport"]),
                                        defaults.string(forKey: "transport").flatMap { TransportPreference(rawValue: $0) }) ?? .auto
        self.crossingEdge = pick(CrossingEdge(configName: sharedCfg["CrossingEdge"]),
                                 (defaults.object(forKey: "edge") as? Int).flatMap { CrossingEdge(rawValue: UInt8(truncatingIfNeeded: $0)) }) ?? .left
        self.legionPortal = pick(EdgePortal(configObject: sharedCfg["MacPortal"]), savedPortal("legionPortalV1")) ?? .defaultLegion
        self.pollingRate = pick((sharedCfg["PollingRateHz"] as? Int).flatMap { PollingRate(rawValue: $0) },
                                (defaults.object(forKey: "pollingRate") as? Int).flatMap { PollingRate(rawValue: $0) }) ?? .hz500
        self.sensitivity = pick(sharedCfg["Sensitivity"] as? Double, defaults.object(forKey: "sensitivity") as? Double) ?? 1.0
        self.barrierMs = pick(sharedCfg["BarrierMs"] as? Int, defaults.object(forKey: "barrierMs") as? Int) ?? 40
        // Mac key bindings live only in UserDefaults; they are kept while they agree with SwapCmdCtrl.
        let initialSwap = pick(sharedCfg["SwapCmdCtrl"] as? Bool, defaults.object(forKey: "swapCmdCtrl") as? Bool) ?? true
        if let rawData = defaults.data(forKey: "keyBindingsV1"),
           let decoded = try? JSONDecoder().decode(KeyBindingsConfig.self, from: rawData),
           (decoded.leftCommand == .leftCtrl) == initialSwap {
            // One-time move off the old Fn/Globe -> Left Win preset default (COR-39);
            // a later deliberate choice of Left Win is kept.
            if !defaults.bool(forKey: Self.fnGlobeMigratedKey),
               let migrated = KeyBindingsConfig.migratingLegacyFnGlobe(decoded),
               let encoded = try? JSONEncoder().encode(migrated) {
                defaults.set(encoded, forKey: "keyBindingsV1")
                self.keyBindings = migrated
            } else {
                self.keyBindings = decoded
            }
            self.swapCmdCtrl = initialSwap
        } else {
            self.keyBindings = initialSwap ? KeyBindingsConfig.preset(.macToWinSmart) : KeyBindingsConfig.preset(.passthrough)
            self.swapCmdCtrl = initialSwap
        }
        defaults.set(true, forKey: Self.fnGlobeMigratedKey)
        self.clipboardSync = pick(sharedCfg["ClipboardSync"] as? Bool, defaults.object(forKey: "clipboardSync") as? Bool) ?? true
        self.lockToCurrent = pick(sharedCfg["LockToCurrent"] as? Bool, defaults.object(forKey: "lockToCurrent") as? Bool) ?? false
        self.localName = pick(fileName("LocalName"), defaults.string(forKey: "localName")) ?? Host.current().localizedName ?? "studio-mac"
        self.primaryPeerName = pick(fileName("PrimaryPeerName"), defaults.string(forKey: "primaryPeerName")) ?? "desk-pc"
        self.pixelPeerName = pick(fileName("PixelPeerName"), defaults.string(forKey: "pixelPeerName")) ?? "phone-peer"
        self.showRttInMenuBar = defaults.object(forKey: "showRttInMenuBarV2") as? Bool ?? false
        self.usb4PeerIP = pick(sharedCfg["Usb4PeerIp"] as? String, defaults.string(forKey: "usb4PeerIP")) ?? "10.99.99.2"
        self.lanPeerIP = pick(sharedCfg["LanPeerIp"] as? String, defaults.string(forKey: "lanPeerIP")) ?? ""
        self.tailscalePeerIP = pick(sharedCfg["TailscalePeerIp"] as? String, defaults.string(forKey: "tailscalePeerIP")) ?? ""
        self.selectedSerialDevice = defaults.string(forKey: "selectedSerialDevice") ?? ""
        self.pixelEnabled = pick(sharedCfg["PixelEnabled"] as? Bool, defaults.object(forKey: "pixelEnabled") as? Bool) ?? true
        self.pixelEdge = pick(OptionalCrossingEdge(configName: sharedCfg["PixelEdge"]),
                              (defaults.object(forKey: "pixelEdge") as? Int).flatMap { OptionalCrossingEdge(rawValue: $0) }) ?? .bottom
        self.pixelPortal = pick(EdgePortal(configObject: sharedCfg["PixelPortal"]), savedPortal("pixelPortalV1")) ?? .defaultPixel
        self.pixelLanIP = pick(sharedCfg["PixelLanIp"] as? String, defaults.string(forKey: "pixelLanIP")) ?? ""
        self.pixelTailscaleIP = pick(sharedCfg["PixelTailscaleIp"] as? String, defaults.string(forKey: "pixelTailscaleIP")) ?? ""
        self.startAtLogin = FileManager.default.fileExists(atPath: Self.launchAgentPath)

        self.udp = UDPEngine()
        self.input = InputController(udp: udp)

        udp.onPathsUpdated = { [weak self] newPaths, active in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.latestPaths = newPaths
                let activeInfo = active.flatMap { newPaths[$0] }
                let band = LatencyBand.classify(rttMs: activeInfo?.lastRttMs, alive: activeInfo?.isAlive == true)
                let aliveFlags = [TransportTag.usb4, .lan, .tailscale].map { newPaths[$0]?.isAlive == true ? "1" : "0" }.joined()
                let bandKey = "\(active?.rawValue ?? 0)|\(band)|\(aliveFlags)"
                let bandChanged = (bandKey != self.lastPublishedBandKey)
                if bandChanged {
                    self.lastPublishedBandKey = bandKey
                }
                if self.activeTransport != active {
                    self.activeTransport = active
                }
                if self.isPopoverVisible || bandChanged {
                    self.paths = newPaths
                }
                if bandChanged || self.showRttInMenuBar {
                    self.onMenuBarNeedsUpdate?()
                }
            }
        }
        udp.onPixelPathsUpdated = { [weak self] newPaths, active in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.latestPixelPaths = newPaths
                let activeInfo = active.flatMap { newPaths[$0] }
                let pxBand = LatencyBand.classify(rttMs: activeInfo?.lastRttMs, alive: activeInfo?.isAlive == true)
                let aliveFlags = [TransportTag.lan, .tailscale].map { newPaths[$0]?.isAlive == true ? "1" : "0" }.joined()
                let key = "\(active?.rawValue ?? 0)|\(pxBand)|\(aliveFlags)"
                let changed = (key != self.lastPixelBandKey)
                if changed { self.lastPixelBandKey = key }
                if self.pixelActiveTransport != active {
                    self.pixelActiveTransport = active
                }
                if self.isPopoverVisible || changed {
                    self.pixelPaths = newPaths
                }
                if changed || self.showRttInMenuBar {
                    self.onMenuBarNeedsUpdate?()
                }
            }
        }
        udp.onRoleSyncReceived = { [weak self] remoteRole, remoteEdge in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.applyingRemoteRoleSync = true
                if self.role != remoteRole { self.role = remoteRole }
                if self.crossingEdge != remoteEdge { self.crossingEdge = remoteEdge }
                self.applyingRemoteRoleSync = false
            }
        }
        input.onControlStateChanged = { [weak self] active, target in
            DispatchQueue.main.async {
                guard let self = self else { return }
                if self.controllingRemote != active || self.activeRemoteTarget != target {
                    self.controllingRemote = active
                    self.activeRemoteTarget = target
                    self.onMenuBarNeedsUpdate?()
                    self.agentServer?.broadcastStatusEvent()
                }
            }
        }
        input.onClientStateChanged = { [weak self] active in
            DispatchQueue.main.async {
                guard let self = self else { return }
                if self.controlledByRemote != active {
                    self.controlledByRemote = active
                    self.onMenuBarNeedsUpdate?()
                    self.agentServer?.broadcastStatusEvent()
                }
            }
        }
        input.onAccessibilityChanged = { [weak self] trusted in
            DispatchQueue.main.async {
                guard let self = self else { return }
                if self.hasAccessibility != trusted {
                    self.hasAccessibility = trusted
                }
            }
        }
        input.onPacketStats = { [weak self] hz in
            DispatchQueue.main.async {
                guard let self = self else { return }
                if self.livePacketsPerSec != hz {
                    self.livePacketsPerSec = hz
                }
            }
        }
        input.onInputInspected = { [weak self] evt in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.inspectedEvents.insert(evt, at: 0)
                if self.inspectedEvents.count > 5 {
                    self.inspectedEvents.removeLast(self.inspectedEvents.count - 5)
                }
                self.highlightedModSlot = evt.highlightedModSlot
                self.highlightedMouseSlot = evt.highlightedMouseSlot
            }
        }
        input.onDisplaysChanged = { [weak self] in
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.displayConfigVersion &+= 1
            }
        }

        if !fileFirst && writeSharedConfig() {
            defaults.set(true, forKey: Self.sharedConfigMigratedKey)
        }
        applyAll()
        udp.start()
        udpBindError = udp.bindError
        input.start()
        refreshHardwareStatus()
        startControlSocket()
        let srv = WarpKMAgentServer(model: self)
        self.agentServer = srv
        srv.start()
    }

    func shutdown() {
        flushPendingSave()
        uiRefreshTimer?.invalidate()
        uiRefreshTimer = nil
        agentServer?.stop()
        agentServer = nil
        input.stop()
        udp.stop()
        if controlServerFD >= 0 {
            Darwin.close(controlServerFD)
            controlServerFD = -1
        }
        unlink(ControlSocket.path)
    }

    func setPopoverVisible(_ visible: Bool) {
        isPopoverVisible = visible
        if visible {
            paths = latestPaths
            pixelPaths = latestPixelPaths
            // Pick up a PairingSecret edited in config.json since the routes were last applied.
            udp.setPairingSecret(WarpKMAgentServer.loadSharedConfig()[WireAuth.configKey] as? String ?? "")
            refreshHardwareStatus()
            if uiRefreshTimer == nil {
                uiRefreshTimer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
                    self?.refreshHardwareStatus()
                }
            }
        } else {
            if inspectInputEnabled {
                inspectInputEnabled = false
            }
            uiRefreshTimer?.invalidate()
            uiRefreshTimer = nil
            commitEndpointDrafts()
            flushPendingSave()
        }
    }

    func refreshHardwareStatus() {
        let newUSB4 = UDPEngine.detectUSB4Status()
        if usb4Status != newUSB4 { usb4Status = newUSB4 }
        let newSerial = UDPEngine.scanSerialHIDBridges()
        if availableSerialDevices != newSerial { availableSerialDevices = newSerial }
        if selectedSerialDevice.isEmpty, let first = newSerial.first {
            selectedSerialDevice = first
        }
        let kc = HIDDeviceScanner.connectedKeychronDevices()
        if connectedKeychronDevices != kc { connectedKeychronDevices = kc }
    }

    func applyBindingPreset(_ preset: BindingPreset) {
        keyBindings = KeyBindingsConfig.preset(preset)
    }

    func clearInspectedEvents() {
        inspectedEvents.removeAll()
        highlightedModSlot = nil
        highlightedMouseSlot = nil
    }

    var activePathInfo: PeerPathInfo? {
        guard let t = activeTransport else { return nil }
        return latestPaths[t] ?? paths[t]
    }

    var pixelActivePathInfo: PeerPathInfo? {
        guard let t = pixelActiveTransport else { return nil }
        return latestPixelPaths[t] ?? pixelPaths[t]
    }

    var isAnyRemoteActive: Bool {
        controllingRemote || controlledByRemote
    }

    var canJumpToLegion: Bool {
        enabled && (role == .macHost || role == .dual) && activeTransport != nil && !controllingRemote && !controlledByRemote
    }

    var canJumpToPixel: Bool {
        enabled && pixelEnabled && (role == .macHost || role == .dual) && pixelActiveTransport != nil && !controllingRemote && !controlledByRemote
    }

    var effectiveLatencyBand: LatencyBand {
        if let info = activePathInfo, info.isAlive {
            return LatencyBand.classify(rttMs: info.lastRttMs, alive: true)
        }
        if let pinfo = pixelActivePathInfo, pinfo.isAlive {
            return LatencyBand.classify(rttMs: pinfo.lastRttMs, alive: true)
        }
        return .offline
    }

    var displayedHeaderRttPathInfo: PeerPathInfo? {
        if controllingRemote && activeRemoteTarget == .pixel,
           let pinfo = pixelActivePathInfo, pinfo.isAlive {
            return pinfo
        }
        if let info = activePathInfo, info.isAlive {
            return info
        }
        if let pinfo = pixelActivePathInfo, pinfo.isAlive {
            return pinfo
        }
        return nil
    }

    var liveHeaderRttText: String? {
        guard let info = displayedHeaderRttPathInfo, info.isAlive, let rtt = info.lastRttMs else { return nil }
        return String(format: "%.1f ms", rtt)
    }

    var liveHeaderRttBand: LatencyBand {
        let info = displayedHeaderRttPathInfo
        return LatencyBand.classify(rttMs: info?.lastRttMs, alive: info?.isAlive == true)
    }

    var activeBindingPreset: BindingPreset? {
        keyBindings.activePreset
    }

    func openLogFile() {
        let url = URL(fileURLWithPath: WarpLog.logPath)
        if !FileManager.default.fileExists(atPath: url.path) {
            WarpLog.write("WarpKM v\(WKMProto.appVersion) log initialized")
        }
        NSWorkspace.shared.open(url)
    }

    // MARK: - Physical Display Edge Portal Helpers

    func hostDisplayMetrics(for edge: CrossingEdge) -> HostDisplayMetrics {
        input.outerDisplayMetrics(for: edge)
    }

    func mainHostDisplayMetrics() -> HostDisplayMetrics {
        input.mainDisplayMetrics()
    }

    var portalsConflict: Bool {
        guard pixelEnabled, let pe = pixelEdge.crossingEdge, pe == crossingEdge else { return false }
        return legionPortal.overlaps(pixelPortal)
    }

    func applyLegionPhysicalPreset(inches: Double?) {
        suppressPortalRecalc = true
        defer { suppressPortalRecalc = false }
        if let diag = inches {
            let host = input.outerDisplayMetrics(for: crossingEdge)
            let rw = Int(activePathInfo?.screenW ?? 0) > 0 ? Int(activePathInfo!.screenW) : 2560
            let rh = Int(activePathInfo?.screenH ?? 0) > 0 ? Int(activePathInfo!.screenH) : 1600
            let span = EdgePortal.physicalSpan(
                diagonalInches: diag,
                remoteW: rw,
                remoteH: rh,
                hostEdge: crossingEdge,
                hostPhysicalMm: host.physicalMm
            )
            legionPortal = EdgePortal(position: legionPortal.position, span: span, physicalInches: diag)
        } else {
            legionPortal = EdgePortal(position: 0.5, span: 1.0, physicalInches: 0)
        }
    }

    func applyPixelPhysicalPreset(inches: Double?, landscape: Bool = false, customSpan: Double? = nil) {
        suppressPortalRecalc = true
        defer { suppressPortalRecalc = false }
        if let cs = customSpan {
            pixelPortal = EdgePortal(position: pixelPortal.position, span: cs, physicalInches: 0)
            return
        }
        guard let diag = inches else {
            pixelPortal = EdgePortal(position: 0.5, span: 1.0, physicalInches: 0)
            return
        }
        let targetEdge = pixelEdge.crossingEdge ?? .bottom
        let host = input.outerDisplayMetrics(for: targetEdge)
        let rawW = Int(pixelActivePathInfo?.screenW ?? 0) > 0 ? Int(pixelActivePathInfo!.screenW) : 1080
        let rawH = Int(pixelActivePathInfo?.screenH ?? 0) > 0 ? Int(pixelActivePathInfo!.screenH) : 2404
        let shortSide = min(rawW, rawH)
        let longSide = max(rawW, rawH)
        let rw = landscape ? longSide : shortSide
        let rh = landscape ? shortSide : longSide
        let span = EdgePortal.physicalSpan(
            diagonalInches: diag,
            remoteW: rw,
            remoteH: rh,
            hostEdge: targetEdge,
            hostPhysicalMm: host.physicalMm
        )
        pixelPortal = EdgePortal(position: pixelPortal.position, span: span, physicalInches: diag)
    }

    private func recalcLegionPhysicalSpan() {
        let diag = legionPortal.physicalInches
        guard diag > 1.0 else { return }
        applyLegionPhysicalPreset(inches: diag)
    }

    private func recalcPixelPhysicalSpan(landscapeOverride: Bool?) {
        let diag = pixelPortal.physicalInches
        guard diag > 1.0 else { return }
        let rawW = Int(pixelActivePathInfo?.screenW ?? 1080)
        let rawH = Int(pixelActivePathInfo?.screenH ?? 2404)
        let isLand = landscapeOverride ?? (rawW > rawH)
        applyPixelPhysicalPreset(inches: diag, landscape: isLand)
    }

    func startPixelPeerDaemon() {
        guard !pixelDaemonBusy else { return }
        // Every peer IP reaches the phone's shell, so only IP literals are used (SEC-5).
        let fields = [("LAN peer IP", lanPeerIP), ("Tailscale peer IP", tailscalePeerIP)]
        for (label, value) in fields where !PeerAddress.isValidOrEmpty(value) {
            WarpLog.write("Pixel UHID launcher refused: \(label) is not an IP address")
            return
        }
        // Only the configured device is used and only a binary with the pinned SHA-256 is pushed and
        // started (SEC-16). Both keys are read from config.json on every launch.
        let sharedCfg = WarpKMAgentServer.loadSharedConfig()
        let androidSerial = (sharedCfg["AndroidSerial"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard PeerAddress.isSafeAdbSerial(androidSerial) else {
            WarpLog.write(androidSerial.isEmpty
                ? "Pixel UHID launcher refused: AndroidSerial is not set in config.json. Run \"adb devices\" and set AndroidSerial to the phone's serial."
                : "Pixel UHID launcher refused: AndroidSerial holds characters other than [A-Za-z0-9._:-]")
            return
        }
        guard let androidSha256 = PeerAddress.normalizeSha256(sharedCfg["AndroidBinarySha256"] as? String) else {
            WarpLog.write("Pixel UHID launcher refused: AndroidBinarySha256 is not set to 64 hex digits in config.json. "
                + "Set it to the SHA-256 of the warpkm-android build you trust (shasum -a 256 ~/.warpkm/warpkm-android).")
            return
        }
        pixelDaemonBusy = true
        let lgLan = PeerAddress.normalize(lanPeerIP) ?? ""
        let lgTs = PeerAddress.normalize(tailscalePeerIP) ?? ""
        let pairingSecret = (sharedCfg[WireAuth.configKey] as? String ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        // The clipboard bridge hands synced text to a third-party app's content provider, so the
        // daemon only enables it when AndroidClipboardBridge is true (SEC-18).
        let clipboardBridge = sharedCfg["AndroidClipboardBridge"] as? Bool ?? false
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            var peerParts: [String] = []
            var seen = Set<String>()
            func addPeer(_ tag: String, _ ip: String?) {
                guard let raw = ip?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty else { return }
                let entry = "\(tag):\(raw):48890"
                if seen.insert(entry).inserted {
                    peerParts.append(entry)
                }
            }
            addPeer("lan", UDPEngine.detectLocalLanIP())
            addPeer("ts", UDPEngine.detectLocalTailscaleIP())
            addPeer("lan", lgLan)
            addPeer("ts", lgTs)
            let peersArg = peerParts.joined(separator: ",")
            guard PeerAddress.isSafePeersArg(peersArg) else {
                WarpLog.write("Pixel UHID launcher refused: the peer list holds characters other than [0-9a-z.:,]")
                DispatchQueue.main.async { self?.pixelDaemonBusy = false }
                return
            }

            // Exit codes: 2 adb missing, 3 AndroidSerial not online, 4 no binary matching
            // AndroidBinarySha256 on the phone, 5 pairing secret push failed, 6 the daemon did not
            // stay up after the launch.
            let script = #"""
            ADB=""
            for cand in /opt/homebrew/bin/adb /usr/local/bin/adb "$HOME/Library/Android/sdk/platform-tools/adb" "$(command -v adb 2>/dev/null || true)"; do
              if [ -n "$cand" ] && [ -x "$cand" ]; then
                ADB="$cand"
                break
              fi
            done
            if [ -z "$ADB" ]; then
              echo "adb not found" >&2
              exit 2
            fi
            REMOTE_BIN=/data/local/tmp/warpkm-android
            BIN=""
            # ~/.warpkm/warpkm-android is where `build.sh install --with-peers` puts it; a staged
            # build (dist/WarpKM.app) also finds the dist/warpkm-android next to the bundle. No fixed
            # source-tree path (COR-11); every candidate must match AndroidBinarySha256.
            for cand in "$HOME/.warpkm/warpkm-android" "$BUNDLE_DIR/Contents/Resources/warpkm-android" "$(dirname "$BUNDLE_DIR")/warpkm-android"; do
              if [ -f "$cand" ] && [ "$(shasum -a 256 "$cand" | awk '{print $1}')" = "$ANDROID_SHA256" ]; then
                BIN="$cand"
                break
              fi
            done
            is_online() {
              "$ADB" devices | awk -v s="$1" 'NR>1 && $1==s && $2=="device"{f=1} END{exit f?0:1}'
            }
            # Only the configured device. A paired wireless-debugging device named by its mDNS
            # service is connected through its own _adb-tls-connect advertisement (TLS only); no
            # other device and no legacy adb tcpip port (:5555) is ever connected.
            SERIAL=""
            if is_online "$ANDROID_SERIAL"; then
              SERIAL="$ANDROID_SERIAL"
            else
              case "$ANDROID_SERIAL" in
                *._adb-tls-connect._tcp)
                  INST="${ANDROID_SERIAL%._adb-tls-connect._tcp}"
                  EP=$("$ADB" mdns services 2>/dev/null | awk -v i="$INST" '$1==i && ($2=="_adb-tls-connect._tcp" || $2=="_adb-tls-connect._tcp.") {print $3; exit}')
                  if printf '%s' "$EP" | grep -Eq '^[A-Za-z0-9.-]+:[0-9]{1,5}$'; then
                    "$ADB" connect "$EP" >/dev/null 2>&1 || true
                    if is_online "$ANDROID_SERIAL"; then
                      SERIAL="$ANDROID_SERIAL"
                    elif is_online "$EP"; then
                      SERIAL="$EP"
                    fi
                  fi
                  ;;
              esac
            fi
            if [ -z "$SERIAL" ]; then
              echo "AndroidSerial device is not online in adb" >&2
              exit 3
            fi
            "$ADB" -s "$SERIAL" shell "pkill -x warpkm-android 2>/dev/null || true"
            if [ -n "$BIN" ]; then
              if ! "$ADB" -s "$SERIAL" push "$BIN" "$REMOTE_BIN" >/dev/null 2>&1; then
                echo "adb push of $BIN failed; checking the copy already on the phone" >&2
              fi
            else
              echo "no warpkm-android matching AndroidBinarySha256 in ~/.warpkm or next to WarpKM.app" >&2
            fi
            REMOTE_SHA=$("$ADB" -s "$SERIAL" shell "sha256sum $REMOTE_BIN 2>/dev/null" | awk '{print $1}' | tr -d '\r')
            if [ "$REMOTE_SHA" != "$ANDROID_SHA256" ]; then
              "$ADB" -s "$SERIAL" shell "rm -f $REMOTE_BIN" >/dev/null 2>&1 || true
              echo "warpkm-android on the phone does not match AndroidBinarySha256" >&2
              exit 4
            fi
            # The pairing secret travels as a file (pushed, then chmod 600) rather than on a command
            # line, where other processes on either device could read it.
            SECRET_ARG=""
            if [ -n "$PAIRING_SECRET" ]; then
              TMPKEY=$(mktemp -t warpkm-pairing) || exit 5
              printf '%s' "$PAIRING_SECRET" > "$TMPKEY"
              "$ADB" -s "$SERIAL" push "$TMPKEY" /data/local/tmp/warpkm-pairing.secret >/dev/null 2>&1
              PUSH_RC=$?
              rm -f "$TMPKEY"
              if [ "$PUSH_RC" -ne 0 ]; then
                echo "pushing the pairing secret failed" >&2
                exit 5
              fi
              "$ADB" -s "$SERIAL" shell "chmod 600 /data/local/tmp/warpkm-pairing.secret"
              SECRET_ARG="-pairing-secret-file /data/local/tmp/warpkm-pairing.secret"
            else
              "$ADB" -s "$SERIAL" shell "rm -f /data/local/tmp/warpkm-pairing.secret" || true
            fi
            # The hash is checked once more in the same shell command that starts the daemon.
            "$ADB" -s "$SERIAL" shell "if [ \"\$(sha256sum $REMOTE_BIN 2>/dev/null | cut -d ' ' -f 1)\" = '$ANDROID_SHA256' ]; then chmod 755 $REMOTE_BIN && $CLIP_ENV setsid $REMOTE_BIN -listen :48890 -peers '$PEERS_ARG' -role client $SECRET_ARG -log /data/local/tmp/warpkm-android.log </dev/null >/dev/null 2>&1 & else exit 4; fi" || exit 4
            # The shell returns as soon as the daemon is backgrounded, even if it dies at once (for
            # example when /dev/uhid cannot be opened), so check that it is still running.
            STATE=$("$ADB" -s "$SERIAL" shell "sleep 1; if pidof warpkm-android >/dev/null 2>&1; then echo running; else echo stopped; fi" | tr -d '\r')
            if [ "$STATE" != "running" ]; then
              echo "warpkm-android exited right after it was started; see /data/local/tmp/warpkm-android.log on the phone" >&2
              exit 6
            fi
            """#

            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: "/bin/zsh")
            // -f (no startup files) rather than a login shell: zsh would otherwise run the user-writable
            // ~/.zshenv, ~/.zprofile and ~/.zlogin as a child of WarpKM, which macOS attributes to
            // WarpKM's Accessibility grant, bypassing the hardened runtime (SEC-17). adb is found by
            // its absolute candidate paths above or on the inherited PATH.
            proc.arguments = ["-f", "-c", script]
            var env = ProcessInfo.processInfo.environment
            env["PEERS_ARG"] = peersArg
            env["ANDROID_SERIAL"] = androidSerial
            env["ANDROID_SHA256"] = androidSha256
            env["BUNDLE_DIR"] = Bundle.main.bundlePath
            env["PAIRING_SECRET"] = pairingSecret
            env["CLIP_ENV"] = clipboardBridge ? "WARPKM_ANDROID_CLIPBOARD_BRIDGE=1" : ""
            proc.environment = env
            do {
                try proc.run()
                proc.waitUntilExit()
                let reason: String
                switch proc.terminationStatus {
                case 0: reason = "started"
                case 2: reason = "adb not found"
                case 3: reason = "the AndroidSerial device is not online in adb (connect it over USB or paired wireless debugging)"
                case 4: reason = "no warpkm-android matching AndroidBinarySha256 was found to push, or the copy on the phone differs"
                case 5: reason = "pushing the pairing secret failed"
                case 6: reason = "warpkm-android exited right after it was started (see /data/local/tmp/warpkm-android.log on the phone)"
                default: reason = "failed"
                }
                WarpLog.write("Pixel UHID launcher finished (exit=\(proc.terminationStatus): \(reason), peers=\(peersArg))")
            } catch {
                WarpLog.write("Pixel UHID launcher failed: \(error.localizedDescription)")
            }
            DispatchQueue.main.async {
                self?.pixelDaemonBusy = false
                self?.udp.tickHeartbeatAndProbe()
            }
        }
    }

    var liveRttText: String {
        if let info = displayedHeaderRttPathInfo, info.isAlive, let rtt = info.lastRttMs {
            return String(format: "%.1fms", rtt)
        }
        return "--"
    }

    /// Applies the settings to the engines now and schedules the UserDefaults and config.json
    /// write. Inside batchUpdate it only notes that an apply is due.
    private func saveAndApply() {
        if batchDepth > 0 {
            batchNeedsApply = true
            return
        }
        applyAll()
        schedulePersist()
    }

    /// Runs `body` and applies and saves the settings once afterwards, however many it changed
    /// (agent and CLI multi-field updates, the swapCmdCtrl cascade).
    func batchUpdate(_ body: () -> Void) {
        batchDepth += 1
        body()
        batchDepth -= 1
        if batchDepth == 0 && batchNeedsApply {
            batchNeedsApply = false
            saveAndApply()
        }
    }

    private func schedulePersist() {
        pendingPersist?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self = self else { return }
            self.persistNow(waitForFile: false)
            self.agentServer?.broadcastStatusEvent()
        }
        pendingPersist = work
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.persistDelay, execute: work)
    }

    /// Writes a scheduled settings change now and waits for config.json, if one is pending.
    /// Main thread only.
    func flushPendingSave() {
        guard let work = pendingPersist else { return }
        work.cancel()
        persistNow(waitForFile: true)
        agentServer?.broadcastStatusEvent()
    }

    /// Writes UserDefaults and patches config.json with a snapshot taken here on the main thread.
    /// The file write runs on persistQueue, so the config.json lock wait never blocks the UI.
    /// updateSharedConfig writes nothing while config.json cannot be read (docs/config.md, rule 4).
    private func persistNow(waitForFile: Bool) {
        pendingPersist = nil
        writeDefaults()
        let patch = sharedConfigPatch()
        let write = { _ = Self.patchSharedConfig(patch) }
        if waitForFile {
            persistQueue.sync(execute: write)
        } else {
            persistQueue.async(execute: write)
        }
    }

    private func writeDefaults() {
        defaults.set(enabled, forKey: "enabled")
        defaults.set(role.rawValue, forKey: "role")
        defaults.set(transportPreference.rawValue, forKey: "transport")
        defaults.set(Int(crossingEdge.rawValue), forKey: "edge")
        if let encodedLP = try? JSONEncoder().encode(legionPortal) {
            defaults.set(encodedLP, forKey: "legionPortalV1")
        }
        defaults.set(pollingRate.rawValue, forKey: "pollingRate")
        defaults.set(sensitivity, forKey: "sensitivity")
        defaults.set(barrierMs, forKey: "barrierMs")
        defaults.set(swapCmdCtrl, forKey: "swapCmdCtrl")
        if let encoded = try? JSONEncoder().encode(keyBindings) {
            defaults.set(encoded, forKey: "keyBindingsV1")
        }
        defaults.set(clipboardSync, forKey: "clipboardSync")
        defaults.set(lockToCurrent, forKey: "lockToCurrent")
        defaults.set(localName, forKey: "localName")
        defaults.set(primaryPeerName, forKey: "primaryPeerName")
        defaults.set(pixelPeerName, forKey: "pixelPeerName")
        defaults.set(showRttInMenuBar, forKey: "showRttInMenuBarV2")
        defaults.set(usb4PeerIP, forKey: "usb4PeerIP")
        defaults.set(lanPeerIP, forKey: "lanPeerIP")
        defaults.set(tailscalePeerIP, forKey: "tailscalePeerIP")
        defaults.set(selectedSerialDevice, forKey: "selectedSerialDevice")
        defaults.set(pixelEnabled, forKey: "pixelEnabled")
        defaults.set(pixelEdge.rawValue, forKey: "pixelEdge")
        if let encodedPP = try? JSONEncoder().encode(pixelPortal) {
            defaults.set(encodedPP, forKey: "pixelPortalV1")
        }
        defaults.set(pixelLanIP, forKey: "pixelLanIP")
        defaults.set(pixelTailscaleIP, forKey: "pixelTailscaleIP")
    }

    /// The settings config.json shares with the other components (docs/config.md).
    private func sharedConfigPatch() -> [String: Any] {
        [
            "LocalName": localName,
            "PrimaryPeerName": primaryPeerName,
            "PixelPeerName": pixelPeerName,
            "Enabled": enabled,
            "Role": role.configName,
            "Transport": transportPreference.configName,
            "CrossingEdge": crossingEdge.configName,
            "MacPortal": legionPortal.configObject,
            "PollingRateHz": pollingRate.rawValue,
            "Sensitivity": (sensitivity * 100).rounded() / 100.0,
            "BarrierMs": barrierMs,
            "SwapCmdCtrl": swapCmdCtrl,
            "ClipboardSync": clipboardSync,
            "LockToCurrent": lockToCurrent,
            "Usb4PeerIp": usb4PeerIP,
            "LanPeerIp": lanPeerIP,
            "TailscalePeerIp": tailscalePeerIP,
            "PixelEnabled": pixelEnabled,
            "PixelEdge": pixelEdge.configName,
            "PixelPortal": pixelPortal.configObject,
            "PixelLanIp": pixelLanIP,
            "PixelTailscaleIp": pixelTailscaleIP,
        ]
    }

    /// Only these keys are patched into the file as it is on disk now, so keys written by the
    /// other components survive; nothing is written while config.json cannot be read.
    private static func patchSharedConfig(_ patch: [String: Any]) -> Bool {
        WarpKMAgentServer.updateSharedConfig { shared in
            for (key, value) in patch { shared[key] = value }
        }
    }

    /// Writes the shared settings to config.json now (first-run migration from UserDefaults).
    @discardableResult
    private func writeSharedConfig() -> Bool {
        Self.patchSharedConfig(sharedConfigPatch())
    }

    private func applyAll() {
        let routes = UDPRouteSettings(
            preference: transportPreference, role: role,
            usb4IP: usb4PeerIP, lanIP: lanPeerIP, tsIP: tailscalePeerIP,
            serialDevice: selectedSerialDevice,
            pixelEnabled: pixelEnabled, pixelLanIP: pixelLanIP, pixelTsIP: pixelTailscaleIP
        )
        if routes != appliedRoutes {
            appliedRoutes = routes
            // The pairing secret lives only in config.json (never in UserDefaults), like the agent token.
            udp.setPairingSecret(WarpKMAgentServer.loadSharedConfig()[WireAuth.configKey] as? String ?? "")
            udp.updateConfig(
                preference: transportPreference,
                role: role,
                usb4IP: usb4PeerIP,
                lanIP: lanPeerIP,
                tsIP: tailscalePeerIP,
                serialDevice: selectedSerialDevice,
                pixelEnabled: pixelEnabled,
                pixelLanIP: pixelLanIP,
                pixelTsIP: pixelTailscaleIP
            )
        }
        input.updateSettings(
            enabled: enabled,
            role: role,
            edge: crossingEdge,
            legionPortal: legionPortal,
            pixelEnabled: pixelEnabled,
            pixelEdge: pixelEdge,
            pixelPortal: pixelPortal,
            pollingRate: pollingRate,
            sensitivity: sensitivity,
            barrierMs: barrierMs,
            swapCmdCtrl: swapCmdCtrl,
            clipboardSync: clipboardSync,
            lockToCurrent: lockToCurrent,
            bindings: keyBindings
        )
        onMenuBarNeedsUpdate?()
    }

    // MARK: - Peer endpoint editing

    /// The text a popover endpoint field shows: the draft being typed, else the stored route.
    func endpointText(_ field: PeerRouteField) -> String {
        endpointDrafts[field] ?? route(field)
    }

    func editEndpoint(_ field: PeerRouteField, _ text: String) {
        endpointDrafts[field] = text
    }

    /// Stores a typed route on Return or focus loss. Only IP literals and "" are accepted (the
    /// engine ignores anything else); an invalid entry is dropped and the stored route shown again.
    func commitEndpoint(_ field: PeerRouteField) {
        guard let draft = endpointDrafts.removeValue(forKey: field) else { return }
        guard let ip = PeerAddress.normalize(draft) else {
            WarpLog.write("\(field.label) not changed: the value is not an IPv4 or IPv6 address")
            return
        }
        guard ip != route(field) else { return }
        switch field {
        case .usb4: usb4PeerIP = ip
        case .lan: lanPeerIP = ip
        case .tailscale: tailscalePeerIP = ip
        case .pixelLan: pixelLanIP = ip
        case .pixelTailscale: pixelTailscaleIP = ip
        }
    }

    func commitEndpointDrafts() {
        for field in PeerRouteField.allCases { commitEndpoint(field) }
    }

    private func route(_ field: PeerRouteField) -> String {
        switch field {
        case .usb4: return usb4PeerIP
        case .lan: return lanPeerIP
        case .tailscale: return tailscalePeerIP
        case .pixelLan: return pixelLanIP
        case .pixelTailscale: return pixelTailscaleIP
        }
    }

    private func syncPeerRole() {
        // Tell PC to take the complementary role (Dual stays Dual on both sides)
        let peerRole: HostRole
        switch role {
        case .dual: peerRole = .dual
        case .macHost: peerRole = .macClient
        case .macClient: peerRole = .macHost
        }
        udp.sendRoleSyncToPeer(peerRole: peerRole, peerEdge: crossingEdge.opposite)
    }

    func openAccessibilitySettings() {
        _ = InputController.hasAccessibilityPermission(prompt: true)
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }

    func runQuickBenchmark(rateHz: Int? = nil, tag: TransportTag? = nil, targetOverride: RemoteTarget? = nil, completion: ((BenchmarkResult?) -> Void)? = nil) {
        guard !benchRunning else { completion?(nil); return }
        let hz = rateHz ?? benchRateHz
        let target = targetOverride ?? benchTarget
        benchRunning = true
        udp.runBenchmark(target: target, tag: tag, rateHz: hz, count: 200) { [weak self] res in
            DispatchQueue.main.async {
                self?.benchRunning = false
                if let r = res {
                    self?.latestBench = r
                }
                completion?(res)
            }
        }
    }

    func runCompareTransports(rateHz: Int? = nil, targetOverride: RemoteTarget? = nil, completion: (([BenchmarkResult]) -> Void)? = nil) {
        guard !benchRunning else { completion?([]); return }
        let hz = rateHz ?? benchRateHz
        let target = targetOverride ?? benchTarget
        benchRunning = true
        compareResults = []

        let aliveTags: [TransportTag]
        if target == .pixel {
            let snap = udp.pixelPathSnapshot()
            aliveTags = [TransportTag.lan, .tailscale].filter { snap.paths[$0]?.isAlive == true }
        } else {
            let snap = udp.activePathSnapshot()
            aliveTags = [TransportTag.usb4, .lan, .tailscale].filter { snap.paths[$0]?.isAlive == true }
        }
        guard !aliveTags.isEmpty else {
            benchRunning = false
            completion?([])
            return
        }

        var collected: [BenchmarkResult] = []
        func next(_ idx: Int) {
            if idx >= aliveTags.count {
                DispatchQueue.main.async {
                    self.benchRunning = false
                    self.compareResults = collected
                    if let first = collected.first { self.latestBench = first }
                    completion?(collected)
                }
                return
            }
            self.udp.runBenchmark(target: target, tag: aliveTags[idx], rateHz: hz, count: 150) { res in
                if let r = res { collected.append(r) }
                next(idx + 1)
            }
        }
        next(0)
    }

    // MARK: - LaunchAgent Management

    static var launchAgentPath: String {
        NSHomeDirectory() + "/Library/LaunchAgents/dev.warpkm.app.plist"
    }

    private func applyStartAtLogin(_ on: Bool) {
        let path = Self.launchAgentPath
        if on {
            let plist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>dev.warpkm.app</string>
                <key>ProgramArguments</key>
                <array>
                    <string>/Applications/WarpKM.app/Contents/MacOS/WarpKM</string>
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <dict>
                    <key>SuccessfulExit</key>
                    <false/>
                </dict>
            </dict>
            </plist>
            """
            try? plist.write(toFile: path, atomically: true, encoding: .utf8)
        } else {
            try? FileManager.default.removeItem(atPath: path)
        }
    }

    // MARK: - Local Unix Control Socket (ControlSocket.path) for CLI Companion

    private func startControlSocket() {
        let sockPath = ControlSocket.path
        ControlSocket.removeLegacySocket()
        guard ControlSocket.prepareDirectory(for: sockPath) else { return }
        // Safe to unlink: the directory is ours and nobody else can write to it.
        unlink(sockPath)
        let fd = Darwin.socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return }

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        withUnsafeMutablePointer(to: &addr.sun_path.0) { ptr in
            _ = sockPath.withCString { strncpy(ptr, $0, 104) }
        }
        let bindRes = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        guard bindRes == 0, chmod(sockPath, 0o600) == 0, Darwin.listen(fd, 8) == 0 else {
            WarpLog.write("Control socket: cannot listen on \(sockPath) (errno \(errno)); CLI disabled")
            Darwin.close(fd)
            return
        }
        controlServerFD = fd

        controlQueue.async { [weak self] in
            while let self = self, self.controlServerFD >= 0 {
                let clientFD = Darwin.accept(self.controlServerFD, nil, nil)
                if clientFD < 0 { break }
                guard ControlSocket.peerIsSameUser(clientFD) else {
                    WarpLog.write("Control socket: refused a client running as another user")
                    Darwin.close(clientFD)
                    continue
                }
                self.handleControlClient(fd: clientFD)
            }
        }
    }

    private func handleControlClient(fd: Int32) {
        var tv = timeval(tv_sec: 3, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var buf = [UInt8](repeating: 0, count: 1024)
        let n = Darwin.read(fd, &buf, buf.count)
        let rawCmd = n > 0 ? String(bytes: buf[0..<n], encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "status" : "status"
        let parts = rawCmd.split(separator: " ").map(String.init)
        let rawHead = (parts.first ?? "status").lowercased()
        let cmd: String
        if rawHead.hasPrefix("--") {
            cmd = String(rawHead.dropFirst(2))
        } else if rawHead.hasPrefix("-") {
            cmd = String(rawHead.dropFirst(1))
        } else {
            cmd = rawHead
        }

        let reply: (String) -> Void = { str in
            let data = Array((str + "\n").utf8)
            data.withUnsafeBytes { raw in
                if let base = raw.baseAddress { _ = Darwin.write(fd, base, data.count) }
            }
            Darwin.close(fd)
        }

        switch cmd {
        case "help", "h":
            let helpPayload: [String: Any] = [
                "app": "WarpKM",
                "version": WKMProto.appVersion,
                "commands": [
                    "status",
                    "enable | disable | pause",
                    "role <dual|host|client>",
                    "edge <left|right|top|bottom>",
                    "transport <auto|usb4|lan|ts|usbhid>",
                    "rate <250|500|1000|raw>",
                    "barrier <0..250>",
                    "sensitivity <0.4..2.2>",
                    "jump [legion|pixel]",
                    "release",
                    "pixel-edge <off|left|right|top|bottom>",
                    "legion-portal <pos 0..100> <span 6..100>",
                    "pixel-portal <pos 0..100> <span 6..100>",
                    "pixel-start",
                    "bindings",
                    "preset <macToWinSmart|passthrough|bottomRowWin>",
                    "bench [hz] [legion|pixel] [usb4|lan|ts]",
                    "compare [hz] [legion|pixel]"
                ]
            ]
            if let d = try? JSONSerialization.data(withJSONObject: helpPayload, options: [.prettyPrinted, .sortedKeys]),
               let s = String(data: d, encoding: .utf8) {
                reply(s)
            } else {
                reply("{\"app\":\"WarpKM\",\"version\":\"\(WKMProto.appVersion)\"}")
            }

        case "status":
            DispatchQueue.main.async {
                var pathDict: [String: Any] = [:]
                for (tag, info) in self.latestPaths {
                    pathDict[tag.shortBadge] = [
                        "ip": info.ip,
                        "port": info.port,
                        "alive": info.isAlive,
                        "rtt_ms": info.lastRttMs as Any,
                        "screen": "\(info.screenW)x\(info.screenH)",
                        "os": info.osName
                    ]
                }
                var pxPathDict: [String: Any] = [:]
                for (tag, info) in self.latestPixelPaths {
                    pxPathDict[tag.shortBadge] = [
                        "ip": info.ip,
                        "port": info.port,
                        "alive": info.isAlive,
                        "rtt_ms": info.lastRttMs as Any,
                        "screen": "\(info.screenW)x\(info.screenH)",
                        "os": info.osName
                    ]
                }
                let displaysList: [[String: Any]] = self.input.allDisplaysMetrics().map { d in
                    [
                        "id": Int(d.displayID),
                        "x": Int(d.rect.origin.x),
                        "y": Int(d.rect.origin.y),
                        "width": Int(d.rect.width),
                        "height": Int(d.rect.height),
                        "diag_in": (d.diagonalInches * 10).rounded() / 10.0,
                        "is_main": d.isMain
                    ]
                }
                let payload: [String: Any] = [
                    "version": WKMProto.appVersion,
                    "enabled": self.enabled,
                    "role": self.role.rawValue,
                    "transport_pref": self.transportPreference.rawValue,
                    "active_transport": self.activeTransport?.shortBadge ?? "none",
                    "controlling_remote": self.controllingRemote,
                    "active_target": self.activeRemoteTarget.rawValue,
                    "controlled_by_remote": self.controlledByRemote,
                    "accessibility": self.hasAccessibility,
                    "barrier_ms": self.barrierMs,
                    "sensitivity": (self.sensitivity * 100).rounded() / 100.0,
                    "swap_cmd_ctrl": self.swapCmdCtrl,
                    "clipboard_sync": self.clipboardSync,
                    "edge": self.crossingEdge.label,
                    "legion_portal": [
                        "position": (self.legionPortal.clampedPosition * 100).rounded() / 100.0,
                        "span": (self.legionPortal.clampedSpan * 100).rounded() / 100.0,
                        "start": (self.legionPortal.start * 1000).rounded() / 1000.0,
                        "end": (self.legionPortal.end * 1000).rounded() / 1000.0,
                        "physical_inches": self.legionPortal.physicalInches
                    ],
                    "polling_hz": self.pollingRate.rawValue,
                    "usb4_bridge_up": self.usb4Status.bridgeUp,
                    "usb4_local_ip": self.usb4Status.localIP ?? "",
                    "displays": displaysList,
                    "paths": pathDict,
                    "pixel": [
                        "enabled": self.pixelEnabled,
                        "edge": self.pixelEdge.label,
                        "portal": [
                            "position": (self.pixelPortal.clampedPosition * 100).rounded() / 100.0,
                            "span": (self.pixelPortal.clampedSpan * 100).rounded() / 100.0,
                            "start": (self.pixelPortal.start * 1000).rounded() / 1000.0,
                            "end": (self.pixelPortal.end * 1000).rounded() / 1000.0,
                            "physical_inches": self.pixelPortal.physicalInches
                        ],
                        "active_transport": self.pixelActiveTransport?.shortBadge ?? "none",
                        "paths": pxPathDict
                    ]
                ]
                if let d = try? JSONSerialization.data(withJSONObject: payload, options: [.prettyPrinted, .sortedKeys]),
                   let s = String(data: d, encoding: .utf8) {
                    reply(s)
                } else {
                    reply("{\"error\":\"serialize\"}")
                }
            }

        case "enable":
            DispatchQueue.main.async {
                self.enabled = true
                reply("{\"ok\":true,\"enabled\":true}")
            }

        case "disable", "pause":
            DispatchQueue.main.async {
                self.enabled = false
                reply("{\"ok\":true,\"enabled\":false}")
            }

        case "bench":
            var hz = 500
            var target: RemoteTarget = .legion
            var tag: TransportTag? = nil
            for token in parts.dropFirst() {
                let low = token.lowercased()
                if let num = Int(low), num >= 50 && num <= 2000 {
                    hz = num
                } else if low == "pixel" || low == "android" {
                    target = .pixel
                } else if low == "legion" || low == "win" || low == "windows" {
                    target = .legion
                } else if low == "usb4" || low == "tb4" {
                    tag = .usb4
                } else if low == "lan" || low == "wifi" {
                    tag = .lan
                } else if low == "ts" || low == "tailscale" {
                    tag = .tailscale
                }
            }
            DispatchQueue.main.async {
                self.runQuickBenchmark(rateHz: hz, tag: tag, targetOverride: target) { res in
                    if let r = res,
                       let d = try? JSONEncoder().encode(r),
                       let s = String(data: d, encoding: .utf8) {
                        reply(s)
                    } else {
                        reply("{\"error\":\"no alive \(target.rawValue) peer for benchmark\"}")
                    }
                }
            }

        case "compare":
            var hz = 500
            var target: RemoteTarget = .legion
            for token in parts.dropFirst() {
                let low = token.lowercased()
                if let num = Int(low), num >= 50 && num <= 2000 {
                    hz = num
                } else if low == "pixel" || low == "android" {
                    target = .pixel
                } else if low == "legion" || low == "win" || low == "windows" {
                    target = .legion
                }
            }
            DispatchQueue.main.async {
                self.runCompareTransports(rateHz: hz, targetOverride: target) { list in
                    if let d = try? JSONEncoder().encode(list),
                       let s = String(data: d, encoding: .utf8) {
                        reply(s)
                    } else {
                        reply("[]")
                    }
                }
            }

        case "transport":
            let parsedPref: TransportPreference? = {
                guard parts.count > 1 else { return nil }
                switch parts[1].lowercased() {
                case "auto": return .auto
                case "usb4", "tb4": return .usb4
                case "lan", "wifi": return .lan
                case "ts", "tailscale": return .tailscale
                case "usbhid", "hid": return .usbHID
                default: return nil
                }
            }()
            if let pref = parsedPref {
                DispatchQueue.main.async {
                    self.transportPreference = pref
                    reply("{\"ok\":true,\"transport\":\"\(pref.rawValue)\"}")
                }
            } else {
                reply("{\"error\":\"usage: transport auto|usb4|lan|ts|usbhid\"}")
            }

        case "role":
            if parts.count > 1, let r = HostRole(rawValue: parts[1].lowercased()) {
                DispatchQueue.main.async {
                    self.role = r
                    reply("{\"ok\":true,\"role\":\"\(r.rawValue)\"}")
                }
            } else {
                reply("{\"error\":\"usage: role dual|host|client\"}")
            }

        case "edge":
            if parts.count > 1, let e = CrossingEdge.fromCLI(parts[1]) {
                DispatchQueue.main.async {
                    self.crossingEdge = e
                    reply("{\"ok\":true,\"edge\":\"\(e.label)\"}")
                }
            } else {
                reply("{\"error\":\"usage: edge left|right|top|bottom\"}")
            }

        case "rate":
            let parsedRate: PollingRate? = {
                guard parts.count > 1 else { return nil }
                switch parts[1].lowercased() {
                case "250", "250hz": return .hz250
                case "500", "500hz": return .hz500
                case "1000", "1khz", "1000hz": return .hz1000
                case "0", "raw": return .raw
                default: return nil
                }
            }()
            if let pr = parsedRate {
                DispatchQueue.main.async {
                    self.pollingRate = pr
                    reply("{\"ok\":true,\"polling_hz\":\(pr.rawValue)}")
                }
            } else {
                reply("{\"error\":\"usage: rate 250|500|1000|raw\"}")
            }

        case "barrier":
            if parts.count > 1, let ms = Int(parts[1]) {
                let clamped = min(max(ms, 0), 250)
                DispatchQueue.main.async {
                    self.barrierMs = clamped
                    reply("{\"ok\":true,\"barrier_ms\":\(clamped)}")
                }
            } else {
                reply("{\"error\":\"usage: barrier <0..250>\"}")
            }

        case "sensitivity":
            if parts.count > 1, let val = Double(parts[1]) {
                let clamped = min(max(val, 0.4), 2.2)
                DispatchQueue.main.async {
                    self.sensitivity = clamped
                    reply("{\"ok\":true,\"sensitivity\":\((clamped * 100).rounded() / 100.0)}")
                }
            } else {
                reply("{\"error\":\"usage: sensitivity <0.4..2.2>\"}")
            }

        case "release":
            DispatchQueue.main.async {
                self.input.forceReleaseToLocal()
                reply("{\"ok\":true}")
            }

        case "jump":
            let tgtRaw = parts.count > 1 ? parts[1].lowercased() : "legion"
            let tgt: RemoteTarget = (tgtRaw == "pixel" || tgtRaw == "android") ? .pixel : .legion
            DispatchQueue.main.async {
                if self.udp.isPeerAlive(target: tgt) {
                    self.input.jumpToRemoteNow(target: tgt)
                    reply("{\"ok\":true,\"target\":\"\(tgt.rawValue)\"}")
                } else {
                    reply("{\"error\":\"target \(tgt.rawValue) is offline\"}")
                }
            }

        case "pixel-edge":
            if parts.count > 1, let pe = OptionalCrossingEdge.fromCLI(parts[1]) {
                DispatchQueue.main.async {
                    self.pixelEdge = pe
                    reply("{\"ok\":true,\"pixel_edge\":\"\(pe.label)\"}")
                }
            } else {
                reply("{\"error\":\"usage: pixel-edge off|left|right|top|bottom\"}")
            }

        case "legion-portal", "mac-portal":
            if parts.count >= 3, let pos = Double(parts[1]), let span = Double(parts[2]) {
                let normPos = pos > 1.0 ? pos / 100.0 : pos
                let normSpan = span > 1.0 ? span / 100.0 : span
                DispatchQueue.main.async {
                    self.legionPortal = EdgePortal(position: normPos, span: normSpan, physicalInches: 0)
                    reply("{\"ok\":true,\"start\":\(self.legionPortal.start),\"end\":\(self.legionPortal.end)}")
                }
            } else {
                reply("{\"error\":\"usage: legion-portal <position 0..100> <span 6..100>\"}")
            }

        case "pixel-portal":
            if parts.count >= 3, let pos = Double(parts[1]), let span = Double(parts[2]) {
                let normPos = pos > 1.0 ? pos / 100.0 : pos
                let normSpan = span > 1.0 ? span / 100.0 : span
                DispatchQueue.main.async {
                    self.pixelPortal = EdgePortal(position: normPos, span: normSpan, physicalInches: 0)
                    reply("{\"ok\":true,\"start\":\(self.pixelPortal.start),\"end\":\(self.pixelPortal.end)}")
                }
            } else {
                reply("{\"error\":\"usage: pixel-portal <position 0..100> <span 6..100>\"}")
            }

        case "pixel-start":
            DispatchQueue.main.async {
                self.startPixelPeerDaemon()
                reply("{\"ok\":true,\"starting\":true}")
            }

        case "bindings":
            DispatchQueue.main.async {
                let enc = JSONEncoder()
                enc.outputFormatting = [.prettyPrinted, .sortedKeys]
                if let d = try? enc.encode(self.keyBindings),
                   let s = String(data: d, encoding: .utf8) {
                    reply(s)
                } else {
                    reply("{\"error\":\"encode\"}")
                }
            }

        case "preset":
            if parts.count > 1, let p = BindingPreset.fromCLI(parts[1]) {
                DispatchQueue.main.async {
                    self.applyBindingPreset(p)
                    reply("{\"ok\":true,\"preset\":\"\(p.rawValue)\"}")
                }
            } else {
                reply("{\"error\":\"usage: preset macToWinSmart|passthrough|bottomRowWin\"}")
            }

        default:
            reply("{\"error\":\"unknown command: \(cmd) (try 'help')\"}")
        }
    }
}

/// A peer route field editable in the popover.
enum PeerRouteField: CaseIterable {
    case usb4, lan, tailscale, pixelLan, pixelTailscale

    var label: String {
        switch self {
        case .usb4: return "PC USB4 / TB4 IP"
        case .lan: return "PC LAN IP"
        case .tailscale: return "PC Tailscale IP"
        case .pixelLan: return "Pixel LAN IP"
        case .pixelTailscale: return "Pixel Tailscale IP"
        }
    }
}

/// The settings UDPEngine.updateConfig uses; AppModel.applyAll calls it only when they change.
struct UDPRouteSettings: Equatable {
    let preference: TransportPreference
    let role: HostRole
    let usb4IP: String
    let lanIP: String
    let tsIP: String
    let serialDevice: String
    let pixelEnabled: Bool
    let pixelLanIP: String
    let pixelTsIP: String
}
