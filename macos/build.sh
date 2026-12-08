#!/usr/bin/env bash
set -euo pipefail

MAC_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_DIR="$(cd "${MAC_DIR}/.." && pwd)"
APP_NAME="WarpKM"
APP_BUNDLE="/Applications/${APP_NAME}.app"
CLI_DEST="$HOME/.local/bin/warpkm"
BUILD_OUT="${PROJECT_DIR}/dist"
SDK_PATH="$(xcrun --show-sdk-path)"

mkdir -p "$BUILD_OUT"

echo "==> 1. Building cross-platform Go peer agents (Windows amd64, Linux amd64 & Android arm64 UHID)..."
(
  cd "${PROJECT_DIR}/peer"
  GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -ldflags "-s -w -H=windowsgui" -o "${BUILD_OUT}/warpkm-win.exe" .
  GOOS=linux   GOARCH=amd64 CGO_ENABLED=0 go build -ldflags "-s -w" -o "${BUILD_OUT}/warpkm-linux" .
  GOOS=linux   GOARCH=arm64 CGO_ENABLED=0 go build -tags android_uhid -ldflags "-s -w" -o "${BUILD_OUT}/warpkm-android" .
)

echo "==> 2. Building macOS native Swift app (${APP_NAME}) + CLI..."
APP_BIN="${BUILD_OUT}/WarpKM"
CLI_BIN="${BUILD_OUT}/warpkm-cli"

swiftc -O -whole-module-optimization \
  -target arm64-apple-macosx14.0 \
  -sdk "$SDK_PATH" \
  -framework AppKit -framework SwiftUI -framework Combine \
  -framework CoreGraphics -framework ApplicationServices -framework Network -framework IOKit -framework Carbon \
  $(find "${MAC_DIR}/Sources/WarpKM" -name '*.swift' | sort) \
  -o "$APP_BIN"

swiftc -O \
  -target arm64-apple-macosx14.0 \
  -sdk "$SDK_PATH" \
  -framework Foundation \
  "${MAC_DIR}/Sources/WarpKMCLI/main.swift" \
  -o "$CLI_BIN"

echo "==> 3. Generating vector AppIcon.icns..."
ICON_TMP="$(mktemp -d)"
ICONSET="${ICON_TMP}/AppIcon.iconset"
mkdir -p "$ICONSET"

swift - "$ICONSET" <<'SWIFT'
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
SWIFT

iconutil -c icns "$ICONSET" -o "${BUILD_OUT}/AppIcon.icns"
rm -rf "$ICON_TMP"

echo "==> 4. Assembling & signing ${APP_BUNDLE}..."
rm -rf "$APP_BUNDLE"
mkdir -p "${APP_BUNDLE}/Contents/MacOS" "${APP_BUNDLE}/Contents/Resources"
cp "$APP_BIN" "${APP_BUNDLE}/Contents/MacOS/WarpKM"
cp "${MAC_DIR}/Info.plist" "${APP_BUNDLE}/Contents/Info.plist"
cp "${BUILD_OUT}/AppIcon.icns" "${APP_BUNDLE}/Contents/Resources/AppIcon.icns"
chmod +x "${APP_BUNDLE}/Contents/MacOS/WarpKM"

SIGN_IDENTITY="${WARPKM_CODESIGN_IDENTITY:-}"
if [[ -z "$SIGN_IDENTITY" ]]; then
  SIGN_IDENTITY="$(security find-identity -v -p codesigning 2>/dev/null | awk -F'"' '/Apple Development:/{print $2; exit}' || true)"
fi
if [[ -n "$SIGN_IDENTITY" ]]; then
  echo "    Signing with stable identity: ${SIGN_IDENTITY} (preserves Accessibility TCC)"
  codesign --force --deep --sign "$SIGN_IDENTITY" --identifier "dev.warpkm.app" "$APP_BUNDLE"
else
  echo "    Signing ad-hoc (no Apple Development identity found)"
  codesign --force --deep --sign - --identifier "dev.warpkm.app" "$APP_BUNDLE"
fi

mkdir -p "$(dirname "$CLI_DEST")"
cp "$CLI_BIN" "$CLI_DEST"
chmod +x "$CLI_DEST"

echo "==> Done! Built:"
ls -lh "${APP_BUNDLE}/Contents/MacOS/WarpKM" "$CLI_DEST" "${BUILD_OUT}/warpkm-win.exe" "${BUILD_OUT}/warpkm-linux" "${BUILD_OUT}/warpkm-android"
