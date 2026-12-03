import Foundation
import CoreGraphics
import Darwin

// MARK: - Wire Protocol Constants (WKM1)

enum WKMProto {
    static let appVersion = "0.5.0"
    static let magic: UInt16 = 0x574B // "WK"
    static let version: UInt8 = 1
    static let headerSize = 20
    static let defaultPort: UInt16 = 48890

    static let msgHello: UInt8 = 0x01
    static let msgHelloAck: UInt8 = 0x02
    static let msgEnter: UInt8 = 0x03
    static let msgLeave: UInt8 = 0x04
    static let msgMouseRel: UInt8 = 0x05
    static let msgMouseBtn: UInt8 = 0x06
    static let msgMouseWheel: UInt8 = 0x07
    static let msgKey: UInt8 = 0x08
    static let msgReleaseAll: UInt8 = 0x09
    static let msgPing: UInt8 = 0x0A
    static let msgPong: UInt8 = 0x0B
    static let msgClipboardText: UInt8 = 0x0C
    static let msgRoleSync: UInt8 = 0x0D
    static let msgEnterAck: UInt8 = 0x0E

    // Control hand-off (COR-1), shared with peer/protocol.go and WkmProtocol.cs. HELLO / HELLO_ACK
    // byte 27 carries flags: helloFlagAdvertised says the sender fills in the other bits (older
    // peers send 0), helloFlagAcceptsControl says it would take an ENTER now. A client that
    // advertises answers each accepted ENTER with ENTER_ACK (payload: the ENTER's seq, u32) and
    // each refused one with a LEAVE carrying leaveFlagRejected in byte 21.
    static let helloFlagAcceptsControl: UInt8 = 0x01
    static let helloFlagAdvertised: UInt8 = 0x80
    static let leaveFlagRejected: UInt8 = 0x01

    static func helloFlags(acceptsControl: Bool) -> UInt8 {
        acceptsControl ? (helloFlagAdvertised | helloFlagAcceptsControl) : helloFlagAdvertised
    }

    /// A host may cross to a peer that accepts control or that does not advertise (old peers).
    static func peerAcceptsControl(flags: UInt8) -> Bool {
        (flags & helloFlagAdvertised) == 0 || (flags & helloFlagAcceptsControl) != 0
    }

    /// Peers that advertise answer ENTER with ENTER_ACK or a rejecting LEAVE.
    static func peerAcksEnter(flags: UInt8) -> Bool {
        (flags & helloFlagAdvertised) != 0
    }
}

enum WarpLog {
    private static let lock = NSLock()
    private static let maxBytes: UInt64 = 2 * 1024 * 1024
    private static let formatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy/MM/dd HH:mm:ss"
        return f
    }()

    static var configDir: String { NSHomeDirectory() + "/.warpkm" }
    static var logPath: String { configDir + "/warpkm-mac.log" }

    /// The log names peer IPs and the Android launcher's peer list, so it is not mirrored to the
    /// system log unless WARPKM_NSLOG=1 is set (SEC-19).
    private static let mirrorToSystemLog = ProcessInfo.processInfo.environment["WARPKM_NSLOG"] == "1"

    static func write(_ message: String) {
        if mirrorToSystemLog { NSLog("[WarpKM] %@", message) }
        lock.lock()
        defer { lock.unlock() }
        let fm = FileManager.default
        try? fm.createDirectory(atPath: configDir, withIntermediateDirectories: true,
                                attributes: [.posixPermissions: 0o700])
        if let attrs = try? fm.attributesOfItem(atPath: logPath),
           let size = attrs[.size] as? UInt64,
           size >= maxBytes {
            let oldPath = logPath + ".old"
            try? fm.removeItem(atPath: oldPath)
            try? fm.moveItem(atPath: logPath, toPath: oldPath)
        }
        let line = "\(formatter.string(from: Date())) \(message)\n"
        guard let data = line.data(using: .utf8) else { return }
        // Created 0600, and tightened if an older build left it 0644 (SEC-19).
        let fd = open(logPath, O_WRONLY | O_APPEND | O_CREAT | O_NOFOLLOW, 0o600)
        guard fd >= 0 else { return }
        defer { Darwin.close(fd) }
        _ = fchmod(fd, 0o600)
        data.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
            if let base = raw.baseAddress { _ = Darwin.write(fd, base, raw.count) }
        }
    }
}

enum TransportTag: UInt8, Codable, CaseIterable, Identifiable, Hashable {
    case usb4 = 1
    case lan = 2
    case tailscale = 3
    case usbHID = 4

    var id: UInt8 { rawValue }

    var label: String {
        switch self {
        case .usb4: return "USB4 / TB4"
        case .lan: return "Local LAN"
        case .tailscale: return "Tailscale"
        case .usbHID: return "USB-HID"
        }
    }

    var shortBadge: String {
        switch self {
        case .usb4: return "USB4"
        case .lan: return "LAN"
        case .tailscale: return "TS"
        case .usbHID: return "HID"
        }
    }

    var sfSymbol: String {
        switch self {
        case .usb4: return "bolt.horizontal.fill"
        case .lan: return "wifi"
        case .tailscale: return "network"
        case .usbHID: return "cable.connector"
        }
    }
}

enum TransportPreference: String, Codable, CaseIterable, Identifiable {
    case auto = "auto"
    case usb4 = "usb4"
    case lan = "lan"
    case tailscale = "tailscale"
    case usbHID = "usbhid"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .auto: return "Auto (Fastest)"
        case .usb4: return "USB4 / TB4 Direct"
        case .lan: return "Wi-Fi / Ethernet LAN"
        case .tailscale: return "Tailscale Mesh"
        case .usbHID: return "USB-HID Dongle"
        }
    }

    var shortLabel: String {
        switch self {
        case .auto: return "Auto"
        case .usb4: return "USB4"
        case .lan: return "LAN"
        case .tailscale: return "TS"
        case .usbHID: return "HID"
        }
    }
}

enum HostRole: String, Codable, CaseIterable, Identifiable {
    case dual = "dual"
    case macHost = "host"
    case macClient = "client"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .dual: return "Dual (Both Ways)"
        case .macHost: return "Mac Host → PC"
        case .macClient: return "PC Host → Mac"
        }
    }

    var shortLabel: String {
        switch self {
        case .dual: return "Dual"
        case .macHost: return "Mac → PC"
        case .macClient: return "PC → Mac"
        }
    }

    var wireByte: UInt8 {
        switch self {
        case .macClient: return 0
        case .macHost: return 1
        case .dual: return 2
        }
    }

    static func fromWire(_ b: UInt8) -> HostRole {
        switch b {
        case 0: return .macClient
        case 1: return .macHost
        default: return .dual
        }
    }
}

enum CrossingEdge: UInt8, Codable, CaseIterable, Identifiable {
    case left = 0
    case right = 1
    case top = 2
    case bottom = 3

    var id: UInt8 { rawValue }

    var label: String {
        switch self {
        case .left: return "Left"
        case .right: return "Right"
        case .top: return "Top"
        case .bottom: return "Bottom"
        }
    }

    var opposite: CrossingEdge {
        switch self {
        case .left: return .right
        case .right: return .left
        case .top: return .bottom
        case .bottom: return .top
        }
    }

    static func fromCLI(_ raw: String) -> CrossingEdge? {
        switch raw.lowercased() {
        case "left": return .left
        case "right": return .right
        case "top": return .top
        case "bottom": return .bottom
        default: return nil
        }
    }
}

enum RemoteTarget: String, Codable, CaseIterable, Identifiable {
    case legion = "legion"
    case pixel = "pixel"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .legion: return "PC"
        case .pixel: return "Pixel"
        }
    }

    var activeBadge: String {
        switch self {
        case .legion: return "ON PC"
        case .pixel: return "ON PIXEL"
        }
    }
}

enum OptionalCrossingEdge: Int, Codable, CaseIterable, Identifiable {
    case off = -1
    case left = 0
    case right = 1
    case top = 2
    case bottom = 3

    var id: Int { rawValue }

    var label: String {
        switch self {
        case .off: return "Off"
        case .left: return "Left"
        case .right: return "Right"
        case .top: return "Top"
        case .bottom: return "Bottom"
        }
    }

    var crossingEdge: CrossingEdge? {
        switch self {
        case .off: return nil
        case .left: return .left
        case .right: return .right
        case .top: return .top
        case .bottom: return .bottom
        }
    }

    static func fromCLI(_ raw: String) -> OptionalCrossingEdge? {
        switch raw.lowercased() {
        case "off", "none", "disabled": return .off
        case "left": return .left
        case "right": return .right
        case "top": return .top
        case "bottom": return .bottom
        default: return nil
        }
    }
}

enum PollingRate: Int, Codable, CaseIterable, Identifiable {
    case hz250 = 250
    case hz500 = 500
    case hz1000 = 1000
    case raw = 0

    var id: Int { rawValue }

    var label: String {
        switch self {
        case .hz250: return "250 Hz"
        case .hz500: return "500 Hz"
        case .hz1000: return "1 kHz"
        case .raw: return "Raw"
        }
    }
}

/// Physical edge-crossing portal along a host display's outer edge.
/// Defines the exact sub-segment [start, end] (0.0...1.0) where the cursor can cross
/// to/from a remote display, preventing accidental overflow outside the physical bezel
/// and mapping entry/return coordinates 1:1 across the shared physical seam.
struct EdgePortal: Codable, Equatable {
    /// Alignment along the edge: 0.0 = Top/Left end, 0.5 = Centered, 1.0 = Bottom/Right end.
    var position: Double
    /// Fraction of the host outer display edge covered by this peer's physical display (0.06...1.0).
    var span: Double
    /// Physical diagonal in inches used for proportional sizing (0 = custom manual span).
    var physicalInches: Double

    static let defaultLegion = EdgePortal(position: 1.0, span: 0.54, physicalInches: 16.0)
    static let defaultPixel = EdgePortal(position: 0.5, span: 0.11, physicalInches: 6.8)

    var clampedSpan: Double { min(max(span, 0.06), 1.0) }
    var clampedPosition: Double { min(max(position, 0.0), 1.0) }
    var start: Double { clampedPosition * (1.0 - clampedSpan) }
    var end: Double { start + clampedSpan }

    func contains(_ hostFrac: Double) -> Bool {
        hostFrac >= start && hostFrac <= end
    }

    func overlaps(_ other: EdgePortal) -> Bool {
        max(start, other.start) < min(end, other.end) - 0.005
    }

    /// Maps a host-edge fraction within [start, end] into remote screen 0...65535.
    func hostToRemoteNormU16(_ hostFrac: Double) -> UInt16 {
        let local = min(max((hostFrac - start) / max(0.001, clampedSpan), 0.0), 1.0)
        return UInt16((local * 65535.0).rounded())
    }

    /// Maps a remote screen 0...65535 return position back onto the exact host-edge fraction.
    func remoteToHostFrac(_ normPos: UInt16) -> Double {
        let remoteFrac = Double(normPos) / 65535.0
        return start + remoteFrac * clampedSpan
    }

    /// Computes exact physical edge span ratio from remote diagonal + pixel aspect vs host physical mm.
    static func physicalSpan(
        diagonalInches: Double,
        remoteW: Int,
        remoteH: Int,
        hostEdge: CrossingEdge,
        hostPhysicalMm: CGSize
    ) -> Double {
        guard diagonalInches > 1.0, remoteW > 0, remoteH > 0 else { return 1.0 }
        let rw = Double(remoteW)
        let rh = Double(remoteH)
        let diagPx = hypot(rw, rh)
        guard diagPx > 0 else { return 1.0 }
        let diagMm = diagonalInches * 25.4
        let remotePhysW = diagMm * (rw / diagPx)
        let remotePhysH = diagMm * (rh / diagPx)
        let hostW = hostPhysicalMm.width > 50 ? Double(hostPhysicalMm.width) : 699.0
        let hostH = hostPhysicalMm.height > 50 ? Double(hostPhysicalMm.height) : 400.0
        let ratio: Double
        switch hostEdge {
        case .left, .right:
            ratio = remotePhysH / hostH
        case .top, .bottom:
            ratio = remotePhysW / hostW
        }
        return min(max(ratio, 0.06), 1.0)
    }
}

struct HostDisplayMetrics: Equatable {
    var displayID: CGDirectDisplayID = 0
    var rect: CGRect = CGRect(x: 0, y: 0, width: 3360, height: 1890)
    var physicalMm: CGSize = CGSize(width: 699, height: 400)
    var isMain: Bool = true

    var diagonalInches: Double {
        hypot(Double(physicalMm.width), Double(physicalMm.height)) / 25.4
    }
}

struct BenchmarkResult: Codable, Identifiable {
    let id: UUID
    let targetLabel: String
    let transportLabel: String
    let peerIP: String
    let rateHz: Int
    let sent: Int
    let received: Int
    let lossPct: Double
    let minMs: Double
    let p50Ms: Double
    let p95Ms: Double
    let p99Ms: Double
    let maxMs: Double
    let jitterMs: Double
    let stddevMs: Double
    let oneWayP50Ms: Double
    let peerProcUs: Double
    let framesAt240Hz: Double
    let samplesMs: [Double]
    let timestamp: Date

    init(
        targetLabel: String = "PC",
        transportLabel: String,
        peerIP: String,
        rateHz: Int,
        sent: Int,
        received: Int,
        minMs: Double,
        p50Ms: Double,
        p95Ms: Double,
        p99Ms: Double,
        maxMs: Double,
        jitterMs: Double,
        stddevMs: Double,
        peerProcUs: Double,
        samplesMs: [Double]
    ) {
        self.id = UUID()
        self.targetLabel = targetLabel
        self.transportLabel = transportLabel
        self.peerIP = peerIP
        self.rateHz = rateHz
        self.sent = sent
        self.received = received
        self.lossPct = sent > 0 ? (Double(sent - received) / Double(sent)) * 100.0 : 0
        self.minMs = minMs
        self.p50Ms = p50Ms
        self.p95Ms = p95Ms
        self.p99Ms = p99Ms
        self.maxMs = maxMs
        self.jitterMs = jitterMs
        self.stddevMs = stddevMs
        self.oneWayP50Ms = p50Ms / 2.0
        self.peerProcUs = peerProcUs
        self.framesAt240Hz = (p50Ms / 2.0) / (1000.0 / 240.0)
        self.samplesMs = samplesMs
        self.timestamp = Date()
    }
}

// MARK: - Little-Endian Binary Helpers

@inline(__always)
func writeU16LE(_ buf: inout [UInt8], _ offset: Int, _ v: UInt16) {
    buf[offset] = UInt8(truncatingIfNeeded: v)
    buf[offset + 1] = UInt8(truncatingIfNeeded: v >> 8)
}

@inline(__always)
func writeU32LE(_ buf: inout [UInt8], _ offset: Int, _ v: UInt32) {
    buf[offset] = UInt8(truncatingIfNeeded: v)
    buf[offset + 1] = UInt8(truncatingIfNeeded: v >> 8)
    buf[offset + 2] = UInt8(truncatingIfNeeded: v >> 16)
    buf[offset + 3] = UInt8(truncatingIfNeeded: v >> 24)
}

@inline(__always)
func writeU64LE(_ buf: inout [UInt8], _ offset: Int, _ v: UInt64) {
    for i in 0..<8 {
        buf[offset + i] = UInt8(truncatingIfNeeded: v >> (i * 8))
    }
}

@inline(__always)
func readU16LE(_ ptr: UnsafePointer<UInt8>, _ offset: Int) -> UInt16 {
    UInt16(ptr[offset]) | (UInt16(ptr[offset + 1]) << 8)
}

@inline(__always)
func readU32LE(_ ptr: UnsafePointer<UInt8>, _ offset: Int) -> UInt32 {
    UInt32(ptr[offset])
        | (UInt32(ptr[offset + 1]) << 8)
        | (UInt32(ptr[offset + 2]) << 16)
        | (UInt32(ptr[offset + 3]) << 24)
}

@inline(__always)
func readU64LE(_ ptr: UnsafePointer<UInt8>, _ offset: Int) -> UInt64 {
    var v: UInt64 = 0
    for i in 0..<8 {
        v |= UInt64(ptr[offset + i]) << (i * 8)
    }
    return v
}

@inline(__always)
func monotonicNowNs() -> UInt64 {
    DispatchTime.now().uptimeNanoseconds
}

/// Seconds since a monotonicNowNs() stamp; .infinity for 0 (never). Peer liveness and safety
/// timeouts use this instead of Date() so a wall-clock step cannot trip or stretch them (COR-41).
func monotonicSecondsSince(_ stampNs: UInt64, now: UInt64 = monotonicNowNs()) -> TimeInterval {
    if stampNs == 0 { return .infinity }
    if now <= stampNs { return 0 }
    return TimeInterval(now - stampNs) / 1_000_000_000.0
}

// MARK: - macOS CGKeyCode <-> USB HID Usage Page 0x07

enum KeyCodeMapper {
    static let macToHID: [UInt16: UInt16] = [
        // Letters
        0x00: 0x04, // A
        0x0B: 0x05, // B
        0x08: 0x06, // C
        0x02: 0x07, // D
        0x0E: 0x08, // E
        0x03: 0x09, // F
        0x05: 0x0A, // G
        0x04: 0x0B, // H
        0x22: 0x0C, // I
        0x26: 0x0D, // J
        0x28: 0x0E, // K
        0x25: 0x0F, // L
        0x2E: 0x10, // M
        0x2D: 0x11, // N
        0x1F: 0x12, // O
        0x23: 0x13, // P
        0x0C: 0x14, // Q
        0x0F: 0x15, // R
        0x01: 0x16, // S
        0x11: 0x17, // T
        0x20: 0x18, // U
        0x09: 0x19, // V
        0x0D: 0x1A, // W
        0x07: 0x1B, // X
        0x10: 0x1C, // Y
        0x06: 0x1D, // Z
        // Numbers
        0x12: 0x1E, // 1
        0x13: 0x1F, // 2
        0x14: 0x20, // 3
        0x15: 0x21, // 4
        0x17: 0x22, // 5
        0x16: 0x23, // 6
        0x1A: 0x24, // 7
        0x1C: 0x25, // 8
        0x19: 0x26, // 9
        0x1D: 0x27, // 0
        // Controls & Punctuation
        0x24: 0x28, // Return
        0x35: 0x29, // Escape
        0x33: 0x2A, // Backspace (Delete)
        0x30: 0x2B, // Tab
        0x31: 0x2C, // Space
        0x1B: 0x2D, // -
        0x18: 0x2E, // =
        0x21: 0x2F, // [
        0x1E: 0x30, // ]
        0x2A: 0x31, // \
        0x29: 0x33, // ;
        0x27: 0x34, // '
        0x32: 0x35, // `
        0x2B: 0x36, // ,
        0x2F: 0x37, // .
        0x2C: 0x38, // /
        0x39: 0x39, // CapsLock
        // Function keys
        0x7A: 0x3A, // F1
        0x78: 0x3B, // F2
        0x63: 0x3C, // F3
        0x76: 0x3D, // F4
        0x60: 0x3E, // F5
        0x61: 0x3F, // F6
        0x62: 0x40, // F7
        0x64: 0x41, // F8
        0x65: 0x42, // F9
        0x6D: 0x43, // F10
        0x67: 0x44, // F11
        0x6F: 0x45, // F12
        0x69: 0x68, // F13
        0x6B: 0x69, // F14
        0x71: 0x6A, // F15
        0x6A: 0x6B, // F16
        0x40: 0x6C, // F17
        0x4F: 0x6D, // F18
        0x50: 0x6E, // F19
        0x5A: 0x6F, // F20
        // Special & ISO
        0x0A: 0x64, // ISO Non-US Backslash / Section
        0x6E: 0x65, // Application / Context Menu
        // Navigation
        0x72: 0x49, // Insert / Help
        0x73: 0x4A, // Home
        0x74: 0x4B, // PageUp
        0x75: 0x4C, // Forward Delete
        0x77: 0x4D, // End
        0x79: 0x4E, // PageDown
        0x7C: 0x4F, // Right Arrow
        0x7B: 0x50, // Left Arrow
        0x7D: 0x51, // Down Arrow
        0x7E: 0x52, // Up Arrow
        // Numpad (full-size keyboards)
        0x47: 0x53, // Clear / NumLock
        0x4B: 0x54, // KP /
        0x43: 0x55, // KP *
        0x4E: 0x56, // KP -
        0x45: 0x57, // KP +
        0x4C: 0x58, // KP Enter
        0x53: 0x59, // KP 1
        0x54: 0x5A, // KP 2
        0x55: 0x5B, // KP 3
        0x56: 0x5C, // KP 4
        0x57: 0x5D, // KP 5
        0x58: 0x5E, // KP 6
        0x59: 0x5F, // KP 7
        0x5B: 0x60, // KP 8
        0x5C: 0x61, // KP 9
        0x52: 0x62, // KP 0
        0x41: 0x63, // KP .
        // Modifiers
        0x3B: 0xE0, // Left Control
        0x38: 0xE1, // Left Shift
        0x3A: 0xE2, // Left Option/Alt
        0x37: 0xE3, // Left Command/GUI
        0x3E: 0xE4, // Right Control
        0x3C: 0xE5, // Right Shift
        0x3D: 0xE6, // Right Option/Alt
        0x36: 0xE7, // Right Command/GUI
    ]

    static let hidToMac: [UInt16: UInt16] = {
        var rev: [UInt16: UInt16] = [:]
        for (mac, hid) in macToHID {
            rev[hid] = mac
        }
        return rev
    }()

    /// Maps macOS keycode to USB HID Usage ID, optionally swapping Command <-> Control for natural Windows/Android shortcuts.
    @inline(__always)
    static func toHID(macKeyCode: UInt16, swapCmdCtrl: Bool) -> UInt16? {
        guard var hid = macToHID[macKeyCode] else { return nil }
        if swapCmdCtrl {
            switch hid {
            case 0xE3: hid = 0xE0 // Left Cmd -> Left Ctrl
            case 0xE0: hid = 0xE3 // Left Ctrl -> Left Win
            case 0xE7: hid = 0xE4 // Right Cmd -> Right Ctrl
            case 0xE4: hid = 0xE7 // Right Ctrl -> Right Win
            default: break
            }
        }
        return hid
    }

    @inline(__always)
    static func toMac(hidUsage: UInt16) -> UInt16? {
        hidToMac[hidUsage]
    }

    /// Maps media/volume HID usages to Apple IOKit NX_KEYTYPE_* constants for systemDefined injection.
    @inline(__always)
    static func mediaNXKeyType(forHID hid: UInt16) -> Int32? {
        switch hid {
        case 0x7F: return 7  // NX_KEYTYPE_MUTE
        case 0x80: return 0  // NX_KEYTYPE_SOUND_UP
        case 0x81: return 1  // NX_KEYTYPE_SOUND_DOWN
        case 0xE8: return 16 // NX_KEYTYPE_PLAY
        case 0xE9: return 17 // NX_KEYTYPE_NEXT
        case 0xEA: return 18 // NX_KEYTYPE_PREVIOUS
        default:   return nil
        }
    }

    static func hidName(_ hid: UInt16) -> String {
        switch hid {
        case 0x04...0x1D:
            let scalar = UnicodeScalar(Int(hid - 0x04) + 65)!
            return String(Character(scalar))
        case 0x1E...0x26: return "\(hid - 0x1D)"
        case 0x27: return "0"
        case 0x28: return "Return"
        case 0x29: return "Escape"
        case 0x2A: return "Backspace"
        case 0x2B: return "Tab"
        case 0x2C: return "Space"
        case 0x2D: return "-"
        case 0x2E: return "="
        case 0x2F: return "["
        case 0x30: return "]"
        case 0x31: return "\\"
        case 0x33: return ";"
        case 0x34: return "'"
        case 0x35: return "`"
        case 0x36: return ","
        case 0x37: return "."
        case 0x38: return "/"
        case 0x39: return "CapsLock"
        case 0x3A...0x45: return "F\(hid - 0x39)"
        case 0x46: return "PrintScreen"
        case 0x49: return "Insert"
        case 0x4A: return "Home"
        case 0x4B: return "PageUp"
        case 0x4C: return "Delete"
        case 0x4D: return "End"
        case 0x4E: return "PageDown"
        case 0x4F: return "Right"
        case 0x50: return "Left"
        case 0x51: return "Down"
        case 0x52: return "Up"
        case 0x58: return "KP Enter"
        case 0x64: return "ISO \\"
        case 0x65: return "Menu/Apps"
        case 0x68...0x6F: return "F\(hid - 0x68 + 13)"
        case 0x7F: return "Mute"
        case 0x80: return "Vol Up"
        case 0x81: return "Vol Down"
        case 0xE0: return "Left Ctrl"
        case 0xE1: return "Left Shift"
        case 0xE2: return "Left Alt"
        case 0xE3: return "Left Win/Cmd"
        case 0xE4: return "Right Ctrl"
        case 0xE5: return "Right Shift"
        case 0xE6: return "Right Alt"
        case 0xE7: return "Right Win/Cmd"
        case 0xE8: return "Play/Pause"
        case 0xE9: return "Media Next"
        case 0xEA: return "Media Prev"
        default: return String(format: "0x%02X", hid)
        }
    }
}
