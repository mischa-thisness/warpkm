import SwiftUI
import AppKit

enum LatencyBand {
    case fast      // < 12 ms  -> White (normal)
    case medium    // 12..25ms -> Yellow
    case slow      // > 25 ms  -> Red
    case offline   // no peer  -> Red

    static func classify(rttMs: Double?, alive: Bool) -> LatencyBand {
        guard alive else { return .offline }
        guard let rtt = rttMs else { return .fast }
        if rtt < 12.0 { return .fast }
        if rtt <= 25.0 { return .medium }
        return .slow
    }

    var swiftUIColor: Color {
        switch self {
        case .fast: return .primary
        case .medium: return .yellow
        case .slow, .offline: return .red
        }
    }

    var nsColor: NSColor {
        switch self {
        case .fast: return .white
        case .medium: return .systemYellow
        case .slow, .offline: return .systemRed
        }
    }

    var label: String {
        switch self {
        case .fast: return "Normal"
        case .medium: return "Medium"
        case .slow: return "Slow"
        case .offline: return "Offline"
        }
    }
}

struct WarpKMPopoverView: View {
    @ObservedObject var model: AppModel

    static let popoverSize = NSSize(width: 436, height: 636)

    var body: some View {
        VStack(spacing: 0) {
            headerBar
            Divider().opacity(0.35)

            if let bindError = model.udpBindError {
                udpBindBanner(bindError)
                Divider().opacity(0.35)
            }

            if !model.hasAccessibility {
                accessibilityBanner
                Divider().opacity(0.35)
            }

            // Tab selector
            Picker("", selection: $model.uiSelectedTab) {
                Text("Control").tag(0)
                Text("Bindings").tag(1)
                Text("Latency").tag(2)
                Text("Tuning").tag(3)
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .padding(.horizontal, 16)
            .padding(.top, 10)
            .padding(.bottom, 8)

            ScrollView(.vertical, showsIndicators: true) {
                VStack(spacing: 10) {
                    if model.uiSelectedTab == 0 {
                        controlTab
                    } else if model.uiSelectedTab == 1 {
                        bindingsTab
                    } else if model.uiSelectedTab == 2 {
                        latencyLabTab
                    } else {
                        tuningTab
                    }
                }
                .padding(.horizontal, 16)
                .padding(.top, 2)
                .padding(.bottom, 14)
                .frame(maxWidth: .infinity)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)

            Divider().opacity(0.35)
            footerBar
        }
        .frame(width: Self.popoverSize.width, height: Self.popoverSize.height)
    }

    // MARK: - Header

    private var latencyBand: LatencyBand {
        model.effectiveLatencyBand
    }

    private var headerBar: some View {
        HStack(spacing: 10) {
            ZStack {
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .fill(statusColor.opacity(0.18))
                    .frame(width: 34, height: 34)
                Image(systemName: (model.controllingRemote || model.controlledByRemote) ? "cursorarrow.motionlines" : "rectangle.on.rectangle.angled")
                    .font(.system(size: 15, weight: .semibold))
                    .foregroundColor(statusColor)
            }

            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text("WarpKM")
                        .font(.system(size: 14, weight: .bold))
                    Text(statusBadgeText)
                        .font(.system(size: 10, weight: .semibold))
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(statusColor.opacity(0.18))
                        .foregroundColor(statusColor)
                        .clipShape(Capsule())

                    if let rttText = model.liveHeaderRttText {
                        let rttBand = model.liveHeaderRttBand
                        Text(rttText)
                            .font(.system(size: 10, weight: .semibold, design: .monospaced))
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(rttBand.swiftUIColor.opacity(0.14))
                            .foregroundColor(rttBand == .fast ? .primary : rttBand.swiftUIColor)
                            .clipShape(Capsule())
                    }
                }
                Text(statusSubtitle)
                    .font(.system(size: 11))
                    .foregroundColor(.secondary)
                    .lineLimit(1)
                    .truncationMode(.tail)
            }
            .layoutPriority(1)

            Spacer(minLength: 4)

            Toggle("", isOn: $model.enabled)
                .toggleStyle(.switch)
                .labelsHidden()
                .controlSize(.small)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
    }

    private var statusColor: Color {
        if !model.enabled { return .secondary }
        if model.udpBindError != nil { return .red }
        if model.controllingRemote || model.controlledByRemote { return .cyan }
        switch latencyBand {
        case .fast: return .green
        case .medium: return .yellow
        case .slow, .offline: return .red
        }
    }

    private var statusBadgeText: String {
        if !model.enabled { return "PAUSED" }
        if model.udpBindError != nil { return "NO UDP" }
        if model.controllingRemote { return model.activeRemoteTarget.activeBadge }
        if model.controlledByRemote { return "FROM PC" }
        if let t = model.activeTransport { return t.shortBadge }
        if let pt = model.pixelActiveTransport { return "PX·\(pt.shortBadge)" }
        return "OFFLINE"
    }

    private var statusSubtitle: String {
        if model.controllingRemote && model.activeRemoteTarget == .pixel,
           let pinfo = model.pixelActivePathInfo, pinfo.isAlive {
            return "\(pinfo.osName) · \(pinfo.ip) · \(pinfo.screenW)×\(pinfo.screenH)"
        }
        if let info = model.activePathInfo, info.isAlive {
            if let pinfo = model.pixelActivePathInfo, pinfo.isAlive {
                return "\(info.osName) + Pixel (\(pinfo.tag.shortBadge))"
            }
            return "\(info.osName) · \(info.ip) · \(info.screenW)×\(info.screenH)"
        }
        if let pinfo = model.pixelActivePathInfo, pinfo.isAlive {
            return "\(pinfo.osName) · \(pinfo.ip) · \(pinfo.screenW)×\(pinfo.screenH)"
        }
        if model.udpBindError != nil {
            return "UDP :48890 unavailable · see warp_diagnostics"
        }
        return "Waiting for PC or Pixel on UDP :48890…"
    }

    private func udpBindBanner(_ reason: String) -> some View {
        HStack(alignment: .center, spacing: 10) {
            Image(systemName: "exclamationmark.octagon.fill")
                .font(.system(size: 15))
                .foregroundColor(.red)
            VStack(alignment: .leading, spacing: 2) {
                Text("Peers Cannot Reach This Mac")
                    .font(.system(size: 11.5, weight: .semibold))
                Text(reason)
                    .font(.system(size: 10))
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 4)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 9)
        .background(Color.red.opacity(0.12))
    }

    private var accessibilityBanner: some View {
        HStack(alignment: .center, spacing: 10) {
            Image(systemName: "exclamationmark.triangle.fill")
                .font(.system(size: 15))
                .foregroundColor(.orange)
            VStack(alignment: .leading, spacing: 2) {
                Text("Accessibility Permission Needed")
                    .font(.system(size: 11.5, weight: .semibold))
                Text("Toggle WarpKM ON in Privacy → Accessibility (if already ON, toggle OFF → ON once).")
                    .font(.system(size: 10))
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 4)
            Button("Grant") {
                model.openAccessibilitySettings()
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.small)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 9)
        .background(Color.orange.opacity(0.12))
    }

    // MARK: - Tab 0: Control

    private var controlTab: some View {
        VStack(spacing: 10) {
            // Unified Windows PC card — mirrors Pixel's sleek single-card layout
            sectionCard(title: "Windows PC", icon: "laptopcomputer") {
                HStack(spacing: 8) {
                    let lgInfo = model.activePathInfo
                    let lgAlive = lgInfo?.isAlive == true
                    let lgBand = LatencyBand.classify(rttMs: lgInfo?.lastRttMs, alive: lgAlive)
                    Circle()
                        .fill(lgAlive ? (lgBand == .fast ? Color.green : lgBand.swiftUIColor) : Color.secondary.opacity(0.4))
                        .frame(width: 7, height: 7)
                    if let lg = lgInfo, lgAlive {
                        let rtt = lg.lastRttMs.map { String(format: " · %.1f ms", $0) } ?? ""
                        let res = (lg.screenW > 0 && lg.screenH > 0) ? " · \(lg.screenW)×\(lg.screenH)" : ""
                        Text("\(lg.tag.shortBadge) (\(lg.ip))\(rtt)\(res)")
                            .font(.system(size: 10.5, design: .monospaced))
                            .lineLimit(1)
                            .truncationMode(.tail)
                    } else {
                        Text("Offline — waiting for the PC on UDP :48890")
                            .font(.system(size: 11))
                            .foregroundColor(.secondary)
                    }
                    Spacer(minLength: 4)
                }

                // Role selector (compact equal-width pill bar)
                HStack(spacing: 8) {
                    Text("Role:")
                        .font(.system(size: 11))
                        .foregroundColor(.secondary)
                        .frame(width: 38, alignment: .leading)
                    pillSegmentBar(
                        items: HostRole.allCases.map { ($0, $0.shortLabel) },
                        selection: $model.role,
                        tint: .accentColor
                    )
                }

                // Crossing Edge selector
                HStack(spacing: 8) {
                    Text("Edge:")
                        .font(.system(size: 11))
                        .foregroundColor(.secondary)
                        .frame(width: 38, alignment: .leading)
                    pillSegmentBar(
                        items: CrossingEdge.allCases.map { ($0, $0.label) },
                        selection: $model.crossingEdge,
                        tint: .accentColor
                    )
                }

                // Mouse Polling Rate selector (equal-width pills -> zero "Raw" cutoff!)
                HStack(spacing: 8) {
                    Text("Rate:")
                        .font(.system(size: 11))
                        .foregroundColor(.secondary)
                        .frame(width: 38, alignment: .leading)
                    pillSegmentBar(
                        items: PollingRate.allCases.map { ($0, $0.label) },
                        selection: $model.pollingRate,
                        tint: .accentColor
                    )
                }

                if model.role == .macHost || model.role == .dual {
                    HStack(spacing: 8) {
                        Button {
                            model.input.jumpToRemoteNow(target: .legion)
                        } label: {
                            Label("Jump to PC", systemImage: "arrow.left.to.line")
                                .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(.borderedProminent)
                        .controlSize(.small)
                        .disabled(!model.canJumpToLegion)

                        if model.isAnyRemoteActive {
                            Button("Release") {
                                model.input.forceReleaseToLocal()
                            }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                        }
                    }
                    .padding(.top, 2)
                } else {
                    HStack(spacing: 8) {
                        Text("Listening for input from the PC as host.")
                            .font(.system(size: 10.5))
                            .foregroundColor(.secondary)
                        Spacer()
                        if model.isAnyRemoteActive {
                            Button("Release") {
                                model.input.forceReleaseToLocal()
                            }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                        }
                    }
                    .padding(.top, 2)
                }
            }

            // Android (UHID Cursor) card
            sectionCard(title: "Android (UHID Cursor)", icon: "iphone.gen3") {
                HStack(spacing: 8) {
                    let pxInfo = model.pixelActivePathInfo
                    let pxAlive = pxInfo?.isAlive == true
                    Circle()
                        .fill(pxAlive ? Color.green : Color.secondary.opacity(0.4))
                        .frame(width: 7, height: 7)
                    if let p = pxInfo, pxAlive {
                        let rtt = p.lastRttMs.map { String(format: " · %.1f ms", $0) } ?? ""
                        let res = (p.screenW > 0 && p.screenH > 0) ? " · \(p.screenW)×\(p.screenH)" : ""
                        Text("\(p.tag.shortBadge) (\(p.ip))\(rtt)\(res)")
                            .font(.system(size: 10.5, design: .monospaced))
                            .lineLimit(1)
                            .truncationMode(.tail)
                    } else {
                        Text("Offline — start UHID peer on Pixel")
                            .font(.system(size: 11))
                            .foregroundColor(.secondary)
                    }
                    Spacer(minLength: 4)
                    Toggle("", isOn: $model.pixelEnabled)
                        .toggleStyle(.switch)
                        .labelsHidden()
                        .controlSize(.mini)
                }

                HStack(spacing: 8) {
                    Text("Edge:")
                        .font(.system(size: 11))
                        .foregroundColor(.secondary)
                        .frame(width: 38, alignment: .leading)
                    pillSegmentBar(
                        items: OptionalCrossingEdge.allCases.map { ($0, $0.label) },
                        selection: $model.pixelEdge,
                        tint: .cyan
                    )
                }

                if model.portalsConflict {
                    Text("Overlap: Pixel & PC share \(model.crossingEdge.label) with overlapping zones — slide them apart below or pick another edge.")
                        .font(.system(size: 10))
                        .foregroundColor(.orange)
                        .fixedSize(horizontal: false, vertical: true)
                }

                HStack(spacing: 8) {
                    Button {
                        model.input.jumpToRemoteNow(target: .pixel)
                    } label: {
                        Label("Jump to Pixel", systemImage: "cursorarrow.click.2")
                            .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(.cyan)
                    .controlSize(.small)
                    .disabled(!model.canJumpToPixel)

                    Button {
                        model.startPixelPeerDaemon()
                    } label: {
                        if model.pixelDaemonBusy {
                            ProgressView().controlSize(.mini)
                        } else {
                            Label("Start Peer", systemImage: "bolt.fill")
                        }
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                    .disabled(model.pixelDaemonBusy)
                }
                .padding(.top, 2)
            }

            // Physical Edge Placement & Proportional Bezel Alignment
            physicalPlacementCard

            // Transport selector + live path health
            sectionCard(title: "Transport Link", icon: "bolt.horizontal.fill") {
                pillSegmentBar(
                    items: [
                        (TransportPreference.auto, "Auto"),
                        (TransportPreference.usb4, "USB4"),
                        (TransportPreference.lan, "LAN"),
                        (TransportPreference.tailscale, "TS"),
                        (TransportPreference.usbHID, "HID")
                    ],
                    selection: $model.transportPreference,
                    tint: .accentColor
                )

                // Live path badges
                HStack(spacing: 6) {
                    pathChip(tag: .usb4)
                    pathChip(tag: .lan)
                    pathChip(tag: .tailscale)
                }
                .padding(.top, 3)

                // USB4 / Thunderbolt Direct status row
                HStack(spacing: 6) {
                    Circle()
                        .fill(model.usb4Status.bridgeUp ? Color.green : Color.secondary.opacity(0.4))
                        .frame(width: 7, height: 7)
                    Text(model.usb4Status.bridgeUp
                         ? "USB4/TB4 Active (\(model.usb4Status.localIP ?? model.usb4Status.interfaceName))"
                         : "USB4/TB4 Direct: plug cable for ~0.2ms link")
                        .font(.system(size: 10.5))
                        .foregroundColor(.secondary)
                        .lineLimit(1)
                    Spacer()
                    Button(model.uiShowUSB4Help ? "Hide" : "Setup") {
                        model.uiShowUSB4Help.toggle()
                    }
                    .buttonStyle(.link)
                    .font(.system(size: 10.5))
                }
                .padding(.top, 2)

                if model.uiShowUSB4Help {
                    VStack(alignment: .leading, spacing: 5) {
                        Text("USB-to-USB Setup:")
                            .font(.system(size: 11, weight: .semibold))
                        Text("1. USB4 / TB4 Cable (~0.2ms): Plug USB4/TB4 cable between this Mac & the PC. Assign 10.99.99.1/30 on Mac Thunderbolt Bridge and 10.99.99.2/30 on the PC USB4 P2P.")
                            .font(.system(size: 10))
                            .foregroundColor(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                        Text("2. USB-HID Dongle (RP2040/Teensy): Choose 'USB-HID Dongle' above when plugged into /dev/cu.usbmodem*.")
                            .font(.system(size: 10))
                            .foregroundColor(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .padding(8)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(Color.primary.opacity(0.05))
                    .cornerRadius(6)
                }

                if model.transportPreference == .usbHID {
                    HStack {
                        Text("Serial Port:")
                            .font(.system(size: 11))
                        Spacer()
                        if model.availableSerialDevices.isEmpty {
                            Text("No /dev/cu.usbmodem* found")
                                .font(.system(size: 10.5))
                                .foregroundColor(.secondary)
                        } else {
                            Picker("", selection: $model.selectedSerialDevice) {
                                ForEach(model.availableSerialDevices, id: \.self) { dev in
                                    Text(dev.replacingOccurrences(of: "/dev/", with: "")).tag(dev)
                                }
                            }
                            .labelsHidden()
                            .frame(maxWidth: 185)
                        }
                    }
                    .padding(.top, 2)
                }

                DisclosureGroup("Peer Endpoints", isExpanded: $model.uiShowEndpointsEditor) {
                    VStack(spacing: 6) {
                        endpointRow(.usb4)
                        endpointRow(.lan)
                        endpointRow(.tailscale)
                        Divider().opacity(0.3)
                        endpointRow(.pixelLan)
                        endpointRow(.pixelTailscale)
                    }
                    .padding(.top, 4)
                }
                .font(.system(size: 11))
                .foregroundColor(.secondary)
                .padding(.top, 2)
            }
        }
    }

    // MARK: - Physical Edge Placement & Alignment Card

    private var physicalPlacementCard: some View {
        let _ = model.displayConfigVersion
        let editingPixel = (model.uiSelectedPlacementTarget == .pixel)
        let activeEdge: CrossingEdge = editingPixel ? (model.pixelEdge.crossingEdge ?? .bottom) : model.crossingEdge
        let activePortal: EdgePortal = editingPixel ? model.pixelPortal : model.legionPortal
        let isVerticalEdge = (activeEdge == .left || activeEdge == .right)
        let hostMetrics = model.hostDisplayMetrics(for: activeEdge)
        let startPct = Int((activePortal.start * 100).rounded())
        let endPct = Int((activePortal.end * 100).rounded())
        let spanPct = Int((activePortal.clampedSpan * 100).rounded())

        return sectionCard(title: "Physical Edge Placement (Drag to Align)", icon: "rectangle.3.group") {
            // Interactive proportional desk canvas
            DeskEdgeLayoutView(
                model: model,
                hostMetrics: model.mainHostDisplayMetrics()
            )
            .frame(height: 162)

            // Target toggle + exact portal range badge
            HStack(spacing: 6) {
                pillSegmentBar(
                    items: [
                        (RemoteTarget.legion, "PC · \(model.crossingEdge.label)"),
                        (RemoteTarget.pixel, "Pixel · \(model.pixelEdge.label)")
                    ],
                    selection: $model.uiSelectedPlacementTarget,
                    tint: editingPixel ? .cyan : .accentColor
                )
            }

            HStack(spacing: 6) {
                Text("\(activeEdge.label) zone: \(startPct)%–\(endPct)%")
                    .font(.system(size: 10.5, weight: .semibold, design: .monospaced))
                    .foregroundColor(editingPixel ? .cyan : .accentColor)
                Spacer()
                Text(String(format: "%d%% of %.1f\" edge", spanPct, hostMetrics.diagonalInches))
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundColor(.secondary)
            }

            // Physical size presets (auto-computed from real host mm + remote aspect)
            HStack(spacing: 5) {
                Text("Size:")
                    .font(.system(size: 10.5))
                    .foregroundColor(.secondary)
                    .frame(width: 34, alignment: .leading)
                if editingPixel {
                    presetChip("6.8\" Port", active: abs(model.pixelPortal.physicalInches - 6.8) < 0.2 && model.pixelPortal.clampedSpan < 0.16, tint: .cyan) {
                        model.applyPixelPhysicalPreset(inches: 6.8, landscape: false)
                    }
                    presetChip("6.8\" Land", active: abs(model.pixelPortal.physicalInches - 6.8) < 0.2 && model.pixelPortal.clampedSpan >= 0.16, tint: .cyan) {
                        model.applyPixelPhysicalPreset(inches: 6.8, landscape: true)
                    }
                    presetChip("20%", active: model.pixelPortal.physicalInches == 0 && abs(model.pixelPortal.clampedSpan - 0.20) < 0.02, tint: .cyan) {
                        model.applyPixelPhysicalPreset(inches: nil, customSpan: 0.20)
                    }
                    presetChip("Full", active: model.pixelPortal.clampedSpan >= 0.99, tint: .cyan) {
                        model.applyPixelPhysicalPreset(inches: nil)
                    }
                } else {
                    presetChip("14\"", active: abs(model.legionPortal.physicalInches - 14.0) < 0.2, tint: .accentColor) {
                        model.applyLegionPhysicalPreset(inches: 14.0)
                    }
                    presetChip("16\"", active: abs(model.legionPortal.physicalInches - 16.0) < 0.2, tint: .accentColor) {
                        model.applyLegionPhysicalPreset(inches: 16.0)
                    }
                    presetChip("24\"", active: abs(model.legionPortal.physicalInches - 24.0) < 0.2, tint: .accentColor) {
                        model.applyLegionPhysicalPreset(inches: 24.0)
                    }
                    presetChip("27\"", active: abs(model.legionPortal.physicalInches - 27.0) < 0.2, tint: .accentColor) {
                        model.applyLegionPhysicalPreset(inches: 27.0)
                    }
                    presetChip("Full", active: model.legionPortal.clampedSpan >= 0.99, tint: .accentColor) {
                        model.applyLegionPhysicalPreset(inches: nil)
                    }
                }
            }

            // Position slider + quick align snaps
            HStack(spacing: 6) {
                Text("Pos:")
                    .font(.system(size: 10.5))
                    .foregroundColor(.secondary)
                    .frame(width: 34, alignment: .leading)
                Slider(
                    value: Binding(
                        get: { editingPixel ? model.pixelPortal.position : model.legionPortal.position },
                        set: { val in
                            if editingPixel {
                                model.pixelPortal.position = val
                            } else {
                                model.legionPortal.position = val
                            }
                        }
                    ),
                    in: 0.0...1.0,
                    step: 0.01,
                    onEditingChanged: { editing in
                        if !editing { model.flushPendingSave() }
                    }
                )
                .controlSize(.small)
                .disabled(activePortal.clampedSpan >= 0.999)

                HStack(spacing: 3) {
                    snapMiniButton(isVerticalEdge ? "Top" : "L") {
                        if editingPixel { model.pixelPortal.position = 0.0 } else { model.legionPortal.position = 0.0 }
                    }
                    snapMiniButton("Mid") {
                        if editingPixel { model.pixelPortal.position = 0.5 } else { model.legionPortal.position = 0.5 }
                    }
                    snapMiniButton(isVerticalEdge ? "Bot" : "R") {
                        if editingPixel { model.pixelPortal.position = 1.0 } else { model.legionPortal.position = 1.0 }
                    }
                }
            }

            // Exact edge span slider
            HStack(spacing: 6) {
                Text("Span:")
                    .font(.system(size: 10.5))
                    .foregroundColor(.secondary)
                    .frame(width: 34, alignment: .leading)
                Slider(
                    value: Binding(
                        get: { editingPixel ? model.pixelPortal.span : model.legionPortal.span },
                        set: { val in
                            if editingPixel {
                                model.pixelPortal = EdgePortal(position: model.pixelPortal.position, span: val, physicalInches: 0)
                            } else {
                                model.legionPortal = EdgePortal(position: model.legionPortal.position, span: val, physicalInches: 0)
                            }
                        }
                    ),
                    in: 0.06...1.0,
                    step: 0.01,
                    onEditingChanged: { editing in
                        if !editing { model.flushPendingSave() }
                    }
                )
                .controlSize(.small)
                Text("\(spanPct)%")
                    .font(.system(size: 10.5, design: .monospaced))
                    .foregroundColor(.secondary)
                    .frame(width: 34, alignment: .trailing)
            }

            Text("Cursor only crosses inside the highlighted bezel zone and maps 1:1 to/from the remote display.")
                .font(.system(size: 9.5))
                .foregroundColor(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func presetChip(_ title: String, active: Bool, tint: Color, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 10, weight: active ? .semibold : .medium))
                .frame(maxWidth: .infinity)
                .padding(.vertical, 3.5)
                .background(active ? tint.opacity(0.24) : Color.primary.opacity(0.06), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                        .stroke(active ? tint.opacity(0.75) : Color.clear, lineWidth: 1)
                )
                .foregroundColor(active ? tint : .primary)
        }
        .buttonStyle(.plain)
    }

    private func snapMiniButton(_ title: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 9.5, weight: .medium))
                .padding(.horizontal, 5.5)
                .padding(.vertical, 2.5)
                .background(Color.primary.opacity(0.08), in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                .foregroundColor(.secondary)
        }
        .buttonStyle(.plain)
    }

    private func pillSegmentBar<T: Hashable>(
        items: [(T, String)],
        selection: Binding<T>,
        tint: Color
    ) -> some View {
        HStack(spacing: 2) {
            ForEach(Array(items.enumerated()), id: \.offset) { _, pair in
                let isSel = (selection.wrappedValue == pair.0)
                Button {
                    selection.wrappedValue = pair.0
                } label: {
                    Text(pair.1)
                        .font(.system(size: 10.5, weight: isSel ? .semibold : .medium))
                        .lineLimit(1)
                        .minimumScaleFactor(0.82)
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 4.5)
                        .padding(.horizontal, 4)
                        .background(
                            isSel ? tint : Color.clear,
                            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                        )
                        .foregroundColor(isSel ? .white : .primary.opacity(0.85))
                }
                .buttonStyle(.plain)
            }
        }
        .padding(2.5)
        .background(Color.primary.opacity(0.08), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    private func pathChip(tag: TransportTag) -> some View {
        let info = model.paths[tag]
        let alive = info?.isAlive == true
        let isSelected = model.activeTransport == tag
        let band = LatencyBand.classify(rttMs: info?.lastRttMs, alive: alive)
        let rttStr = info?.lastRttMs.map { String(format: "%.1fms", $0) } ?? (alive ? "up" : "offline")

        return VStack(spacing: 2) {
            HStack(spacing: 4) {
                Circle()
                    .fill(alive ? (band == .fast ? Color.green : band.swiftUIColor) : Color.secondary.opacity(0.3))
                    .frame(width: 6, height: 6)
                Text(tag.shortBadge)
                    .font(.system(size: 10.5, weight: .semibold))
            }
            Text(rttStr)
                .font(.system(size: 10, design: .monospaced))
                .foregroundColor(alive ? .primary : .secondary)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 6)
        .background(isSelected ? Color.accentColor.opacity(0.14) : Color.primary.opacity(0.05))
        .overlay(
            RoundedRectangle(cornerRadius: 6, style: .continuous)
                .stroke(isSelected ? Color.accentColor.opacity(0.55) : Color.clear, lineWidth: 1)
        )
        .cornerRadius(6)
    }

    // Typing edits a draft; the route is validated and stored on Return or focus loss, so
    // half-typed addresses are neither applied nor saved (ENG-15).
    private func endpointRow(_ field: PeerRouteField) -> some View {
        HStack {
            Text(field.label)
                .font(.system(size: 11))
                .foregroundColor(.secondary)
            Spacer()
            TextField(
                "",
                text: Binding(
                    get: { model.endpointText(field) },
                    set: { model.editEndpoint(field, $0) }
                ),
                onEditingChanged: { editing in
                    if !editing { model.commitEndpoint(field) }
                },
                onCommit: { model.commitEndpoint(field) }
            )
                .textFieldStyle(.roundedBorder)
                .font(.system(size: 11, design: .monospaced))
                .frame(width: 155)
        }
    }

    // MARK: - Tab 1: Keychron Key & Mouse Bindings

    private var bindingsTab: some View {
        VStack(spacing: 10) {
            // Connected Keychron hardware + Presets
            sectionCard(title: "Keychron Devices & Presets (Mac → PC)", icon: "keyboard") {
                if !model.connectedKeychronDevices.isEmpty {
                    HStack(spacing: 6) {
                        Circle().fill(Color.green).frame(width: 6, height: 6)
                        Text(model.connectedKeychronDevices.joined(separator: " · "))
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundColor(.primary)
                            .lineLimit(1)
                            .truncationMode(.tail)
                    }
                } else {
                    Text("Applies whenever Mac sends keyboard & mouse input to the PC.")
                        .font(.system(size: 10.5))
                        .foregroundColor(.secondary)
                }

                HStack(spacing: 6) {
                    let curPreset = model.activeBindingPreset
                    ForEach(BindingPreset.allCases) { preset in
                        presetChip(presetShortName(preset), active: curPreset == preset, tint: .accentColor) {
                            model.applyBindingPreset(preset)
                        }
                    }
                }
                .padding(.top, 2)
            }

            // Live Input Checker / Inspector
            sectionCard(title: "Live Key & Mouse Inspector", icon: "magnifyingglass.circle") {
                HStack(spacing: 8) {
                    Button {
                        model.inspectInputEnabled.toggle()
                    } label: {
                        HStack(spacing: 5) {
                            Circle()
                                .fill(model.inspectInputEnabled ? Color.cyan : Color.secondary.opacity(0.5))
                                .frame(width: 7, height: 7)
                            Text(model.inspectInputEnabled ? "Inspecting — Press Any Key / Side Btn" : "Inspect Live Input")
                                .font(.system(size: 11, weight: .semibold))
                        }
                        .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(model.inspectInputEnabled ? .cyan : .accentColor)
                    .controlSize(.small)

                    if !model.inspectedEvents.isEmpty {
                        Button("Clear") {
                            model.clearInspectedEvents()
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                    }
                }

                if model.inspectedEvents.isEmpty {
                    Text("Click Inspect, then press Cmd, Opt, Ctrl, Fn, or your Keychron mouse side buttons to verify what the PC receives.")
                        .font(.system(size: 10))
                        .foregroundColor(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                } else {
                    VStack(spacing: 4) {
                        ForEach(model.inspectedEvents.prefix(4)) { ev in
                            HStack(spacing: 6) {
                                Text(ev.kind)
                                    .font(.system(size: 9, weight: .bold, design: .monospaced))
                                    .padding(.horizontal, 5)
                                    .padding(.vertical, 1.5)
                                    .background(ev.kind == "MOUSE" ? Color.purple.opacity(0.22) : Color.cyan.opacity(0.2))
                                    .foregroundColor(ev.kind == "MOUSE" ? .purple : .cyan)
                                    .cornerRadius(4)
                                Text(ev.sourceText)
                                    .font(.system(size: 10, design: .monospaced))
                                    .lineLimit(1)
                                Spacer(minLength: 2)
                                Text("→ \(ev.targetText)")
                                    .font(.system(size: 10, weight: .semibold, design: .monospaced))
                                    .foregroundColor(.green)
                                    .lineLimit(1)
                            }
                            .padding(.vertical, 2)
                        }
                    }
                    .padding(6)
                    .background(Color.black.opacity(0.18))
                    .cornerRadius(6)
                }
            }

            // Mouse Side Buttons
            sectionCard(title: "Mouse Side & Middle Buttons", icon: "computermouse") {
                ForEach(MouseButtonSlot.allCases) { slot in
                    let isHi = (model.highlightedMouseSlot == slot)
                    HStack(spacing: 8) {
                        Text(slot.label)
                            .font(.system(size: 11, weight: isHi ? .semibold : .regular))
                            .foregroundColor(isHi ? .cyan : .primary)
                        Spacer()
                        Picker("", selection: Binding(
                            get: { model.keyBindings.action(for: slot) },
                            set: { model.keyBindings.setAction($0, for: slot) }
                        )) {
                            ForEach(MouseButtonAction.allCases) { act in
                                Text(act.label).tag(act)
                            }
                        }
                        .labelsHidden()
                        .pickerStyle(.menu)
                        .frame(width: 175)
                    }
                    .padding(.horizontal, isHi ? 5 : 0)
                    .padding(.vertical, isHi ? 2 : 0)
                    .background(isHi ? Color.cyan.opacity(0.12) : Color.clear)
                    .cornerRadius(5)
                }
            }

            // Modifiers & Special Keys (Cmd, Opt/Alt, Ctrl, Fn, Caps)
            sectionCard(title: "Modifiers & Special Keys (Alt / Cmd / Ctrl / Fn / Win)", icon: "command") {
                ForEach(ModifierSlot.allCases) { slot in
                    let isHi = (model.highlightedModSlot == slot)
                    HStack(spacing: 8) {
                        Text(slot.label)
                            .font(.system(size: 11, weight: isHi ? .semibold : .regular))
                            .foregroundColor(isHi ? .cyan : .primary)
                        Spacer()
                        Picker("", selection: Binding(
                            get: { model.keyBindings.target(for: slot) },
                            set: { model.keyBindings.setTarget($0, for: slot) }
                        )) {
                            ForEach(RemoteKeyTarget.allCases) { tgt in
                                Text(tgt.label).tag(tgt)
                            }
                        }
                        .labelsHidden()
                        .pickerStyle(.menu)
                        .frame(width: 155)
                    }
                    .padding(.horizontal, isHi ? 5 : 0)
                    .padding(.vertical, isHi ? 2 : 0)
                    .background(isHi ? Color.cyan.opacity(0.12) : Color.clear)
                    .cornerRadius(5)
                }
            }
        }
    }

    private func presetShortName(_ p: BindingPreset) -> String {
        switch p {
        case .macToWinSmart: return "Mac → Win"
        case .passthrough:   return "1:1 Win Mode"
        case .bottomRowWin:  return "Win Row"
        }
    }

    // MARK: - Tab 2: Latency & Jitter Lab

    private var latencyLabTab: some View {
        let targetAlive = (model.benchTarget == .pixel) ? (model.pixelActiveTransport != nil) : (model.activeTransport != nil)
        return VStack(spacing: 10) {
            sectionCard(title: "Mouse-Rate Latency & Jitter Test", icon: "waveform.path.ecg") {
                HStack {
                    Text("Target Peer:")
                        .font(.system(size: 11.5))
                    Spacer()
                    pillSegmentBar(
                        items: [(RemoteTarget.legion, "PC"), (RemoteTarget.pixel, "Pixel")],
                        selection: $model.benchTarget,
                        tint: model.benchTarget == .pixel ? .cyan : .accentColor
                    )
                    .frame(width: 220)
                }

                HStack {
                    Text("Test Rate:")
                        .font(.system(size: 11.5))
                    Spacer()
                    pillSegmentBar(
                        items: [(250, "250 Hz"), (500, "500 Hz"), (1000, "1 kHz")],
                        selection: $model.benchRateHz,
                        tint: .accentColor
                    )
                    .frame(width: 220)
                }

                HStack(spacing: 8) {
                    Button {
                        model.runQuickBenchmark()
                    } label: {
                        if model.benchRunning {
                            ProgressView().controlSize(.small).frame(maxWidth: .infinity)
                        } else {
                            Label("Run Quick Test", systemImage: "play.fill")
                                .frame(maxWidth: .infinity)
                        }
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(model.benchTarget == .pixel ? .cyan : .accentColor)
                    .controlSize(.regular)
                    .disabled(model.benchRunning || !targetAlive)

                    Button {
                        model.runCompareTransports()
                    } label: {
                        Label("Compare All", systemImage: "chart.bar.xaxis")
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.regular)
                    .disabled(model.benchRunning || !targetAlive)
                }
                .padding(.top, 4)

                if let res = model.latestBench {
                    VStack(spacing: 8) {
                        HStack {
                            Text("\(res.targetLabel) · \(res.transportLabel) (\(res.peerIP)) · \(res.rateHz) Hz")
                                .font(.system(size: 11, weight: .semibold))
                                .lineLimit(1)
                                .truncationMode(.tail)
                            Spacer()
                            Text(String(format: "Loss: %.1f%%", res.lossPct))
                                .font(.system(size: 10.5, design: .monospaced))
                                .foregroundColor(res.lossPct > 0 ? .orange : .green)
                        }

                        RTTSparklineView(samples: res.samplesMs, p50: res.p50Ms, p99: res.p99Ms)
                            .frame(height: 70)

                        LazyVGrid(columns: [
                            GridItem(.flexible()), GridItem(.flexible()), GridItem(.flexible())
                        ], spacing: 6) {
                            metricTile("p50 RTT", String(format: "%.2f ms", res.p50Ms), highlight: true)
                            metricTile("p95 RTT", String(format: "%.2f ms", res.p95Ms))
                            metricTile("p99 RTT", String(format: "%.2f ms", res.p99Ms))
                            metricTile("Jitter", String(format: "%.2f ms", res.jitterMs))
                            metricTile("1-Way Est", String(format: "%.2f ms", res.oneWayP50Ms))
                            metricTile("240Hz Lag", String(format: "%.2f fr", res.framesAt240Hz))
                        }

                        Text(String(format: "Min %.2fms · Max %.2fms · σ %.2fms · Peer %.0fµs",
                                    res.minMs, res.maxMs, res.stddevMs, res.peerProcUs))
                            .font(.system(size: 9.5, design: .monospaced))
                            .foregroundColor(.secondary)
                            .frame(maxWidth: .infinity, alignment: .leading)
                    }
                    .padding(.top, 6)
                } else {
                    Text("Sends 200 paced 32-byte binary UDP packets at real mouse polling rates to measure end-to-end RTT, RFC 3550 jitter, loss, and 240 Hz frame impact.")
                        .font(.system(size: 10.5))
                        .foregroundColor(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.top, 4)
                }
            }

            if model.compareResults.count > 1 {
                let compTitle = "Transport Comparison\(model.compareResults.first.map { " (\($0.targetLabel))" } ?? "")"
                sectionCard(title: compTitle, icon: "list.bullet.rectangle") {
                    ForEach(model.compareResults) { r in
                        HStack {
                            Text(r.transportLabel)
                                .font(.system(size: 11, weight: .semibold))
                                .frame(width: 82, alignment: .leading)
                            Text(String(format: "p50 %.2fms", r.p50Ms))
                                .font(.system(size: 10.5, design: .monospaced))
                            Spacer()
                            Text(String(format: "p99 %.2fms", r.p99Ms))
                                .font(.system(size: 10.5, design: .monospaced))
                                .foregroundColor(.secondary)
                            Text(String(format: "jit %.2fms", r.jitterMs))
                                .font(.system(size: 10.5, design: .monospaced))
                                .foregroundColor(.cyan)
                        }
                        .padding(.vertical, 2)
                    }
                }
            }
        }
    }

    private func metricTile(_ title: String, _ value: String, highlight: Bool = false) -> some View {
        VStack(spacing: 2) {
            Text(title)
                .font(.system(size: 9.5))
                .foregroundColor(.secondary)
            Text(value)
                .font(.system(size: 12, weight: .bold, design: .monospaced))
                .foregroundColor(highlight ? .green : .primary)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 5)
        .background(Color.primary.opacity(0.05))
        .cornerRadius(6)
    }

    // MARK: - Tab 3: Tuning

    private var tuningTab: some View {
        VStack(spacing: 10) {
            sectionCard(title: "Cursor & Keyboard", icon: "slider.horizontal.3") {
                VStack(alignment: .leading, spacing: 4) {
                    HStack {
                        Text("Remote Cursor Speed")
                            .font(.system(size: 11.5))
                        Spacer()
                        Text(String(format: "%.2f×", model.sensitivity))
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundColor(.secondary)
                    }
                    Slider(value: $model.sensitivity, in: 0.4...2.2, step: 0.05, onEditingChanged: { editing in
                        if !editing { model.flushPendingSave() }
                    })
                }

                HStack {
                    Text("Edge Barrier Delay")
                        .font(.system(size: 11.5))
                    Spacer()
                    pillSegmentBar(
                        items: [(0, "0 ms"), (40, "40 ms"), (80, "80 ms")],
                        selection: $model.barrierMs,
                        tint: .accentColor
                    )
                    .frame(width: 190)
                }

                Toggle("Smart Mac ↔ Win Modifier Swap (⌘ ↔ Ctrl)", isOn: $model.swapCmdCtrl)
                    .font(.system(size: 11.5))
                Button {
                    model.uiSelectedTab = 1
                } label: {
                    Label("Customize Keychron Keys & Mouse Buttons…", systemImage: "keyboard")
                        .font(.system(size: 11))
                }
                .buttonStyle(.link)
                Toggle("Auto-Sync Text Clipboard on Cross", isOn: $model.clipboardSync)
                    .font(.system(size: 11.5))
            }

            sectionCard(title: "Menu Bar Icon Color Scale", icon: "paintpalette") {
                LazyVGrid(columns: [GridItem(.flexible(), alignment: .leading), GridItem(.flexible(), alignment: .leading)], alignment: .leading, spacing: 6) {
                    legendDot(color: .white, text: "< 12ms Normal")
                    legendDot(color: .yellow, text: "12–25ms Med")
                    legendDot(color: .red, text: "> 25ms Slow / Off")
                    legendDot(color: .cyan, text: "Active Control")
                }
                .padding(.vertical, 2)

                HStack(spacing: 6) {
                    iconStateLegendChip(symbol: "rectangle.on.rectangle.angled", label: "LAN", color: .primary)
                    iconStateLegendChip(symbol: "bolt.horizontal.fill", label: "USB4", color: .primary)
                    iconStateLegendChip(symbol: "cursorarrow.motionlines", label: "Active", color: .cyan)
                    iconStateLegendChip(symbol: "rectangle.slash", label: "Paused", color: .secondary)
                }
                .padding(.vertical, 2)

                Toggle("Also show numeric ms text in Menu Bar", isOn: $model.showRttInMenuBar)
                    .font(.system(size: 11.5))
            }

            sectionCard(title: "App & Safety", icon: "shield.checkered") {
                Toggle("Start WarpKM at Login", isOn: $model.startAtLogin)
                    .font(.system(size: 11.5))

                HStack {
                    Text("Accessibility Permission")
                        .font(.system(size: 11.5))
                    Spacer()
                    if model.hasAccessibility {
                        Text("Granted")
                            .font(.system(size: 10.5, weight: .semibold))
                            .padding(.horizontal, 7)
                            .padding(.vertical, 2)
                            .background(Color.green.opacity(0.18))
                            .foregroundColor(.green)
                            .clipShape(Capsule())
                    } else {
                        Button("Grant Required") {
                            model.openAccessibilitySettings()
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.mini)
                        .tint(.orange)
                    }
                }
                .padding(.top, 2)

                HStack {
                    Text("Toggle Flyout Hotkey")
                        .font(.system(size: 11.5))
                    Spacer()
                    Text("⌃⌥W")
                        .font(.system(size: 11, weight: .semibold, design: .monospaced))
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.primary.opacity(0.08))
                        .cornerRadius(4)
                }

                HStack {
                    Text("Hardware Panic Unlock")
                        .font(.system(size: 11.5))
                    Spacer()
                    Text("⌃⌥⌘⎋")
                        .font(.system(size: 11, weight: .semibold, design: .monospaced))
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.primary.opacity(0.08))
                        .cornerRadius(4)
                }

                HStack {
                    Text("Version \(WKMProto.appVersion)")
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundColor(.secondary)
                    Spacer()
                    Button("Open Log File") {
                        model.openLogFile()
                    }
                    .buttonStyle(.link)
                    .font(.system(size: 10.5))
                }
                .padding(.top, 2)
            }
        }
    }

    private func legendDot(color: Color, text: String) -> some View {
        HStack(spacing: 4) {
            Circle()
                .fill(color)
                .overlay(Circle().stroke(Color.primary.opacity(0.25), lineWidth: 0.5))
                .frame(width: 8, height: 8)
            Text(text)
                .font(.system(size: 10))
                .foregroundColor(.secondary)
        }
    }

    private func iconStateLegendChip(symbol: String, label: String, color: Color) -> some View {
        HStack(spacing: 4) {
            Image(systemName: symbol)
                .font(.system(size: 10, weight: .semibold))
                .foregroundColor(color)
            Text(label)
                .font(.system(size: 9.5, weight: .medium))
                .foregroundColor(.secondary)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 4)
        .background(Color.primary.opacity(0.05), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
    }

    // MARK: - Footer & Helpers

    private var footerBar: some View {
        HStack {
            Text("⌃⌥⌘⎋ Panic Release · ⌃⌥W")
                .font(.system(size: 11))
                .foregroundColor(.secondary)
            Spacer()
            if model.livePacketsPerSec > 0 {
                Text("\(model.livePacketsPerSec) pkt/s")
                    .font(.system(size: 10.5, design: .monospaced))
                    .foregroundColor(.cyan)
            }
            Button("Quit") {
                model.shutdown()
                NSApp.terminate(nil)
            }
            .buttonStyle(.borderless)
            .font(.system(size: 11.5, weight: .medium))
            .foregroundColor(.secondary)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 9)
    }

    private func sectionCard<Content: View>(title: String, icon: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 6) {
                Image(systemName: icon)
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundColor(.accentColor)
                Text(title)
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundColor(.secondary)
            }
            content()
        }
        .padding(11)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color.primary.opacity(0.05))
        .cornerRadius(9)
    }
}

// MARK: - Interactive Physical Desk Edge Placement Canvas

struct DeskEdgeLayoutView: View {
    @ObservedObject var model: AppModel
    let hostMetrics: HostDisplayMetrics

    var body: some View {
        GeometryReader { geo in
            let w = geo.size.width
            let h = geo.size.height

            // Compute proportional Mac display box centered inside the canvas with margins for side/top/bottom peers
            let aspect = max(1.2, min(2.4, Double(hostMetrics.rect.width / max(1, hostMetrics.rect.height))))
            let maxMacW = w - 126
            let maxMacH = h - 56
            let macW = min(maxMacW, maxMacH * CGFloat(aspect))
            let macH = macW / CGFloat(aspect)
            let macRect = CGRect(
                x: (w - macW) / 2.0,
                y: (h - macH) / 2.0,
                width: macW,
                height: macH
            )

            ZStack {
                // Desk background surface
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .fill(Color.black.opacity(0.24))
                    .overlay(
                        RoundedRectangle(cornerRadius: 8, style: .continuous)
                            .stroke(Color.primary.opacity(0.08), lineWidth: 1)
                    )

                // Center Mac Display (real physical proportion)
                RoundedRectangle(cornerRadius: 5, style: .continuous)
                    .fill(Color.primary.opacity(0.09))
                    .overlay(
                        RoundedRectangle(cornerRadius: 5, style: .continuous)
                            .stroke(Color.primary.opacity(0.28), lineWidth: 1.2)
                    )
                    .frame(width: macRect.width, height: macRect.height)
                    .position(x: macRect.midX, y: macRect.midY)

                VStack(spacing: 1.5) {
                    Text(String(format: "Mac %.1f\"", hostMetrics.diagonalInches))
                        .font(.system(size: 10.5, weight: .semibold))
                    Text("\(Int(hostMetrics.rect.width))×\(Int(hostMetrics.rect.height))")
                        .font(.system(size: 9, design: .monospaced))
                        .foregroundColor(.secondary)
                    Text("drag peers along edges")
                        .font(.system(size: 8.5))
                        .foregroundColor(.secondary.opacity(0.8))
                }
                .position(x: macRect.midX, y: macRect.midY)

                // PC active bezel seam + draggable proportional display block
                portalSeam(edge: model.crossingEdge, portal: model.legionPortal, macRect: macRect, color: .accentColor)
                peerBlock(
                    target: .legion,
                    title: "PC",
                    edge: model.crossingEdge,
                    portal: model.legionPortal,
                    macRect: macRect,
                    color: .accentColor,
                    depth: 48,
                    minVisualLength: 28
                )

                // Pixel active bezel seam + draggable proportional phone block
                if model.pixelEnabled, let pEdge = model.pixelEdge.crossingEdge {
                    portalSeam(edge: pEdge, portal: model.pixelPortal, macRect: macRect, color: .cyan)
                    peerBlock(
                        target: .pixel,
                        title: "Pixel",
                        edge: pEdge,
                        portal: model.pixelPortal,
                        macRect: macRect,
                        color: .cyan,
                        depth: 22,
                        minVisualLength: 30
                    )
                }
            }
            .coordinateSpace(name: "deskCanvas")
        }
    }

    @ViewBuilder
    private func portalSeam(edge: CrossingEdge, portal: EdgePortal, macRect: CGRect, color: Color) -> some View {
        let s = CGFloat(portal.start)
        let len = CGFloat(portal.clampedSpan)
        switch edge {
        case .left:
            Capsule()
                .fill(color)
                .shadow(color: color.opacity(0.65), radius: 3)
                .frame(width: 3.5, height: max(6, macRect.height * len))
                .position(x: macRect.minX, y: macRect.minY + macRect.height * (s + len / 2.0))
        case .right:
            Capsule()
                .fill(color)
                .shadow(color: color.opacity(0.65), radius: 3)
                .frame(width: 3.5, height: max(6, macRect.height * len))
                .position(x: macRect.maxX, y: macRect.minY + macRect.height * (s + len / 2.0))
        case .top:
            Capsule()
                .fill(color)
                .shadow(color: color.opacity(0.65), radius: 3)
                .frame(width: max(6, macRect.width * len), height: 3.5)
                .position(x: macRect.minX + macRect.width * (s + len / 2.0), y: macRect.minY)
        case .bottom:
            Capsule()
                .fill(color)
                .shadow(color: color.opacity(0.65), radius: 3)
                .frame(width: max(6, macRect.width * len), height: 3.5)
                .position(x: macRect.minX + macRect.width * (s + len / 2.0), y: macRect.maxY)
        }
    }

    @ViewBuilder
    private func peerBlock(
        target: RemoteTarget,
        title: String,
        edge: CrossingEdge,
        portal: EdgePortal,
        macRect: CGRect,
        color: Color,
        depth: CGFloat,
        minVisualLength: CGFloat
    ) -> some View {
        let isSelected = (model.uiSelectedPlacementTarget == target)
        let s = CGFloat(portal.start)
        let span = CGFloat(portal.clampedSpan)
        let centerFrac = s + span / 2.0
        let gap: CGFloat = 5.0

        let blockSize: CGSize = {
            switch edge {
            case .left, .right:
                let exactH = macRect.height * span
                return CGSize(width: depth, height: max(minVisualLength, exactH))
            case .top, .bottom:
                let exactW = macRect.width * span
                return CGSize(width: max(minVisualLength, exactW), height: depth)
            }
        }()

        let blockCenter: CGPoint = {
            switch edge {
            case .left:
                let cy = macRect.minY + macRect.height * centerFrac
                let clampedY = min(max(cy, macRect.minY + blockSize.height / 2.0 - 4), macRect.maxY - blockSize.height / 2.0 + 4)
                return CGPoint(x: macRect.minX - gap - blockSize.width / 2.0, y: clampedY)
            case .right:
                let cy = macRect.minY + macRect.height * centerFrac
                let clampedY = min(max(cy, macRect.minY + blockSize.height / 2.0 - 4), macRect.maxY - blockSize.height / 2.0 + 4)
                return CGPoint(x: macRect.maxX + gap + blockSize.width / 2.0, y: clampedY)
            case .top:
                let cx = macRect.minX + macRect.width * centerFrac
                let clampedX = min(max(cx, macRect.minX + blockSize.width / 2.0 - 4), macRect.maxX - blockSize.width / 2.0 + 4)
                return CGPoint(x: clampedX, y: macRect.minY - gap - blockSize.height / 2.0)
            case .bottom:
                let cx = macRect.minX + macRect.width * centerFrac
                let clampedX = min(max(cx, macRect.minX + blockSize.width / 2.0 - 4), macRect.maxX - blockSize.width / 2.0 + 4)
                return CGPoint(x: clampedX, y: macRect.maxY + gap + blockSize.height / 2.0)
            }
        }()

        ZStack {
            RoundedRectangle(cornerRadius: 5, style: .continuous)
                .fill(color.opacity(isSelected ? 0.30 : 0.16))
                .overlay(
                    RoundedRectangle(cornerRadius: 5, style: .continuous)
                        .stroke(color.opacity(isSelected ? 0.95 : 0.55), lineWidth: isSelected ? 1.5 : 1.0)
                )
            Text(title)
                .font(.system(size: 8.5, weight: .bold))
                .foregroundColor(isSelected ? .white : color)
                .lineLimit(1)
                .minimumScaleFactor(0.75)
                .padding(.horizontal, 2)
        }
        .frame(width: blockSize.width, height: blockSize.height)
        .contentShape(Rectangle())
        .onHover { hovering in
            if hovering {
                ((edge == .left || edge == .right) ? NSCursor.resizeUpDown : NSCursor.resizeLeftRight).set()
            } else {
                NSCursor.arrow.set()
            }
        }
        .gesture(
            DragGesture(minimumDistance: 0, coordinateSpace: .named("deskCanvas"))
                .onChanged { value in
                    if model.uiSelectedPlacementTarget != target {
                        model.uiSelectedPlacementTarget = target
                    }
                    let sp = portal.clampedSpan
                    guard sp < 0.999 else { return }
                    let cursorFrac: Double
                    switch edge {
                    case .left, .right:
                        cursorFrac = Double((value.location.y - macRect.minY) / max(1, macRect.height))
                    case .top, .bottom:
                        cursorFrac = Double((value.location.x - macRect.minX) / max(1, macRect.width))
                    }
                    let desiredStart = cursorFrac - sp / 2.0
                    let newPos = min(max(desiredStart / (1.0 - sp), 0.0), 1.0)
                    if target == .pixel {
                        model.pixelPortal.position = newPos
                    } else {
                        model.legionPortal.position = newPos
                    }
                }
                .onEnded { _ in
                    // The drag moved the portal in memory; write the settings once, now (PERF-2).
                    model.flushPendingSave()
                }
        )
        .position(blockCenter)
        .zIndex(isSelected ? 2 : 1)
    }
}

// MARK: - Native SwiftUI RTT Sparkline

struct RTTSparklineView: View {
    let samples: [Double]
    let p50: Double
    let p99: Double

    var body: some View {
        GeometryReader { geo in
            let w = geo.size.width
            let h = geo.size.height
            let maxVal = max(samples.max() ?? 10.0, p99 * 1.15, 1.0)

            ZStack {
                RoundedRectangle(cornerRadius: 6)
                    .fill(Color.black.opacity(0.22))

                let y50 = h - CGFloat(p50 / maxVal) * (h - 8) - 4
                Path { p in
                    p.move(to: CGPoint(x: 4, y: y50))
                    p.addLine(to: CGPoint(x: w - 4, y: y50))
                }
                .stroke(Color.green.opacity(0.45), style: StrokeStyle(lineWidth: 1, dash: [3, 3]))

                if samples.count > 1 {
                    Path { p in
                        let step = (w - 8) / CGFloat(samples.count - 1)
                        for (idx, val) in samples.enumerated() {
                            let x = 4 + CGFloat(idx) * step
                            let y = h - CGFloat(min(val, maxVal) / maxVal) * (h - 8) - 4
                            if idx == 0 { p.move(to: CGPoint(x: x, y: y)) }
                            else { p.addLine(to: CGPoint(x: x, y: y)) }
                        }
                    }
                    .stroke(Color.cyan, lineWidth: 1.4)
                }
            }
        }
    }
}
