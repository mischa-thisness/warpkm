#!/usr/bin/env python3
"""
warpkm_clipd.py — Universal Zero-Dependency WarpKM WKC1 Real-Time Clipboard Sync Daemon.

Implements the exact WKC1 reliable TCP (:48891) clipboard protocol shared by:
  - WarpKMWin (Windows 11 .NET 8)
  - WarpKM.app (macOS Swift)
  - warpkm-android / warpkm-peer (Go)

Features:
  - Pure Python 3.9+ standard library (zero pip installs)
  - Native macOS in-process NSPasteboard access via ctypes + libobjc (zero subprocesses,
    supports UTF-8 text up to 4 MiB AND PNG/TIFF images up to 16 MiB!)
  - Automatic config reload from ~/.config/warpkm/config.json (or WARPKM_CONFIG_PATH)
  - Multi-transport failover per peer (USB4 -> LAN -> Tailscale) + ACK verification + retry
  - HMAC-SHA256 authentication (when ClipboardToken is set) + peer IP allowlist fallback
  - Echo / loop prevention (never bounces a received clipboard back to peers)
  - Built-in isolated --self-test

Usage:
  python3 mcp/warpkm_clipd.py
  python3 mcp/warpkm_clipd.py --config ~/.config/warpkm/config.json
  python3 mcp/warpkm_clipd.py --self-test
"""

from __future__ import annotations

import argparse
import ctypes
import hashlib
import hmac
import json
import os
import platform
import secrets
import shutil
import signal
import socket
import struct
import subprocess
import sys
import threading
import time
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

WKC_MAGIC = b"WKC1"
WKC_VERSION = 1
WKC_DEFAULT_PORT = 48891
WKC_HEADER_SIZE = 64
WKC_ACK_SIZE = 20

WKC_MSG_PUSH = 1
WKC_MSG_ACK = 2
WKC_MSG_PING = 3
WKC_MSG_PONG = 4

WKC_MIME_TEXT_UTF8 = 1
WKC_MIME_IMAGE_PNG = 2

WKC_FLAG_AUTHENTICATED = 0x01
WKC_FLAG_FORCE_APPLY = 0x02

WKC_ACK_APPLIED = 0
WKC_ACK_DUPLICATE = 1
WKC_ACK_REJECTED_AUTH = 2
WKC_ACK_REJECTED_DISABLED = 3
WKC_ACK_ERROR = 4

WKC_MAX_TEXT_BYTES = 4 * 1024 * 1024
WKC_MAX_IMAGE_BYTES = 16 * 1024 * 1024

ACK_NAMES = {
    WKC_ACK_APPLIED: "applied",
    WKC_ACK_DUPLICATE: "duplicate",
    WKC_ACK_REJECTED_AUTH: "rejected_auth",
    WKC_ACK_REJECTED_DISABLED: "rejected_disabled",
    WKC_ACK_ERROR: "error",
}


def log(msg: str) -> None:
    ts = time.strftime("%Y/%m/%d %H:%M:%S")
    sys.stderr.write(f"{ts} {msg}\n")
    sys.stderr.flush()


def wkc_compute_hash(mime_type: int, payload: bytes) -> int:
    """FNV-1a 64-bit hash over [mime_type] || payload (exact cross-platform parity)."""
    h = 0xCBF29CE484222325
    prime = 0x100000001B3
    mask = 0xFFFFFFFFFFFFFFFF
    h = ((h ^ (mime_type & 0xFF)) * prime) & mask
    for b in payload:
        h = ((h ^ b) * prime) & mask
    return h


def wkc_compute_auth_tag(token: str, header32: bytes, payload: bytes) -> bytes:
    mac = hmac.new(token.encode("utf-8"), digestmod=hashlib.sha256)
    mac.update(header32)
    if payload:
        mac.update(payload)
    return mac.digest()


def wkc_build_push_header(
    msg_type: int,
    mime_type: int,
    flags: int,
    content_hash: int,
    sender_id: int,
    timestamp_ms: int,
    payload: bytes,
    token: str,
) -> bytes:
    if token:
        flags |= WKC_FLAG_AUTHENTICATED
    else:
        flags &= ~WKC_FLAG_AUTHENTICATED
    first32 = struct.pack(
        "<4sBBBBQIqI",
        WKC_MAGIC,
        WKC_VERSION,
        msg_type,
        mime_type,
        flags,
        content_hash,
        sender_id & 0xFFFFFFFF,
        timestamp_ms,
        len(payload),
    )
    tag = wkc_compute_auth_tag(token, first32, payload) if token else (b"\x00" * 32)
    return first32 + tag


def wkc_build_ack(msg_type: int, status: int, content_hash: int, payload_len: int) -> bytes:
    return struct.pack(
        "<4sBBBBQI",
        WKC_MAGIC,
        WKC_VERSION,
        msg_type,
        status,
        0,
        content_hash,
        payload_len & 0xFFFFFFFF,
    )


def recv_exact(sock: socket.socket, n: int) -> Optional[bytes]:
    chunks = bytearray()
    while len(chunks) < n:
        try:
            part = sock.recv(n - len(chunks))
        except OSError:
            return None
        if not part:
            return None
        chunks.extend(part)
    return bytes(chunks)


def resolve_config_path(override: Optional[str] = None) -> Path:
    if override:
        return Path(override).expanduser()
    env = os.environ.get("WARPKM_CONFIG_PATH", "").strip()
    if env:
        return Path(env).expanduser()
    xdg = Path.home() / ".config" / "warpkm" / "config.json"
    if xdg.exists():
        return xdg
    legacy = Path.home() / ".warpkm" / "config.json"
    if legacy.exists():
        return legacy
    return xdg


# ---------------------------------------------------------------------------
# Platform Clipboard Backends
# ---------------------------------------------------------------------------


class MacPasteboardBackend:
    """Zero-dependency native macOS NSPasteboard bridge via ctypes + libobjc."""

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.objc = ctypes.CDLL("/usr/lib/libobjc.A.dylib")
        ctypes.CDLL("/System/Library/Frameworks/AppKit.framework/AppKit")

        self.objc.objc_getClass.restype = ctypes.c_void_p
        self.objc.objc_getClass.argtypes = [ctypes.c_char_p]
        self.objc.sel_registerName.restype = ctypes.c_void_p
        self.objc.sel_registerName.argtypes = [ctypes.c_char_p]

        self.msg_id = ctypes.CFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p)(("objc_msgSend", self.objc))
        self.msg_long = ctypes.CFUNCTYPE(ctypes.c_long, ctypes.c_void_p, ctypes.c_void_p)(("objc_msgSend", self.objc))
        self.msg_ulong = ctypes.CFUNCTYPE(ctypes.c_ulong, ctypes.c_void_p, ctypes.c_void_p)(("objc_msgSend", self.objc))
        self.msg_id_id = ctypes.CFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p)(("objc_msgSend", self.objc))
        self.msg_bool_id_id = ctypes.CFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p)(("objc_msgSend", self.objc))
        self.msg_id_bytes_len = ctypes.CFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_ulong)(("objc_msgSend", self.objc))
        self.msg_id_cstr = ctypes.CFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_char_p)(("objc_msgSend", self.objc))
        self.msg_cstr = ctypes.CFUNCTYPE(ctypes.c_char_p, ctypes.c_void_p, ctypes.c_void_p)(("objc_msgSend", self.objc))
        self.msg_id_ulong_id = ctypes.CFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_ulong, ctypes.c_void_p)(("objc_msgSend", self.objc))

        self.cls_pool = self.objc.objc_getClass(b"NSAutoreleasePool")
        self.cls_pb = self.objc.objc_getClass(b"NSPasteboard")
        self.cls_str = self.objc.objc_getClass(b"NSString")
        self.cls_data = self.objc.objc_getClass(b"NSData")
        self.cls_bmp = self.objc.objc_getClass(b"NSBitmapImageRep")
        self.cls_dict = self.objc.objc_getClass(b"NSDictionary")

        self.sel_alloc = self.objc.sel_registerName(b"alloc")
        self.sel_init = self.objc.sel_registerName(b"init")
        self.sel_drain = self.objc.sel_registerName(b"drain")
        self.sel_general = self.objc.sel_registerName(b"generalPasteboard")
        self.sel_change_count = self.objc.sel_registerName(b"changeCount")
        self.sel_clear = self.objc.sel_registerName(b"clearContents")
        self.sel_str_utf8 = self.objc.sel_registerName(b"stringWithUTF8String:")
        self.sel_utf8_str = self.objc.sel_registerName(b"UTF8String")
        self.sel_str_for_type = self.objc.sel_registerName(b"stringForType:")
        self.sel_set_str_for_type = self.objc.sel_registerName(b"setString:forType:")
        self.sel_data_for_type = self.objc.sel_registerName(b"dataForType:")
        self.sel_set_data_for_type = self.objc.sel_registerName(b"setData:forType:")
        self.sel_data_with_bytes = self.objc.sel_registerName(b"dataWithBytes:length:")
        self.sel_bytes = self.objc.sel_registerName(b"bytes")
        self.sel_length = self.objc.sel_registerName(b"length")
        self.sel_image_rep_data = self.objc.sel_registerName(b"imageRepWithData:")
        self.sel_rep_using_type = self.objc.sel_registerName(b"representationUsingType:properties:")
        self.sel_dict = self.objc.sel_registerName(b"dictionary")

        # NSBitmapImageFileTypePNG = 4
        self.ns_png_file_type = 4

    def _pool_push(self) -> int:
        return self.msg_id(self.msg_id(self.cls_pool, self.sel_alloc), self.sel_init)

    def _pool_pop(self, pool: int) -> None:
        if pool:
            self.msg_id(pool, self.sel_drain)

    def _nsstring(self, s: str) -> int:
        return self.msg_id_cstr(self.cls_str, self.sel_str_utf8, s.encode("utf-8"))

    def _nsdata_to_bytes(self, nsdata: int, max_len: int) -> Optional[bytes]:
        if not nsdata:
            return None
        length = int(self.msg_ulong(nsdata, self.sel_length))
        if length <= 0 or length > max_len:
            return None
        ptr = self.msg_id(nsdata, self.sel_bytes)
        if not ptr:
            return None
        return ctypes.string_at(ptr, length)

    def change_count(self) -> int:
        with self.lock:
            pool = self._pool_push()
            try:
                pb = self.msg_id(self.cls_pb, self.sel_general)
                return int(self.msg_long(pb, self.sel_change_count))
            finally:
                self._pool_pop(pool)

    def read(self) -> Optional[Tuple[int, bytes]]:
        with self.lock:
            pool = self._pool_push()
            try:
                pb = self.msg_id(self.cls_pb, self.sel_general)
                t_text = self._nsstring("public.utf8-plain-text")
                ns_str = self.msg_id_id(pb, self.sel_str_for_type, t_text)
                if ns_str:
                    raw_ptr = self.msg_cstr(ns_str, self.sel_utf8_str)
                    if raw_ptr:
                        raw = bytes(raw_ptr)
                        if 0 < len(raw) <= WKC_MAX_TEXT_BYTES:
                            return (WKC_MIME_TEXT_UTF8, raw)

                t_png = self._nsstring("public.png")
                ns_png = self.msg_id_id(pb, self.sel_data_for_type, t_png)
                png_bytes = self._nsdata_to_bytes(ns_png, WKC_MAX_IMAGE_BYTES)
                if png_bytes and len(png_bytes) > 8:
                    return (WKC_MIME_IMAGE_PNG, png_bytes)

                t_tiff = self._nsstring("public.tiff")
                ns_tiff = self.msg_id_id(pb, self.sel_data_for_type, t_tiff)
                if ns_tiff:
                    rep = self.msg_id_id(self.cls_bmp, self.sel_image_rep_data, ns_tiff)
                    if rep:
                        empty_dict = self.msg_id(self.cls_dict, self.sel_dict)
                        conv = self.msg_id_ulong_id(rep, self.sel_rep_using_type, self.ns_png_file_type, empty_dict)
                        conv_bytes = self._nsdata_to_bytes(conv, WKC_MAX_IMAGE_BYTES)
                        if conv_bytes and len(conv_bytes) > 8:
                            return (WKC_MIME_IMAGE_PNG, conv_bytes)
                return None
            finally:
                self._pool_pop(pool)

    def write(self, mime_type: int, payload: bytes) -> Tuple[bool, int]:
        with self.lock:
            pool = self._pool_push()
            try:
                pb = self.msg_id(self.cls_pb, self.sel_general)
                self.msg_long(pb, self.sel_clear)
                ok = False
                if mime_type == WKC_MIME_TEXT_UTF8:
                    ns_val = self.msg_id_cstr(self.cls_str, self.sel_str_utf8, payload)
                    t_text = self._nsstring("public.utf8-plain-text")
                    if ns_val:
                        ok = bool(self.msg_bool_id_id(pb, self.sel_set_str_for_type, ns_val, t_text))
                elif mime_type == WKC_MIME_IMAGE_PNG:
                    buf = ctypes.create_string_buffer(payload, len(payload))
                    ns_data = self.msg_id_bytes_len(self.cls_data, self.sel_data_with_bytes, ctypes.byref(buf), len(payload))
                    t_png = self._nsstring("public.png")
                    if ns_data:
                        ok = bool(self.msg_bool_id_id(pb, self.sel_set_data_for_type, ns_data, t_png))
                cc = int(self.msg_long(pb, self.sel_change_count))
                return (ok, cc)
            finally:
                self._pool_pop(pool)


class SubprocessClipboardBackend:
    """Fallback backend for Linux (wl-copy/xclip/xsel) and Windows."""

    def __init__(self) -> None:
        self._sys = platform.system().lower()
        self._seq = 0

    def change_count(self) -> int:
        # Always trigger read check on non-macOS polling fallback
        self._seq += 1
        return self._seq

    def read(self) -> Optional[Tuple[int, bytes]]:
        try:
            if self._sys == "darwin" and shutil.which("pbpaste"):
                raw = subprocess.check_output(["pbpaste"], timeout=2.0)
                return (WKC_MIME_TEXT_UTF8, raw) if raw else None
            if self._sys == "windows":
                raw = subprocess.check_output(
                    ["powershell", "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-Clipboard -Raw"],
                    timeout=3.0,
                )
                return (WKC_MIME_TEXT_UTF8, raw) if raw else None
            for cmd in (["wl-paste", "-n"], ["xclip", "-o", "-selection", "clipboard"], ["xsel", "-ob"]):
                if shutil.which(cmd[0]):
                    raw = subprocess.check_output(cmd, timeout=2.0)
                    return (WKC_MIME_TEXT_UTF8, raw) if raw else None
        except Exception:
            pass
        return None

    def write(self, mime_type: int, payload: bytes) -> Tuple[bool, int]:
        if mime_type != WKC_MIME_TEXT_UTF8:
            return (False, self._seq)
        try:
            if self._sys == "darwin" and shutil.which("pbcopy"):
                subprocess.run(["pbcopy"], input=payload, timeout=2.0, check=True)
                self._seq += 1
                return (True, self._seq)
            if self._sys == "windows":
                subprocess.run(
                    ["powershell", "-NoProfile", "-NonInteractive", "-Command", "[Console]::InputEncoding=[Text.Encoding]::UTF8; Set-Clipboard -Value ([Console]::In.ReadToEnd())"],
                    input=payload,
                    timeout=3.0,
                    check=True,
                )
                self._seq += 1
                return (True, self._seq)
            for cmd in (["wl-copy"], ["xclip", "-i", "-selection", "clipboard"], ["xsel", "-ib"]):
                if shutil.which(cmd[0]):
                    subprocess.run(cmd, input=payload, timeout=2.0, check=True)
                    self._seq += 1
                    return (True, self._seq)
        except Exception:
            pass
        return (False, self._seq)


def create_clipboard_backend() -> Any:
    if platform.system().lower() == "darwin":
        try:
            return MacPasteboardBackend()
        except Exception as e:
            log(f"[clipd] MacPasteboardBackend fallback to pbcopy/pbpaste: {e}")
    return SubprocessClipboardBackend()


# ---------------------------------------------------------------------------
# WKC1 Server & Live Watcher Daemon
# ---------------------------------------------------------------------------


class ClipDaemon:
    def __init__(
        self,
        cfg_path: Path,
        backend: Any,
        bind_host: str = "0.0.0.0",
        port_override: Optional[int] = None,
        token_override: Optional[str] = None,
        poll_interval_s: float = 0.15,
    ) -> None:
        self.cfg_path = cfg_path
        self.backend = backend
        self.bind_host = bind_host
        self.port_override = port_override
        self.token_override = token_override
        self.poll_interval_s = poll_interval_s
        self.sender_id = secrets.randbelow(0x7FFFFFFF) + 1

        self.cfg_lock = threading.Lock()
        self.state_lock = threading.Lock()
        self.stop_event = threading.Event()

        self._cfg: Dict[str, Any] = {}
        self._cfg_mtime: float = 0.0
        self.port: int = WKC_DEFAULT_PORT
        self.token: str = ""
        self.enabled: bool = True

        self._server_sock: Optional[socket.socket] = None
        self.bound_port: int = 0

        self._last_change_count: int = -1
        self._last_local_hash: int = 0
        self._last_local_mime: int = 0
        self._last_applied_hash: int = 0
        self._last_applied_at: float = 0.0
        self._last_acked_by_peer: Dict[str, int] = {}
        self._last_good_route_by_peer: Dict[str, Tuple[str, str, int]] = {}

        self.reload_config(force=True)

    def reload_config(self, force: bool = False) -> None:
        try:
            st = self.cfg_path.stat()
            if not force and st.st_mtime == self._cfg_mtime:
                return
            data = json.loads(self.cfg_path.read_text(encoding="utf-8"))
            self._cfg_mtime = st.st_mtime
        except Exception:
            if not force:
                return
            data = {}

        with self.cfg_lock:
            self._cfg = data
            p = int(data.get("ClipboardPort") or WKC_DEFAULT_PORT)
            if self.port_override is not None:
                p = self.port_override
            self.port = p if 0 <= p <= 65535 else WKC_DEFAULT_PORT
            tok = (self.token_override if self.token_override is not None else str(data.get("ClipboardToken") or os.environ.get("WARPKM_CLIP_TOKEN") or "")).strip()
            self.token = tok
            self.enabled = bool(data.get("Enabled", True)) and bool(data.get("ClipboardSync", True))

    def _peer_groups(self) -> List[Tuple[str, str, List[Tuple[str, str, int]]]]:
        with self.cfg_lock:
            c = dict(self._cfg)
            port = self.port

        groups: List[Tuple[str, str, List[Tuple[str, str, int]]]] = []

        def add_group(key: str, name: str, raw_routes: List[Tuple[str, Any]]) -> None:
            routes: List[Tuple[str, str, int]] = []
            seen = set()
            for tr, ip in raw_routes:
                s = str(ip or "").strip()
                if s and s not in seen:
                    seen.add(s)
                    routes.append((tr, s, port))
            if routes:
                groups.append((key, name, routes))

        add_group(
            "primary",
            str(c.get("PrimaryPeerName") or "primary"),
            [("usb4", c.get("Usb4PeerIp")), ("lan", c.get("LanPeerIp")), ("tailscale", c.get("TailscalePeerIp"))],
        )
        if bool(c.get("PixelEnabled", True)):
            add_group(
                "pixel",
                str(c.get("PixelPeerName") or "pixel"),
                [("lan", c.get("PixelLanIp")), ("tailscale", c.get("PixelTailscaleIp"))],
            )
        for ep in c.get("ExtraPeers") or []:
            if isinstance(ep, dict) and ep.get("Enabled", True):
                k = str(ep.get("Id") or ep.get("Name") or "extra").strip()
                n = str(ep.get("Name") or k).strip()
                add_group(k, n, [("usb4", ep.get("Usb4Ip")), ("lan", ep.get("LanIp")), ("tailscale", ep.get("TailscaleIp"))])
        return groups

    def _allowed_ips(self) -> set:
        ips = {"127.0.0.1"}
        for _, _, routes in self._peer_groups():
            for _, ip, _ in routes:
                ips.add(ip)
        return ips

    def _peer_key_for_ip(self, ip: str) -> Optional[str]:
        for key, _, routes in self._peer_groups():
            for _, rip, _ in routes:
                if rip == ip:
                    return key
        return None

    def start(self, watch: bool = True) -> None:
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind((self.bind_host, self.port))
        srv.listen(16)
        srv.settimeout(0.5)
        self._server_sock = srv
        self.bound_port = srv.getsockname()[1]

        # Seed initial clipboard silently without broadcasting on startup
        self._last_change_count = self.backend.change_count()
        init = self.backend.read()
        if init:
            mime, raw = init
            h = wkc_compute_hash(mime, raw)
            with self.state_lock:
                self._last_local_mime = mime
                self._last_local_hash = h

        log(f"[clipd] WKC1 TCP server listening on {self.bind_host}:{self.bound_port} (peers={len(self._peer_groups())} auth={bool(self.token)})")

        t_accept = threading.Thread(target=self._accept_loop, name="wkc-accept", daemon=True)
        t_accept.start()

        if watch:
            t_watch = threading.Thread(target=self._watch_loop, name="wkc-watch", daemon=True)
            t_watch.start()

    def stop(self) -> None:
        self.stop_event.set()
        if self._server_sock:
            try:
                self._server_sock.close()
            except OSError:
                pass
            self._server_sock = None

    def _accept_loop(self) -> None:
        srv = self._server_sock
        while not self.stop_event.is_set() and srv is not None:
            try:
                conn, addr = srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=self._handle_conn, args=(conn, addr[0]), daemon=True).start()

    def _handle_conn(self, conn: socket.socket, remote_ip: str) -> None:
        with conn:
            try:
                conn.settimeout(10.0)
                conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                self.reload_config()
                with self.cfg_lock:
                    tok = self.token
                    en = self.enabled

                if remote_ip not in self._allowed_ips():
                    log(f"[clipd] RX rejected non-allowlisted IP {remote_ip}")
                    return

                hdr = recv_exact(conn, WKC_HEADER_SIZE)
                if not hdr or hdr[:4] != WKC_MAGIC or hdr[4] != WKC_VERSION:
                    return

                _, _, msg_type, mime_type, flags, content_hash, remote_sid, _ts_ms, payload_len = struct.unpack(
                    "<4sBBBBQIqI", hdr[:32]
                )
                max_len = WKC_MAX_IMAGE_BYTES if mime_type == WKC_MIME_IMAGE_PNG else WKC_MAX_TEXT_BYTES
                if payload_len > max_len:
                    conn.sendall(wkc_build_ack(WKC_MSG_ACK, WKC_ACK_ERROR, content_hash, payload_len))
                    return

                payload = recv_exact(conn, payload_len) if payload_len > 0 else b""
                if payload is None:
                    return

                if tok:
                    has_auth = (flags & WKC_FLAG_AUTHENTICATED) != 0
                    expected = wkc_compute_auth_tag(tok, hdr[:32], payload)
                    if not has_auth or not hmac.compare_digest(expected, hdr[32:64]):
                        log(f"[clipd] RX auth failed from {remote_ip}")
                        resp_t = WKC_MSG_PONG if msg_type == WKC_MSG_PING else WKC_MSG_ACK
                        conn.sendall(wkc_build_ack(resp_t, WKC_ACK_REJECTED_AUTH, content_hash, payload_len))
                        return
                    # P2 Replay Defense: enforce +/- 60s timestampMs freshness window (covered by HMAC)
                    now_ms = int(time.time() * 1000)
                    if _ts_ms > 0 and abs(now_ms - _ts_ms) > 60_000:
                        log(f"[clipd] RX replay/skew rejected from {remote_ip} (skew={now_ms - _ts_ms}ms)")
                        resp_t = WKC_MSG_PONG if msg_type == WKC_MSG_PING else WKC_MSG_ACK
                        conn.sendall(wkc_build_ack(resp_t, WKC_ACK_REJECTED_AUTH, content_hash, payload_len))
                        return

                if msg_type == WKC_MSG_PING:
                    conn.sendall(wkc_build_ack(WKC_MSG_PONG, WKC_ACK_APPLIED, content_hash, 0))
                    return
                if msg_type != WKC_MSG_PUSH:
                    return

                if not en:
                    conn.sendall(wkc_build_ack(WKC_MSG_ACK, WKC_ACK_REJECTED_DISABLED, content_hash, payload_len))
                    return

                if remote_sid == self.sender_id or not payload:
                    conn.sendall(wkc_build_ack(WKC_MSG_ACK, WKC_ACK_DUPLICATE, content_hash, payload_len))
                    return

                computed = wkc_compute_hash(mime_type, payload)
                if content_hash != 0 and computed != content_hash:
                    conn.sendall(wkc_build_ack(WKC_MSG_ACK, WKC_ACK_ERROR, computed, payload_len))
                    return
                content_hash = computed

                force = (flags & WKC_FLAG_FORCE_APPLY) != 0
                peer_key = self._peer_key_for_ip(remote_ip)
                with self.state_lock:
                    is_dup = (not force) and (self._last_local_hash == content_hash) and (self._last_local_mime == mime_type)
                    if peer_key:
                        self._last_acked_by_peer[peer_key] = content_hash

                if is_dup:
                    conn.sendall(wkc_build_ack(WKC_MSG_ACK, WKC_ACK_DUPLICATE, content_hash, payload_len))
                    return

                with self.state_lock:
                    self._last_applied_hash = content_hash
                    self._last_applied_at = time.monotonic()
                    self._last_local_hash = content_hash
                    self._last_local_mime = mime_type

                ok, new_cc = self.backend.write(mime_type, payload)
                with self.state_lock:
                    self._last_change_count = new_cc

                status = WKC_ACK_APPLIED if ok else WKC_ACK_ERROR
                mime_label = "image/png" if mime_type == WKC_MIME_IMAGE_PNG else "text/utf8"
                log(f"[clipd] RX {mime_label} {len(payload)}B from {remote_ip} ({peer_key or 'peer'}) -> {ACK_NAMES.get(status, 'error')}")
                conn.sendall(wkc_build_ack(WKC_MSG_ACK, status, content_hash, payload_len))
            except Exception:
                pass

    def _watch_loop(self) -> None:
        cfg_tick = 0
        while not self.stop_event.wait(self.poll_interval_s):
            cfg_tick += 1
            if cfg_tick >= 20:
                cfg_tick = 0
                self.reload_config()

            with self.cfg_lock:
                en = self.enabled
            if not en:
                continue

            cc = self.backend.change_count()
            with self.state_lock:
                prev_cc = self._last_change_count
            if cc == prev_cc:
                continue
            with self.state_lock:
                self._last_change_count = cc

            item = self.backend.read()
            if not item:
                continue
            mime_type, payload = item
            if not payload:
                continue
            h = wkc_compute_hash(mime_type, payload)

            with self.state_lock:
                if h == self._last_applied_hash and (time.monotonic() - self._last_applied_at) < 4.0:
                    self._last_local_hash = h
                    self._last_local_mime = mime_type
                    continue
                if h == self._last_local_hash and mime_type == self._last_local_mime:
                    continue
                self._last_local_hash = h
                self._last_local_mime = mime_type

            self._broadcast_async(mime_type, payload, h)

    def _broadcast_async(self, mime_type: int, payload: bytes, content_hash: int) -> None:
        for peer_key, peer_name, routes in self._peer_groups():
            if peer_key == "pixel" and mime_type != WKC_MIME_TEXT_UTF8:
                continue
            threading.Thread(
                target=self._push_with_retry,
                args=(peer_key, peer_name, routes, mime_type, payload, content_hash),
                daemon=True,
            ).start()

    def _push_with_retry(
        self,
        peer_key: str,
        peer_name: str,
        routes: List[Tuple[str, str, int]],
        mime_type: int,
        payload: bytes,
        content_hash: int,
    ) -> None:
        ok, status = self.push_to_routes(peer_key, peer_name, routes, mime_type, payload, content_hash, force=False)
        if not ok and status not in ("rejected_auth", "rejected_disabled"):
            time.sleep(0.65)
            with self.state_lock:
                still_same = self._last_local_hash == content_hash
                acked = self._last_acked_by_peer.get(peer_key) == content_hash
            if still_same and not acked:
                self.push_to_routes(peer_key, peer_name, routes, mime_type, payload, content_hash, force=False)

    def push_to_routes(
        self,
        peer_key: str,
        peer_name: str,
        routes: List[Tuple[str, str, int]],
        mime_type: int,
        payload: bytes,
        content_hash: int,
        force: bool = False,
    ) -> Tuple[bool, str]:
        with self.cfg_lock:
            tok = self.token
        flags = WKC_FLAG_FORCE_APPLY if force else 0
        hdr = wkc_build_push_header(
            WKC_MSG_PUSH,
            mime_type,
            flags,
            content_hash,
            self.sender_id,
            int(time.time() * 1000),
            payload,
            tok,
        )
        with self.state_lock:
            sticky = self._last_good_route_by_peer.get(peer_key)
        ordered_routes = list(routes)
        if sticky and sticky in ordered_routes:
            ordered_routes.remove(sticky)
            ordered_routes.insert(0, sticky)

        last_status = "unreachable"
        for transport, ip, port in ordered_routes:
            timeout = 1.3 if transport == "tailscale" else 0.45
            t0 = time.monotonic()
            try:
                with socket.create_connection((ip, port), timeout=timeout) as s:
                    s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                    s.settimeout(8.0 if len(payload) > 262_144 else 3.5)
                    s.sendall(hdr)
                    if payload:
                        s.sendall(payload)
                    ack = recv_exact(s, WKC_ACK_SIZE)
                    if not ack or ack[:4] != WKC_MAGIC or ack[5] != WKC_MSG_ACK:
                        last_status = "invalid_ack"
                        continue
                    status_code = ack[6]
                    status_name = ACK_NAMES.get(status_code, "error")
                    if status_code in (WKC_ACK_APPLIED, WKC_ACK_DUPLICATE):
                        with self.state_lock:
                            self._last_acked_by_peer[peer_key] = content_hash
                            self._last_good_route_by_peer[peer_key] = (transport, ip, port)
                        ms = (time.monotonic() - t0) * 1000.0
                        mime_label = "image/png" if mime_type == WKC_MIME_IMAGE_PNG else "text/utf8"
                        log(f"[clipd] TX {mime_label} {len(payload)}B -> {peer_name} ({transport}:{ip}) ACK={status_name} ({ms:.1f}ms)")
                        return (True, status_name)
                    last_status = status_name
                    if status_code in (WKC_ACK_REJECTED_AUTH, WKC_ACK_REJECTED_DISABLED):
                        log(f"[clipd] TX -> {peer_name} ({ip}) rejected: {status_name}")
                        return (False, status_name)
            except Exception as exc:
                last_status = type(exc).__name__
        return (False, last_status)


def run_self_test() -> int:
    class MemBackend:
        def __init__(self) -> None:
            self.cc = 0
            self.item: Optional[Tuple[int, bytes]] = None

        def change_count(self) -> int:
            return self.cc

        def read(self) -> Optional[Tuple[int, bytes]]:
            return self.item

        def write(self, mime_type: int, payload: bytes) -> Tuple[bool, int]:
            self.item = (mime_type, payload)
            self.cc += 1
            return (True, self.cc)

    tok = "self-test-hmac-secret-42"
    b_srv = MemBackend()
    b_cli = MemBackend()
    srv = ClipDaemon(Path("/nonexistent"), b_srv, bind_host="127.0.0.1", port_override=0, token_override=tok)
    srv.start(watch=False)
    try:
        cli = ClipDaemon(Path("/nonexistent"), b_cli, bind_host="127.0.0.1", port_override=srv.bound_port, token_override=tok)
        long_text = ("WarpKM WKC1 🚀 self-test payload — " * 300).encode("utf-8")
        h = wkc_compute_hash(WKC_MIME_TEXT_UTF8, long_text)
        routes = [("lan", "127.0.0.1", srv.bound_port)]

        ok1, st1 = cli.push_to_routes("srv", "srv", routes, WKC_MIME_TEXT_UTF8, long_text, h)
        assert ok1 and st1 == "applied", f"expected applied, got {ok1} {st1}"
        assert b_srv.item == (WKC_MIME_TEXT_UTF8, long_text), "payload mismatch"

        ok2, st2 = cli.push_to_routes("srv", "srv", routes, WKC_MIME_TEXT_UTF8, long_text, h)
        assert ok2 and st2 == "duplicate", f"expected duplicate, got {ok2} {st2}"

        bad_cli = ClipDaemon(Path("/nonexistent"), b_cli, bind_host="127.0.0.1", port_override=srv.bound_port, token_override="wrong")
        ok3, st3 = bad_cli.push_to_routes("srv", "srv", routes, WKC_MIME_TEXT_UTF8, b"bad", wkc_compute_hash(WKC_MIME_TEXT_UTF8, b"bad"))
        assert (not ok3) and st3 == "rejected_auth", f"expected rejected_auth, got {ok3} {st3}"
        print(json.dumps({"ok": True, "tested_bytes": len(long_text), "port": srv.bound_port, "auth_verified": True}))
        return 0
    finally:
        srv.stop()


def main() -> int:
    parser = argparse.ArgumentParser(description="WarpKM WKC1 reliable real-time clipboard sync daemon")
    parser.add_argument("--config", help="Path to config.json (default ~/.config/warpkm/config.json)")
    parser.add_argument("--bind", default="0.0.0.0", help="Bind IP (default 0.0.0.0)")
    parser.add_argument("--port", type=int, default=None, help="Override WKC1 TCP port (default 48891)")
    parser.add_argument("--self-test", action="store_true", help="Run isolated loopback self-test and exit")
    args = parser.parse_args()

    if args.self_test:
        return run_self_test()

    cfg_path = resolve_config_path(args.config)
    backend = create_clipboard_backend()
    daemon = ClipDaemon(cfg_path, backend, bind_host=args.bind, port_override=args.port)
    daemon.start(watch=True)

    def _sig(_signum: int, _frame: Any) -> None:
        daemon.stop()

    signal.signal(signal.SIGINT, _sig)
    signal.signal(signal.SIGTERM, _sig)

    while not daemon.stop_event.wait(1.0):
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
