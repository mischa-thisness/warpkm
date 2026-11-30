import Foundation
import Darwin

let args = Array(CommandLine.arguments.dropFirst())
let firstArg = args.first?.lowercased() ?? ""
if firstArg == "mcp-config" || firstArg == "--mcp-config" {
    let client = args.count > 1 ? args[1].lowercased() : "http"
    let port = ProcessInfo.processInfo.environment["WARPKM_MCP_PORT"] ?? "18433"
    if client == "vscode" {
        print("{\n  \"servers\": {\n    \"warpkm\": {\n      \"type\": \"http\",\n      \"url\": \"http://127.0.0.1:\(port)/mcp\"\n    }\n  }\n}")
    } else if client == "stdio" || client == "claude" || client == "python" {
        print("{\n  \"mcpServers\": {\n    \"warpkm\": {\n      \"command\": \"python3\",\n      \"args\": [\"mcp/warpkm_mcp.py\"]\n    }\n  }\n}")
    } else {
        print("{\n  \"mcpServers\": {\n    \"warpkm\": {\n      \"url\": \"http://127.0.0.1:\(port)/mcp\"\n    }\n  }\n}")
    }
    exit(0)
}
let cmd = args.isEmpty ? "status" : args.joined(separator: " ")

let sockPath = "/tmp/warpkm.sock"
let fd = Darwin.socket(AF_UNIX, SOCK_STREAM, 0)
guard fd >= 0 else {
    fputs("Failed to create socket\n", stderr)
    exit(1)
}

var tv = timeval(tv_sec: 15, tv_usec: 0)
setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

var addr = sockaddr_un()
addr.sun_family = sa_family_t(AF_UNIX)
withUnsafeMutablePointer(to: &addr.sun_path.0) { ptr in
    _ = sockPath.withCString { strncpy(ptr, $0, 104) }
}

let res = withUnsafePointer(to: &addr) {
    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
        Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
    }
}
guard res == 0 else {
    let first = args.first?.lowercased() ?? ""
    if first == "help" || first == "-h" || first == "--help" {
        print("WarpKM CLI — commands: status, enable, disable, pause, role, edge, transport, rate, barrier, sensitivity, jump, release, pixel-edge, legion-portal, pixel-portal, pixel-start, bindings, preset, bench, compare")
        Darwin.close(fd)
        exit(0)
    }
    fputs("WarpKM.app is not running (cannot connect to \(sockPath))\n", stderr)
    Darwin.close(fd)
    exit(1)
}

let sendBytes = Array((cmd + "\n").utf8)
sendBytes.withUnsafeBytes { raw in
    if let base = raw.baseAddress { _ = Darwin.write(fd, base, sendBytes.count) }
}

var out = Data()
var buf = [UInt8](repeating: 0, count: 4096)
while true {
    let n = Darwin.read(fd, &buf, buf.count)
    if n <= 0 { break }
    out.append(contentsOf: buf[0..<n])
}
Darwin.close(fd)

if let str = String(data: out, encoding: .utf8) {
    print(str, terminator: "")
}
