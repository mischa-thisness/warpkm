# Changelog

All notable changes to **WarpKM** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Fixed
- **Windows Downstream `WH_MOUSE_LL` Keepalive During Remote Control (`Win32InputController.cs`):** Emits a ~1 Hz absolute zero-movement synthetic mouse keepalive (`MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK` at the parked cursor coordinate) while actively forwarding physical input to a remote peer (stopping 1.5 s after input ceases so Windows idle/sleep timers remain exact). Passes straight through WarpKM's `LLMHF_INJECTED` guard to downstream hooks so background input watchdogs (such as dictation apps) never falsely detect hook silence, re-arm ahead of WarpKM, or hijack remote modifier keys.

### Changed
- **OLED × Google Neon Visual Rebrand & Technical Copy Polish (`README.md`, `docs/assets/`, `llms.txt`, `SECURITY.md`, `mcp/README.md`, `skills/`):** Regenerated hero banner, GitHub social preview, luminous vector icon, architecture blueprint, and showcase frames in true `#000000` OLED Neon styling, and refined repo descriptions, badges, and docs to focus on concrete engineering specifications and technical differentiators.
- **Documentation Alignment (`2026-12-05`):** Updated `README.md` heading version to `v0.6.0` to match the latest release.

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
