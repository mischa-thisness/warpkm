#!/usr/bin/env bash
# WarpKM macOS build script.
#
#   ./build.sh [build] [options]   Compile the app + CLI and assemble a signed bundle under dist/.
#                                  Never touches /Applications or ~/.local/bin. (default)
#   ./build.sh install [options]   Build, then install the bundle and the CLI.
#
# See `./build.sh --help` for options and environment variables.
set -euo pipefail

usage() {
  cat <<'USAGE'
Usage: macos/build.sh [build|install] [--with-peers]

Commands:
  build         Compile WarpKM + the warpkm CLI and assemble a signed
                WarpKM.app inside the build directory (default: <repo>/dist).
                Nothing outside the build directory is modified. (default)
  install       Run `build`, then replace /Applications/WarpKM.app and copy
                the CLI to ~/.local/bin/warpkm.

Options:
  --with-peers  Also cross-compile the Go peer agents (Windows amd64,
                Linux amd64, Android arm64 UHID). Requires Go.
  -h, --help    Show this help.

Environment:
  SIGN_ID            codesign identity. Default "-" (ad hoc): every rebuild
                     changes the CDHash, so macOS asks you to re-grant
                     Accessibility after each install. Set it to a stable
                     identity (for example a self-signed "WarpKM Dev"
                     code-signing certificate) to keep the grant.
  WARPKM_BUILD_DIR   Build output directory (default: <repo>/dist).
  WARPKM_INSTALL_DIR Directory that receives WarpKM.app on `install`
                     (default: /Applications).
  WARPKM_CLI_DEST    CLI destination on `install`
                     (default: ~/.local/bin/warpkm).
USAGE
}

COMMAND="build"
WITH_PEERS=0
for arg in "$@"; do
  case "$arg" in
    build|install) COMMAND="$arg" ;;
    --with-peers)  WITH_PEERS=1 ;;
    -h|--help)     usage; exit 0 ;;
    *)
      echo "build.sh: unknown argument: ${arg}" >&2
      usage >&2
      exit 2
      ;;
  esac
done

MAC_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_DIR="$(cd "${MAC_DIR}/.." && pwd)"
APP_NAME="WarpKM"
BUNDLE_ID="dev.warpkm.app"
BUILD_OUT="${WARPKM_BUILD_DIR:-${PROJECT_DIR}/dist}"
STAGED_APP="${BUILD_OUT}/${APP_NAME}.app"
INSTALL_APP="${WARPKM_INSTALL_DIR:-/Applications}/${APP_NAME}.app"
CLI_DEST="${WARPKM_CLI_DEST:-$HOME/.local/bin/warpkm}"
SIGN_ID="${SIGN_ID:--}"
SDK_PATH="$(xcrun --show-sdk-path)"

mkdir -p "$BUILD_OUT"
BUILD_OUT="$(cd "$BUILD_OUT" && pwd)"
STAGED_APP="${BUILD_OUT}/${APP_NAME}.app"

if [ "$WITH_PEERS" -eq 1 ]; then
  if ! command -v go >/dev/null 2>&1; then
    echo "build.sh: --with-peers needs the Go toolchain, but 'go' is not on PATH." >&2
    exit 1
  fi
  echo "==> Building cross-platform Go peer agents (Windows amd64, Linux amd64 & Android arm64 UHID)..."
  (
    cd "${PROJECT_DIR}/peer"
    GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build -ldflags "-s -w -H=windowsgui" -o "${BUILD_OUT}/warpkm-win.exe" .
    GOOS=linux   GOARCH=amd64 CGO_ENABLED=0 go build -ldflags "-s -w" -o "${BUILD_OUT}/warpkm-linux" .
    GOOS=linux   GOARCH=arm64 CGO_ENABLED=0 go build -tags android_uhid -ldflags "-s -w" -o "${BUILD_OUT}/warpkm-android" .
  )
fi

echo "==> Building macOS native Swift app (${APP_NAME}) + CLI..."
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

echo "==> Generating vector AppIcon.icns..."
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

echo "==> Assembling & signing ${STAGED_APP} (identity: ${SIGN_ID})..."
rm -rf "$STAGED_APP"
mkdir -p "${STAGED_APP}/Contents/MacOS" "${STAGED_APP}/Contents/Resources"
cp "$APP_BIN" "${STAGED_APP}/Contents/MacOS/WarpKM"
cp "${MAC_DIR}/Info.plist" "${STAGED_APP}/Contents/Info.plist"
cp "${BUILD_OUT}/AppIcon.icns" "${STAGED_APP}/Contents/Resources/AppIcon.icns"
chmod +x "${STAGED_APP}/Contents/MacOS/WarpKM"

codesign --force --deep --sign "$SIGN_ID" --identifier "$BUNDLE_ID" "$STAGED_APP"

BUILT=("${STAGED_APP}/Contents/MacOS/WarpKM" "$CLI_BIN")
if [ "$WITH_PEERS" -eq 1 ]; then
  BUILT+=("${BUILD_OUT}/warpkm-win.exe" "${BUILD_OUT}/warpkm-linux" "${BUILD_OUT}/warpkm-android")
fi

if [ "$COMMAND" = "install" ]; then
  echo "==> Installing ${INSTALL_APP} and ${CLI_DEST}..."
  mkdir -p "$(dirname "$INSTALL_APP")"
  rm -rf "$INSTALL_APP"
  ditto "$STAGED_APP" "$INSTALL_APP"

  mkdir -p "$(dirname "$CLI_DEST")"
  cp "$CLI_BIN" "$CLI_DEST"
  chmod +x "$CLI_DEST"
  BUILT+=("${INSTALL_APP}/Contents/MacOS/WarpKM" "$CLI_DEST")

  if [ "$SIGN_ID" = "-" ]; then
    echo "note: ad-hoc signature. Re-enable WarpKM in System Settings > Privacy & Security > Accessibility,"
    echo "      or set SIGN_ID to a stable code-signing identity so the grant survives rebuilds."
  fi
fi

echo "==> Done! Built:"
ls -lh "${BUILT[@]}"
if [ "$COMMAND" = "build" ]; then
  echo "Nothing was installed. Run '$0 install' to install to ${INSTALL_APP}."
fi
