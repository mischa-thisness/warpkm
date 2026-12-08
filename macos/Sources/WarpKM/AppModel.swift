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
            if !syncingBindingsFromSwap {
                syncingBindingsFromSwap = true
                if swapCmdCtrl {
                    keyBindings.leftCommand = .leftCtrl
                    keyBindings.leftControl = .leftWin
                    keyBindings.rightCommand = .rightCtrl
                    keyBindings.rightControl = .rightWin
                } else {
                    keyBindings.leftCommand = .leftWin
                    keyBindings.leftControl = .leftCtrl
                    keyBindings.rightCommand = .rightWin
                    keyBindings.rightControl = .rightCtrl
                }
                syncingBindingsFromSwap = false
            }
            saveAndApply()
        }
    }
    @Published var keyBindings: KeyBindingsConfig {
        didSet {
            if !syncingBindingsFromSwap {
                syncingBindingsFromSwap = true
                swapCmdCtrl = (keyBindings.leftCommand == .leftCtrl)
                syncingBindingsFromSwap = false
            }
            saveAndApply()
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

    // Secondary peer: Pixel 10 Pro XL (Android UHID)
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
    let clipSync: ClipboardSyncService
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

    private let defaults = UserDefaults.standard

    init() {
        let sharedCfg = WarpKMAgentServer.loadSharedConfig()
        func sharedStr(_ key: String) -> String? {
            guard let s = (sharedCfg[key] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !s.isEmpty else { return nil }
            return s
        }
        func sharedBool(_ key: String) -> Bool? { sharedCfg[key] as? Bool }
        func sharedInt(_ key: String) -> Int? { sharedCfg[key] as? Int }
        func sharedDouble(_ key: String) -> Double? {
            if let d = sharedCfg[key] as? Double { return d }
            if let i = sharedCfg[key] as? Int { return Double(i) }
            return nil
        }

        self.enabled = sharedBool("Enabled") ?? (defaults.object(forKey: "enabled") as? Bool ?? true)
        self.role = sharedStr("Role").flatMap { HostRole(rawValue: $0.lowercased()) }
            ?? HostRole(rawValue: (defaults.string(forKey: "role") ?? "dual").lowercased())
            ?? .dual
        self.transportPreference = sharedStr("Transport").flatMap {
            let low = $0.lowercased()
            return TransportPreference(rawValue: low == "ts" ? "tailscale" : low)
        } ?? TransportPreference(rawValue: (defaults.string(forKey: "transport") ?? "auto").lowercased())
            ?? .auto
        self.crossingEdge = sharedStr("CrossingEdge").flatMap { CrossingEdge.fromCLI($0) }
            ?? CrossingEdge(rawValue: UInt8(defaults.object(forKey: "edge") as? Int ?? 0))
            ?? .left
        if let rawLP = defaults.data(forKey: "legionPortalV1"),
           let decodedLP = try? JSONDecoder().decode(EdgePortal.self, from: rawLP) {
            self.legionPortal = decodedLP
        } else {
            self.legionPortal = .defaultLegion
        }
        self.pollingRate = sharedInt("PollingRateHz").flatMap { PollingRate(rawValue: $0) }
            ?? PollingRate(rawValue: defaults.object(forKey: "pollingRate") as? Int ?? 500)
            ?? .hz500
        self.sensitivity = sharedDouble("Sensitivity") ?? (defaults.object(forKey: "sensitivity") as? Double ?? 1.0)
        self.barrierMs = sharedInt("BarrierMs") ?? (defaults.object(forKey: "barrierMs") as? Int ?? 40)
        let initialSwap = sharedBool("SwapCmdCtrl") ?? (defaults.object(forKey: "swapCmdCtrl") as? Bool ?? true)
        if let rawData = defaults.data(forKey: "keyBindingsV1"),
           let decoded = try? JSONDecoder().decode(KeyBindingsConfig.self, from: rawData) {
            self.keyBindings = decoded
            self.swapCmdCtrl = (decoded.leftCommand == .leftCtrl)
        } else {
            self.keyBindings = initialSwap ? KeyBindingsConfig.preset(.macToWinSmart) : KeyBindingsConfig.preset(.passthrough)
            self.swapCmdCtrl = initialSwap
        }
        self.clipboardSync = sharedBool("ClipboardSync") ?? (defaults.object(forKey: "clipboardSync") as? Bool ?? true)
        self.lockToCurrent = sharedBool("LockToCurrent") ?? (defaults.object(forKey: "lockToCurrent") as? Bool ?? false)
        self.localName = sharedStr("LocalName") ?? defaults.string(forKey: "localName") ?? (Host.current().localizedName ?? "studio-mac")
        self.primaryPeerName = sharedStr("PrimaryPeerName") ?? defaults.string(forKey: "primaryPeerName") ?? "desk-pc"
        self.pixelPeerName = sharedStr("PixelPeerName") ?? defaults.string(forKey: "pixelPeerName") ?? "phone-peer"
        self.showRttInMenuBar = defaults.object(forKey: "showRttInMenuBarV2") as? Bool ?? false
        self.usb4PeerIP = sharedStr("Usb4PeerIp") ?? defaults.string(forKey: "usb4PeerIP") ?? "10.99.99.2"
        self.lanPeerIP = sharedStr("LanPeerIp") ?? defaults.string(forKey: "lanPeerIP") ?? ""
        self.tailscalePeerIP = sharedStr("TailscalePeerIp") ?? defaults.string(forKey: "tailscalePeerIP") ?? ""
        self.selectedSerialDevice = defaults.string(forKey: "selectedSerialDevice") ?? ""
        self.pixelEnabled = sharedBool("PixelEnabled") ?? (defaults.object(forKey: "pixelEnabled") as? Bool ?? true)
        let savedPxEdge = defaults.object(forKey: "pixelEdge") as? Int ?? OptionalCrossingEdge.bottom.rawValue
        self.pixelEdge = sharedStr("PixelEdge").flatMap { OptionalCrossingEdge.fromCLI($0) }
            ?? OptionalCrossingEdge(rawValue: savedPxEdge)
            ?? .bottom
        if let rawPP = defaults.data(forKey: "pixelPortalV1"),
           let decodedPP = try? JSONDecoder().decode(EdgePortal.self, from: rawPP) {
            self.pixelPortal = decodedPP
        } else {
            self.pixelPortal = .defaultPixel
        }
        self.pixelLanIP = sharedStr("PixelLanIp") ?? defaults.string(forKey: "pixelLanIP") ?? ""
        self.pixelTailscaleIP = sharedStr("PixelTailscaleIp") ?? defaults.string(forKey: "pixelTailscaleIP") ?? ""
        self.startAtLogin = FileManager.default.fileExists(atPath: Self.launchAgentPath)

        self.udp = UDPEngine()
        self.clipSync = ClipboardSyncService(udp: udp)
        self.input = InputController(udp: udp)
        self.input.attachClipboardSync(self.clipSync)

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
                    let nextUSB4 = UDPEngine.detectUSB4Status(expectedPeerIP: self.usb4PeerIP)
                    if self.usb4Status != nextUSB4 { self.usb4Status = nextUSB4 }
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
        udp.onNetworkChanged = { [weak self] in
            DispatchQueue.main.async {
                guard let self = self else { return }
                let next = UDPEngine.detectUSB4Status(expectedPeerIP: self.usb4PeerIP)
                if self.usb4Status != next {
                    self.usb4Status = next
                    self.agentServer?.broadcastStatusEvent()
                }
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

        applyAll()
        udp.start()
        clipSync.start()
        input.start()
        refreshHardwareStatus()
        startControlSocket()
        let srv = WarpKMAgentServer(model: self)
        self.agentServer = srv
        srv.start()
    }

    func shutdown() {
        uiRefreshTimer?.invalidate()
        uiRefreshTimer = nil
        agentServer?.stop()
        agentServer = nil
        input.stop()
        clipSync.stop()
        udp.stop()
        if controlServerFD >= 0 {
            Darwin.close(controlServerFD)
            controlServerFD = -1
        }
        unlink("/tmp/warpkm.sock")
    }

    func setPopoverVisible(_ visible: Bool) {
        isPopoverVisible = visible
        if visible {
            paths = latestPaths
            pixelPaths = latestPixelPaths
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
        }
    }

    func refreshHardwareStatus() {
        let newUSB4 = UDPEngine.detectUSB4Status(expectedPeerIP: usb4PeerIP)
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
        pixelDaemonBusy = true
        let pxLan = pixelLanIP
        let pxTs = pixelTailscaleIP
        let lgLan = lanPeerIP
        let lgTs = tailscalePeerIP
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
            BIN=""
            for cand in "$HOME/.warpkm/warpkm-android" "$HOME/Projects/warpkm/dist/warpkm-android" "$BUNDLE_DIR/../../dist/warpkm-android"; do
              if [ -f "$cand" ]; then
                BIN="$cand"
                break
              fi
            done
            SERIAL=$("$ADB" devices | awk 'NR>1 && $2=="device"{print $1; exit}')
            if [ -z "$SERIAL" ]; then
              INST=$(perl -e 'alarm 2; exec @ARGV' dns-sd -B _adb-tls-connect._tcp local. 2>/dev/null | awk '/Add/{print $7; exit}')
              if [ -n "$INST" ]; then
                PORT=$(perl -e 'alarm 2; exec @ARGV' dns-sd -L "$INST" _adb-tls-connect._tcp local. 2>/dev/null | sed -n 's/.*can be reached at [^:]*:\([0-9]*\).*/\1/p' | head -n 1)
                if [ -n "$PORT" ]; then
                  if [ -n "$PIXEL_LAN" ]; then "$ADB" connect "$PIXEL_LAN:$PORT" >/dev/null 2>&1 || true; fi
                  if [ -n "$PIXEL_TS" ]; then "$ADB" connect "$PIXEL_TS:$PORT" >/dev/null 2>&1 || true; fi
                  SERIAL=$("$ADB" devices | awk 'NR>1 && $2=="device"{print $1; exit}')
                fi
              fi
            fi
            if [ -z "$SERIAL" ]; then
              if [ -n "$PIXEL_LAN" ]; then "$ADB" connect "$PIXEL_LAN:5555" >/dev/null 2>&1 || true; fi
              if [ -n "$PIXEL_TS" ]; then "$ADB" connect "$PIXEL_TS:5555" >/dev/null 2>&1 || true; fi
              SERIAL=$("$ADB" devices | awk 'NR>1 && $2=="device"{print $1; exit}')
            fi
            if [ -z "$SERIAL" ]; then
              echo "no adb device connected" >&2
              exit 3
            fi
            "$ADB" -s "$SERIAL" shell "pkill -x warpkm-android 2>/dev/null || true"
            if [ -n "$BIN" ]; then
              "$ADB" -s "$SERIAL" push "$BIN" /data/local/tmp/warpkm-android >/dev/null 2>&1 || true
            fi
            "$ADB" -s "$SERIAL" shell "if [ -f /data/local/tmp/warpkm-android ]; then chmod 755 /data/local/tmp/warpkm-android && setsid /data/local/tmp/warpkm-android -listen :48890 -peers '$PEERS_ARG' -role client -log /data/local/tmp/warpkm-android.log </dev/null >/dev/null 2>&1 & else exit 4; fi"
            """#

            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: "/bin/zsh")
            proc.arguments = ["-lc", script]
            var env = ProcessInfo.processInfo.environment
            env["PEERS_ARG"] = peersArg
            env["PIXEL_LAN"] = pxLan
            env["PIXEL_TS"] = pxTs
            env["BUNDLE_DIR"] = Bundle.main.bundlePath
            proc.environment = env
            do {
                try proc.run()
                proc.waitUntilExit()
                WarpLog.write("Pixel UHID launcher finished (exit=\(proc.terminationStatus), peers=\(peersArg))")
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

    private func saveAndApply() {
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
        var shared = WarpKMAgentServer.loadSharedConfig()
        shared["LocalName"] = localName
        shared["PrimaryPeerName"] = primaryPeerName
        shared["PixelPeerName"] = pixelPeerName
        shared["Enabled"] = enabled
        shared["Role"] = role.rawValue
        shared["Transport"] = transportPreference.rawValue
        shared["CrossingEdge"] = crossingEdge.label
        shared["PollingRateHz"] = pollingRate.rawValue
        shared["Sensitivity"] = (sensitivity * 100).rounded() / 100.0
        shared["BarrierMs"] = barrierMs
        shared["SwapCmdCtrl"] = swapCmdCtrl
        shared["ClipboardSync"] = clipboardSync
        shared["LockToCurrent"] = lockToCurrent
        shared["Usb4PeerIp"] = usb4PeerIP
        shared["LanPeerIp"] = lanPeerIP
        shared["TailscalePeerIp"] = tailscalePeerIP
        shared["PixelEnabled"] = pixelEnabled
        shared["PixelEdge"] = pixelEdge.label
        shared["PixelLanIp"] = pixelLanIP
        shared["PixelTailscaleIp"] = pixelTailscaleIP
        WarpKMAgentServer.saveSharedConfig(shared)
        applyAll()
    }

    private func applyAll() {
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
        let shared = WarpKMAgentServer.loadSharedConfig()
        let clipPort = UInt16((shared["ClipboardPort"] as? Int).flatMap { ($0 > 0 && $0 <= 65535) ? $0 : nil } ?? Int(WkcProto.defaultPort))
        let clipTok = (shared["ClipboardToken"] as? String) ?? ""
        clipSync.updateConfig(
            enabled: enabled,
            clipboardSync: clipboardSync,
            port: clipPort,
            token: clipTok,
            primaryName: primaryPeerName,
            pixelName: pixelPeerName,
            usb4IP: usb4PeerIP,
            lanIP: lanPeerIP,
            tsIP: tailscalePeerIP,
            pixelEnabled: pixelEnabled,
            pixelLanIP: pixelLanIP,
            pixelTsIP: pixelTailscaleIP
        )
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
        agentServer?.broadcastStatusEvent()
    }

    private func syncPeerRole() {
        // Tell Legion to take the complementary role (Dual stays Dual on both sides)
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

    // MARK: - Local Unix Control Socket (/tmp/warpkm.sock) for CLI Companion

    private func startControlSocket() {
        let sockPath = "/tmp/warpkm.sock"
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
        guard bindRes == 0, Darwin.listen(fd, 8) == 0 else {
            Darwin.close(fd)
            return
        }
        controlServerFD = fd

        controlQueue.async { [weak self] in
            while let self = self, self.controlServerFD >= 0 {
                let clientFD = Darwin.accept(self.controlServerFD, nil, nil)
                if clientFD < 0 { break }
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
                let freshUSB4 = UDPEngine.detectUSB4Status(expectedPeerIP: self.usb4PeerIP)
                if self.usb4Status != freshUSB4 { self.usb4Status = freshUSB4 }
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
                    "usb4_cable_linked": self.usb4Status.cableLinked,
                    "usb4_service_disabled": self.usb4Status.serviceDisabled,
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
