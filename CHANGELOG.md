# Changelog

All notable changes to **WarpKM** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **macOS USB4 / Thunderbolt 4 Auto-IP & Route Guard (`macos/scripts/warpkm-usb4-autoip.sh`, `macos/launchdaemons/dev.warpkm.usb4-autoip.plist`):** Symmetric macOS companion to Windows' `warpkm-usb4-autoip.ps1`. Ensures the macOS `Thunderbolt Bridge` network service stays enabled at static `10.99.99.1/30` (no router), applies `mtu 9000` and `net.inet.tcp.tso=0` to avoid asymmetric `bridge0` TX stalls, guards the `10.99.99.0/30` route against VPN/Tailscale exit-node hijacks, clears stale static host routes, and supports `--status`, `--install`, and `--uninstall`.

### Fixed
- **Automatic USB4 / TB4 Hot-Plug Detection, Self-Heal & Bridge Diagnostics (Windows + macOS):**
  - **Windows (`windows/scripts/warpkm-usb4-autoip.ps1`, `WarpConfig.cs`, `UdpEngine.cs`, `WarpViewModel.cs`, `WarpKMAgentServer.cs`):** Prefers active `Up` USB4/TB4 P2P adapters, clears stale duplicate `/30` bindings from inactive/ghosted USB4 adapters after switching physical ports, retries Private network profile assignment, flushes incomplete peer ARP entries, cuts USB4 interface poll lag from `15 s` to `3 s` with coalesced multi-wave `NetworkChange` reprobes (`300 ms` / `1.5 s` / `3.5 s`), and auto-provisions missing `/30` IPv4 when running elevated.
  - **macOS (`UDPEngine.swift`, `AppModel.swift`, `MenuBarUI.swift`, `WarpKMAgentServer.swift`, `ClipboardSyncService.swift`, `macos/build.sh`):** Detects active `bridge0` L2 media via `SIOCGIFMEDIA` (`IFM_ACTIVE`) even when `Thunderbolt Bridge` is disabled in macOS Network Settings and surfaces actionable diagnostics in the menu bar UI and `/api/v1/diagnostics`; adds `isFresh` (`< 2.0 s`) fast failover parity in `Auto` mode and multi-wave `NWPathMonitor` reprobes; prioritizes `~/.config/warpkm/config.json` over stale `UserDefaults` on launch; enforces `±60 s` replay window + peer-IP allowlist and defers duplicate pasteboard watching if TCP `:48891` is owned by an external `warpkm_clipd.py` daemon; auto-detects installed `Apple Development:` codesigning identities in `macos/build.sh` to preserve macOS Accessibility TCC across rebuilds.
- **Live USB4 Bridge Status Freshness When UI Closed (`UdpEngine.cs`, `WarpViewModel.cs`, `AppModel.swift`, `WarpKMAgentServer.swift`):** Kept live USB4 peer reachability and bridge interface telemetry fresh in `/api/v1/status`, `/api/v1/diagnostics`, and CLI `status` even while the Windows tray flyout or macOS menu bar popover is closed.
- **Windows Downstream `WH_MOUSE_LL` Keepalive During Remote Control (`Win32InputController.cs`):** Emits a ~1 Hz absolute zero-movement synthetic mouse keepalive (`MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK` at the parked cursor coordinate) while actively forwarding physical input to a remote peer (stopping 1.5 s after input ceases so Windows idle/sleep timers remain exact). Passes straight through WarpKM's `LLMHF_INJECTED` guard to downstream hooks so background input watchdogs (such as dictation apps) never falsely detect hook silence, re-arm ahead of WarpKM, or hijack remote modifier keys.

### Changed
- **Unified `0.6.0` Runtime & Documentation Alignment:** Aligned runtime version strings (`WarpKMWin.csproj`, `WarpKMAgentServer.cs`, `macos/Info.plist`, `Protocol.swift`, `mcp/warpkm_mcp.py`, `peer/mcp_server.go`) and repository docs (`README.md`, `llms.txt`, `mcp/README.md`, `SECURITY.md`, `skills/warpkm/SKILL.md`, `AGENTS.md`) to `v0.6.0`, including `WKC1` security details and USB4/TB4 auto-IP diagnostics guidance.
- **OLED × Google Neon Visual Rebrand & Technical Copy Polish (`README.md`, `docs/assets/`, `llms.txt`, `SECURITY.md`, `mcp/README.md`, `skills/`):** Regenerated hero banner, GitHub social preview, luminous vector icon, architecture blueprint, and showcase frames in true `#000000` OLED Neon styling, and refined repo descriptions, badges, and docs to focus on concrete engineering specifications and technical differentiators.

## [v0.6.0] — 2026-12-04

### Highlights
- **CI & Repo Hygiene:** Upgraded CI to Node 24-compatible Actions (`@v7`/`@v6`) with concurrency/timeouts, normalized `.gitattributes`, and added Dependabot & Issue/PR templates.

### Security
- **WKC1 Replay Defense & Strict Peer Allowlists (`84e66ed`):** Enforced `±60 s` timestamp freshness checks alongside constant-time HMAC-SHA256 verification on `WKC1` TCP `:48891` clipboard frames, and enforced configured-peer source-IP allowlists on both `WKM1` UDP `:48890` and `WKC1` TCP `:48891`.

### Added
- **Cross-OS `WKC1` Clipboard Sync (`6215b4c`):** Added authenticated TCP `:48891` (`WKC1`) cross-OS clipboard synchronization across macOS, Windows, Android, and the Go peer daemon.

### Changed
- **Documentation & Sovereign Studio Visuals (`84e66ed`, `ca3030a`, `a2f0fcb`):** Updated `README.md` security model and Sovereign Studio visuals (hero banner, schematics, screenshots, and social preview).

## [v0.5.0] — 2026-11-29

### Added
- **Initial MIT Public Release (`6359153`, `236d952`, `0d138e6`):**
  - Ultra-low-latency 26-byte UDP (`WKM1` `:48890`) software KVM spanning macOS (`WarpKM.app`), Windows 11 (`WarpKMWin`), Android UHID, and Linux (`warpkm-peer`), with hardware panic release and 2.5 s peer heartbeat timeout.
  - Embedded Streamable HTTP MCP, REST API v1, OpenAPI 3.1, and SSE server (`127.0.0.1:18433`), zero-hijack `warp_send_input` gate (`agent_allow_input_injection: false` default + explicit `confirm: true`), portable AI agent skill (`skills/warpkm/SKILL.md`), `llms.txt`, `AGENTS.md`, `SECURITY.md`, and `CONTRIBUTING.md`.
