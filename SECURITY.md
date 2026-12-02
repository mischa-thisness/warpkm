# Security Policy

## Security Model & Built-In Guardrails

WarpKM is designed for **zero-cloud, local-network / point-to-point USB4 / private Tailscale mesh** operation:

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
5. **UDP `WKM1` Peer Authentication:**
   - Every implementation (`WarpKM.app`, `WarpKMWin.exe`, `warpkm-peer` including the Android daemon) drops `WKM1` datagrams whose source address is not one of the configured peer IPs (`Usb4PeerIp`, `LanPeerIp`, `TailscalePeerIp`, and `PixelLanIp`/`PixelTailscaleIp` while the Android peer is enabled; `-peers` for `warpkm-peer`). A Go peer with no peers configured accepts nothing. Which route a peer is reached on (USB4, LAN, Tailscale) and whether a sender is the Android peer are decided by the configured address it matched, never by the transport or OS bytes in its `HELLO`, so a spoofed `HELLO` cannot redirect where keystrokes and clipboard text are sent; `warpkm-peer` likewise sends host-mode input only to its configured endpoints.
   - Datagrams whose source is the receiving machine itself (`127.0.0.0/8` or one of its own interface addresses) are always dropped, even when that address is configured as a peer: otherwise any local process, including a sandboxed app or one without Accessibility, UIPI or Android input permissions, could drive input through WarpKM's privileges. The own-address list is refreshed when the network changes (every 30 s in `warpkm-peer`). For development on a single machine only, `WARPKM_ALLOW_LOCAL_PEERS=1` turns this check off.
   - `ROLE_SYNC` (a peer telling this machine which role and crossing edge to use) is applied only when a `PairingSecret` is set, only from the primary peer and only with valid role and edge values; the macOS and Windows apps then save the synced role like a local change. `warpkm-peer` ignores `ROLE_SYNC` unless it is also started with `-allow-remote-role`, because host mode installs global keyboard and mouse hooks; its Windows host capture can always be ended locally with `Ctrl+Alt+Win+Esc`.
   - Received clipboard text (`CLIPBOARD_TEXT`) replaces the local clipboard only when `ClipboardSync` is on (and, with it off, no implementation sends the local clipboard either; `warpkm-peer` re-reads the setting from `config.json` every 5 s), and in every implementation only from the peer this machine is controlling or being controlled by (or the peer that handed control back less than 3 s ago), and at most once every 200 ms; other clipboard datagrams are dropped. The Android daemon writes the clipboard from a single worker that keeps only the newest pending text. As a consequence, `warp_clipboard` `push_to_peer`/`sync_all` reach a peer only while a control session with it is active or has just ended.
   - **Set a `PairingSecret` on every machine.** It is a shared 32-byte key written as 64 hexadecimal characters, generated once with `python3 mcp/warpkm_mcp.py --generate-pairing-secret` (or `openssl rand -hex 32`) and copied into `~/.config/warpkm/config.json` on each peer. With it, every datagram carries the sender's clock and an HMAC-SHA256 tag (truncated to 16 bytes) over the whole datagram; receivers drop datagrams without a valid tag, with a clock more than 30 s away from their own, or whose (session, sequence) pair they have already accepted. Without it a host that spoofs a peer's source address on the same network can still inject input, so the source-address check alone is only a stopgap.
   - All peers must use the same mode: a peer with a `PairingSecret` ignores peers without one (and vice versa), and peers need clocks synchronised to within 30 s. `warpkm-peer` also reads the secret from `WARPKM_PAIRING_SECRET` or `-pairing-secret-file`; the macOS and Windows apps push it to the Android daemon as a `chmod 600` file. Restart `warpkm-peer` after changing it. A malformed secret disables `WKM1` traffic (it fails closed) and is reported in the log.
   - The secret is stored in `config.json` like `agent_remote_token` and is redacted by the configuration read endpoints. Keep that file readable only by your user.
   - The payload is authenticated, not encrypted: keystrokes and clipboard text are still readable on the network. Use `UDP :48890` over trusted links (direct USB4/Thunderbolt 4 cables, private home LANs, or WireGuard/Tailscale tunnels) and allow it only on Private/Tailscale firewall profiles — never expose `UDP 48890` or `TCP 18433` to untrusted public Wi-Fi or the public internet.

## Reporting a Vulnerability

Please do **not** open a public GitHub issue for security vulnerabilities. Report vulnerabilities privately via [GitHub Security Advisories](https://github.com/mischa-thisness/warpkm/security/advisories/new) with reproduction steps and affected component(s). We aim to acknowledge reports within 72 hours.
