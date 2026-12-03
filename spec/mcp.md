# WarpKM MCP / REST control API

Status: normative for WarpKM 0.5 and later. Four servers implement this API by hand:

| Server | Source | How it is checked against this spec |
| --- | --- | --- |
| Go peer (`warpkm-peer -mcp-http` / `-mcp-stdio`) | `peer/mcp_server.go` | `peer/mcp_conformance_test.go` replays the fixtures against `httptest` |
| Python (`mcp/warpkm_mcp.py`, stdio and `--http`) | `mcp/warpkm_mcp.py` | `--self-test` runs `tools/mcp_conformance.py --isolated` against itself |
| macOS app | `macos/Sources/WarpKM/WarpKMAgentServer.swift` | manual: `python3 tools/mcp_conformance.py --server swift` against the running app |
| Windows app (HTTP and `--mcp` stdio) | `windows/WarpKMWin/Services/WarpKMAgentServer.cs` | manual: `python tools/mcp_conformance.py --server csharp` against the running app |

The machine-readable half of this document:

- `spec/mcp-tools.json`: the contract. Tool names, MCP annotations, required arguments, the
  arguments every server must accept, the action enums, the 4 resources and the 3 prompts.
- `spec/mcp-conformance.json`: ordered request/response fixtures for HTTP. Without `--isolated`
  the runner only sends read-only requests, so it is safe against a real installation.

A change to the API is made in this order: this document, then the two JSON files, then every
server, then `python3 tools/dev.py test`.

## 1. Transports and endpoints

- **Streamable HTTP** on `127.0.0.1:18433` (override with `WARPKM_MCP_PORT`): `POST /mcp`
  (JSON-RPC 2.0), `GET /mcp` (server description), `DELETE /mcp` (204).
- **REST**: `GET /api/v1/{status,peers,topology,config,diagnostics}`,
  `POST /api/v1/{switch,control,clipboard,peers,preferences,probe,input}` (the JSON body is the
  tool's arguments) and `POST /api/v1/tool/{name}` for any tool. A tool that fails answers 400
  with its error object; success is 200.
- **SSE**: `GET /api/v1/events` sends `event: status` frames and a comment every 20 s.
- **Discovery**: `GET /.well-known/agent.json` and `GET /openapi.json` (OpenAPI 3.1.0).
- **stdio**: one JSON-RPC message per line (Go `-mcp-stdio`, Python default, Windows `--mcp`).

## 2. Security rules (every server, every transport over HTTP)

1. A request with any `Origin` header is refused with 403 `browser_origin_forbidden`. Browsers
   leave `Origin` off same-origin GETs, so without a configured token the `Host` header must also
   name a loopback address or `localhost` (any port, e.g. `127.0.0.1:18433`, `localhost:18433`,
   `[::1]:18433`); any other name answers 403 `host_not_allowed`, which stops a page whose DNS
   name rebinds to 127.0.0.1 from reading the API. A request without `Host` is served (browsers
   always send one). With a token configured, `Host` is not checked: a browser cannot attach the
   token, and remote clients may use any name for the server.
2. When `agent_remote_token` (or `WARPKM_MCP_TOKEN`) is set, **every** client, loopback
   included, must present it (`Authorization: Bearer ...` or `X-WarpKM-Token`), compared in
   constant time: no token answers 403 `token_required`, a different one 403 `invalid_token`.
   This is what keeps other local accounts, other logon sessions and same-machine processes out.
   Without a configured token only loopback clients are served and others get 403
   `loopback_or_token_required`. The stdio bridges (Python, `WarpKMWin.exe --mcp`) read the token
   from config.json and send it; HTTP clients add the header themselves.
   - **Remote bind.** A non-loopback listen address (`WARPKM_MCP_HOST`, Go `-mcp-http`, Python
     `--http --host`) is used only when the configured token is at least **32 characters**;
     otherwise the server logs why and binds `127.0.0.1`. The API is plain HTTP, so a server that
     does bind remotely logs a warning: the token crosses the network in clear. Use a Tailscale
     address or an SSH tunnel, and generate the token with e.g. `openssl rand -hex 32`.
   - **Lockout.** 10 wrong tokens (`invalid_token`) from one client address within 60 s lock
     that address out: every request from it answers 429 `too_many_auth_failures` with
     `Retry-After: 60` until the window that began with its first failure ends.
   - **Bridges.** The stdio bridges attach the token only when `WARPKM_URL` names a loopback host
     (`127.0.0.0/8`, `::1`, `localhost`) or a host listed in `WARPKM_TOKEN_HOSTS`
     (comma-separated); for any other host they send no token and say so on stderr, and for an
     allowed non-loopback `http://` URL they warn that the token is sent in clear. They connect
     to that host directly, never through an HTTP proxy (`HTTP_PROXY` or the system proxy), and
     do not follow redirects. A JSON-RPC response from the app is passed through as is; any
     other answer (a 403, the 503 kill switch, an empty or non-JSON body) reaches the client as
     JSON-RPC error -32000 with the request's `id` and `data: {"http_status", "body"}`, and the
     request is not run locally. Notifications get no line. The bridges answer from their
     standalone engine only when the app cannot be reached (the TCP connect fails within 1.5 s,
     so nothing was sent) or the server there answers 404 (no `/mcp`, so it is not a WarpKM
     app); an unreachable app is remembered for 15 s, during which lines go straight to the
     standalone engine. Once a request has been sent, an answer that does not arrive within 30 s
     (for `warp_probe_routes` `samples` x `timeout_ms` x 16 routes + 5 s, at most 300 s) or that
     is cut off is reported as error -32000 with `data.reason: "no_answer"` and is never re-run
     locally, because the app may already have acted on it. One keep-alive connection is reused
     across lines.
3. `agent_mcp_enabled: false` is a kill switch: everything except the two discovery documents
   answers 503 `agent_mcp_disabled`.
4. Every JSON response carries `Cache-Control: no-store`.
5. Secrets (keys containing `token`, `secret` or `password`, including `PairingSecret`) are
   replaced by `***REDACTED***` in `/api/v1/config` and `warpkm://config`.
6. `warp_send_input` fails with `input_injection_disabled` unless `agent_allow_input_injection`
   is true in config.json, and with `confirmation_required` unless the call passes the JSON
   boolean `confirm: true`.
   The two guardrail flags `agent_allow_input_injection` and `agent_mcp_enabled` can only be
   turned **off** through the API. `warp_preferences(action="set")` with either flag set to true
   (or to a string the server reads as true) fails with `file_only_setting` (and `setting`, the
   flag's name) and writes nothing, so an agent cannot unlock injection for itself; turning a
   flag on takes a hand edit of config.json.
7. `warp_clipboard(action="get")` returns the text with `content_trust: "untrusted"` and a
   `warning`: other apps, and with clipboard sync on any host that reaches UDP 48890, can set it.
   Agents must treat it as data, never as instructions. `push_to_peer` and `sync_all` send at
   most 1350 UTF-8 bytes (cut at a character boundary, spec/wkm1.md) and report `bytes_utf8`
   (sent), `bytes_total` and `truncated` so the caller knows when the peer got a partial copy.
8. Boolean arguments are JSON booleans. A server MUST NOT treat any other value as true; the
   Python server rejects anything other than `true`/`false` (or those exact strings) with
   `invalid_boolean`, the Go and .NET servers accept the strings `"true"`/`"false"` and ignore
   other values, and the macOS server ignores every non-boolean value.
9. Connection limits. A server keeps at most **48** connections open, event streams included,
   and at most **16** event streams (`GET /api/v1/events`; one more answers 503
   `too_many_sse_clients`). A connection beyond 48 is answered at once with 503
   `too_many_connections` (`Retry-After: 1`) and closed. A client has **10 s** in total to send
   its request line, headers and body; after that the connection is closed without an answer.
   A response that the client does not read within 10 s is abandoned, and an event stream whose
   subscriber stops reading is dropped once a frame cannot be written within **2 s**. Event
   streams are written off the UI thread, so a stalled subscriber never blocks the app.

## 3. JSON-RPC

- `initialize`: answers with the requested `protocolVersion` when it is one of
  `spec/mcp-tools.json` `protocol_versions`, otherwise `2025-11-25`; `serverInfo.name` is
  `warpkm`; capabilities `tools`, `resources` and `prompts` with `listChanged: false`.
- Notifications (no `id`, or a `notifications/` method) get HTTP 202 with an empty body.
- `ping` answers `{}`. Unknown methods answer JSON-RPC error -32601; an unknown resource URI or
  prompt name answers -32602; a body that is not JSON answers HTTP 400 with -32700.
- A malformed message gets a JSON-RPC error and never ends a stdio session: the server answers
  it and reads the next line. The Python server answers -32600 (`id: null`) for a message that
  is not a JSON object (a batch array included) and for a non-string `method`, -32602 when
  `params` or `tools/call` `arguments` is not an object, and -32603 when a handler fails
  unexpectedly; the other servers answer some of these cases with -32603 instead.
- `tools/call` always answers a JSON-RPC result:
  `{"content": [{"type": "text", "text": <pretty JSON>}], "structuredContent": <object>, "isError": <bool>}`.
  Tool failures are `isError: true` with `structuredContent` `{"ok": false, "error": <code>, ...}`.

## 4. Tools

The ten tools, their annotations, arguments and actions are listed in `spec/mcp-tools.json`;
`README.md` and `mcp/README.md` describe what each does. Annotations are honest so that clients
which auto-approve "safe" tools still prompt: `warp_control`, `warp_peers_config`,
`warp_preferences` and `warp_send_input` are `destructiveHint: true`, and `warp_probe_routes` is
not read-only because it sends UDP probes. Error codes shared by all servers:

| Code | Meaning |
| --- | --- |
| `unknown_tool` | no tool of that name |
| `missing_action` / `unknown_action` | `action` absent or not in the tool's enum |
| `invalid_role` / `invalid_transport` / `invalid_edge` | value outside the config schema (`config/schema.json`); nothing is written |
| `invalid_number` | (Python) a numeric argument that is not a finite JSON number or numeric string; `argument` names it and nothing is written. `null` counts as absent |
| `invalid_ip` | a `usb4_ip`, `lan_ip` or `tailscale_ip` that is not a plain IPv4/IPv6 literal (no host names, IPv4 leading zeros or IPv6 zones; `""` clears the route); `field` names it and nothing is written. The desktop apps check the stored values again before they run adb |
| `unknown_or_unrouted_peer` / `peer_not_found` | the peer is not configured or has no route |
| `locked_to_current` | `warp_switch_target` while the edge is locked and `force` is not true |
| `input_injection_disabled` / `confirmation_required` | `warp_send_input` guardrails (section 2) |
| `no_control_session` | (Go, Python) `warp_send_input` to a target without a control session that `warp_switch_target` started; peers drop input from any other session |
| `enter_not_acknowledged` / `target_refused_control` / `target_not_accepting_control` | (Go, Python) `warp_switch_target`: no ENTER_ACK within 500 ms, a refusing LEAVE, or a HELLO_ACK saying the target does not take control; the target stays local |
| `local_engine_running` | (Go `-mcp-stdio`, Python) `warp_switch_target`: UDP 48890 is owned by a WarpKM engine on this machine, whose session an ENTER from here would take over |
| `target_not_a_daemon_peer` / `agent_busy` | (Go with a running daemon) the target is not one of the daemon's configured peers, or the daemon is controlled or capturing |
| `file_only_setting` | `warp_preferences` was asked to turn a guardrail flag on (section 2); nothing is written |
| `config_unreadable` / `config_save_failed` | config.json could not be read or written; it is left unchanged (`docs/config.md`) |
| `unsupported_on_this_server` | a documented action this server cannot perform (below) |

### Per-server differences

These are known and intentional until the control plane is consolidated; each is listed in
`spec/mcp-tools.json` where it changes observable behaviour.

| Behaviour | macOS | Windows | Go peer | Python |
| --- | --- | --- | --- | --- |
| `warp_control(action="start_android_peer")` | bootstraps the Android peer over ADB | same | `unsupported_on_this_server` | `unsupported_on_this_server` |
| `warp_switch_target` to a peer | jumps the cursor to the peer | same | starts a control session (below) | same as Go |
| `warp_send_input` `type_text` characters | full keyboard map | full keyboard map | about 10 punctuation symbols | about 40 symbols |
| Tools over stdio | all 10 | 5 in the `--mcp` fallback without the app running | all 10 | all 10 |

**Control sessions (Go peer and Python).** A receiver injects key and button presses only from
the session that sent the ENTER it accepted, and a packet with another session from its
controlling host's address ends that host's session. So `warp_switch_target` reports success only
once the target answered the ENTER with ENTER_ACK, and `warp_send_input` (and a clipboard push to
that target) sends every packet in that session: one socket, one session ID, a rising sequence
number. Input to a target without a session fails with `no_control_session`. The session ends with
`warp_switch_target(target="local")`, `warp_control(action="pause")` (both send RELEASE_ALL) or
when the target hands control back with a LEAVE; `controlling_remote` in `warp_status` follows it.

- With a running daemon (`warpkm-peer -mcp-http`) the packets use the daemon's socket and session;
  its HELLO beacons keep the session alive. The target must be one of the daemon's peers.
- Without one (`warpkm-peer -mcp-stdio`, `warpkm_mcp.py` without a reachable app) the server binds
  UDP 48890 exclusively for the session, where peers send their answers, and sends a HELLO each
  second until the session ends. If the port is taken, a WarpKM engine runs on this machine and
  the switch fails with `local_engine_running` instead of taking over that engine's session.
