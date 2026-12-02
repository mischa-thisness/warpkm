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

extension EdgePortal {
    /// The config.json form: {"Position", "Span", "PhysicalInches"}.
    var configObject: [String: Any] {
        ["Position": position, "Span": span, "PhysicalInches": physicalInches]
    }

    init?(configObject: Any?) {
        guard let d = configObject as? [String: Any],
              let pos = (d["Position"] as? NSNumber)?.doubleValue,
              let span = (d["Span"] as? NSNumber)?.doubleValue else {
            return nil
        }
        let inches = (d["PhysicalInches"] as? NSNumber)?.doubleValue ?? 0
        self.init(position: min(max(pos, 0), 1), span: min(max(span, 0.06), 1), physicalInches: max(inches, 0))
    }
}
