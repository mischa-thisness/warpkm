# WarpKM — Workspace Context for Coding Agents

Read `README.md` and `mcp/README.md` for architecture, wire protocol, and MCP/REST details.

## Quick Orientation
- **Public Repo (MIT):** `https://github.com/mischa-thisness/warpkm`
- **Components:**
  - **Windows (`windows/WarpKMWin/`):** `.NET 10` WPF Fluent 2 KVM host/client (`WarpKMWin.csproj`, build via `windows/build.ps1`), Named Pipe CLI (`WarpIpcServer.cs`), embedded Streamable HTTP MCP/REST/SSE + native `--mcp` stdio (`Services/WarpKMAgentServer.cs`), and configurable USB4 P2P script (`windows/scripts/warpkm-usb4-autoip.ps1`).
  - **macOS (`macos/`):** Native SwiftUI/AppKit menu bar app (`Sources/WarpKM/`, bundle ID `dev.warpkm.app`, build-only via `macos/build.sh`, install via `macos/build.sh install`, SwiftPM manifest `macos/Package.swift` for `swift build` / `swift test`), Unix socket CLI (`Sources/WarpKMCLI/main.swift`), embedded POSIX-socket MCP/REST/SSE (`Sources/WarpKM/WarpKMAgentServer.swift`), and LaunchAgent template (`macos/launchagents/dev.warpkm.app.plist`).
  - **Go Peer (`peer/`):** Zero-dependency Go 1.26+ peer daemon (`main.go`, `protocol.go`, `platform.go` (the `Platform` interface the agent injects through), `android_uhid.go`, `win32_windows.go`, `stub_other.go`) plus embedded Go HTTP/stdio MCP/REST/SSE (`mcp_server.go`) and unit tests (`protocol_test.go`, `mcp_server_test.go`).
  - **Universal Python MCP (`mcp/warpkm_mcp.py`):** Pure Python 3.11+ stdlib stdio + `--http` MCP server with live HTTP proxy, standalone `WKM1` UDP fallback, `--print-config`, and isolated `--self-test`.
  - **AI Discovery:** `llms.txt`, `mcp/README.md`, `skills/warpkm/SKILL.md`, `/.well-known/agent.json`, `/openapi.json`.
- **Configuration & Zero-PII Rule:** All user peer IPs, hostnames, and optional remote tokens live strictly outside the repo in `~/.config/warpkm/config.json` (fallback `~/.warpkm/config.json`, override `WARPKM_CONFIG_PATH`; clean RFC 5737/6598 example in `config/config.example.json`). Never commit personal hostnames, LAN/Tailscale IPs, serial numbers, or tokens.
- **Wire & Agent Ports:** `UDP :48890` (`WKM1` 20-byte header + compact binary payload, magic `0x574B`, version `1`, DSCP EF `0xB8`), `HTTP 127.0.0.1:18433` (`/mcp`, `/api/v1/*`, `/api/v1/events` SSE, `/openapi.json`, `/.well-known/agent.json`; override via `WARPKM_MCP_PORT`).
- **Verification Commands** (identical to CI, which calls the same script once per component):
  - `python3 tools/dev.py all` runs check + test + build for every installed toolchain and lists what it skipped; nothing is installed.
  - Subsets: `python3 tools/dev.py check|test|build --only go,dotnet,swift,python,repo` (a component named in `--only` must be runnable).
  - Lint: `python3 tools/dev.py lint` (`gofmt`/`staticcheck`/`errcheck`, `ruff`/`mypy` via `tools/requirements-dev.txt`, `swift format lint`); .NET analyzers run in the build (`windows/Directory.Build.props`, new warnings are errors). Format Go with `gofmt`, never by hand.
  - What they wrap: `go vet` (4 build configurations) + `go test -race ./...` + cross-compiles in `peer/`; `dotnet build windows/WarpKM.sln -c Release -warnaserror`; `macos/build.sh build` + `swift build` + `swift test` (macOS only); `python3 -m py_compile` + `mcp/warpkm_mcp.py --self-test`; the example-config and personal-path/secret scan.
