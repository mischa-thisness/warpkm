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

1. A request with any `Origin` header is refused with 403 `browser_origin_forbidden`.
2. Loopback clients are accepted without a token. When `agent_remote_token` (or
   `WARPKM_MCP_TOKEN`) is set, a loopback request that presents a different token is refused
   with 403, and non-loopback clients must present it (`Authorization: Bearer ...` or
   `X-WarpKM-Token`), compared in constant time.
3. `agent_mcp_enabled: false` is a kill switch: everything except the two discovery documents
   answers 503 `agent_mcp_disabled`.
4. Every JSON response carries `Cache-Control: no-store`.
5. Secrets (keys containing `token`, `secret` or `password`, including `PairingSecret`) are
   replaced by `***REDACTED***` in `/api/v1/config` and `warpkm://config`.
6. `warp_send_input` fails with `input_injection_disabled` unless `agent_allow_input_injection`
   is true in config.json, and with `confirmation_required` unless the call passes the JSON
   boolean `confirm: true`.
7. Boolean arguments are JSON booleans. A server MUST NOT treat any other value as true; the
   Python server rejects anything other than `true`/`false` (or those exact strings) with
   `invalid_boolean`, the Go and .NET servers accept the strings `"true"`/`"false"` and ignore
   other values, and the macOS server ignores every non-boolean value.

## 3. JSON-RPC

- `initialize`: answers with the requested `protocolVersion` when it is one of
  `spec/mcp-tools.json` `protocol_versions`, otherwise `2025-11-25`; `serverInfo.name` is
  `warpkm`; capabilities `tools`, `resources` and `prompts` with `listChanged: false`.
- Notifications (no `id`, or a `notifications/` method) get HTTP 202 with an empty body.
- `ping` answers `{}`. Unknown methods answer JSON-RPC error -32601; an unknown resource URI or
  prompt name answers -32602; a body that is not JSON answers HTTP 400 with -32700.
- `tools/call` always answers a JSON-RPC result:
  `{"content": [{"type": "text", "text": <pretty JSON>}], "structuredContent": <object>, "isError": <bool>}`.
  Tool failures are `isError: true` with `structuredContent` `{"ok": false, "error": <code>, ...}`.

## 4. Tools

The ten tools, their annotations, arguments and actions are listed in `spec/mcp-tools.json`;
`README.md` and `mcp/README.md` describe what each does. Error codes shared by all servers:

| Code | Meaning |
| --- | --- |
| `unknown_tool` | no tool of that name |
| `missing_action` / `unknown_action` | `action` absent or not in the tool's enum |
| `invalid_role` / `invalid_transport` / `invalid_edge` | value outside the config schema (`config/schema.json`); nothing is written |
| `unknown_or_unrouted_peer` / `peer_not_found` | the peer is not configured or has no route |
| `locked_to_current` | `warp_switch_target` while the edge is locked and `force` is not true |
| `input_injection_disabled` / `confirmation_required` | `warp_send_input` guardrails (section 2) |
| `config_unreadable` / `config_save_failed` | config.json could not be read or written; it is left unchanged (`docs/config.md`) |
| `unsupported_on_this_server` | a documented action this server cannot perform (below) |

### Per-server differences

These are known and intentional until the control plane is consolidated; each is listed in
`spec/mcp-tools.json` where it changes observable behaviour.

| Behaviour | macOS | Windows | Go peer | Python |
| --- | --- | --- | --- | --- |
| `warp_control(action="start_android_peer")` | bootstraps the Android peer over ADB | same | `unsupported_on_this_server` | `unsupported_on_this_server` |
| `warp_switch_target` to a peer | jumps the cursor to the peer | same | sends one ENTER from a temporary socket | same as Go |
| `warp_send_input` `type_text` characters | full keyboard map | full keyboard map | about 10 punctuation symbols | about 40 symbols |
| Tools over stdio | all 10 | 5 in the `--mcp` fallback without the app running | all 10 | all 10 |
