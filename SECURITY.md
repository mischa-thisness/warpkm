# Security Policy

## Security Model & Built-In Guardrails

WarpKM operates directly over **point-to-point USB4, LAN, and private Tailscale links** with strict peer allowlisting:

1. **Loopback-Only MCP & REST Default:**
   - The embedded Streamable HTTP MCP, REST API v1, OpenAPI 3.1, Agent Manifest, and SSE server (`WarpKM.app`, `WarpKMWin.exe`, `warpkm-peer`, and `mcp/warpkm_mcp.py`) binds strictly to `127.0.0.1:18433` by default.
   - Binding to a non-loopback interface via `WARPKM_MCP_HOST` is refused unless a strong Bearer token (`agent_remote_token` or `WARPKM_MCP_TOKEN`) is configured.
2. **Browser CSRF & DNS-Rebinding Protection:**
   - All HTTP endpoints reject any request containing a browser `Origin:` header with `403 Forbidden` (`browser_origin_forbidden`).
   - All JSON responses include `Cache-Control: no-store`.
3. **Constant-Time Authentication & Secret Redaction:**
   - Remote agent authentication uses constant-time comparison (`Authorization: Bearer <token>` or `X-WarpKM-Token`).
   - Configuration read endpoints (`warpkm://config`, `GET /api/v1/config`, `warp_preferences(action="get")`) automatically redact `agent_remote_token` and any `*token*`/`*secret*`/`*password*` keys.
4. **Zero-Hijack Synthetic Input Gate & Master Kill Switch:**
   - `warp_send_input` is disabled by default (`"agent_allow_input_injection": false`) and requires BOTH explicit opt-in configuration AND `"confirm": true` on every invocation.
   - Setting `"agent_mcp_enabled": false` immediately disables `/mcp`, `/api/v1/*`, and `/api/v1/events` (`503 Service Unavailable`).
5. **UDP `WKM1` Transport & Peer Allowlists:**
   - `UDP :48890` carries unencrypted low-latency HID packets for sub-millisecond performance and enforces configured-peer source-IP allowlisting. Use it strictly over trusted networks: direct USB4/Thunderbolt 4 point-to-point cables, trusted private home LANs, or encrypted WireGuard/Tailscale tunnels.
   - Always configure host firewalls to allow `UDP 48890` and `TCP 48891` only on Private/Tailscale profiles — never expose `UDP 48890`, `TCP 48891`, or `TCP 18433` to untrusted public Wi-Fi or the public internet.
6. **Authenticated `WKC1` Clipboard Sync (`TCP :48891`):**
   - Cross-OS clipboard frames enforce configured-peer source-IP allowlists and, when a shared clipboard secret is configured, verify constant-time HMAC-SHA256 signatures alongside a `±60 s` timestamp freshness window to block replay attacks.

## Reporting a Vulnerability

Please do **not** open a public GitHub issue for security vulnerabilities. Report vulnerabilities privately via [GitHub Security Advisories](https://github.com/mischa-thisness/warpkm/security/advisories/new) with reproduction steps and affected component(s). We aim to acknowledge reports within 72 hours.
