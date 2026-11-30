import AppKit
import SwiftUI
import Darwin
import Carbon.HIToolbox

final class WarpKMAppDelegate: NSObject, NSApplicationDelegate, NSPopoverDelegate {
    private var statusItem: NSStatusItem!
    private var popover: NSPopover!
    private var model: AppModel!
    private var termSource: DispatchSourceSignal?
    private var intSource: DispatchSourceSignal?
    private var hotKeyRef: EventHotKeyRef?
    private var hotKeyHandlerRef: EventHandlerRef?
    private var lastIconKey: String = ""
    private var lastTitle: String = ""
    private var lastImagePos: NSControl.ImagePosition? = nil

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)

        model = AppModel()
        model.onMenuBarNeedsUpdate = { [weak self] in
            self?.updateStatusButton()
        }

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let btn = statusItem.button {
            btn.action = #selector(statusBarClicked(_:))
            btn.target = self
            btn.sendAction(on: [.leftMouseUp, .rightMouseUp])
        }

        let hosting = NSHostingController(rootView: WarpKMPopoverView(model: model))
        hosting.preferredContentSize = WarpKMPopoverView.popoverSize
        hosting.view.frame = NSRect(origin: .zero, size: WarpKMPopoverView.popoverSize)

        popover = NSPopover()
        popover.behavior = .transient
        popover.animates = true
        popover.contentSize = WarpKMPopoverView.popoverSize
        popover.contentViewController = hosting
        popover.delegate = self

        registerGlobalToggleHotkey()
        updateStatusButton()

        // Ensure SIGTERM / SIGINT cleanly releases cursor lock & remote held keys
        signal(SIGTERM, SIG_IGN)
        signal(SIGINT, SIG_IGN)
        let ts = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
        ts.setEventHandler { [weak self] in
            self?.unregisterGlobalToggleHotkey()
            self?.model.shutdown()
            NSApp.terminate(nil)
        }
        ts.resume()
        termSource = ts

        let isrc = DispatchSource.makeSignalSource(signal: SIGINT, queue: .main)
        isrc.setEventHandler { [weak self] in
            self?.unregisterGlobalToggleHotkey()
            self?.model.shutdown()
            NSApp.terminate(nil)
        }
        isrc.resume()
        intSource = isrc
    }

    func applicationWillTerminate(_ notification: Notification) {
        unregisterGlobalToggleHotkey()
        model.shutdown()
    }

    // MARK: - Global Toggle Hotkey (⌃⌥W)

    private func registerGlobalToggleHotkey() {
        var eventType = EventTypeSpec(
            eventClass: OSType(kEventClassKeyboard),
            eventKind: UInt32(kEventHotKeyPressed)
        )
        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        let installErr = InstallEventHandler(
            GetApplicationEventTarget(),
            { _, _, userData -> OSStatus in
                guard let userData = userData else { return noErr }
                let del = Unmanaged<WarpKMAppDelegate>.fromOpaque(userData).takeUnretainedValue()
                DispatchQueue.main.async {
                    del.togglePopoverFromHotkey()
                }
                return noErr
            },
            1,
            &eventType,
            selfPtr,
            &hotKeyHandlerRef
        )
        guard installErr == noErr else {
            WarpLog.write("Warning: InstallEventHandler for ⌃⌥W returned \(installErr)")
            return
        }
        let hotKeyID = EventHotKeyID(signature: OSType(0x574B4D31), id: UInt32(1))
        let regErr = RegisterEventHotKey(
            UInt32(kVK_ANSI_W),
            UInt32(controlKey | optionKey),
            hotKeyID,
            GetApplicationEventTarget(),
            OptionBits(0),
            &hotKeyRef
        )
        if regErr != noErr {
            WarpLog.write("Warning: RegisterEventHotKey(⌃⌥W) returned \(regErr)")
        }
    }

    private func unregisterGlobalToggleHotkey() {
        if let hk = hotKeyRef {
            UnregisterEventHotKey(hk)
            hotKeyRef = nil
        }
        if let eh = hotKeyHandlerRef {
            RemoveEventHandler(eh)
            hotKeyHandlerRef = nil
        }
    }

    private func togglePopoverFromHotkey() {
        guard let btn = statusItem.button else { return }
        togglePopover(btn)
    }

    private func coloredSymbol(_ name: String, color: NSColor?, template: Bool) -> NSImage? {
        guard let base = NSImage(systemSymbolName: name, accessibilityDescription: "WarpKM") else {
            return nil
        }
        let sizeCfg = NSImage.SymbolConfiguration(pointSize: 14, weight: .medium)
        if template || color == nil {
            let img = base.withSymbolConfiguration(sizeCfg) ?? base
            img.isTemplate = true
            return img
        }
        let colorCfg = NSImage.SymbolConfiguration(paletteColors: [color!])
        let combined = sizeCfg.applying(colorCfg)
        let img = base.withSymbolConfiguration(combined) ?? base
        img.isTemplate = false
        return img
    }

    private func updateStatusButton() {
        guard let btn = statusItem.button else { return }

        let info = model.activePathInfo
        let alive = info?.isAlive == true
        let pxInfo = model.pixelActivePathInfo
        let pxAlive = pxInfo?.isAlive == true
        let band = model.effectiveLatencyBand

        let symName: String
        let iconColor: NSColor?
        let useTemplate: Bool

        if !model.enabled {
            symName = "rectangle.slash"
            iconColor = .secondaryLabelColor
            useTemplate = true
        } else if model.controllingRemote || model.controlledByRemote {
            symName = "cursorarrow.motionlines"
            iconColor = .systemCyan
            useTemplate = false
        } else {
            symName = (model.activeTransport == .usb4) ? "bolt.horizontal.fill" : "rectangle.on.rectangle.angled"
            switch band {
            case .fast:
                // Crisp native menu bar white (template adapts to dark/light bar)
                iconColor = nil
                useTemplate = true
            case .medium:
                iconColor = .systemYellow
                useTemplate = false
            case .slow, .offline:
                iconColor = .systemRed
                useTemplate = false
            }
        }

        let iconKey = "\(symName)|\(useTemplate)|\(iconColor?.description ?? "nil")"
        if iconKey != lastIconKey {
            lastIconKey = iconKey
            btn.image = coloredSymbol(symName, color: iconColor, template: useTemplate)
        }

        let desiredPos: NSControl.ImagePosition = model.showRttInMenuBar ? .imageLeading : .imageOnly
        if lastImagePos != desiredPos {
            lastImagePos = desiredPos
            btn.imagePosition = desiredPos
        }

        let rttInfo = model.displayedHeaderRttPathInfo
        let desiredTitle: String
        if model.showRttInMenuBar && model.enabled, let rtt = rttInfo?.lastRttMs, rttInfo?.isAlive == true {
            desiredTitle = String(format: " %.1fms", rtt)
        } else {
            desiredTitle = ""
        }
        if desiredTitle != lastTitle {
            lastTitle = desiredTitle
            btn.title = desiredTitle
        }

        // Rich hover tooltip always shows active control state, exact RTT & connected peers
        let newTip: String
        if !model.enabled {
            newTip = "WarpKM — Paused"
        } else if model.controllingRemote {
            let activeInfo = (model.activeRemoteTarget == .pixel) ? pxInfo : info
            let rttStr = activeInfo?.lastRttMs.map { String(format: " · %.1f ms", $0) } ?? ""
            newTip = "WarpKM · \(model.activeRemoteTarget.activeBadge)\(rttStr)"
        } else if model.controlledByRemote {
            let rttStr = info?.lastRttMs.map { String(format: " · %.1f ms", $0) } ?? ""
            newTip = "WarpKM · FROM LEGION\(rttStr)"
        } else if let info = info, alive {
            let rttStr = info.lastRttMs.map { String(format: " · %.1f ms", $0) } ?? ""
            let pxSuffix = (pxAlive && pxInfo != nil) ? " + Pixel (\(pxInfo!.tag.shortBadge))" : ""
            newTip = "WarpKM · \(info.tag.label) (\(info.ip))\(rttStr) · [\(band.label)]\(pxSuffix)"
        } else if let pinfo = pxInfo, pxAlive {
            let rttStr = pinfo.lastRttMs.map { String(format: " · %.1f ms", $0) } ?? ""
            newTip = "WarpKM · Pixel \(pinfo.tag.label) (\(pinfo.ip))\(rttStr) · [\(band.label)]"
        } else {
            newTip = "WarpKM · Offline (waiting for Legion or Pixel)"
        }
        if btn.toolTip != newTip {
            btn.toolTip = newTip
        }
    }

    private func makeMenuItem(_ title: String, action: Selector, keyEquivalent: String = "", modifiers: NSEvent.ModifierFlags = [], enabled: Bool = true) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: keyEquivalent)
        item.target = self
        if !modifiers.isEmpty {
            item.keyEquivalentModifierMask = modifiers
        }
        item.isEnabled = enabled
        return item
    }

    @objc private func statusBarClicked(_ sender: NSStatusBarButton) {
        guard let event = NSApp.currentEvent else {
            togglePopover(sender)
            return
        }
        if event.type == .rightMouseUp {
            let menu = NSMenu()
            menu.autoenablesItems = false

            menu.addItem(makeMenuItem("Open WarpKM", action: #selector(openPopoverFromMenu), keyEquivalent: "w", modifiers: [.control, .option]))
            menu.addItem(.separator())
            menu.addItem(makeMenuItem(model.enabled ? "Pause WarpKM" : "Enable WarpKM", action: #selector(toggleEnabled)))
            menu.addItem(makeMenuItem("Jump to Legion Now", action: #selector(jumpToLegion), enabled: model.canJumpToLegion))
            menu.addItem(makeMenuItem("Jump to Pixel Now", action: #selector(jumpToPixel), enabled: model.canJumpToPixel))
            menu.addItem(makeMenuItem("Start Pixel UHID Peer", action: #selector(startPixelPeer), enabled: !model.pixelDaemonBusy))
            menu.addItem(makeMenuItem("Panic Release Cursor", action: #selector(panicRelease)))
            menu.addItem(.separator())

            let roleSubmenu = NSMenu()
            roleSubmenu.autoenablesItems = false
            let dualItem = makeMenuItem("Dual (Both Ways)", action: #selector(setRoleDual))
            dualItem.state = (model.role == .dual) ? .on : .off
            let hostItem = makeMenuItem("MacBook Host → Legion", action: #selector(setRoleMacHost))
            hostItem.state = (model.role == .macHost) ? .on : .off
            let clientItem = makeMenuItem("Legion Host → MacBook", action: #selector(setRoleMacClient))
            clientItem.state = (model.role == .macClient) ? .on : .off
            roleSubmenu.addItem(dualItem)
            roleSubmenu.addItem(hostItem)
            roleSubmenu.addItem(clientItem)

            let roleRoot = NSMenuItem(title: "Role", action: nil, keyEquivalent: "")
            roleRoot.submenu = roleSubmenu
            menu.addItem(roleRoot)

            menu.addItem(makeMenuItem("Open Log File", action: #selector(openLogFile)))
            menu.addItem(.separator())
            menu.addItem(makeMenuItem("Quit WarpKM", action: #selector(quitApp), keyEquivalent: "q", modifiers: [.command]))

            statusItem.menu = menu
            statusItem.button?.performClick(nil)
            statusItem.menu = nil
        } else {
            togglePopover(sender)
        }
    }

    private func togglePopover(_ sender: NSStatusBarButton) {
        if popover.isShown {
            popover.performClose(sender)
        } else {
            model.setPopoverVisible(true)
            model.refreshHardwareStatus()
            _ = model.input.retryInstallTapIfTrusted()
            popover.contentSize = WarpKMPopoverView.popoverSize
            popover.show(relativeTo: sender.bounds, of: sender, preferredEdge: .minY)
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    func popoverDidClose(_ notification: Notification) {
        model.setPopoverVisible(false)
    }

    @objc private func openPopoverFromMenu() {
        guard let btn = statusItem.button else { return }
        if !popover.isShown {
            togglePopover(btn)
        } else {
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    @objc private func toggleEnabled() { model.enabled.toggle() }
    @objc private func jumpToLegion() { model.input.jumpToRemoteNow(target: .legion) }
    @objc private func jumpToPixel() { model.input.jumpToRemoteNow(target: .pixel) }
    @objc private func startPixelPeer() { model.startPixelPeerDaemon() }
    @objc private func panicRelease() { model.input.forceReleaseToLocal() }
    @objc private func setRoleDual() { model.role = .dual }
    @objc private func setRoleMacHost() { model.role = .macHost }
    @objc private func setRoleMacClient() { model.role = .macClient }
    @objc private func openLogFile() { model.openLogFile() }
    @objc private func quitApp() {
        unregisterGlobalToggleHotkey()
        model.shutdown()
        NSApp.terminate(nil)
    }
}

let app = NSApplication.shared
let delegate = WarpKMAppDelegate()
app.delegate = delegate
app.run()
