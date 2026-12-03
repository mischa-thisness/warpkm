# MCP & AI Agent Integration (`warpkm` v0.5.0)

`warpkm` ships as a **first-class, AI-agent-native multi-peer KVM platform** with zero cloud dependencies. Across macOS (`WarpKM.app`), Windows 11 (`WarpKMWin.exe`), Android (`warpkm-peer`; Linux builds run MCP and probing only, with no input injection yet), and Python (`mcp/warpkm_mcp.py`), it exposes:

- **Embedded Streamable HTTP MCP:** `POST http://127.0.0.1:18433/mcp` (zero runtime dependencies; protocols `2024-11-05` through `2026-01-26`)
- **Universal Stdio MCP:**
  - Cross-platform Python 3.11+ stdlib: `python3 mcp/warpkm_mcp.py` (proxies `:18433/mcp` with full standalone `WKM1` UDP & config fallback)
  - Windows native (zero Python): `WarpKMWin.exe --mcp`
  - Go peer native (Linux / Android Termux / macOS / Windows): `warpkm-peer -mcp-stdio`
- **Local REST API v1 + OpenAPI 3.1:** `GET http://127.0.0.1:18433/openapi.json` & `/api/v1/*`
- **Live Server-Sent Events (SSE):** `GET http://127.0.0.1:18433/api/v1/events`
- **Agent Discovery Manifest:** `GET http://127.0.0.1:18433/.well-known/agent.json`

---

## 1-Step Client Setup

### Option A — Streamable HTTP MCP (Recommended: Zero Dependencies)
Works with **Antigravity, Cursor, Claude Code, Codex, Windsurf, OpenAI Agents SDK**:
```json
{
  "mcpServers": {
    "warpkm": {
      "url": "http://127.0.0.1:18433/mcp"
    }
  }
}
```
**VS Code (`.vscode/mcp.json`):**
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

### Option B — Stdio MCP (Claude Desktop / Headless / Offline Fallback)
Cross-platform Python 3.11+ stdlib (zero pip installs; on macOS the `python3` that ships with the Xcode Command Line Tools is 3.9, so point `command` at a python.org or Homebrew `python3`):
```json
{
  "mcpServers": {
    "warpkm": {
      "command": "python3",
      "args": ["/absolute/path/to/warpkm/mcp/warpkm_mcp.py"]
    }
  }
}
```
Windows native (zero Python required):
```json
{
  "mcpServers": {
    "warpkm": {
      "command": "C:\\path\\to\\WarpKMWin.exe",
      "args": ["--mcp"]
    }
  }
}
```
Headless Go peer (Android Termux, or Linux for MCP and probing only):
```json
{
  "mcpServers": {
    "warpkm": {
      "command": "/usr/local/bin/warpkm-peer",
      "args": ["-mcp-stdio"]
    }
  }
}
```

Generate snippets automatically with:
```bash
python3 mcp/warpkm_mcp.py --print-config [http|stdio|claude|cursor|antigravity|codex|vscode]
```

---

## MCP Capabilities

The normative API is [`spec/mcp.md`](../spec/mcp.md) with the tool contract in `spec/mcp-tools.json`. Check any running server with `python3 tools/mcp_conformance.py --server go|python|swift|csharp --base-url http://127.0.0.1:18433` (read-only by default).

### 10 Tools (with MCP Annotations & `structuredContent`)

| Tool | Read-Only | Destructive | What It Controls |
|---|---|---|---|
| `warp_status` | Yes | No | Active target node, local role, transport route (USB4/LAN/Tailscale), live RTT ms, packet stats, paused/locked state, safety flags |
| `warp_list_peers` | Yes | No | All configured peers, routes, screen edges, portal bounds, reachability & RTT |
| `warp_switch_target` | No | No | Switch active keyboard/mouse target to `local` or any configured peer by name/ID |
| `warp_control` | No | Yes | `pause`, `resume`, `toggle_pause`, `lock_to_current`, `unlock_screen_edge`, `reconnect`, `start_android_peer` (macOS and Windows apps only; `warpkm-peer` and this Python server answer `unsupported_on_this_server`) |
| `warp_clipboard` | No | No | `get`, `push_to_peer`, `sync_all` clipboard transfer across mesh peers (at most 1350 UTF-8 bytes, cut at a character boundary; pushes report `bytes_utf8`, `bytes_total` and `truncated`); `get` labels the text `content_trust: "untrusted"` (other apps and LAN peers can set it). Android is one-way: the phone's clipboard is never read, and text reaches it only with `AndroidClipboardBridge` and the third-party Droidrun Portal app (`warp_diagnostics` reports `clipboard.read`/`clipboard.write` on the Go peer) |
| `warp_peers_config` | No | Yes | `upsert_peer`, `remove_peer`, `set_routes`, `set_edge_layout` persisted to `~/.config/warpkm/config.json` |
| `warp_preferences` | No | Yes | `get` (secrets redacted) or `set` role, transport, polling Hz, sensitivity, barrier ms, hotkeys, scroll direction; the two safety flags can only be set to `false` here (`file_only_setting` otherwise) |
| `warp_probe_routes` | No (sends UDP probes) | No | Actively measures live `WKM1 MsgPing`/`MsgPong` UDP latency across USB4, LAN, and Tailscale routes and ranks optimal route |
| `warp_send_input` | No | **Yes (Opt-In)** | Strictly gated by `agent_allow_input_injection: true` (default `false`) AND `confirm: true` — emits synthetic `WKM1` key chords/text/mouse |
| `warp_diagnostics` | Yes | No | Checks UDP `:48890` bind, USB4 bridge, Accessibility/UIPI/UHID permissions, portal overlaps, and config health. Paths under your home folder are shown as `~`; local interface addresses only with `include_network_interfaces=true` |

### 4 Live Resources (`resources/read`)
- `warpkm://status` — Live unified KVM state JSON
- `warpkm://peers` — Configured peers, routes, reachability & RTT JSON
- `warpkm://topology` — Host display metrics & desk edge portal layout JSON
- `warpkm://config` — Current `~/.config/warpkm/config.json` *(secret tokens automatically redacted)*

### 3 Built-In Prompts (`prompts/get`)
- `optimize-kvm-routing` — Probe USB4, LAN, and Tailscale routes and tune transport & polling rate
- `configure-three-node-desk` — Configure non-overlapping physical edge portals for a 3-node desk
- `diagnose-kvm-latency` — Diagnose UDP bind, USB4 IP, jitter/loss, and OS permissions

---

## REST API v1 & Real-Time SSE

Base URL: `http://127.0.0.1:18433` (override via `WARPKM_MCP_PORT`).

- `GET /.well-known/agent.json` — Agent discovery manifest
- `GET /openapi.json` — OpenAPI 3.1.0 schema
- `GET /api/v1/status`, `/api/v1/peers`, `/api/v1/topology`, `/api/v1/config`, `/api/v1/diagnostics`
- `GET /api/v1/events` — Real-time SSE (`event: status` on connect and every target/control/config transition + 20s `: ping`)
- `POST /api/v1/switch`, `/api/v1/control`, `/api/v1/clipboard`, `/api/v1/peers`, `/api/v1/preferences`, `/api/v1/probe`, `/api/v1/input`, `/api/v1/tool/<tool_name>`

---

## Safety & Security Guardrails

- **Loopback-Only Default:** Binds `127.0.0.1:18433`. A non-loopback bind is refused unless `agent_remote_token` (or `WARPKM_MCP_TOKEN`) is at least 32 characters (`openssl rand -hex 32`). The API is plain HTTP, so the token crosses the network in clear: prefer a Tailscale address or an SSH tunnel. 10 wrong tokens from one address within 60 s answer `429 too_many_auth_failures` until the window ends. The stdio bridges send the token only to a loopback `WARPKM_URL` or a host listed in `WARPKM_TOKEN_HOSTS`.
- **Browser CSRF / DNS-Rebinding Block:** Any request carrying a browser `Origin:` header is immediately rejected (`403 browser_origin_forbidden`). Without a token, a request whose `Host` is not a loopback address or `localhost` is rejected too (`403 host_not_allowed`), so a rebinding page cannot read status or config with a same-origin GET. All JSON responses include `Cache-Control: no-store`.
- **Constant-Time Token Auth:** Once `agent_remote_token` (or `WARPKM_MCP_TOKEN`) is set, every request, including those from `127.0.0.1`, needs `Authorization: Bearer <token>` (or `X-WarpKM-Token`), compared in constant time (`403 token_required` / `403 invalid_token` otherwise). Setting a token is how you keep other accounts and processes on the same machine out of the API. The stdio bridges read the token from `config.json` and send it; an HTTP client config needs a header, for example `"headers": {"Authorization": "Bearer <your agent_remote_token>"}`. Without a token, loopback callers are served without one.
- **Master Kill Switch (`agent_mcp_enabled`):** Set `"agent_mcp_enabled": false` in `~/.config/warpkm/config.json` to immediately return `503 agent_mcp_disabled` on all MCP/REST/SSE endpoints.
- **Input Injection Gate:** `agent_allow_input_injection` defaults to `false`. Synthetic input via `warp_send_input` is rejected unless BOTH `agent_allow_input_injection: true` in `config.json` AND `"confirm": true` are provided. The flag can only be turned on by editing `config.json`; `warp_preferences` refuses it with `file_only_setting`.
- **Control Sessions (standalone mode):** Without the app, `warp_switch_target` reports success only after the peer acknowledged the ENTER (`enter_not_acknowledged` otherwise), and `warp_send_input` works only inside that session (`no_control_session` otherwise): one socket bound to UDP 48890, one session ID, rising sequence numbers, a HELLO each second until `warp_switch_target(target="local")` or `pause`. If a WarpKM engine already holds UDP 48890 on this machine the switch fails with `local_engine_running` instead of taking over its session. Details: `spec/mcp.md`.
- **Secret Redaction:** `warpkm://config`, `GET /api/v1/config`, and `warp_preferences(action="get")` automatically redact `agent_remote_token`.

## Self-Test Verification

Run the isolated zero-mutation end-to-end self-test (uses a temporary config directory and ephemeral loopback UDP/HTTP sockets):
```bash
python3 mcp/warpkm_mcp.py --self-test
```
