# Contributing to WarpKM

Contributions, bug reports, latency optimizations, and platform improvements are welcome!

## Development & Verification Checklist

Before submitting a pull request, please verify:

1. **Zero Personal Data (Zero-PII):**
   - Never commit personal hostnames, private LAN/Tailscale IPs, device serials, emails, local home paths, or tokens, and do not name the exact models of your own devices in code, UI or docs (say "Mac", "PC", "Android phone", "keyboard"). `tools/dev.py check --only repo` rejects the common ones.
   - Use RFC 5737 / RFC 6598 documentation addresses (`192.168.1.20`, `100.64.0.20`) and generic node names (`studio-mac`, `desk-pc`, `phone-peer`) in examples and docs.
2. **Preserve `WKM1` Wire Compatibility:**
   - [`spec/wkm1.md`](spec/wkm1.md) is the wire protocol; `spec/wkm1-vectors.json` holds its byte-exact test vectors. Change the spec first, then `tools/wkm1_vectors.py`, run `python3 tools/wkm1_vectors.py --write`, and make every implementation pass again: macOS (`Protocol.swift` / `UDPEngine.swift`, `SpecVectorTests.swift`), Windows (`WkmProtocol.cs` / `UdpEngine.cs`, `windows/WarpKMWin.Tests/SpecVectorTests.cs`), Go (`peer/protocol.go` / `peer/main.go`, `spec_vectors_test.go`), and Python (`mcp/warpkm_mcp.py --self-test`). Never edit the vectors file by hand; `tools/dev.py check` rejects it.
3. **Preserve MCP / REST / Guardrail Parity:**
   - Any new MCP tool, resource, or guardrail must enforce loopback-only defaults, browser `Origin:` rejection (`403`), `Cache-Control: no-store`, secret redaction, and opt-in safety gates across all servers.
   - [`spec/mcp.md`](spec/mcp.md) is the API; `spec/mcp-tools.json` is the tool contract and `spec/mcp-conformance.json` the shared request/response fixtures. The Go tests (`peer/mcp_conformance_test.go`) and the Python `--self-test` replay them; check the macOS and Windows apps with `python3 tools/mcp_conformance.py --server swift|csharp` while the app runs (read-only unless you add `--isolated`, which needs a throwaway config).
4. **Run Local Build & Tests** with the same entry point CI uses (`python` instead of `python3` on Windows). Toolchains: .NET 10 SDK (Windows app), Go 1.26+ (peer), Python 3.11+ (MCP bridge), Xcode Command Line Tools (macOS app):
   ```bash
   python3 tools/dev.py all        # check + test + build for every toolchain installed on this machine
   ```
   | Command | What it runs |
   | --- | --- |
   | `python3 tools/dev.py check` | `go vet` for the Linux, Windows, Android UHID and macOS build configurations, Python syntax, the example config, `bash -n macos/build.sh`, and the personal-path / secret scan |
   | `python3 tools/dev.py test` | `go test -race ./...`, the Python MCP `--self-test`, its unit and stdio tests (`mcp/tests`) and the `--print-config` printers, `swift test` (macOS), `dotnet test windows/WarpKM.sln` (Windows) |
   | `python3 tools/dev.py build` | Go cross-compiles into `dist/`, `dotnet build windows/WarpKM.sln -c Release -warnaserror` (Windows), `macos/build.sh build` + `swift build` (macOS) |

   - Add `--only go,python` (components: `go`, `dotnet`, `swift`, `python`, `repo`) to run a subset. Without `--only`, toolchains you do not have are skipped and listed in the summary; with `--only`, a missing toolchain is an error. CI runs one `--only` component per job, so between them the jobs run everything.
   - Nothing above installs anything: build output stays in `dist/` and `bin/`, and your installed app and its macOS Accessibility grant are untouched. To install, use `macos/build.sh install` (replaces `/Applications/WarpKM.app`) or `windows/build.ps1` (publishes to `windows/WarpKMWin/publish`).
   - **Formatters and linters:** `python3 tools/dev.py lint` runs `gofmt -l`, `staticcheck` and `errcheck` (Go), `ruff` and `mypy` (Python, install with `python3 -m pip install -r tools/requirements-dev.txt`) and `swift format lint` (macOS). The .NET analyzers run inside every build via `windows/Directory.Build.props`, where new warnings are errors. Whitespace conventions live in `.editorconfig`. In CI the Python lint is blocking; the Go and Swift lint steps are report-only until the existing sources have been formatted once.
   - The underlying commands still work on their own, e.g. `cd peer && go test -race ./...` or `cd macos && ./build.sh && swift test`.

## Submitting Changes

1. Fork the repository and create a focused feature/fix branch.
2. Keep commits concise and scoped to a single concern.
3. Open a pull request describing the motivation, platform(s) tested, and verification output.
