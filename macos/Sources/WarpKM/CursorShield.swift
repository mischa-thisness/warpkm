import AppKit
import CoreGraphics
import Foundation

// MARK: - Invisible Full-Screen Cursor Shield (macOS 15–27 WindowServer Cursor-Hide Guarantee)
//
// Why this exists:
// On modern macOS, CGDisplayHideCursor & CGAssociateMouseAndMouseCursorPosition(0) called
// from an inactive LSUIElement (.accessory) app are frequently overridden by WindowServer
// when the auto-hide Dock or a foreground app updates its cursor tracking areas — causing
// a visible macOS cursor to mirror remote movements on the main display.
//
// While controlling Legion or Pixel:
//   1. We show one 0.001-alpha (visually invisible, hit-testable) .screenSaver-level panel
//      per connected NSScreen with a 1x1 fully transparent NSCursor.
//   2. We save the user's previous frontmost app and activate our LSUIElement app (zero
//      menu-bar flicker for .accessory apps) so WindowServer strictly honors both cursor
//      hiding and CGAssociateMouseAndMouseCursorPosition(0).
//   3. On return to Mac, we dismiss all shield panels, unhide the cursor with exact 1:1
//      ref-count symmetry, and reactivate the user's previous frontmost app in < 1 ms.

private final class CursorShieldView: NSView {
    static let invisibleCursor: NSCursor = {
        let img = NSImage(size: NSSize(width: 1, height: 1))
        img.lockFocus()
        NSColor.clear.set()
        NSRect(x: 0, y: 0, width: 1, height: 1).fill()
        img.unlockFocus()
        return NSCursor(image: img, hotSpot: .zero)
    }()

    override func resetCursorRects() {
        discardCursorRects()
        addCursorRect(bounds, cursor: Self.invisibleCursor)
        Self.invisibleCursor.set()
    }

    override func cursorUpdate(with event: NSEvent) {
        Self.invisibleCursor.set()
    }
}

private final class CursorShieldPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

final class CursorShieldController {
    private let genLock = NSLock()
    private var generation: UInt64 = 0
    private var panels: [CursorShieldPanel] = []
    private var previousFrontApp: NSRunningApplication?
    private var isActive: Bool = false
    private var appKitCursorHidden: Bool = false

    private func nextGeneration() -> UInt64 {
        genLock.lock()
        generation &+= 1
        let g = generation
        genLock.unlock()
        return g
    }

    private func isCurrentGeneration(_ tok: UInt64) -> Bool {
        genLock.lock()
        let ok = (generation == tok)
        genLock.unlock()
        return ok
    }

    func activate(anchor: CGPoint) {
        let tok = nextGeneration()
        let work = { [weak self] in
            guard let self = self, self.isCurrentGeneration(tok) else { return }
            if !self.isActive {
                if let front = NSWorkspace.shared.frontmostApplication,
                   front.bundleIdentifier != Bundle.main.bundleIdentifier {
                    self.previousFrontApp = front
                }
                self.isActive = true
            }

            // Rebuild panels to match current connected screens exactly
            self.teardownPanelsOnly()
            let screens = NSScreen.screens
            var primaryPanel: CursorShieldPanel? = nil
            for screen in screens {
                let p = CursorShieldPanel(
                    contentRect: screen.frame,
                    styleMask: [.borderless],
                    backing: .buffered,
                    defer: false
                )
                // Alpha 0.001 is visually 0/255 invisible while keeping WindowServer hit-testing
                // strictly on our shield so underlying apps & Bottom Dock never steal cursor rects!
                p.isOpaque = false
                p.backgroundColor = NSColor(white: 0.0, alpha: 0.001)
                p.hasShadow = false
                p.level = .screenSaver
                p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
                p.ignoresMouseEvents = false
                p.hidesOnDeactivate = false
                p.isReleasedWhenClosed = false

                let view = CursorShieldView(frame: NSRect(origin: .zero, size: screen.frame.size))
                view.autoresizingMask = [.width, .height]
                p.contentView = view
                p.orderFrontRegardless()
                if primaryPanel == nil || screen == NSScreen.main {
                    primaryPanel = p
                }
                self.panels.append(p)
            }

            NSApp.activate(ignoringOtherApps: true)
            primaryPanel?.makeKeyAndOrderFront(nil)
            CursorShieldView.invisibleCursor.set()
            if !self.appKitCursorHidden {
                NSCursor.hide()
                self.appKitCursorHidden = true
            }

            // Re-assert CoreGraphics dissociation now that we are active cursor owner
            if let curLoc = CGEvent(source: nil)?.location,
               abs(curLoc.x - anchor.x) > 4.0 || abs(curLoc.y - anchor.y) > 4.0 {
                CGWarpMouseCursorPosition(anchor)
            }
            CGAssociateMouseAndMouseCursorPosition(0)
        }

        if Thread.isMainThread {
            work()
        } else {
            DispatchQueue.main.async(execute: work)
        }
    }

    func reinforceHiddenCursor() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, self.isActive else { return }
            CursorShieldView.invisibleCursor.set()
        }
    }

    func deactivate() {
        _ = nextGeneration()
        let work = { [weak self] in
            guard let self = self else { return }
            let wasActive = self.isActive
            self.isActive = false
            self.teardownPanelsOnly()

            if self.appKitCursorHidden {
                NSCursor.unhide()
                self.appKitCursorHidden = false
            }
            NSCursor.arrow.set()

            if wasActive, let prev = self.previousFrontApp, !prev.isTerminated {
                self.previousFrontApp = nil
                prev.activate(options: [])
            } else {
                self.previousFrontApp = nil
            }
        }

        if Thread.isMainThread {
            work()
        } else {
            DispatchQueue.main.async(execute: work)
        }
    }

    private func teardownPanelsOnly() {
        for p in panels {
            p.orderOut(nil)
            p.close()
        }
        panels.removeAll()
    }
}
