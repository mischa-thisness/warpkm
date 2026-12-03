import XCTest
import CoreGraphics
@testable import WarpKM

/// The virtual client cursor is clamped to the nearest real display, not to the
/// bounding box of all displays, so it cannot drift into gaps between offset
/// monitors (COR-43).
final class DisplayClampTests: XCTestCase {
    // A 1920x1080 main display with a smaller 1280x720 display to its right,
    // bottom-aligned: the area above the small display is a gap in the union.
    private let main = CGRect(x: 0, y: 0, width: 1920, height: 1080)
    private let side = CGRect(x: 1920, y: 360, width: 1280, height: 720)
    private var rects: [CGRect] { [main, side] }
    private var union: CGRect { main.union(side) }

    func testPointOnADisplayIsUnchanged() {
        let p = CGPoint(x: 2500, y: 700)
        XCTAssertEqual(InputController.clampToDisplays(p, rects: rects, union: union), p)
    }

    func testPointInTheGapSnapsToTheNearestDisplay() {
        // Above the side display, inside the union but on no display.
        let p = CGPoint(x: 2600, y: 100)
        let c = InputController.clampToDisplays(p, rects: rects, union: union)
        XCTAssertEqual(c, CGPoint(x: 2600, y: 360))
        XCTAssertTrue(side.contains(c))
    }

    func testPointNearTheMainDisplayEdgeSnapsToMain() {
        let p = CGPoint(x: 1950, y: 50)
        let c = InputController.clampToDisplays(p, rects: rects, union: union)
        XCTAssertEqual(c, CGPoint(x: 1919, y: 50))
        XCTAssertTrue(main.contains(c))
    }

    func testOutsideTheUnionClampsToTheLastPixel() {
        let c = InputController.clampToDisplays(CGPoint(x: 5000, y: 5000), rects: rects, union: union)
        XCTAssertEqual(c, CGPoint(x: 3199, y: 1079))
    }

    func testNoDisplaysFallsBackToTheUnion() {
        let c = InputController.clampToDisplays(CGPoint(x: -10, y: 2000), rects: [], union: main)
        XCTAssertEqual(c, CGPoint(x: 0, y: 1079))
    }
}
