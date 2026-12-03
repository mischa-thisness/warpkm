"""Unit tests for mcp/warpkm_mcp.py (stdlib unittest only).

Run with `python3 -m unittest discover -s mcp/tests -v` or `python3 tools/dev.py test --only python`.
They complement the end-to-end `warpkm_mcp.py --self-test`: WKM1 against the shared vectors in
spec/wkm1-vectors.json, config.json handling, strict boolean arguments, and the stdio transport
(proxying to a running app, and the standalone fallback). Every test uses a temporary config
(WARPKM_CONFIG_PATH) and loopback-only servers; the user's real config is never read or written.
"""

from __future__ import annotations

import hashlib
import http.client
import http.server
import importlib.util
import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from types import ModuleType
from typing import Any, Dict, List, Optional, Tuple

ROOT = Path(__file__).resolve().parents[2]
MCP_SCRIPT = ROOT / "mcp" / "warpkm_mcp.py"
VECTORS = json.loads((ROOT / "spec" / "wkm1-vectors.json").read_text(encoding="utf-8"))


def _load_module() -> ModuleType:
    spec = importlib.util.spec_from_file_location("warpkm_mcp_under_test", MCP_SCRIPT)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {MCP_SCRIPT}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


wk = _load_module()


class IsolatedConfig(unittest.TestCase):
    """Points WARPKM_CONFIG_PATH at a fresh temporary file and clears the token variables."""

    _ENV = ("WARPKM_CONFIG_PATH", "WARPKM_MCP_TOKEN", "WARPKM_URL", "WARPKM_MCP_PORT", "WARPKM_TOKEN_HOSTS")

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="warpkm-mcp-unittest-")
        self.cfg_path = Path(self._tmp.name) / "config.json"
        self._saved_env = {k: os.environ.get(k) for k in self._ENV}
        for k in self._ENV:
            os.environ.pop(k, None)
        os.environ["WARPKM_CONFIG_PATH"] = str(self.cfg_path)

    def tearDown(self) -> None:
        for k, v in self._saved_env.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v
        self._tmp.cleanup()


class WireVectorTests(unittest.TestCase):
    """WKM1 framing against spec/wkm1-vectors.json (shared with Go, Swift and C#)."""

    def test_constants(self) -> None:
        c = VECTORS["constants"]
        self.assertEqual(wk.WKM_MAGIC, c["magic"])
        self.assertEqual(wk.WKM_VERSION, c["version"])
        self.assertEqual(wk.WKM_VERSION_AUTH, c["version_sealed"])
        self.assertEqual(wk.WKM_HEADER_SIZE, c["header_size"])
        self.assertEqual(wk.WKM_DEFAULT_PORT, c["default_port"])
        self.assertEqual(wk.WKM_AUTH_TRAILER_SIZE, c["sealed_trailer_size"])
        self.assertEqual(wk.WKM_AUTH_MAX_SKEW_MS, c["sealed_max_skew_ms"])
        for name, code in c["message_types"].items():
            self.assertEqual(getattr(wk, "MSG_" + name), code, name)

    def test_message_headers(self) -> None:
        for m in VECTORS["messages"]:
            with self.subTest(m["name"]):
                wire = bytes.fromhex(m["hex"])
                f = m["fields"]
                self.assertEqual(wk.wkm_decode_header(wire), (m["type_code"], f["seq"], f["timestamp_ns"], f["session_id"]))
                header = wk.wkm_encode_header(m["type_code"], f["seq"], f["timestamp_ns"], f["session_id"])
                self.assertEqual(header, wire[: wk.WKM_HEADER_SIZE])

    def test_header_errors(self) -> None:
        for e in VECTORS["header_errors"]:
            with self.subTest(e["name"]):
                self.assertIsNone(wk.wkm_decode_header(bytes.fromhex(e["hex"])))

    def test_seal_and_open(self) -> None:
        s = VECTORS["sealed"]
        key = bytes.fromhex(s["key_hex"])
        nonce = bytes.fromhex(s["nonce_hex"])
        for c in s["cases"]:
            with self.subTest(c["name"]):
                plain = bytes.fromhex(c["plain_hex"])
                sealed = wk.wkm_seal(plain, key, s["wall_ms"], nonce)
                self.assertEqual(sealed.hex(), c["sealed_hex"])
                self.assertEqual(wk.wkm_open(sealed, key, s["wall_ms"]), plain)

        keys: Dict[str, Optional[bytes]] = {"vector": key, "zero": bytes(32), "none": None}
        for ok in s["open_ok"]:
            with self.subTest(ok["name"]):
                got = wk.wkm_open(bytes.fromhex(ok["hex"]), keys[ok["key"]], ok["now_ms"])
                self.assertEqual(got, bytes.fromhex(ok["plain_hex"]))
        for bad in s["open_errors"]:
            with self.subTest(bad["name"]):
                self.assertIsNone(wk.wkm_open(bytes.fromhex(bad["hex"]), keys[bad["key"]], bad["now_ms"]))

    def test_clipboard_truncation(self) -> None:
        for c in VECTORS["clipboard_truncation"]:
            with self.subTest(c["name"]):
                prefix = wk.utf8_safe_prefix(c["text"], c["max_bytes"])
                self.assertEqual(len(prefix), c["prefix_len"])
                self.assertEqual(hashlib.sha256(prefix).hexdigest(), c["prefix_sha256"])
                prefix.decode("utf-8")  # never ends inside a character


class ArgumentTests(unittest.TestCase):
    def test_parse_bool_arg_is_strict(self) -> None:
        cases: List[Tuple[Any, Optional[bool]]] = [
            (True, True), (False, False), ("true", True), (" FALSE ", False),
            ("yes", None), ("1", None), (1, None), (0, None), (None, None), ("", None),
        ]
        for value, want in cases:
            with self.subTest(value=value):
                self.assertIs(wk.parse_bool_arg(value), want)

    def test_bool_arg_rejects_malformed(self) -> None:
        self.assertTrue(wk.bool_arg({}, "confirm", True))
        self.assertFalse(wk.bool_arg({"confirm": None}, "confirm", False))
        with self.assertRaises(wk.InvalidArgument):
            wk.bool_arg({"confirm": "false-ish"}, "confirm", False)

    def test_pairing_secret(self) -> None:
        self.assertIsNone(wk.parse_pairing_secret(""))
        self.assertEqual(wk.parse_pairing_secret("00" * 32), bytes(32))
        for bad in ("00" * 31, "zz" * 32, "00" * 33):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                wk.parse_pairing_secret(bad)


class ConfigTests(IsolatedConfig):
    """config.json sharing rules (docs/config.md)."""

    def test_example_config_round_trip_keeps_unknown_keys(self) -> None:
        example = json.loads((ROOT / "config" / "config.example.json").read_text(encoding="utf-8"))
        example["FutureKey"] = {"nested": 42}
        self.cfg_path.write_text(json.dumps(example), encoding="utf-8")

        cfg = wk.load_config()
        self.assertEqual(cfg["LocalName"], example["LocalName"])
        cfg["ClipboardSync"] = not example["ClipboardSync"]
        wk.save_config(cfg)

        saved = json.loads(self.cfg_path.read_text(encoding="utf-8"))
        self.assertEqual(saved["FutureKey"], {"nested": 42})
        self.assertEqual(saved["ClipboardSync"], not example["ClipboardSync"])
        for key in example:
            self.assertIn(key.lower(), {k.lower() for k in saved}, key)
        self.assertTrue(self.cfg_path.with_name("config.json.bak").exists())
        self.assertFalse(self.cfg_path.with_name("config.json.lock").exists())

    def test_broken_file_is_never_overwritten(self) -> None:
        broken = '{ "LocalName": "desk-pc", '
        self.cfg_path.write_text(broken, encoding="utf-8")
        cfg = wk.load_config()
        self.assertEqual(cfg["LocalName"], wk.default_config()["LocalName"])
        self.assertIsNotNone(wk.config_problem())
        with self.assertRaises(wk.ConfigSaveError) as ctx:
            wk.save_config(cfg)
        self.assertEqual(ctx.exception.code, "config_unreadable")
        self.assertEqual(self.cfg_path.read_text(encoding="utf-8"), broken)

    def test_enum_spelling_and_unknown_values(self) -> None:
        self.cfg_path.write_text(json.dumps({"role": "host", "Transport": "Carrier-Pigeon", "crossingedge": "LEFT"}), encoding="utf-8")
        cfg = wk.load_config()
        self.assertEqual(cfg["Role"], "Host")
        self.assertEqual(cfg["Transport"], wk.default_config()["Transport"])
        self.assertEqual(cfg["CrossingEdge"], "Left")
        self.assertNotIn("role", cfg)

    def test_missing_file_gives_defaults_and_save_creates_it(self) -> None:
        cfg = wk.load_config()
        wk.save_config(cfg)
        saved = json.loads(self.cfg_path.read_text(encoding="utf-8"))
        self.assertEqual(saved["config_version"], wk.CONFIG_VERSION)
        self.assertFalse(self.cfg_path.with_name("config.json.bak").exists())

    @unittest.skipIf(os.name == "nt", "POSIX permission bits")
    def test_config_files_are_private(self) -> None:
        nested = Path(self._tmp.name) / "warpkm" / "config.json"
        os.environ["WARPKM_CONFIG_PATH"] = str(nested)
        wk.save_config(wk.load_config())
        nested.chmod(0o644)
        wk.save_config(wk.load_config())
        self.assertEqual(nested.stat().st_mode & 0o777, 0o600)
        self.assertEqual(nested.with_name("config.json.bak").stat().st_mode & 0o777, 0o600)
        self.assertEqual(nested.parent.stat().st_mode & 0o777, 0o700)


class _FakeApp(http.server.BaseHTTPRequestHandler):
    """Stands in for a running WarpKM app's /mcp endpoint. Behaviour is chosen per request id."""

    seen: List[Dict[str, Any]] = []

    def log_message(self, format: str, *args: Any) -> None:  # noqa: A002 - BaseHTTPRequestHandler signature
        pass

    def do_POST(self) -> None:  # noqa: N802 - http.server naming
        raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
        try:
            body = json.loads(raw)
        except ValueError:
            body = None
        type(self).seen.append({"path": self.path, "auth": self.headers.get("Authorization"), "body": body})
        mode = self.server.mode  # type: ignore[attr-defined]
        rid = body.get("id") if isinstance(body, dict) else None
        if mode == "absent":
            self._reply(404, b"")
        elif mode == "redirect":
            self.send_response(302)
            self.send_header("Location", self.server.redirect_to)  # type: ignore[attr-defined]
            self.send_header("Content-Length", "0")
            self.end_headers()
        elif rid == 1:
            self._reply(200, json.dumps({"jsonrpc": "2.0", "id": 1, "result": {"proxied": True}}).encode())
        elif rid == 2:
            self._reply(202, b"")
        else:
            self._reply(503, json.dumps({"ok": False, "error": "agent_mcp_disabled"}).encode())

    def do_GET(self) -> None:  # noqa: N802 - http.server naming
        # Only reached by a followed redirect (urllib turns a redirected POST into a GET).
        type(self).seen.append({"path": self.path, "auth": self.headers.get("Authorization"), "body": None})
        self._reply(404, b"")

    def _reply(self, status: int, payload: bytes) -> None:
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


class HttpSecurityTests(IsolatedConfig):
    """spec/mcp.md section 2 against the real --http server on an ephemeral loopback port."""

    def _serve(self) -> int:
        engine = wk.WarpKMStandaloneEngine(port=0)
        srv = wk._ThreadingHTTPServer(("127.0.0.1", 0), wk.make_http_handler(engine))
        threading.Thread(target=srv.serve_forever, daemon=True).start()
        self.addCleanup(srv.server_close)
        self.addCleanup(srv.shutdown)
        return srv.server_address[1]

    def _get(self, port: int, path: str, headers: Dict[str, str]) -> Tuple[int, Dict[str, Any]]:
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=10)
        try:
            conn.putrequest("GET", path, skip_host=True)
            for k, v in headers.items():
                conn.putheader(k, v)
            conn.endheaders()
            resp = conn.getresponse()
            raw = resp.read()
            return resp.status, json.loads(raw) if raw.strip() else {}
        finally:
            conn.close()

    def test_port_cannot_be_shared_by_a_second_socket(self) -> None:
        # A second socket asking for address reuse must not be able to bind the server's port
        # (SO_EXCLUSIVEADDRUSE on Windows; a TCP listener refuses the co-bind on POSIX).
        port = self._serve()
        other = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            other.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            with self.assertRaises(OSError):
                other.bind(("127.0.0.1", port))
                other.listen(1)
        finally:
            other.close()

    def test_rebinding_host_is_refused_without_a_token(self) -> None:
        port = self._serve()
        status, body = self._get(port, "/api/v1/status", {"Host": "rebind.example:18433"})
        self.assertEqual((status, body.get("error")), (403, "host_not_allowed"))
        status, _ = self._get(port, "/api/v1/status", {"Host": f"127.0.0.1:{port}"})
        self.assertEqual(status, 200)
        status, _ = self._get(port, "/api/v1/status", {"Host": f"localhost:{port}"})
        self.assertEqual(status, 200)

    def test_token_mode_does_not_check_host(self) -> None:
        os.environ["WARPKM_MCP_TOKEN"] = "placeholder-token-for-tests"
        port = self._serve()
        status, body = self._get(port, "/api/v1/status", {"Host": "agent.example:18433"})
        self.assertEqual((status, body.get("error")), (403, "token_required"))
        status, _ = self._get(port, "/api/v1/status", {"Host": "agent.example:18433", "Authorization": "Bearer placeholder-token-for-tests"})
        self.assertEqual(status, 200)

    def test_wrong_tokens_lock_the_address_out(self) -> None:
        os.environ["WARPKM_MCP_TOKEN"] = "placeholder-token-for-tests"
        port = self._serve()
        for _ in range(wk.AUTH_FAIL_LIMIT):
            status, _ = self._get(port, "/api/v1/status", {"Host": "127.0.0.1", "Authorization": "Bearer wrong-placeholder"})
            self.assertEqual(status, 403)
        status, body = self._get(port, "/api/v1/status", {"Host": "127.0.0.1", "Authorization": "Bearer placeholder-token-for-tests"})
        self.assertEqual((status, body.get("error")), (429, "too_many_auth_failures"))

    def test_bridge_sends_the_token_only_to_trusted_hosts(self) -> None:
        self.assertTrue(wk.token_may_be_sent_to("http://127.0.0.1:18433"))
        self.assertTrue(wk.token_may_be_sent_to("http://[::1]:18433"))
        self.assertFalse(wk.token_may_be_sent_to("http://agent.example:18433"))
        os.environ["WARPKM_TOKEN_HOSTS"] = "other.example, agent.example"
        self.assertTrue(wk.token_may_be_sent_to("http://agent.example:18433"))


class StdioTests(IsolatedConfig):
    """The default stdio transport, run as a subprocess the way MCP clients start it."""

    def _fake_app(self, mode: str, redirect_to: str = "") -> str:
        _FakeApp.seen = []
        srv = http.server.HTTPServer(("127.0.0.1", 0), _FakeApp)
        srv.mode = mode  # type: ignore[attr-defined]
        srv.redirect_to = redirect_to  # type: ignore[attr-defined]
        threading.Thread(target=srv.serve_forever, daemon=True).start()
        self.addCleanup(srv.server_close)
        self.addCleanup(srv.shutdown)
        return f"http://127.0.0.1:{srv.server_address[1]}"

    def _run_stdio(self, url: str, lines: List[str], token: str = "", extra_env: Optional[Dict[str, str]] = None) -> List[Dict[str, Any]]:
        env = dict(os.environ)
        env["WARPKM_URL"] = url
        if token:
            env["WARPKM_MCP_TOKEN"] = token
        env.update(extra_env or {})
        proc = subprocess.run(
            [sys.executable, str(MCP_SCRIPT)],
            input="\n".join(lines) + "\n",
            capture_output=True,
            text=True,
            encoding="utf-8",
            env=env,
            timeout=60,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)
        return [json.loads(line) for line in proc.stdout.splitlines() if line.strip()]

    def test_standalone_fallback_when_no_app_is_running(self) -> None:
        url = self._fake_app("absent")
        out = self._run_stdio(url, [
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18"}}),
            json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}),
            "",
            "{not json",
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}),
            json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "warp_status", "arguments": {}}}),
            json.dumps({"jsonrpc": "2.0", "id": 4, "method": "no/such/method"}),
        ])
        self.assertEqual(len(out), 5, out)  # nothing for the notification or the blank line
        init, parse_err, tools, status, unknown = out
        self.assertEqual(init["id"], 1)
        self.assertEqual(init["result"]["protocolVersion"], "2025-06-18")
        self.assertEqual(parse_err["error"]["code"], -32700)
        names = {t["name"] for t in tools["result"]["tools"]}
        self.assertIn("warp_status", names)
        self.assertIs(status["result"]["isError"], False)
        self.assertEqual(status["result"]["structuredContent"]["mode"], "standalone_udp")
        self.assertEqual(unknown["error"]["code"], -32601)
        # Every request was offered to the app first.
        self.assertEqual([r["path"] for r in _FakeApp.seen], ["/mcp"] * 6)
        # The standalone path did not write a config file.
        self.assertFalse(self.cfg_path.exists())

    def test_requests_are_proxied_to_a_running_app(self) -> None:
        url = self._fake_app("present")
        out = self._run_stdio(url, [
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "notifications/initialized"}),
            json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/list"}),
        ], token="placeholder-token")
        # 200 is passed through, 202 writes nothing, and the app's 503 refusal is relayed as a
        # JSON-RPC error with the request id (COR-14) rather than answered by the standalone
        # engine behind the app's back.
        self.assertEqual(out, [
            {"jsonrpc": "2.0", "id": 1, "result": {"proxied": True}},
            {"jsonrpc": "2.0", "id": 3, "error": {
                "code": -32000,
                "message": "WarpKM app refused the request (HTTP 503): agent_mcp_disabled",
                "data": {"http_status": 503, "body": {"ok": False, "error": "agent_mcp_disabled"}},
            }},
        ])
        self.assertEqual([r["auth"] for r in _FakeApp.seen], ["Bearer placeholder-token"] * 3)

    def test_bridge_ignores_http_proxy_settings(self) -> None:
        # urllib would send a 127.0.0.1 request, token included, through HTTP_PROXY; the closed
        # port below stands in for a proxy that must never see it.
        url = self._fake_app("present")
        proxy = {k: "http://127.0.0.1:9" for k in ("HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy")}
        proxy.update({"NO_PROXY": "", "no_proxy": ""})
        out = self._run_stdio(url, [json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"})],
                              token="placeholder-token", extra_env=proxy)
        self.assertEqual(out, [{"jsonrpc": "2.0", "id": 1, "result": {"proxied": True}}])
        self.assertEqual([r["auth"] for r in _FakeApp.seen], ["Bearer placeholder-token"])

    def test_bridge_does_not_follow_redirects_with_the_token(self) -> None:
        target = self._fake_app("present")
        _FakeApp.seen = []
        url = self._fake_app("redirect", redirect_to=target + "/mcp")
        out = self._run_stdio(url, [json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"})], token="placeholder-token")
        # Only the redirecting server was contacted; the 302 reached the client as an error.
        self.assertEqual([r["auth"] for r in _FakeApp.seen], ["Bearer placeholder-token"])
        self.assertEqual(len(out), 1)
        self.assertNotEqual(out[0].get("result"), {"proxied": True})


if __name__ == "__main__":
    unittest.main()
