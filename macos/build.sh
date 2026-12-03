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
Usage: macos/build.sh [build|install] [--with-peers] [--force]

Commands:
  build         Compile WarpKM + the warpkm CLI and assemble a signed
                WarpKM.app inside the build directory (default: <repo>/dist).
                Nothing outside the build directory is modified. (default)
  install       Run `build`, then replace /Applications/WarpKM.app and copy
                the CLI to ~/.local/bin/warpkm. With --with-peers it also
                copies warpkm-android to ~/.warpkm/warpkm-android, where
                "Start Pixel UHID Peer" looks for it.

Options:
  --with-peers  Also cross-compile the Go peer agents (Windows amd64,
                Linux amd64, Android arm64 UHID). Requires Go.
  --force       Rebuild everything, ignoring up-to-date binaries and the
                cached AppIcon.icns.
  -h, --help    Show this help.

Environment:
  SIGN_ID            codesign identity. Default "-" (ad hoc): every rebuild
                     changes the CDHash, so macOS asks you to re-grant
                     Accessibility after each install. Set it to a stable
                     identity to keep the grant: a "Developer ID
                     Application: ..." certificate for builds you hand to
                     others, or a self-signed "WarpKM Dev" code-signing
                     certificate for your own machine. The app is always
                     signed with the hardened runtime and
                     macos/WarpKM.entitlements (no entitlement that allows
                     code injection); Developer ID identities also get a
                     secure timestamp.
  NOTARY_PROFILE     Optional `xcrun notarytool store-credentials` keychain
                     profile. When set, the signed app is submitted for
                     notarization, and the ticket is stapled to it.
                     Requires a Developer ID SIGN_ID.
  WARPKM_BUILD_DIR   Build output directory (default: <repo>/dist).
  WARPKM_INSTALL_DIR Directory that receives WarpKM.app on `install`
                     (default: /Applications).
  WARPKM_CLI_DEST    CLI destination on `install`
                     (default: ~/.local/bin/warpkm).
  WARPKM_ANDROID_DEST warpkm-android destination on `install --with-peers`
                     (default: ~/.warpkm/warpkm-android).
USAGE
}

COMMAND="build"
WITH_PEERS=0
FORCE=0
for arg in "$@"; do
  case "$arg" in
    build|install) COMMAND="$arg" ;;
    --with-peers)  WITH_PEERS=1 ;;
    --force)       FORCE=1 ;;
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
ANDROID_DEST="${WARPKM_ANDROID_DEST:-$HOME/.warpkm/warpkm-android}"
SIGN_ID="${SIGN_ID:--}"
NOTARY_PROFILE="${NOTARY_PROFILE:-}"
ENTITLEMENTS="${MAC_DIR}/WarpKM.entitlements"
if [ -n "$NOTARY_PROFILE" ] && [ "$SIGN_ID" = "-" ]; then
  echo "build.sh: NOTARY_PROFILE needs SIGN_ID set to a Developer ID Application identity; ad-hoc signatures cannot be notarized." >&2
  exit 2
fi
SDK_PATH="$(xcrun --show-sdk-path)"

mkdir -p "$BUILD_OUT"
BUILD_OUT="$(cd "$BUILD_OUT" && pwd)"
STAGED_APP="${BUILD_OUT}/${APP_NAME}.app"

APP_BIN="${BUILD_OUT}/WarpKM"
CLI_BIN="${BUILD_OUT}/warpkm-cli"
ICON_OUT="${BUILD_OUT}/AppIcon.icns"
ICON_SCRIPT="${MAC_DIR}/scripts/generate-icon.swift"
APP_SOURCES=()
while IFS= read -r src; do
  APP_SOURCES+=("$src")
done < <(find "${MAC_DIR}/Sources/WarpKM" -name '*.swift' | sort)
CLI_SOURCES=("${MAC_DIR}/Sources/WarpKMCLI/main.swift")

# up_to_date <output> <input>...: true when <output> exists and is newer than
# every input and than this script (so flag changes here trigger a rebuild).
# Pass the source directories as inputs too: deleting or renaming a file only
# changes its directory's mtime, and must not leave the old binary in place.
up_to_date() {
  local out="$1" f
  shift
  if [ "$FORCE" -eq 1 ] || [ ! -e "$out" ]; then
    return 1
  fi
  for f in "${MAC_DIR}/build.sh" "$@"; do
    if [ "$f" -nt "$out" ]; then
      return 1
    fi
  done
  return 0
}

# The independent steps below run concurrently; wait_all fails the build if any of them failed.
JOB_PIDS=()
JOB_NAMES=()
spawn() {
  local name="$1"
  shift
  "$@" &
  JOB_PIDS+=("$!")
  JOB_NAMES+=("$name")
}
wait_all() {
  local i rc=0
  if [ "${#JOB_PIDS[@]}" -eq 0 ]; then
    return 0
  fi
  for i in "${!JOB_PIDS[@]}"; do
    if ! wait "${JOB_PIDS[$i]}"; then
      echo "build.sh: step failed: ${JOB_NAMES[$i]}" >&2
      rc=1
    fi
  done
  JOB_PIDS=()
  JOB_NAMES=()
  return "$rc"
}

build_peer() { # build_peer <goos> <goarch> <output> <ldflags> [extra go build args...]
  local goos="$1" goarch="$2" out="$3" ldflags="$4"
  shift 4
  (cd "${PROJECT_DIR}/peer" && GOOS="$goos" GOARCH="$goarch" CGO_ENABLED=0 go build ${@+"$@"} -ldflags "$ldflags" -o "$out" .)
}

build_app() {
  if up_to_date "$APP_BIN" "${MAC_DIR}/Sources/WarpKM" "${APP_SOURCES[@]}"; then
    echo "    ${APP_NAME} binary is up to date (use --force to rebuild)."
    return 0
  fi
  swiftc -O -whole-module-optimization \
    -target arm64-apple-macosx14.0 \
    -sdk "$SDK_PATH" \
    -framework AppKit -framework SwiftUI -framework Combine \
    -framework CoreGraphics -framework ApplicationServices -framework Network -framework IOKit -framework Carbon \
    "${APP_SOURCES[@]}" \
    -o "$APP_BIN"
}

build_cli() {
  if up_to_date "$CLI_BIN" "${MAC_DIR}/Sources/WarpKMCLI" "${CLI_SOURCES[@]}"; then
    echo "    warpkm CLI binary is up to date (use --force to rebuild)."
    return 0
  fi
  swiftc -O \
    -target arm64-apple-macosx14.0 \
    -sdk "$SDK_PATH" \
    -framework Foundation \
    "${CLI_SOURCES[@]}" \
    -o "$CLI_BIN"
}

# AppIcon.icns only depends on the generator script, so it is cached by the
# script's SHA-256 instead of being re-rendered through `swift` on every build.
build_icon() {
  local stamp="${ICON_OUT}.sha256" want tmp iconset
  want="$(shasum -a 256 "$ICON_SCRIPT" | awk '{print $1}')"
  if [ "$FORCE" -eq 0 ] && [ -s "$ICON_OUT" ] && [ -f "$stamp" ] && [ "$(cat "$stamp")" = "$want" ]; then
    echo "    AppIcon.icns is up to date (use --force to regenerate)."
    return 0
  fi
  tmp="$(mktemp -d)"
  iconset="${tmp}/AppIcon.iconset"
  mkdir -p "$iconset"
  swift "$ICON_SCRIPT" "$iconset"
  iconutil -c icns "$iconset" -o "$ICON_OUT"
  rm -rf "$tmp"
  printf '%s\n' "$want" > "$stamp"
}

if [ "$WITH_PEERS" -eq 1 ]; then
  if ! command -v go >/dev/null 2>&1; then
    echo "build.sh: --with-peers needs the Go toolchain, but 'go' is not on PATH." >&2
    exit 1
  fi
  echo "==> Building cross-platform Go peer agents (Windows amd64, Linux amd64 & Android arm64 UHID)..."
  # GUI subsystem (no console window for the daemon); -mcp-config attaches to the calling
  # console to print, and -mcp-stdio uses the pipes the MCP client gives it.
  spawn "Go peer (windows/amd64)" build_peer windows amd64 "${BUILD_OUT}/warpkm-win.exe" "-s -w -H=windowsgui"
  spawn "Go peer (linux/amd64)"   build_peer linux   amd64 "${BUILD_OUT}/warpkm-linux"   "-s -w"
  spawn "Go peer (android/arm64)" build_peer linux   arm64 "${BUILD_OUT}/warpkm-android" "-s -w" -tags android_uhid
fi

echo "==> Building macOS native Swift app (${APP_NAME}) + CLI and AppIcon.icns..."
spawn "Swift app (${APP_NAME})" build_app
spawn "Swift CLI (warpkm)"      build_cli
spawn "AppIcon.icns"            build_icon
wait_all

echo "==> Assembling & signing ${STAGED_APP} (identity: ${SIGN_ID})..."
rm -rf "$STAGED_APP"
mkdir -p "${STAGED_APP}/Contents/MacOS" "${STAGED_APP}/Contents/Resources"
cp "$APP_BIN" "${STAGED_APP}/Contents/MacOS/WarpKM"
cp "${MAC_DIR}/Info.plist" "${STAGED_APP}/Contents/Info.plist"
cp "$ICON_OUT" "${STAGED_APP}/Contents/Resources/AppIcon.icns"
chmod +x "${STAGED_APP}/Contents/MacOS/WarpKM"

# Hardened runtime (--options runtime) with an entitlements file that allows no code injection, so
# no other process can load a dylib (for example through DYLD_INSERT_LIBRARIES) into the app that
# holds the Accessibility grant (SEC-17). macos/WarpKM.entitlements is deliberately empty: never add
# disable-library-validation, allow-dyld-environment-variables, allow-unsigned-executable-memory
# or get-task-allow to it (CI checks). The bundle has a single executable, so --deep is not
# needed. Developer ID signatures (and anything being notarized) get a secure timestamp, which
# notarization requires; ad-hoc and self-signed builds skip it so they still build offline.
SIGN_ARGS=(--force --options runtime --entitlements "$ENTITLEMENTS" --sign "$SIGN_ID" --identifier "$BUNDLE_ID")
case "$SIGN_ID" in
  "Developer ID Application"*) SIGN_ARGS+=(--timestamp) ;;
  *) if [ -n "$NOTARY_PROFILE" ]; then SIGN_ARGS+=(--timestamp); fi ;;
esac
codesign "${SIGN_ARGS[@]}" "$STAGED_APP"
codesign --verify --strict "$STAGED_APP"

if [ -n "$NOTARY_PROFILE" ]; then
  echo "==> Notarizing ${STAGED_APP} (keychain profile: ${NOTARY_PROFILE})..."
  NOTARY_ZIP="${BUILD_OUT}/${APP_NAME}-notarize.zip"
  rm -f "$NOTARY_ZIP"
  ditto -c -k --keepParent "$STAGED_APP" "$NOTARY_ZIP"
  xcrun notarytool submit "$NOTARY_ZIP" --keychain-profile "$NOTARY_PROFILE" --wait
  rm -f "$NOTARY_ZIP"
  xcrun stapler staple "$STAGED_APP"
  spctl --assess --type execute --verbose "$STAGED_APP"
fi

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

  if [ "$WITH_PEERS" -eq 1 ]; then
    # The app looks for warpkm-android in ~/.warpkm (and next to its bundle), not in the clone,
    # so an installed /Applications/WarpKM.app finds it wherever the repo lives (COR-11).
    mkdir -p "$(dirname "$ANDROID_DEST")"
    cp "${BUILD_OUT}/warpkm-android" "$ANDROID_DEST"
    chmod 755 "$ANDROID_DEST"
    BUILT+=("$ANDROID_DEST")
  fi

  if [ "$SIGN_ID" = "-" ]; then
    echo "note: ad-hoc signature. Re-enable WarpKM in System Settings > Privacy & Security > Accessibility,"
    echo "      or set SIGN_ID to a stable code-signing identity so the grant survives rebuilds."
  fi
fi

echo "==> Done! Built:"
ls -lh "${BUILT[@]}"
if [ "$WITH_PEERS" -eq 1 ]; then
  # The apps push warpkm-android only when its hash equals AndroidBinarySha256 in config.json.
  echo "AndroidBinarySha256 for this warpkm-android: $(shasum -a 256 "${BUILD_OUT}/warpkm-android" | awk '{print $1}')"
fi
if [ "$COMMAND" = "build" ]; then
  echo "Nothing was installed. Run '$0 install' to install to ${INSTALL_APP}."
fi
