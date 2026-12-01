// Renders the WarpKM AppIcon.iconset PNGs. Usage: swift generate-icon.swift <AppIcon.iconset dir>
// build.sh runs this only when this file changes (it caches dist/AppIcon.icns by content hash).
import AppKit
import Foundation

let iconsetPath = CommandLine.arguments[1]
let sizes: [(String, Int)] = [
    ("icon_16x16.png", 16), ("icon_16x16@2x.png", 32),
    ("icon_32x32.png", 32), ("icon_32x32@2x.png", 64),
    ("icon_128x128.png", 128), ("icon_128x128@2x.png", 256),
    ("icon_256x256.png", 256), ("icon_256x256@2x.png", 512),
    ("icon_512x512.png", 512), ("icon_512x512@2x.png", 1024),
]

for (name, px) in sizes {
    let s = CGFloat(px)
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px,
                               bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true,
                               isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)

    let rect = NSRect(x: 0, y: 0, width: s, height: s)
    let bg = NSBezierPath(roundedRect: rect.insetBy(dx: s * 0.06, dy: s * 0.06), xRadius: s * 0.22, yRadius: s * 0.22)
    let grad = NSGradient(starting: NSColor(calibratedRed: 0.08, green: 0.14, blue: 0.26, alpha: 1),
                          ending: NSColor(calibratedRed: 0.04, green: 0.07, blue: 0.14, alpha: 1))!
    grad.draw(in: bg, angle: -90)

    NSColor(calibratedRed: 0.2, green: 0.85, blue: 1.0, alpha: 0.35).setStroke()
    bg.lineWidth = max(1, s * 0.02)
    bg.stroke()

    if let sym = NSImage(systemSymbolName: "bolt.horizontal.fill", accessibilityDescription: nil) {
        let cfg = NSImage.SymbolConfiguration(pointSize: s * 0.44, weight: .bold)
        let configured = sym.withSymbolConfiguration(cfg) ?? sym
        let imgSize = configured.size
        let dest = NSRect(x: (s - imgSize.width) / 2, y: (s - imgSize.height) / 2, width: imgSize.width, height: imgSize.height)
        NSColor(calibratedRed: 0.28, green: 0.88, blue: 1.0, alpha: 1.0).set()
        configured.draw(in: dest, from: .zero, operation: .sourceOver, fraction: 1.0)
    }

    NSGraphicsContext.restoreGraphicsState()
    let data = rep.representation(using: .png, properties: [:])!
    try data.write(to: URL(fileURLWithPath: iconsetPath).appendingPathComponent(name))
}
