import XCTest
@testable import WarpKM

/// Fn/Globe is not forwarded as Win by default, and saved legacy presets are
/// moved off the old default once (COR-39).
final class KeyBindingsTests: XCTestCase {
    func testPresetsDoNotForwardFnGlobe() {
        for p in BindingPreset.allCases {
            XCTAssertEqual(KeyBindingsConfig.preset(p).fnGlobe, .disabled, p.rawValue)
            XCTAssertNil(KeyBindingsConfig.preset(p).mapMacKeyToHID(0x3F), p.rawValue)
        }
    }

    func testLegacyPresetWithFnAsWinIsMigrated() throws {
        for p in [BindingPreset.macToWinSmart, .bottomRowWin] {
            var legacy = KeyBindingsConfig.preset(p)
            legacy.fnGlobe = .leftWin
            let migrated = try XCTUnwrap(KeyBindingsConfig.migratingLegacyFnGlobe(legacy), p.rawValue)
            XCTAssertEqual(migrated, KeyBindingsConfig.preset(p))
        }
    }

    func testCustomBindingsAreLeftAlone() {
        var custom = KeyBindingsConfig.preset(.macToWinSmart)
        custom.fnGlobe = .leftWin
        custom.capsLock = .leftCtrl
        XCTAssertNil(KeyBindingsConfig.migratingLegacyFnGlobe(custom))
        XCTAssertNil(KeyBindingsConfig.migratingLegacyFnGlobe(KeyBindingsConfig.preset(.passthrough)))
    }
}
