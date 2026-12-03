<!-- sovereign-studio:hero:start -->
<p align="center">
  <img src="docs/assets/hero-banner.png" alt="WarpKM — 26-BYTE UDP SOFTWARE KVM" width="100%" />
</p>
<!-- sovereign-studio:hero:end -->

# WarpKM — Ultra-Low-Latency 3-Node KVM & AI-Native MCP Server (v0.5.0)

[![Release](https://img.shields.io/github/v/release/mischa-thisness/warpkm?style=flat-square)](https://github.com/mischa-thisness/warpkm/releases)
[![CI](https://github.com/mischa-thisness/warpkm/actions/workflows/ci.yml/badge.svg)](https://github.com/mischa-thisness/warpkm/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](LICENSE)
[![Platforms](https://img.shields.io/badge/Platforms-macOS%20%7C%20Windows%2011%20%7C%20Android%20UHID-222222?style=flat-square)](#quick-start)
[![MCP](https://img.shields.io/badge/MCP-Streamable%20HTTP%20%26%20Stdio-6E56CF?style=flat-square)](#ai-agent--mcp-integration)
[![Zero Cloud](https://img.shields.io/badge/Cloud-Zero%20Cloud%2026B%20UDP%20WKM1-16A34A?style=flat-square)](#security-model)

Ultra-low-latency cross-platform keyboard & mouse KVM across **macOS (`WarpKM.app`)**, **Windows 11 (`WarpKMWin`)**, and **Android (`/dev/uhid` Go peer)** (Linux builds, but cannot inject input yet; see [Linux status](#linux-status)) using a custom **26-byte binary UDP wire protocol (`WKM1`, `UDP :48890`)**, multi-transport auto-failover (**USB4/TB4 Direct** → **LAN** → **Tailscale**), physical millimeter-accurate desk edge portals, and a **native embedded MCP / REST v1 / OpenAPI 3.1 / SSE AI-agent server**.

[Highlights](#highlights) · [AI Agent & MCP](#ai-agent--mcp-integration) · [Repository Layout](#repository-layout) · [Quick Start](#quick-start) · [Configuration](#configuration-configwarpkmconfigjson) · [Security Model](#security-model) · [Documentation](#documentation)

Licensed under the [MIT License](LICENSE).

---

<!-- sovereign-studio:showcase:start -->
## Visual Showcase

<p align="center">
  <img src="docs/assets/showcase-desktop.png" alt="WarpKM Visual Showcase" width="100%" />
</p>
<!-- sovereign-studio:showcase:end -->

---

## Highlights

- **AI-Native / Full Embedded MCP Control (Zero Dependencies):**
  - **Embedded Streamable HTTP MCP (`http://127.0.0.1:18433/mcp`):** Built directly into `WarpKM.app` (Swift), `WarpKMWin.exe` (C#), and `warpkm-peer` (Go `-mcp-http 127.0.0.1:18433`) — connect Claude Code, Cursor, Antigravity, Codex, VS Code, Windsurf, or OpenAI Agents with zero runtime installs.
  - **Universal Stdio MCP:** Zero-dependency Python 3.11+ stdlib server (`mcp/warpkm_mcp.py`, macOS/Windows/Linux/Termux, with real standalone `WKM1` UDP probing, clipboard sync, and config management when the GUI app is closed), native zero-Python `WarpKMWin.exe --mcp` on Windows, and native `warpkm-peer -mcp-stdio` in Go.
  - **10 Full Read & Write Tools + 4 Live Resources + 3 Prompts:** Inspect live status/RTT/packet telemetry, list and configure peers & edge portals, switch active targets, pause/resume/lock screen edges, sync UTF-8 clipboard across peers, probe live multi-transport UDP latency, run diagnostics, and emit opt-in synthetic `WKM1` input.
  - **Local REST API v1 + OpenAPI 3.1 + Live SSE Events:** `/api/v1/*`, `/openapi.json`, `/.well-known/agent.json`, and `/api/v1/events` real-time Server-Sent Events stream, plus repo-root [llms.txt](llms.txt) and portable [skills/warpkm/SKILL.md](skills/warpkm/SKILL.md).
  - **Safety Guardrails:** Loopback-only (`127.0.0.1:18433`) default, browser `Origin:` and non-loopback `Host:` rejection (`403`), `Cache-Control: no-store`, optional constant-time Bearer token auth (`agent_remote_token`, required from every caller once set), master kill switch (`agent_mcp_enabled`), automatic secret redaction, and synthetic input injection that is off by default, can only be turned on by editing `config.json` (`agent_allow_input_injection`), and needs `confirm: true` on every call. Without a token, every local process and user account can use the API; see [SECURITY.md](SECURITY.md).
- **26-Byte Binary UDP Wire Protocol (`WKM1`, `UDP :48890`):**
  - Zero JSON on the hot path, zero TCP head-of-line stalls, monotonic `uint32` sequence ordering, peer-restart detection, 3× redundant `ENTER`/`LEAVE` edge handoffs, and DSCP EF (`0xB8`) QoS tagging for Wi-Fi WMM priority.
  - Acknowledged hand-off: every `HELLO`/`HELLO_ACK` says whether the sender takes control right now (flags byte 27: `0x80` flags present, `0x01` accepting; it is not while paused, in a Host-only role, or while it controls another peer). A host only crosses to a peer that accepts, the client answers `ENTER` with `ENTER_ACK` (`0x0E`) or with a `LEAVE` flagged as a refusal (byte 21 `0x01`), and the host takes its input back if neither arrives within 300 ms. A client that is paused or switched to Host while controlled sends `LEAVE` so the host releases too. Peers from before this change send flags `0` and are handled as before.
- **Multi-Transport Auto-Failover:**
  1. **USB4 / Thunderbolt 4 Direct** (`10.99.99.1 ↔ 10.99.99.2`, ~0.65 ms p50 RTT, 0.05 ms jitter at 1000 Hz)
  2. **Local Network (Wi-Fi / Ethernet)** (e.g., `192.168.1.20 ↔ 192.168.1.21 ↔ 192.168.1.30`)
  3. **Tailscale Mesh** (e.g., `100.64.0.20 ↔ 100.64.0.21 ↔ 100.64.0.30`)
- **Simultaneous 3-Node Edge Portals & Android `/dev/uhid` Peer:**
  - Millimeter-accurate physical desk edge placement across multi-monitor macOS, Windows 11, and Android (`/dev/uhid` `BUS_USB` virtual mouse + boot keyboard daemon) with automatic ADB daemon bootstrapping.
- **Full Windows ↔ macOS Feature Parity:**
  - Unified 4-tab dark flyout (`Control`, `Bindings`, `Latency`, `Tuning`), 5-pill transport bar, interactive drag-to-align desk canvas, and dual-target Latency & Jitter Lab.
  - Global flyout toggle (`Ctrl + Opt + W` on macOS / `Ctrl + Alt + W` on Windows) and hardware panic release (`Ctrl + Opt + Cmd + Esc` / `Ctrl + Alt + Win + Esc`).
  - Zero-allocation lock-free input hooks (`WH_MOUSE_LL`/`WH_KEYBOARD_LL` + Raw Input on Windows; dual `CGEventTap` + `CGWarp` spike shield on macOS), bidirectional media keys, smooth wheel scrolling, and clipboard sync for text up to 1350 UTF-8 bytes (longer text is not synced automatically; explicit agent pushes cut it at a character boundary and report `truncated`).

---

## AI Agent & MCP Integration

Whenever `WarpKM.app`, `WarpKMWin.exe`, `warpkm-peer -mcp-http`, or `python3 mcp/warpkm_mcp.py --http` is running, your KVM mesh is immediately controllable by any AI agent over **Streamable HTTP MCP**, **stdio MCP**, or **REST + SSE**.

### 1-Step MCP Connection

**Option A — Embedded Streamable HTTP MCP (Recommended · Zero Dependencies):**
Works with Antigravity, Cursor, Claude Code, Codex, Windsurf, and OpenAI Agents:
```json
{
  "mcpServers": {
    "warpkm": {
      "url": "http://127.0.0.1:18433/mcp"
    }
  }
}
```
For **VS Code** (`.vscode/mcp.json`), use:
```json
{
  "servers": {
    "warpkm": {
      "type": "http",
      "url": "http://127.0.0.1:18433/mcp"
    }
  }
}
```

**Option B — Stdio MCP (Claude Desktop / Offline Fallback / Zero-Python Windows / Headless Go Peer):**
- **Cross-platform Python 3.11+ stdlib** (proxies live `:18433/mcp`, falls back to standalone `WKM1` UDP + config when GUI is closed):
  ```json
  { "mcpServers": { "warpkm": { "command": "python3", "args": ["/path/to/warpkm/mcp/warpkm_mcp.py"] } } }
  ```
- **Windows native (zero Python):**
  ```json
  { "mcpServers": { "warpkm": { "command": "C:\\path\\to\\WarpKMWin.exe", "args": ["--mcp"] } } }
  ```
- **Android Termux / Linux native Go peer (MCP only on Linux, see [Linux status](#linux-status)):**
  ```json
  { "mcpServers": { "warpkm": { "command": "/usr/local/bin/warpkm-peer", "args": ["-mcp-stdio"] } } }
  ```
- **CLI Config Generators:** Run `python3 mcp/warpkm_mcp.py --print-config [http|stdio|claude|cursor|antigravity|codex|vscode]`, `WarpKMWin.exe --mcp-config http`, `warpkm mcp-config http`, or `warpkm-peer -mcp-config http` (the GUI-subsystem `warpkm-win.exe` that `macos/build.sh --with-peers` links attaches to the console it was started from to print; in cmd the text can land after the next prompt, and `> file` redirection works too).

### MCP Tools, Resources & Prompts

| Tool | Read-Only | Controls |
|---|---|---|
| `warp_status` | Yes | Active target node, local role, active transport route, live RTT ms, packet stats, paused/locked state, safety flags |
| `warp_list_peers` | Yes | All configured peers, USB4/LAN/Tailscale routes, screen edges, portal geometry, reachability & RTT |
| `warp_switch_target` | No | Switch active keyboard/mouse target to `local` or any configured peer by name/ID |
| `warp_control` | No | `pause`, `resume`, `toggle_pause`, `lock_to_current`, `unlock_screen_edge`, `reconnect`, `start_android_peer` (macOS and Windows apps only; `warpkm-peer` and the Python server answer `unsupported_on_this_server`) |
| `warp_clipboard` | No | `get`, `push_to_peer`, `sync_all` UTF-8 clipboard transfer across mesh peers, both ways between the desktops (a peer accepts pushed text only during, or within 3 s after, a control session with the sender); `get` labels the text untrusted. Android is one-way, see below |
| `warp_peers_config` | No | `upsert_peer`, `remove_peer`, `set_routes`, `set_edge_layout` in `~/.config/warpkm/config.json` |
| `warp_preferences` | No | `get` (secrets redacted) or `set` role, transport, polling Hz, sensitivity, edge barrier ms, hotkeys; guardrail flags can only be turned off here, never on |
| `warp_probe_routes` | No (sends UDP) | Live `WKM1 MsgPing`/`MsgPong` UDP latency probe across USB4, LAN, and Tailscale routes with optimal route ranking |
| `warp_send_input` | No *(Opt-In)* | Strictly gated by `agent_allow_input_injection: true` + `confirm: true` — emits synthetic `WKM1` key chords/text/mouse |
| `warp_diagnostics` | Yes | Checks UDP `:48890` socket bind, USB4 interface, Accessibility/UIPI/UHID readiness, portal overlaps, config validity. Paths under your home folder are shown as `~`; local interface addresses only with `include_network_interfaces=true` |

- **4 Live Resources (`resources/read`):** `warpkm://status`, `warpkm://peers`, `warpkm://topology`, `warpkm://config` *(secret tokens automatically redacted)*.
- **3 Built-In Prompts (`prompts/get`):** `optimize-kvm-routing`, `configure-three-node-desk`, `diagnose-kvm-latency`.

### What Your AI Agent Can Do (Example Prompts)

- **Diagnose KVM latency & rank multi-transport routes (Read):** *"Probe live `WKM1` UDP latency across USB4, LAN, and Tailscale to every peer and check if my USB4 bridge or Accessibility/UIPI hooks have any issues."* → calls `warp_probe_routes(peer="all", samples=3)` and `warp_diagnostics`.
- **Switch active target or lock screen edges (Write):** *"Lock my cursor to my current monitor while I play a fullscreen game"* or *"Switch keyboard and mouse focus to `studio-mac` and bootstrap the Android `/dev/uhid` peer."* → calls `warp_control(action="lock_to_current")`, `warp_switch_target`, or `warp_control(action="start_android_peer")` (served by WarpKM.app or WarpKMWin, which bootstrap the Android peer over ADB).
- **Sync UTF-8 clipboard across all 3 nodes (Read + Write):** *"Push this command snippet from my clipboard to both my Mac and Android phone."* → calls `warp_clipboard(action="sync_all")`.
- **Configure 3-node desk topology & edge portals (Write):** *"Add my new phone LAN/Tailscale routes and align its portal along the bottom-right edge of my primary display with a 120 ms edge barrier."* → calls `warp_peers_config` and `warp_preferences`.
- **Zero-hijack synthetic input gate (Guardrail):** *"Type or send a hotkey to a remote peer."* → `warp_send_input` is blocked by default (`agent_allow_input_injection: false`) and requires BOTH explicit config opt-in AND `confirm: true` on every call.

> **Android clipboard is one-way and needs a third-party app.** The Android peer cannot read the phone's clipboard, so nothing is ever synced from the phone to the desktops. Desktop-to-phone works only with `AndroidClipboardBridge: true` in `config.json` and the third-party Droidrun Portal app (`com.droidrun.portal`) installed on the phone, which then receives every synced item; see [docs/config.md](docs/config.md). `warp_diagnostics` on the Go peer reports this under `clipboard`.

### Local REST API v1, OpenAPI 3.1 & Real-Time SSE

All capabilities are also exposed over HTTP on `http://127.0.0.1:18433` (configurable via `WARPKM_MCP_PORT`):
- **Discovery & Live Stream (`GET`):** `/.well-known/agent.json`, `/openapi.json`, `/api/v1/status`, `/api/v1/peers`, `/api/v1/topology`, `/api/v1/config`, `/api/v1/diagnostics`, `/api/v1/events` (`text/event-stream` SSE).
- **Control (`POST`):** `/api/v1/switch`, `/api/v1/control`, `/api/v1/clipboard`, `/api/v1/peers`, `/api/v1/preferences`, `/api/v1/probe`, `/api/v1/input`, `/api/v1/tool/<tool_name>`.

```bash
# Inspect unified KVM status
curl -s http://127.0.0.1:18433/api/v1/status

# Lock cursor to current monitor (block accidental edge crossings)
curl -s -X POST http://127.0.0.1:18433/api/v1/control \
  -H "Content-Type: application/json" \
  -d '{"action":"lock_to_current"}'

# Probe live WKM1 UDP latency across USB4, LAN, and Tailscale routes
curl -s -X POST http://127.0.0.1:18433/api/v1/probe \
  -H "Content-Type: application/json" \
  -d '{"peer":"all","samples":3}'

# Subscribe to real-time KVM state events (SSE)
curl -N http://127.0.0.1:18433/api/v1/events
```

See [mcp/README.md](mcp/README.md) for full client configs, Bearer token auth, and self-test instructions (`python3 mcp/warpkm_mcp.py --self-test`).

---

<!-- sovereign-studio:arch:start -->
## Architecture & Signal Flow

<p align="center">
  <img src="docs/assets/architecture.png" alt="WarpKM Architecture & Signal Flow" width="100%" />
</p>
<!-- sovereign-studio:arch:end -->

---

## Repository Layout

```text
warpkm/
├── macos/
│   ├── Sources/
│   │   ├── WarpKM/           # Native SwiftUI/AppKit macOS menu bar app + embedded MCP (:18433)
│   │   └── WarpKMCLI/        # Local Unix socket CLI (~/.local/bin/warpkm)
│   ├── Tests/WarpKMTests/    # XCTest unit tests (`swift test`)
│   ├── Package.swift         # SwiftPM manifest for `swift build` / `swift test` / IDE indexing
│   ├── Info.plist            # Bundle ID: dev.warpkm.app
│   ├── build.sh              # `build` (dist/ only) or `install` WarpKM.app + CLI; `--with-peers` adds the Go peers
│   └── launchagents/         # dev.warpkm.app.plist LaunchAgent template
├── windows/
│   ├── WarpKMWin/            # Native .NET 10 WPF Fluent 2 KVM host/client + embedded MCP (:18433) & --mcp stdio
│   ├── WarpKMWin.Tests/      # xUnit: WKM1 spec vectors, edge portals, HID table vs Go, config.json round trips
│   ├── scripts/              # warpkm-usb4-autoip.ps1 (configurable USB4/TB4 P2P auto-IP)
│   ├── WarpKM.sln            # Solution for `dotnet build` / `dotnet test` (app + tests)
│   └── build.ps1             # Single-command publish & optional \WarpKM-Peer tray restart
├── peer/                     # Zero-dependency Go peer agent (Android UHID / headless Windows; Linux build-only)
│   ├── android_uhid.go       # Android /dev/uhid virtual HID keyboard+mouse daemon
│   ├── main.go               # Multi-host UDP peer loop & -mcp-http / -mcp-stdio flags
│   ├── mcp_server.go         # Embedded Go Streamable HTTP + stdio MCP, REST v1, OpenAPI 3.1, SSE
│   ├── mcp_server_test.go    # Go MCP/guardrail/UDP probe unit tests
│   ├── platform.go           # Platform interface (screen, injection, clipboard, host capture)
│   ├── platform_test.go      # fakePlatform recorder + handlePacket state-machine tests
│   ├── protocol.go           # 26-byte WKM1 binary codec
│   ├── protocol_test.go      # Wire protocol unit tests
│   ├── win32_windows.go      # Headless Win32 peer fallback
│   ├── stub_other.go         # Linux/other: no-op injection stub (refuses ENTER)
│   └── go.mod
├── mcp/
│   ├── warpkm_mcp.py         # Universal zero-dependency Python 3.11+ stdio & --http MCP server
│   ├── tests/                # stdlib unittest: WKM1 vectors, config.json rules, stdio proxy & fallback
│   └── README.md             # Client setup, tool schemas, REST/SSE & guardrails
├── skills/
│   └── warpkm/SKILL.md       # Portable cross-agent skill definition
├── shared_icons/             # Cross-OS tray icons + SharedSymbolAssets.cs
├── config/
│   ├── config.example.json   # Example ~/.config/warpkm/config.json (RFC 5737/6598 addresses)
│   └── schema.json           # JSON Schema for config.json (rules in docs/config.md)
├── tools/
│   └── dev.py                # One-command check / test / build (`python3 tools/dev.py all`), also what CI runs
├── .github/workflows/ci.yml  # Automated Go (vet + tests), .NET 10, macOS Swift build/tests, Python self-test & PII hygiene CI
├── llms.txt                  # Machine-readable AI discovery index
├── AGENTS.md                 # Developer / coding-agent quick context
├── SECURITY.md               # Security model & vulnerability reporting
├── CONTRIBUTING.md           # Contribution guide
└── LICENSE                   # MIT License
```

---

## Quick Start

### 1. Prerequisites

| Platform | Required | Optional |
|---|---|---|
| **macOS** | macOS 14+ (Apple Silicon), Xcode Command Line Tools (`swiftc`), Go 1.26+ (only for `--with-peers`) | `adb` (Android UHID daemon bootstrap), USB4/TB4 cable |
| **Windows 11** | Windows 11 (x64), [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) to run (not needed for a `build.ps1 -SelfContained` build), .NET 10 SDK to build | Android Platform-Tools (`adb`), USB4/TB4 cable |
| **Android** (Linux: build-only) | Go 1.26+ (to cross-compile `warpkm-android`, or the experimental `warpkm-linux`) | `/dev/uhid` access on Android (via ADB shell) |
| **Python MCP Bridge** | Python 3.11+ (stdlib only — zero `pip install`). On macOS the Xcode Command Line Tools `python3` is 3.9: install a current one from python.org or Homebrew | — |

These are the oldest versions CI builds and tests; all were still receiving security fixes when the floor was last raised (.NET 10 LTS, Go 1.26, Python 3.11). Older toolchains may work but are unsupported.

### 2. Build & Run

Contributors: `python3 tools/dev.py all` runs every check, test and build that CI runs, without installing anything (see [CONTRIBUTING.md](CONTRIBUTING.md)).

#### Windows 11 (`WarpKMWin`)
```powershell
git clone https://github.com/mischa-thisness/warpkm.git
cd warpkm\windows
.\build.ps1
.\WarpKMWin\publish\WarpKMWin.exe --tray
```
`build.ps1` makes a framework-dependent single file that runs on the .NET 10 Desktop Runtime (LTS, patched through Windows Update / Microsoft Update). `.\build.ps1 -SelfContained` bundles the runtime instead, so the target PC needs no .NET install; rebuild it after each .NET servicing release to pick up runtime security fixes.

**Elevation.** WarpKMWin works without administrator rights, except that Windows (UIPI) blocks its input injection into elevated windows. To run it elevated, install it where only administrators can write, from an elevated PowerShell:
```powershell
New-Item -ItemType Directory -Force "$env:ProgramFiles\WarpKM" | Out-Null
Copy-Item .\WarpKMWin\publish\* "$env:ProgramFiles\WarpKM" -Recurse -Force
& "$env:ProgramFiles\WarpKM\WarpKMWin.exe" --tray
```
An elevated WarpKMWin started from a user-writable folder (such as `publish\` in your clone) logs and reports a `warp_diagnostics` issue, because any program you run could replace the files there and inherit administrator rights. *Start at login* registers the `WarpKM-Peer` task to run elevated only when WarpKMWin is elevated and installed under `%ProgramFiles%`; otherwise the task runs with your normal rights. A task registered elevated by an older version is re-registered without elevation the next time it starts WarpKMWin elevated from a user-writable folder; re-enable *Start at login* after installing to `%ProgramFiles%` to get an elevated task again. An elevated WarpKMWin also runs `adb.exe` only from under `%ProgramFiles%` (for example `winget install Google.PlatformTools --scope machine` from an elevated shell); a non-elevated one also finds the per-user WinGet and Android SDK copies and `adb.exe` on `PATH`. It never runs an `adb.cmd`/`.bat` wrapper.

*(Allow `UDP 48890` inbound in Windows Defender Firewall for peer heartbeats and input handoff, limited to your peers' addresses.)*

**USB4 / Thunderbolt direct cable (optional).** From an elevated PowerShell, `windows\scripts\warpkm-usb4-autoip.ps1` gives the inbox *USB4(TM) P2P Network Adapter* or *Thunderbolt(TM) Networking* adapter the static address `10.99.99.2/30` (`-LocalIp`, `-PrefixLength`) and adds one firewall rule, `WarpKM-USB4-P2P-UDP-48890`, that allows inbound `UDP 48890` only on that adapter and only from its `/30`. It configures a single adapter (pass `-InterfaceAlias` to choose one), never touches dock Ethernet NICs, and does not change any connection's network category. `-Remove` deletes the address and rule and restores the adapter's earlier DHCP setting; `-SkipFirewallRule` leaves the firewall alone. Failures are logged as failures to `%ProgramData%\WarpKM\usb4-autoip.log` (readable by administrators only) and the script exits 1. Earlier versions also switched the adapter to the *Private* profile; if you relied on that, run the script once more to get the scoped rule, and switch the adapter back to *Public* in Settings if you want.

#### macOS (`WarpKM.app`) + Cross-Compiled Go Peers
```bash
git clone https://github.com/mischa-thisness/warpkm.git
cd warpkm/macos
./build.sh install --with-peers   # WarpKM.app -> /Applications, CLI -> ~/.local/bin/warpkm, Go peers -> dist/, warpkm-android -> ~/.warpkm/
open /Applications/WarpKM.app
```
`build.sh` has two commands. Neither needs Go unless you pass `--with-peers`:

| Command | What it does |
| --- | --- |
| `./build.sh` (same as `./build.sh build`) | Compiles the app and CLI and assembles a signed `dist/WarpKM.app`. Touches nothing outside `dist/`, so it is safe as a compile check. |
| `./build.sh install` | Runs `build`, then replaces `/Applications/WarpKM.app` and copies the CLI to `~/.local/bin/warpkm`. |
| `--with-peers` | Also cross-compiles the Windows, Linux and Android UHID Go peers into `dist/` (requires Go). With `install`, also copies `warpkm-android` to `~/.warpkm/warpkm-android` (`WARPKM_ANDROID_DEST`), where *Start Pixel UHID Peer* looks for it. |
| `--force` | Rebuilds everything. Without it, binaries newer than their sources and the cached `AppIcon.icns` are reused, and the independent steps run in parallel. |

For day-to-day development, `cd macos && swift build` and `swift test` use `macos/Package.swift` and never install anything; opening `macos/` in Xcode gives indexing and a test target.

> **macOS Accessibility TCC Note:** By default the bundle is signed ad hoc, so every rebuild changes its CDHash and each `./build.sh install` requires re-enabling `WarpKM.app` in **System Settings → Privacy & Security → Accessibility**. Until it is re-enabled the Mac tells its peers it is not accepting control, so the pointer stays on the other machine instead of crossing onto a Mac that cannot inject input. To keep the grant across rebuilds, sign with a stable identity:
> 1. Open **Keychain Access → Certificate Assistant → Create a Certificate…**, name it e.g. `WarpKM Dev`, Identity Type **Self-Signed Root**, Certificate Type **Code Signing**.
> 2. Build with it: `SIGN_ID="WarpKM Dev" ./build.sh install` (grant Accessibility once more after the first install with the new identity).
>
> The app is always signed with the hardened runtime and the deliberately empty [`macos/WarpKM.entitlements`](macos/WarpKM.entitlements) (no `disable-library-validation` or `allow-dyld-environment-variables`), so other processes cannot inject a dylib into the process that holds the Accessibility grant. To ship builds to other Macs, sign with a Developer ID certificate and notarize: store App Store Connect credentials once with `xcrun notarytool store-credentials warpkm-notary`, then run `SIGN_ID="Developer ID Application: <your name> (<TEAMID>)" NOTARY_PROFILE=warpkm-notary ./build.sh`; the signature gets a secure timestamp and the notarization ticket is stapled to `dist/WarpKM.app`.
>
> Run `./build.sh --help` for all options (`WARPKM_BUILD_DIR`, `WARPKM_INSTALL_DIR`, `WARPKM_CLI_DEST`).

#### Headless Go Peer (Windows / Android; Linux build-only) with Embedded MCP
```bash
cd peer
go build -o warpkm-peer .
./warpkm-peer -listen :48890 -peers "usb4:10.99.99.1:48890,lan:192.168.1.20:48890,ts:100.64.0.20:48890" -mcp-http 127.0.0.1:18433
```
The role is fixed at start (`-role client|host`, `-edge`). A peer's `ROLE_SYNC` can switch it only when the daemon is started with `-allow-remote-role` and a `PairingSecret` is set, because host mode installs global input hooks. On Windows, `Ctrl+Alt+Win+Esc` ends host capture locally at any time. Host mode only starts capturing toward a configured peer that was heard within the last 2 s and accepts control, sends `ENTER` three times, and gives input back to Windows (with `RELEASE_ALL` to the peer) when the `ENTER` is refused or not acknowledged within 300 ms, or when the peer has been silent for 2.5 s.

**One WKM1 listener per machine.** Every component holds `UDP 48890` and its MCP port exclusively (no `SO_REUSEADDR`/`SO_REUSEPORT` sharing; `SO_EXCLUSIVEADDRUSE` on Windows), so a second WarpKM program on the same machine gets a bind error instead of silently receiving part of the traffic. Do not run `warpkm-peer` next to `WarpKMWin` or `WarpKM.app` with the same ports: `warpkm-peer` exits with `listen udp ... address already in use`, WarpKMWin keeps running without UDP and shows a tray warning, WarpKM.app shows a banner in the menu-bar popover, and both set their status to `NO UDP` and report the reason in `warp_diagnostics`.

#### Linux status

Linux is **not a supported KVM target yet**. `warpkm-linux` (and `warpkm-peer` built on Linux or macOS) compiles from `peer/stub_other.go`, whose input injection, cursor, screen size, clipboard and host capture are all placeholders: nothing would reach the Linux desktop. So that input never disappears into it, this build refuses every `ENTER` and advertises in its `HELLO` that it does not accept control; the desktop apps and the Go host keep the pointer on their side. The UDP heartbeat, probing and the embedded MCP/REST server work, which is useful for testing. A real evdev/uinput backend is planned.

Without cloning: `go install github.com/mischa-thisness/warpkm/peer@latest` builds the same program into `$(go env GOPATH)/bin`, where Go names the binary `peer` after the module's last path element.

---

## Configuration (`~/.config/warpkm/config.json`)

All components (`WarpKMWin`, `WarpKM.app`, `warpkm-peer`, and `mcp/warpkm_mcp.py`) share one file, `~/.config/warpkm/config.json` (with automatic fallback to legacy `~/.warpkm/config.json` or explicit `WARPKM_CONFIG_PATH`). Its keys are defined in [config/schema.json](config/schema.json); [docs/config.md](docs/config.md) describes how the components share it (unknown keys are kept, a file with a JSON error is never overwritten, `config.json.bak` holds the previous version). Copy [config/config.example.json](config/config.example.json) to `~/.config/warpkm/config.json` and substitute your own LAN/Tailscale IPs:

```json
{
  "config_version": 1,
  "LocalName": "desk-pc",
  "PrimaryPeerName": "studio-mac",
  "PixelPeerName": "phone-peer",
  "Usb4PeerIp": "10.99.99.1",
  "LanPeerIp": "192.168.1.20",
  "TailscalePeerIp": "100.64.0.20",
  "PixelLanIp": "192.168.1.30",
  "PixelTailscaleIp": "100.64.0.30",
  "PairingSecret": "<64 hex characters, identical on every peer>",
  "agent_mcp_enabled": true,
  "agent_mcp_port": 18433,
  "agent_remote_token": "",
  "agent_allow_input_injection": false
}
```

`PairingSecret` encrypts and authenticates every `WKM1` packet between your machines, so keystrokes and clipboard text are not readable on the network. Generate one with `python3 mcp/warpkm_mcp.py --generate-pairing-secret` and put the same value in `config.json` on every peer; the apps push it to the Android daemon themselves. Packets from addresses that are not configured peers are always dropped. See [SECURITY.md](SECURITY.md#security-model--built-in-guardrails).

To let the desktop apps deploy the Android peer over adb, also set `AndroidSerial` (the phone's serial from `adb devices`) and `AndroidBinarySha256` (the SHA-256 of your `warpkm-android` build, printed by `macos/build.sh --with-peers`). The apps deploy only to that device, push and start only a binary with that hash, and never open a legacy unencrypted `adb tcpip` (`:5555`) connection; use USB or paired wireless debugging. See [docs/config.md](docs/config.md#android-peer-bootstrap-androidserial-androidbinarysha256).

### Environment Variables
- `WARPKM_CONFIG_PATH`: Override config file path (used for custom installs and isolated tests).
- `WARPKM_LOG_PATH`: Override the `WarpKMWin` log file (default `~/.warpkm/warpkm-win.log`; the .NET tests point it at a temporary folder).
- `WARPKM_MCP_PORT`: Override embedded HTTP MCP/REST/SSE port (default `18433`).
- `WARPKM_MCP_TOKEN`: Optional Bearer token (overrides `agent_remote_token`). Once set, every caller of the MCP/REST API, loopback included, must send it; it is also what allows a remote LAN/Tailscale bind.
- `WARPKM_MCP_HOST`: Optional bind address (a non-loopback bind is refused unless the Bearer token is at least 32 characters; the API is plain HTTP, so prefer a Tailscale address or an SSH tunnel).
- `WARPKM_URL`: Target HTTP MCP base URL for stdio proxies (default `http://127.0.0.1:18433`).
- `WARPKM_TOKEN_HOSTS`: Comma-separated non-loopback hosts the stdio proxies may send the token to; a `WARPKM_URL` on any other host gets no token.
- `WARPKM_PEERS`: Default comma-separated peer list for `warpkm-peer` if `-peers` is omitted. `warpkm-peer` only accepts `WKM1` from these addresses.
- `WARPKM_PAIRING_SECRET`: `PairingSecret` for `warpkm-peer` when it is not in `config.json` (`-pairing-secret-file <path>` takes precedence over both).
- `WARPKM_ALLOW_LOCAL_PEERS`: Development only. `1` lets the apps and `warpkm-peer` accept `WKM1` from their own machine (loopback or a local address), which is otherwise always dropped because any local process could send it.

---

## Security Model

- **Zero Cloud:** All `WKM1` UDP `:48890` input packets and `:18433` MCP/REST/SSE control traffic stay strictly on your local network, USB4 P2P cable, or private Tailscale mesh.
- **Authenticated Peers:** `WKM1` is accepted only from the configured peer addresses and, once a `PairingSecret` is set on every machine, only with a valid HMAC-SHA256 tag, a fresh sender clock and an unseen sequence number. With the secret the payload (keystrokes, mouse events, clipboard text) is also encrypted; without it everything travels in cleartext.
- **Loopback-Only Default & Browser CSRF Defense:** The embedded HTTP server binds to `127.0.0.1:18433` by default, rejects any request carrying a browser `Origin:` header (`403 browser_origin_forbidden`), without a token rejects any `Host` other than a loopback address or `localhost` (`403 host_not_allowed`, against DNS rebinding), and sets `Cache-Control: no-store`.
- **Token Auth & Secret Redaction:** Without `agent_remote_token` / `WARPKM_MCP_TOKEN`, loopback callers need no token, so every local process and every user account on the machine can use the API (read the clipboard, change peer IPs, switch targets). With a token, every caller, loopback included, must send `Authorization: Bearer <token>`, compared in constant time; a remote bind needs a token of 32+ characters and is plain HTTP. `warpkm://config`, `GET /api/v1/config`, and `warp_preferences(action="get")` automatically redact tokens.
- **Input Injection Gate & Kill Switch:** `warp_send_input` is disabled by default (`agent_allow_input_injection: false`) and requires both that flag and `confirm: true` per call. The flag can only be turned on by editing `config.json`; the API refuses it (`file_only_setting`). Setting `agent_mcp_enabled: false` immediately returns `503` on all MCP/REST endpoints.
- **Panic Release:** `Ctrl + Opt + Cmd + Esc` (macOS) / `Ctrl + Alt + Win + Esc` (Windows) ends capture while this machine is the controlling host, a 2.5 s heartbeat timeout releases held keys and the cursor when a peer goes silent, and the tray/menu-bar "Panic Release Cursor" item works at any time.
- **`UDP 48890` is unauthenticated without a `PairingSecret`:** only the source address is checked, and nothing is encrypted. Set a `PairingSecret` and allow `UDP 48890` only from your peers' addresses.

See [SECURITY.md](SECURITY.md) for the complete threat model and disclosure process.

---

## AI Authorship & Provenance

This project — including its native platform implementations, embedded & stdio MCP/REST/OpenAPI/SSE server, CLI tooling, test suites, CI workflows, and documentation — was generated and built by **Gemini 4 Neon (Extra High / XHigh reasoning effort)** in **Google Antigravity**, under the direction, testing, and architectural review of Mischa.

---

## Documentation

- [mcp/README.md](mcp/README.md) — Streamable HTTP & stdio MCP setup, 10 tools, 4 resources, 3 prompts, REST/SSE, and guardrails.
- [llms.txt](llms.txt) — Concise machine-readable index for LLMs and autonomous coding agents.
- [AGENTS.md](AGENTS.md) — Quick architecture & codebase orientation for coding agents.
- [skills/warpkm/SKILL.md](skills/warpkm/SKILL.md) — Drop-in portable AI agent skill.
- [config/config.example.json](config/config.example.json) — Shared `~/.config/warpkm/config.json` example.
- [config/schema.json](config/schema.json) and [docs/config.md](docs/config.md) — Config schema and the rules every component follows when it writes the file.
- [spec/wkm1.md](spec/wkm1.md) and [spec/mcp.md](spec/mcp.md) — The `WKM1` wire protocol and the MCP/REST API, with shared test vectors and conformance fixtures every implementation runs.
- [SECURITY.md](SECURITY.md) — Security posture and vulnerability reporting.
- [CONTRIBUTING.md](CONTRIBUTING.md) — Development workflow and test checklist.
- [LICENSE](LICENSE) — MIT License.
