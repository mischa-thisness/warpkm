# Contributing to WarpKM

Contributions, bug reports, latency optimizations, and platform improvements are welcome!

## Development & Verification Checklist

Before submitting a pull request, please verify:

1. **Zero Personal Data (Zero-PII):**
   - Never commit personal hostnames, private LAN/Tailscale IPs, device serials, emails, local home paths, or tokens.
   - Use RFC 5737 / RFC 6598 documentation addresses (`192.168.1.20`, `100.64.0.20`) and generic node names (`studio-mac`, `desk-pc`, `phone-peer`) in examples and docs.
2. **Preserve `WKM1` Wire Compatibility:**
   - All changes to `WKM1` binary packets must keep macOS (`Protocol.swift` / `UDPEngine.swift`), Windows (`WkmProtocol.cs` / `UdpEngine.cs`), Go (`peer/protocol.go` / `peer/main.go`), and Python (`mcp/warpkm_mcp.py`) byte-for-byte compatible.
3. **Preserve MCP / REST / Guardrail Parity:**
   - Any new MCP tool, resource, or guardrail must enforce loopback-only defaults, browser `Origin:` rejection (`403`), `Cache-Control: no-store`, secret redaction, and opt-in safety gates across all servers.
4. **Run Local Build & Tests:**
   - **Go Peer:** `cd peer && go test -v ./... && go build ./...`
   - **Windows (`WarpKMWin`):** `dotnet build windows/WarpKMWin/WarpKMWin.csproj -c Release`
   - **macOS (`WarpKM.app`):** `cd macos && ./build.sh && swift test` (build-only: output stays in `dist/`, your installed app and its Accessibility grant are untouched; use `./build.sh install` only when you want to replace `/Applications/WarpKM.app`)
   - **Python MCP Server:** `python3 -m py_compile mcp/warpkm_mcp.py && python3 mcp/warpkm_mcp.py --self-test`

## Submitting Changes

1. Fork the repository and create a focused feature/fix branch.
2. Keep commits concise and scoped to a single concern.
3. Open a pull request describing the motivation, platform(s) tested, and verification output.
