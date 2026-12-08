---
name: warpkm
description: Inspect and control WarpKM ultra-low-latency 26-byte UDP WKM1 multi-peer KVM across macOS, Windows 11, Linux, and Android (/dev/uhid) via embedded Streamable HTTP MCP (:18433/mcp), stdio MCP, REST v1, or SSE.
---

# WarpKM — Portable AI Agent Skill

Use this skill whenever the user wants to inspect active KVM state/RTT, switch keyboard & mouse focus between computers/phones, lock or pause screen-edge crossing, sync UTF-8 clipboards across peers, tune USB4/LAN/Tailscale routing, configure physical desk edge portals, or diagnose KVM latency.

## Preferred Control Ladder

1. **MCP First (Fastest & Richest):**
   - Connect via Streamable HTTP at `http://127.0.0.1:18433/mcp` (embedded in `WarpKM.app`, `WarpKMWin.exe`, `warpkm-peer -mcp-http`, or `python3 mcp/warpkm_mcp.py --http`), OR via stdio (`python3 mcp/warpkm_mcp.py`, `WarpKMWin.exe --mcp`, or `warpkm-peer -mcp-stdio`).
   - Call `warp_status` or `warp_list_peers` (or read `warpkm://status` / `warpkm://topology`) first when current KVM state is unknown.
2. **Local REST API / SSE (Non-MCP Agents):**
   - Inspect schema at `GET http://127.0.0.1:18433/openapi.json` and manifest at `GET http://127.0.0.1:18433/.well-known/agent.json`.
   - Read live state at `GET /api/v1/status`, subscribe to real-time transitions at `GET /api/v1/events`, or call `POST /api/v1/switch`, `/api/v1/control`, `/api/v1/clipboard`, `/api/v1/peers`, `/api/v1/preferences`, `/api/v1/probe`, or `/api/v1/tool/<name>`.
3. **Local CLI Fallback:**
   - macOS: `warpkm status` (`enable`, `pause`, `role`, `edge`, `transport`, `rate`, `barrier`, `sensitivity`, `jump`, `release`, `bench`, `compare`, `mcp-config`).
   - Windows: `WarpKMWin.exe --status` (`--enable`, `--pause`, `--role`, `--transport`, `--jump`, `--release`, `--bench`, `--compare`, `--mcp`, `--mcp-config`).

## High-Signal Tool Selection

- **Read unified status & packet telemetry:** `warp_status`
- **Inspect peers, routes, and edge portals:** `warp_list_peers`
- **Switch cursor & keyboard focus:** `warp_switch_target(target="local" | "<peer>")`
- **Prevent accidental edge crossings (gaming / full-screen focus):** `warp_control(action="lock_to_current")` and `warp_control(action="unlock_screen_edge")`
- **Sync clipboard text across desk:** `warp_clipboard(action="get" | "push_to_peer" | "sync_all")`
- **Benchmark & rank USB4 / LAN / Tailscale routes:** `warp_probe_routes(peer="all", samples=5)`
- **Configure peers, IPs, and non-overlapping desk portals:** `warp_peers_config`
- **Tune pointer scaling, barrier ms, polling rate, or safety flags:** `warp_preferences`
- **Troubleshoot socket, USB4/TB4 bridge, pinned-transport, Accessibility/UIPI/UHID, or portal conflicts:** `warp_diagnostics`
- **Automatic USB4 / TB4 direct link:** Keep `transport` set to `auto` (`USB4 → LAN → Tailscale`) on both hosts so hot-plugging a TB4/USB4 cable upgrades automatically without cutting LAN/Tailscale fallback. If `warp_diagnostics` reports a linked cable with a disabled macOS Thunderbolt Bridge or missing `/30` IP, use `sudo ./macos/scripts/warpkm-usb4-autoip.sh --install` (macOS) or `windows/scripts/warpkm-usb4-autoip.ps1` (Windows).

## Zero-Hijack Safety Guardrails

- **Never hijack live physical input silently:** `warp_send_input` is strictly disabled by default (`agent_allow_input_injection: false`). NEVER enable `agent_allow_input_injection` or pass `confirm: true` unless the user explicitly asks to send synthetic keyboard/mouse input to a peer.
- **No Cloud / No Secret Leakage:** Never print or transmit `agent_remote_token`; `warpkm://config` and `warp_preferences(action="get")` automatically redact it.
- **Emergency Cursor Recovery:** If the user reports a trapped cursor or stuck modifier key, immediately call `warp_switch_target(target="local")` or remind them of the hardware panic chord (`Ctrl+Opt+Cmd+Esc` on macOS / `Ctrl+Alt+Win+Esc` on Windows).
