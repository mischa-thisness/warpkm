import Foundation

// Spellings used in the shared config.json (config/schema.json, docs/config.md). Readers match
// them case-insensitively; writers use exactly these, so WarpKMWin, warpkm-peer and
// mcp/warpkm_mcp.py read what this app writes.

extension HostRole {
    var configName: String {
        switch self {
        case .dual: return "Dual"
        case .macHost: return "Host"
        case .macClient: return "Client"
        }
    }

    init?(configName: Any?) {
        guard let s = configName as? String,
              let v = HostRole.allCases.first(where: { $0.configName.caseInsensitiveCompare(s.trimmingCharacters(in: .whitespaces)) == .orderedSame }) else {
            return nil
        }
        self = v
    }
}

extension TransportPreference {
    var configName: String {
        switch self {
        case .auto: return "Auto"
        case .usb4: return "Usb4"
        case .lan: return "Lan"
        case .tailscale: return "Tailscale"
        case .usbHID: return "UsbHid"
        }
    }

    init?(configName: Any?) {
        guard let s = configName as? String,
              let v = TransportPreference.allCases.first(where: { $0.configName.caseInsensitiveCompare(s.trimmingCharacters(in: .whitespaces)) == .orderedSame }) else {
            return nil
        }
        self = v
    }
}

extension CrossingEdge {
    var configName: String { label }

    init?(configName: Any?) {
        guard let s = configName as? String,
              let v = CrossingEdge.allCases.first(where: { $0.label.caseInsensitiveCompare(s.trimmingCharacters(in: .whitespaces)) == .orderedSame }) else {
            return nil
        }
        self = v
    }
}

extension OptionalCrossingEdge {
    var configName: String { label }

    init?(configName: Any?) {
        guard let s = configName as? String,
              let v = OptionalCrossingEdge.allCases.first(where: { $0.label.caseInsensitiveCompare(s.trimmingCharacters(in: .whitespaces)) == .orderedSame }) else {
            return nil
        }
        self = v
    }
}
