# Shared configuration (`config.json`)

Every WarpKM component on a machine reads and writes the same file:

| Component | Reads | Writes |
|-----------|-------|--------|
| `WarpKMWin` (Windows app, `--mcp` standalone) | all keys it models | all keys it models |
| `WarpKM.app` (macOS app and its MCP server) | see [macOS](#macos) | the keys listed there |
| `warpkm-peer` (Go daemon and its MCP server) | all keys it models | all keys it models |
| `mcp/warpkm_mcp.py` (standalone fallback) | every key | every key it loaded |

The keys, types, allowed values and defaults are defined in [`config/schema.json`](../config/schema.json)
(JSON Schema 2020-12). [`config/config.example.json`](../config/config.example.json) is a complete
example with documentation-only addresses.

## Location

1. `WARPKM_CONFIG_PATH`, when set.
2. `~/.config/warpkm/config.json`, when it exists.
3. `~/.warpkm/config.json` (legacy), when it exists.
4. Otherwise `~/.config/warpkm/config.json` is created on the first save.

On Windows, when both files exist and `WARPKM_CONFIG_PATH` is not set, `WarpKMWin` also mirrors its
changes into the legacy file, following the same rules as below.

## Rules every implementation follows

These rules keep four independent writers from destroying each other's settings, or the user's.

1. **Strict JSON.** The file is one JSON object, UTF-8, without comments or trailing commas.
2. **Version.** `config_version` is `1`. A writer adds it when it is missing. A reader that finds a
   newer version logs a warning, reads the keys it knows and keeps the rest.
3. **Unknown keys survive.** A save re-reads the file and replaces only the keys that implementation
   writes. Keys it does not model (for example `Bindings` for the Go peer, or keys added by a newer
   release) are written back unchanged.
4. **An unreadable file is never overwritten.** If the file is not valid JSON, is not an object, or
   (in `WarpKMWin` and `warpkm-peer`, which load into typed structures) holds a value of the wrong JSON
   type for a known key, the component logs the error, runs on defaults or its last good values, and
   refuses every save until the file is fixed. Nothing is renamed or deleted: fix the file in place and
   the next load and save work again. The error is reported by the `warp_diagnostics` MCP tool, and
   tools that would change the config return `config_unreadable`.
5. **Unknown enum values are not fatal.** Enum values are read case-insensitively. A value that is not
   in the schema (for example `"Transport": "wifi"`) falls back to that key's default and is logged; the
   rest of the file still loads. `mcp/warpkm_mcp.py` treats boolean keys the same way: `"true"`/`"false"`
   strings are read as booleans, any other non-boolean falls back to the default, and the guardrail flags
   `agent_mcp_enabled` and `agent_allow_input_injection` fall back to `false`.
6. **Canonical spelling on write.** Writers use the spellings in the schema: `Role` `Dual`/`Host`/`Client`,
   `Transport` `Auto`/`Usb4`/`Lan`/`Tailscale`/`UsbHid`, `CrossingEdge` `Left`/`Right`/`Top`/`Bottom`,
   `PixelEdge` `Off`/`Left`/`Right`/`Top`/`Bottom`, `ExtraPeers[].Edge` in lower case. MCP tools reject any
   other value with an error instead of storing it.
7. **Locking.** A writer holds `config.json.lock` (created exclusively next to the file) for the whole
   read-modify-write. It waits up to 2 seconds for another writer; a lock file older than 10 seconds is
   treated as left behind by a crashed process and removed.
8. **Backup and atomic replace.** Before each save the previous file is copied to `config.json.bak`.
   The new content is written to `config.json.tmp` and renamed over `config.json`.
9. **Private files.** `config.json` holds `agent_remote_token` and `PairingSecret` in plain text. On
   macOS and Linux every writer creates `config.json`, `.tmp` and `.bak` as fresh 0600 files (replacing
   0644 files older builds left) and creates a missing config directory 0700. The logs (`warpkm-mac.log`,
   `warpkm-peer -log`) are 0600 too; `WarpKM.app` copies log lines to the system log only with
   `WARPKM_NSLOG=1`. On Windows the files inherit the user-only ACL of the profile folder. Keep
   `WARPKM_CONFIG_PATH` inside a folder only you can read.
10. **Coalesced saves from the desktop apps.** `WarpKM.app` and `WarpKMWin` apply a settings change at
   once but write `config.json` about 0.4 s after the last change of a burst (a slider move, a drag on
   the desk canvas), and at once when the popover or flyout closes, a canvas drag ends,
   `warp_preferences` or `warp_peers_config` changes settings, or the app quits. Another writer that edits the file within that window keeps its
   own keys, because only the app's keys are patched in.

Peer route keys (`Usb4PeerIp`, `LanPeerIp`, `TailscalePeerIp`, `PixelLanIp`, `PixelTailscaleIp`, and
`Usb4Ip`/`LanIp`/`TailscaleIp` in `ExtraPeers`) hold plain IPv4 or IPv6 literals, or `""` for no route.
Host names, IPv4 leading zeros and IPv6 zones are refused by `warp_peers_config` (`invalid_ip`), and the
desktop apps refuse to start the Android peer over adb while `LanPeerIp` or `TailscalePeerIp` (the keys
that reach the phone's shell) holds anything else. The peer IP boxes in the popover and flyout
take a value on Return or when they lose focus, and keep the stored address when the entry is not an
IP literal.

### Android peer bootstrap (`AndroidSerial`, `AndroidBinarySha256`)

`start_android_peer` (and the *Start Android peer* menu items) copy `warpkm-android` to the phone with adb
and start it. Both keys are required; while either is empty or malformed the apps log why and do nothing.

- `AndroidSerial` is the phone's serial exactly as `adb devices` prints it: a USB serial, or for paired
  wireless debugging the `adb-XXXX._adb-tls-connect._tcp` name. Only that device is used, never "the
  first device". A wireless-debugging serial that is not online is connected through its matching
  `_adb-tls-connect` mDNS advertisement (TLS, after a one-time `adb pair`). The apps never run
  `adb connect <ip>:5555`: legacy `adb tcpip` connections are unencrypted, so if you use one, connect it
  yourself and accept that risk.
- `AndroidBinarySha256` is the SHA-256 (64 hex digits) of the `warpkm-android` build you trust. The apps
  push the first candidate whose hash matches (`~/.warpkm/warpkm-android`, which
  `macos/build.sh install --with-peers` fills, then a copy next to the app: beside `dist/WarpKM.app`,
  beside `WarpKMWin.exe`, or the clone's `dist/` when WarpKMWin runs from `windows/WarpKMWin/publish`),
  check the hash of the copy on the phone with `sha256sum`, delete it if it differs, and check
  it again in the command that starts it. Compute it with `shasum -a 256 dist/warpkm-android` (macOS,
  printed by `macos/build.sh --with-peers` too) or `Get-FileHash -Algorithm SHA256 dist\warpkm-android`
  (Windows), and update it whenever you rebuild the Android peer. After starting the daemon the apps check
  that it is still running a second later (`pidof warpkm-android`) and log a failure, with a pointer to
  `/data/local/tmp/warpkm-android.log` on the phone, if it is not.
- `AndroidClipboardBridge` (default `false`). Android has no shell command that sets the clipboard, so
  the daemon can only write synced clipboard text through the `set_clipboard` method of the
  `content://com.droidrun.portal/` provider of the third-party Mobilerun/Droidrun Portal app. With the
  bridge on, every clipboard item synced to the phone (copied passwords included) goes to that app.
  When it is `true` the apps start the daemon with `WARPKM_ANDROID_CLIPBOARD_BRIDGE=1`; before writing,
  the daemon checks with `dumpsys package providers` that the authority belongs to the
  `com.droidrun.portal` package and drops the text otherwise (it does not check the app's signing
  certificate). When it is `false`, text synced to the phone is ignored; the phone never sends its
  clipboard either way, because the shell cannot read it, so Android clipboard sync is one-way
  (desktop to phone) at best. The Go peer's `warp_diagnostics` reports this as `clipboard.read` /
  `clipboard.write`.

`UsbHid` is a macOS-only transport (serial HID bridge). `WarpKMWin` has no such transport: it reads the
value as `Auto` and writes `Auto` on its next save. `warpkm-peer` and `mcp/warpkm_mcp.py` accept and keep it.

## macOS

`config.json` is the source of truth for the settings it shares with the other components. At launch
`WarpKM.app` takes each of these values from `config.json` and falls back to its UserDefaults copy only
when the key is missing:

`Enabled`, `Role`, `Transport`, `CrossingEdge`, `MacPortal`, `PollingRateHz`, `Sensitivity`, `BarrierMs`,
`SwapCmdCtrl`, `ClipboardSync`, `LockToCurrent`, `LocalName`, `PrimaryPeerName`, `PixelPeerName`,
`Usb4PeerIp`, `LanPeerIp`, `TailscalePeerIp`, `PixelEnabled`, `PixelEdge`, `PixelPortal`, `PixelLanIp`,
`PixelTailscaleIp`.

Every settings change writes those keys back to `config.json` (and to UserDefaults as a fallback copy).
The first launch of a build with this rule migrates once: values already in UserDefaults are used and
written to `config.json`, and from then on the file wins. If the file cannot be read at that launch, the
migration is retried at the next one.

`MacPortal` is the primary peer's portal on the Mac's screen. Settings that only the Mac app has (Mac key
bindings, the menu-bar RTT toggle, the serial HID device) stay in UserDefaults; the Mac key bindings are
kept only while they agree with `SwapCmdCtrl`. Edits made to
`config.json` while the app is running are picked up at the next launch; the app's next settings change
writes its own values for the keys above.

## Recovering from a broken file

If an app logs `config.json could not be read`, open the file, fix the JSON error it names (or restore
`config.json.bak`, the version before the last save), and restart the app. Until then no component
writes to the file, so nothing in it is lost.
