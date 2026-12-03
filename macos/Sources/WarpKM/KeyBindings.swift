import Foundation
import CoreGraphics
import IOKit.hid

// MARK: - Keychron / Special Key & Mouse Button Bindings Model

enum ModifierSlot: String, Codable, CaseIterable, Identifiable {
    case leftControl  = "leftControl"
    case leftOption   = "leftOption"
    case leftCommand  = "leftCommand"
    case rightCommand = "rightCommand"
    case rightOption  = "rightOption"
    case rightControl = "rightControl"
    case fnGlobe      = "fnGlobe"
    case capsLock     = "capsLock"

    var id: String { rawValue }

    var macKeyCode: UInt16 {
        switch self {
        case .leftControl:  return 0x3B
        case .leftOption:   return 0x3A
        case .leftCommand:  return 0x37
        case .rightCommand: return 0x36
        case .rightOption:  return 0x3D
        case .rightControl: return 0x3E
        case .fnGlobe:      return 0x3F
        case .capsLock:     return 0x39
        }
    }

    var label: String {
        switch self {
        case .leftControl:  return "Left Control (⌃)"
        case .leftOption:   return "Left Option / Alt (⌥)"
        case .leftCommand:  return "Left Command (⌘)"
        case .rightCommand: return "Right Command (⌘)"
        case .rightOption:  return "Right Option / Alt (⌥)"
        case .rightControl: return "Right Control (⌃)"
        case .fnGlobe:      return "Fn / Globe"
        case .capsLock:     return "Caps Lock (⇪)"
        }
    }

    static func from(macKeyCode: UInt16) -> ModifierSlot? {
        switch macKeyCode {
        case 0x3B: return .leftControl
        case 0x3A: return .leftOption
        case 0x37: return .leftCommand
        case 0x36: return .rightCommand
        case 0x3D: return .rightOption
        case 0x3E: return .rightControl
        case 0x3F: return .fnGlobe
        case 0x39: return .capsLock
        default:   return nil
        }
    }
}

enum RemoteKeyTarget: String, Codable, CaseIterable, Identifiable {
    case leftCtrl    = "leftCtrl"
    case rightCtrl   = "rightCtrl"
    case leftAlt     = "leftAlt"
    case rightAlt    = "rightAlt"
    case leftWin     = "leftWin"
    case rightWin    = "rightWin"
    case leftShift   = "leftShift"
    case rightShift  = "rightShift"
    case capsLock    = "capsLock"
    case escape      = "escape"
    case contextMenu = "contextMenu"
    case printScreen = "printScreen"
    case f13         = "f13"
    case f14         = "f14"
    case f15         = "f15"
    case f16         = "f16"
    case disabled    = "disabled"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .leftCtrl:    return "Left Ctrl"
        case .rightCtrl:   return "Right Ctrl"
        case .leftAlt:     return "Left Alt"
        case .rightAlt:    return "Right Alt / AltGr"
        case .leftWin:     return "Left Win (⊞)"
        case .rightWin:    return "Right Win (⊞)"
        case .leftShift:   return "Left Shift"
        case .rightShift:  return "Right Shift"
        case .capsLock:    return "Caps Lock"
        case .escape:      return "Escape"
        case .contextMenu: return "Menu / Apps Key"
        case .printScreen: return "Print Screen"
        case .f13:         return "F13"
        case .f14:         return "F14"
        case .f15:         return "F15"
        case .f16:         return "F16"
        case .disabled:    return "Disabled"
        }
    }

    var hidUsage: UInt16? {
        switch self {
        case .leftCtrl:    return 0xE0
        case .leftShift:   return 0xE1
        case .leftAlt:     return 0xE2
        case .leftWin:     return 0xE3
        case .rightCtrl:   return 0xE4
        case .rightShift:  return 0xE5
        case .rightAlt:    return 0xE6
        case .rightWin:    return 0xE7
        case .capsLock:    return 0x39
        case .escape:      return 0x29
        case .contextMenu: return 0x65
        case .printScreen: return 0x46
        case .f13:         return 0x68
        case .f14:         return 0x69
        case .f15:         return 0x6A
        case .f16:         return 0x6B
        case .disabled:    return nil
        }
    }
}

enum MouseButtonSlot: String, Codable, CaseIterable, Identifiable {
    case middle = "middle" // CGEvent button 2
    case side1  = "side1"  // CGEvent button 3 (Back / X1)
    case side2  = "side2"  // CGEvent button 4 (Forward / X2)
    case side3  = "side3"  // CGEvent button 5+ (Extra / Thumb)

    var id: String { rawValue }

    var label: String {
        switch self {
        case .middle: return "Middle Click (Btn 2)"
        case .side1:  return "Side 1 / Back (Btn 3)"
        case .side2:  return "Side 2 / Forward (Btn 4)"
        case .side3:  return "Extra / Thumb (Btn 5)"
        }
    }

    static func from(cgButtonNumber: Int64) -> MouseButtonSlot? {
        switch cgButtonNumber {
        case 2: return .middle
        case 3: return .side1
        case 4: return .side2
        case 5...: return .side3
        default: return nil
        }
    }
}

enum MouseButtonAction: String, Codable, CaseIterable, Identifiable {
    case middleClick   = "middleClick"
    case mouseBack     = "mouseBack"     // X1
    case mouseForward  = "mouseForward"  // X2
    case browserBack   = "browserBack"   // Alt + Left
    case browserFwd    = "browserFwd"    // Alt + Right
    case taskView      = "taskView"      // Win + Tab
    case appSwitcher   = "appSwitcher"   // Alt + Tab
    case copy          = "copy"          // Ctrl + C
    case paste         = "paste"         // Ctrl + V
    case undo          = "undo"          // Ctrl + Z
    case closeTab      = "closeTab"      // Ctrl + W
    case winKey        = "winKey"        // Left Win
    case escapeKey     = "escapeKey"     // Escape
    case mediaMute     = "mediaMute"     // Mute
    case mediaPlay     = "mediaPlay"     // Play / Pause
    case disabled      = "disabled"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .middleClick:  return "Middle Click"
        case .mouseBack:    return "Mouse Back (X1)"
        case .mouseForward: return "Mouse Forward (X2)"
        case .browserBack:  return "Browser Back (Alt+←)"
        case .browserFwd:   return "Browser Fwd (Alt+→)"
        case .taskView:     return "Task View (Win+Tab)"
        case .appSwitcher:  return "App Switcher (Alt+Tab)"
        case .copy:         return "Copy (Ctrl+C)"
        case .paste:        return "Paste (Ctrl+V)"
        case .undo:         return "Undo (Ctrl+Z)"
        case .closeTab:     return "Close Tab (Ctrl+W)"
        case .winKey:       return "Windows / Start (⊞)"
        case .escapeKey:    return "Escape"
        case .mediaMute:    return "Mute Audio"
        case .mediaPlay:    return "Play / Pause"
        case .disabled:     return "Disabled"
        }
    }

    /// Native mouse button wire ID if this action sends a native mouse button instead of a key combo.
    var nativeMouseBtn: UInt8? {
        switch self {
        case .middleClick:  return 2
        case .mouseBack:    return 3
        case .mouseForward: return 4
        default:            return nil
        }
    }

    /// Key sequence (modifiers + key HID usages) to press on button-down and release in reverse on button-up.
    var keyComboHID: [UInt16]? {
        switch self {
        case .browserBack: return [0xE2, 0x50] // LAlt + Left
        case .browserFwd:  return [0xE2, 0x4F] // LAlt + Right
        case .taskView:    return [0xE3, 0x2B] // LWin + Tab
        case .appSwitcher: return [0xE2, 0x2B] // LAlt + Tab
        case .copy:        return [0xE0, 0x06] // LCtrl + C
        case .paste:       return [0xE0, 0x19] // LCtrl + V
        case .undo:        return [0xE0, 0x1D] // LCtrl + Z
        case .closeTab:    return [0xE0, 0x1A] // LCtrl + W
        case .winKey:      return [0xE3]       // LWin
        case .escapeKey:   return [0x29]       // Esc
        case .mediaMute:   return [0x7F]       // Mute
        case .mediaPlay:   return [0xE8]       // Play/Pause
        default:           return nil
        }
    }
}

enum BindingPreset: String, CaseIterable, Identifiable {
    case macToWinSmart = "macToWinSmart"
    case passthrough   = "passthrough"
    case bottomRowWin  = "bottomRowWin"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .macToWinSmart: return "Mac → Win Smart"
        case .passthrough:   return "1:1 (Keychron Win Mode)"
        case .bottomRowWin:  return "Physical Win Bottom Row"
        }
    }

    static func fromCLI(_ raw: String) -> BindingPreset? {
        switch raw.lowercased() {
        case "mactowinsmart", "smart", "mac-to-win": return .macToWinSmart
        case "passthrough", "raw", "1:1": return .passthrough
        case "bottomrowwin", "bottomrow", "bottom-row": return .bottomRowWin
        default: return nil
        }
    }
}

struct KeyBindingsConfig: Codable, Equatable {
    var leftControl:  RemoteKeyTarget = .leftWin
    var leftOption:   RemoteKeyTarget = .leftAlt
    var leftCommand:  RemoteKeyTarget = .leftCtrl
    var rightCommand: RemoteKeyTarget = .rightCtrl
    var rightOption:  RemoteKeyTarget = .rightAlt
    var rightControl: RemoteKeyTarget = .rightWin
    // Fn/Globe is not forwarded by default: macOS emits it around Fn-layer keys
    // (Fn+Left arrives as Home), so mapping it to Win turned those into Win+Home
    // and a Globe tap opened Start. Users can still bind it in Key Bindings.
    var fnGlobe:      RemoteKeyTarget = .disabled
    var capsLock:     RemoteKeyTarget = .capsLock

    var mouseMiddle:  MouseButtonAction = .middleClick
    var mouseSide1:   MouseButtonAction = .mouseBack
    var mouseSide2:   MouseButtonAction = .mouseForward
    var mouseSide3:   MouseButtonAction = .taskView

    var activePreset: BindingPreset? {
        for p in BindingPreset.allCases where self == Self.preset(p) {
            return p
        }
        return nil
    }

    static func preset(_ p: BindingPreset) -> KeyBindingsConfig {
        switch p {
        case .macToWinSmart:
            return KeyBindingsConfig()
        case .passthrough:
            return KeyBindingsConfig(
                leftControl: .leftCtrl,
                leftOption: .leftAlt,
                leftCommand: .leftWin,
                rightCommand: .rightWin,
                rightOption: .rightAlt,
                rightControl: .rightCtrl,
                fnGlobe: .disabled,
                capsLock: .capsLock,
                mouseMiddle: .middleClick,
                mouseSide1: .mouseBack,
                mouseSide2: .mouseForward,
                mouseSide3: .taskView
            )
        case .bottomRowWin:
            // Matches physical Windows keyboard order: Ctrl | Win | Alt | Space | Alt | Fn/Menu | Ctrl
            return KeyBindingsConfig(
                leftControl: .leftCtrl,
                leftOption: .leftWin,
                leftCommand: .leftAlt,
                rightCommand: .rightAlt,
                rightOption: .contextMenu,
                rightControl: .rightCtrl,
                fnGlobe: .disabled,
                capsLock: .capsLock,
                mouseMiddle: .middleClick,
                mouseSide1: .mouseBack,
                mouseSide2: .mouseForward,
                mouseSide3: .taskView
            )
        }
    }

    /// Saved bindings from builds before COR-39 stored Fn/Globe -> Left Win as
    /// part of the Smart and Bottom Row presets. Returns the same preset with
    /// Fn/Globe disabled when `saved` is exactly such a legacy preset, else nil.
    static func migratingLegacyFnGlobe(_ saved: KeyBindingsConfig) -> KeyBindingsConfig? {
        guard saved.fnGlobe == .leftWin, saved.activePreset == nil else { return nil }
        var migrated = saved
        migrated.fnGlobe = .disabled
        return migrated.activePreset == nil ? nil : migrated
    }

    func target(for slot: ModifierSlot) -> RemoteKeyTarget {
        switch slot {
        case .leftControl:  return leftControl
        case .leftOption:   return leftOption
        case .leftCommand:  return leftCommand
        case .rightCommand: return rightCommand
        case .rightOption:  return rightOption
        case .rightControl: return rightControl
        case .fnGlobe:      return fnGlobe
        case .capsLock:     return capsLock
        }
    }

    mutating func setTarget(_ target: RemoteKeyTarget, for slot: ModifierSlot) {
        switch slot {
        case .leftControl:  leftControl = target
        case .leftOption:   leftOption = target
        case .leftCommand:  leftCommand = target
        case .rightCommand: rightCommand = target
        case .rightOption:  rightOption = target
        case .rightControl: rightControl = target
        case .fnGlobe:      fnGlobe = target
        case .capsLock:     capsLock = target
        }
    }

    func action(for slot: MouseButtonSlot) -> MouseButtonAction {
        switch slot {
        case .middle: return mouseMiddle
        case .side1:  return mouseSide1
        case .side2:  return mouseSide2
        case .side3:  return mouseSide3
        }
    }

    mutating func setAction(_ action: MouseButtonAction, for slot: MouseButtonSlot) {
        switch slot {
        case .middle: mouseMiddle = action
        case .side1:  mouseSide1 = action
        case .side2:  mouseSide2 = action
        case .side3:  mouseSide3 = action
        }
    }

    @inline(__always)
    func mapMacKeyToHID(_ macKeyCode: UInt16) -> UInt16? {
        if let slot = ModifierSlot.from(macKeyCode: macKeyCode) {
            return target(for: slot).hidUsage
        }
        return KeyCodeMapper.macToHID[macKeyCode]
    }

    func describeMacKeyMapping(_ macKeyCode: UInt16) -> (source: String, output: String, modSlot: ModifierSlot?) {
        if let slot = ModifierSlot.from(macKeyCode: macKeyCode) {
            let t = target(for: slot)
            let out = t.hidUsage.map { "\(t.label) (HID 0x\(String(format: "%02X", $0)))" } ?? "Disabled"
            return (slot.label + String(format: " (0x%02X)", macKeyCode), out, slot)
        }
        if let hid = KeyCodeMapper.macToHID[macKeyCode] {
            let name = KeyCodeMapper.hidName(hid)
            return ("Key \(name)" + String(format: " (mac 0x%02X)", macKeyCode), "\(name)" + String(format: " (HID 0x%02X)", hid), nil)
        }
        return (String(format: "Unmapped Key (mac 0x%02X)", macKeyCode), "Not mapped", nil)
    }

    func describeMouseButtonMapping(_ cgButtonNumber: Int64) -> (source: String, output: String, mouseSlot: MouseButtonSlot?) {
        if let slot = MouseButtonSlot.from(cgButtonNumber: cgButtonNumber) {
            let act = action(for: slot)
            return ("\(slot.label) [raw #\(cgButtonNumber)]", act.label, slot)
        }
        return ("Mouse Button #\(cgButtonNumber)", "Standard", nil)
    }
}

struct InspectedInputEvent: Identifiable, Equatable {
    let id = UUID()
    let timestamp: Date
    let kind: String // "KEY" or "MOUSE"
    let sourceText: String
    let targetText: String
    let highlightedModSlot: ModifierSlot?
    let highlightedMouseSlot: MouseButtonSlot?
}

// MARK: - Connected Keychron / HID Device Discovery (Read-Only IORegistry)

enum HIDDeviceScanner {
    static func connectedKeychronDevices() -> [String] {
        var found: [String] = []
        var seen = Set<String>()
        var iterator: io_iterator_t = 0
        guard let matching = IOServiceMatching("IOHIDDevice") else { return [] }
        guard IOServiceGetMatchingServices(kIOMainPortDefault, matching, &iterator) == KERN_SUCCESS else {
            return []
        }
        defer { IOObjectRelease(iterator) }

        var service = IOIteratorNext(iterator)
        while service != 0 {
            defer {
                IOObjectRelease(service)
                service = IOIteratorNext(iterator)
            }
            if let prodRef = IORegistryEntryCreateCFProperty(service, "Product" as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? String {
                let lower = prodRef.lowercased()
                if lower.contains("keychron") || lower.contains("ultra-link") || lower.contains("q12") {
                    if !seen.contains(prodRef) {
                        seen.insert(prodRef)
                        found.append(prodRef)
                    }
                }
            }
        }
        return found.sorted()
    }
}
