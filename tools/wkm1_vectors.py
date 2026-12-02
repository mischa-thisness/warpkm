#!/usr/bin/env python3
"""Reference encoder for the WKM1 wire protocol and generator of spec/wkm1-vectors.json.

    python3 tools/wkm1_vectors.py           # check that spec/wkm1-vectors.json is up to date
    python3 tools/wkm1_vectors.py --write   # regenerate it after a deliberate protocol change

The vectors are the language-neutral half of spec/wkm1.md. Each implementation replays them
in its own test suite (peer/spec_vectors_test.go, macos/Tests/WarpKMTests/SpecVectorTests.swift,
mcp/warpkm_mcp.py --self-test), so a change made in one language and missed in another fails
there. This file is written from the spec, independently of those implementations, on purpose:
do not import their code here.

Standard library only.
"""

from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import struct
import sys
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

ROOT = Path(__file__).resolve().parent.parent
VECTORS = ROOT / "spec" / "wkm1-vectors.json"

MAGIC = 0x574B
VERSION = 1
VERSION_SEALED = 3
HEADER_SIZE = 20
DEFAULT_PORT = 48890
NONCE_SIZE = 8
TAG_SIZE = 16
TRAILER_SIZE = NONCE_SIZE + 8 + TAG_SIZE
MAX_SKEW_MS = 30_000
KEYSTREAM_LABEL = b"WKM1-ENC"
MAX_CLIPBOARD_BYTES = 1350
REPLAY_WINDOW = 64

MSG = {
    "HELLO": 0x01,
    "HELLO_ACK": 0x02,
    "ENTER": 0x03,
    "LEAVE": 0x04,
    "MOUSE_REL": 0x05,
    "MOUSE_BTN": 0x06,
    "MOUSE_WHEEL": 0x07,
    "KEY": 0x08,
    "RELEASE_ALL": 0x09,
    "PING": 0x0A,
    "PONG": 0x0B,
    "CLIPBOARD_TEXT": 0x0C,
    "ROLE_SYNC": 0x0D,
    "ENTER_ACK": 0x0E,
}

# Fixed test inputs. Never use these values as a real PairingSecret.
VECTOR_KEY = bytes(range(32))
VECTOR_NONCE = bytes(range(0xA0, 0xA8))
VECTOR_WALL_MS = 1767225600000


def header(msg_type: int, seq: int, ts_ns: int, session: int, version: int = VERSION) -> bytes:
    return struct.pack("<HBBIQI", MAGIC, version, msg_type, seq, ts_ns, session)


def encode(name: str, f: Dict[str, Any]) -> bytes:
    """Encode one message from its field dictionary, following spec/wkm1.md section 3."""
    h = header(MSG[name], f["seq"], f["timestamp_ns"], f["session_id"])
    if name in ("HELLO", "HELLO_ACK"):
        return h + struct.pack("<BBHHBBI", f["role"], f["transport"], f["screen_w"], f["screen_h"], f["os"], f["flags"], 0)
    if name in ("ENTER", "LEAVE"):
        return h + struct.pack("<BBH", f["edge"], f["flags"], f["norm_pos"])
    if name == "ENTER_ACK":
        return h + struct.pack("<I", f["enter_seq"])
    if name == "MOUSE_REL":
        return h + struct.pack("<hhBB", f["dx"], f["dy"], f["buttons"], 0)
    if name == "MOUSE_BTN":
        return h + struct.pack("<BB", f["button"], 1 if f["down"] else 0)
    if name == "MOUSE_WHEEL":
        return h + struct.pack("<hhB", f["dx"], f["dy"], f["flags"])
    if name == "KEY":
        return h + struct.pack("<HBB", f["hid_usage"], 1 if f["down"] else 0, f["mods"])
    if name == "RELEASE_ALL":
        return h
    if name == "PING":
        return h + struct.pack("<IQ", f["bench_id"], f["client_send_ns"])
    if name == "PONG":
        return h + struct.pack("<IQI", f["bench_id"], f["client_send_ns"], f["peer_proc_us"])
    if name == "CLIPBOARD_TEXT":
        return h + utf8_safe_prefix(f["text"], MAX_CLIPBOARD_BYTES)
    if name == "ROLE_SYNC":
        return h + struct.pack("<BB", f["role"], f["edge"])
    raise ValueError(name)


def utf8_safe_prefix(text: str, max_bytes: int) -> bytes:
    """The longest prefix of text's UTF-8 encoding that fits max_bytes without splitting a character."""
    raw = text.encode("utf-8")
    if len(raw) <= max_bytes:
        return raw
    end = max_bytes
    while end > 0 and (raw[end] & 0xC0) == 0x80:
        end -= 1
    return raw[:end]


def keystream_xor(key: bytes, nonce_and_clock: bytes, data: bytes) -> bytes:
    out = bytearray(data)
    for block in range((len(data) + 31) // 32):
        stream = hmac.new(key, KEYSTREAM_LABEL + nonce_and_clock + struct.pack("<I", block), hashlib.sha256).digest()
        for i in range(block * 32, min(len(data), block * 32 + 32)):
            out[i] ^= stream[i - block * 32]
    return bytes(out)


def seal(pkt: bytes, key: bytes, wall_ms: int, nonce: bytes) -> bytes:
    nonce_and_clock = nonce + struct.pack("<Q", wall_ms)
    body = pkt[:2] + bytes([VERSION_SEALED]) + pkt[3:HEADER_SIZE] + keystream_xor(key, nonce_and_clock, pkt[HEADER_SIZE:]) + nonce_and_clock
    return body + hmac.new(key, body, hashlib.sha256).digest()[:TAG_SIZE]


def replay_accept(state: Dict[int, List[int]], session: int, seq: int) -> bool:
    """Sliding 64-entry window per session (spec/wkm1.md section 4.4); state maps session -> [max_seq, bitmap]."""
    if session not in state:
        state[session] = [seq, 1]
        return True
    max_seq, bitmap = state[session]
    diff = (seq - max_seq) & 0xFFFFFFFF
    if diff >= 0x80000000:
        diff -= 0x100000000
    if diff > 0:
        bitmap = 1 if diff >= REPLAY_WINDOW else ((bitmap << diff) | 1) & 0xFFFFFFFFFFFFFFFF
        state[session] = [seq, bitmap]
        return True
    off = -diff
    if off >= REPLAY_WINDOW or bitmap & (1 << off):
        return False
    state[session] = [max_seq, bitmap | (1 << off)]
    return True


def base(seq: int, msg_ts: int = 0x0102030405060708, session: int = 0xCAFEBABE) -> Dict[str, Any]:
    return {"seq": seq, "timestamp_ns": msg_ts, "session_id": session}


def message_cases() -> List[Tuple[str, str, Dict[str, Any]]]:
    """(case name, message name, fields). Field names are the ones spec/wkm1.md uses."""
    return [
        ("hello_client_accepts_control", "HELLO", {**base(1), "role": 0, "transport": 2, "screen_w": 2560, "screen_h": 1600, "os": 3, "flags": 0x81}),
        ("hello_legacy_no_flags", "HELLO", {**base(2), "role": 1, "transport": 1, "screen_w": 3360, "screen_h": 1890, "os": 1, "flags": 0x00}),
        ("hello_ack_android_busy", "HELLO_ACK", {**base(3), "role": 0, "transport": 3, "screen_w": 1080, "screen_h": 2404, "os": 4, "flags": 0x80}),
        ("enter_right_middle", "ENTER", {**base(7), "edge": 1, "flags": 0, "norm_pos": 0x8000}),
        ("enter_bottom_max", "ENTER", {**base(8), "edge": 3, "flags": 0, "norm_pos": 0xFFFF}),
        ("leave_left_top", "LEAVE", {**base(9), "edge": 0, "flags": 0, "norm_pos": 0}),
        ("leave_rejected", "LEAVE", {**base(10), "edge": 0, "flags": 0x01, "norm_pos": 0x8000}),
        ("enter_ack", "ENTER_ACK", {**base(11), "enter_seq": 0xA1B2C3D4}),
        ("mouse_rel_negative", "MOUSE_REL", {**base(12), "dx": -17, "dy": 29, "buttons": 0x05}),
        ("mouse_rel_extremes", "MOUSE_REL", {**base(13), "dx": -32768, "dy": 32767, "buttons": 0}),
        ("mouse_btn_x1_down", "MOUSE_BTN", {**base(14), "button": 3, "down": True}),
        ("mouse_btn_left_up", "MOUSE_BTN", {**base(15), "button": 0, "down": False}),
        ("mouse_wheel_hires", "MOUSE_WHEEL", {**base(16), "dx": -3, "dy": 12, "flags": 1}),
        ("key_a_down", "KEY", {**base(17), "hid_usage": 0x04, "down": True, "mods": 0}),
        ("key_media_play_up", "KEY", {**base(18), "hid_usage": 0xE8, "down": False, "mods": 0}),
        ("release_all", "RELEASE_ALL", base(19)),
        ("ping", "PING", {**base(20), "bench_id": 0x01020304, "client_send_ns": 999}),
        ("pong", "PONG", {**base(21), "bench_id": 0x01020304, "client_send_ns": 999, "peer_proc_us": 15}),
        ("clipboard_ascii", "CLIPBOARD_TEXT", {**base(22), "text": "hello-warpkm"}),
        ("clipboard_multibyte", "CLIPBOARD_TEXT", {**base(23), "text": "Grüße ✓ \U0001F600"}),
        ("role_sync_host_right", "ROLE_SYNC", {**base(24), "role": 1, "edge": 1}),
        ("seq_and_session_max", "RELEASE_ALL", {"seq": 0xFFFFFFFF, "timestamp_ns": 0xFFFFFFFFFFFFFFFF, "session_id": 0xFFFFFFFF}),
    ]


def build() -> Dict[str, Any]:
    messages = []
    for case, name, fields in message_cases():
        pkt = encode(name, fields)
        messages.append({"name": case, "type": name, "type_code": MSG[name], "fields": fields, "size": len(pkt), "hex": pkt.hex()})

    good = encode("ENTER", {**base(7), "edge": 1, "flags": 0, "norm_pos": 0x8000})
    bad_magic = bytearray(good)
    bad_magic[0] = 0x00
    bad_version = bytearray(good)
    bad_version[2] = 2
    header_errors = [
        {"name": "empty", "hex": "", "error": "short"},
        {"name": "one_byte_short", "hex": good[: HEADER_SIZE - 1].hex(), "error": "short"},
        {"name": "bad_magic", "hex": bytes(bad_magic).hex(), "error": "bad_magic"},
        {"name": "byte_swapped_magic", "hex": (b"WK" + good[2:]).hex(), "error": "bad_magic"},
        {"name": "unknown_version_2", "hex": bytes(bad_version).hex(), "error": "bad_version"},
        {"name": "sealed_version_without_open", "hex": (good[:2] + bytes([VERSION_SEALED]) + good[3:]).hex(), "error": "bad_version"},
    ]

    clip70 = header(MSG["CLIPBOARD_TEXT"], 9, 1, 0xCAFEBABE) + b"x" * 70
    sealed_cases = []
    for case, pkt in (("enter", good), ("clipboard_70_bytes_three_blocks", clip70), ("release_all_empty_payload", encode("RELEASE_ALL", base(19)))):
        sealed_cases.append({"name": case, "plain_hex": pkt.hex(), "sealed_hex": seal(pkt, VECTOR_KEY, VECTOR_WALL_MS, VECTOR_NONCE).hex()})

    sealed_enter = seal(good, VECTOR_KEY, VECTOR_WALL_MS, VECTOR_NONCE)
    tampered_payload = bytearray(sealed_enter)
    tampered_payload[22] ^= 0x01
    tampered_nonce = bytearray(sealed_enter)
    tampered_nonce[len(good)] ^= 0x01
    tampered_tag = bytearray(sealed_enter)
    tampered_tag[-1] ^= 0x01
    old_auth_v2 = bytearray(sealed_enter)
    old_auth_v2[2] = 2
    open_errors = [
        {"name": "tampered_payload", "hex": bytes(tampered_payload).hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "bad_tag"},
        {"name": "tampered_nonce", "hex": bytes(tampered_nonce).hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "bad_tag"},
        {"name": "tampered_tag", "hex": bytes(tampered_tag).hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "bad_tag"},
        {"name": "wrong_key", "hex": sealed_enter.hex(), "key": "zero", "now_ms": VECTOR_WALL_MS, "error": "bad_tag"},
        {"name": "clock_too_old", "hex": sealed_enter.hex(), "key": "vector", "now_ms": VECTOR_WALL_MS + MAX_SKEW_MS + 1, "error": "clock_skew"},
        {"name": "clock_too_new", "hex": sealed_enter.hex(), "key": "vector", "now_ms": VECTOR_WALL_MS - MAX_SKEW_MS - 1, "error": "clock_skew"},
        {"name": "old_authenticated_only_version_2", "hex": bytes(old_auth_v2).hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "wrong_version"},
        {"name": "plain_datagram_with_key", "hex": good.hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "wrong_version"},
        {"name": "sealed_datagram_without_key", "hex": sealed_enter.hex(), "key": "none", "now_ms": VECTOR_WALL_MS, "error": "wrong_version"},
        {"name": "truncated_trailer", "hex": sealed_enter[: HEADER_SIZE + TRAILER_SIZE - 1].hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "truncated"},
        {"name": "short_header", "hex": sealed_enter[: HEADER_SIZE - 1].hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "truncated"},
        {"name": "bad_magic", "hex": (b"\x00\x00" + sealed_enter[2:]).hex(), "key": "vector", "now_ms": VECTOR_WALL_MS, "error": "bad_magic"},
    ]
    open_ok = [
        {"name": "skew_limit_old", "hex": sealed_enter.hex(), "key": "vector", "now_ms": VECTOR_WALL_MS + MAX_SKEW_MS, "plain_hex": good.hex()},
        {"name": "skew_limit_new", "hex": sealed_enter.hex(), "key": "vector", "now_ms": VECTOR_WALL_MS - MAX_SKEW_MS, "plain_hex": good.hex()},
        {"name": "plain_without_key", "hex": good.hex(), "key": "none", "now_ms": 0, "plain_hex": good.hex()},
    ]

    replay_sequences = []
    for case, steps in (
        ("window_and_duplicates", [(1, 100), (1, 100), (1, 101), (1, 99), (1, 99), (1, 165), (1, 101), (2, 101), (1, 0xFFFFFFFF)]),
        ("uint32_wraparound", [(9, 0xFFFFFFFF), (9, 0), (9, 0xFFFFFFFF), (9, 1), (9, 0xFFFFFFFE)]),
        ("window_edge", [(3, 1000), (3, 937), (3, 936), (3, 937)]),
    ):
        state: Dict[int, List[int]] = {}
        replay_sequences.append({"name": case, "steps": [{"session": s, "seq": q, "accept": replay_accept(state, s, q)} for s, q in steps]})

    truncation = []
    for case, text, limit in (
        ("fits", "hello", MAX_CLIPBOARD_BYTES),
        ("ascii_cut", "x" * 1400, MAX_CLIPBOARD_BYTES),
        ("two_byte_char_on_boundary", "x" * 1349 + "é", MAX_CLIPBOARD_BYTES),
        ("three_byte_char_on_boundary", "x" * 1348 + "✓", MAX_CLIPBOARD_BYTES),
        ("four_byte_char_on_boundary", "x" * 1347 + "\U0001F600", MAX_CLIPBOARD_BYTES),
        ("exact_fit_multibyte", "x" * 1346 + "\U0001F600", MAX_CLIPBOARD_BYTES),
        ("small_limit", "ééé", 5),
    ):
        out = utf8_safe_prefix(text, limit)
        truncation.append({"name": case, "text": text, "max_bytes": limit, "prefix_len": len(out), "prefix_sha256": hashlib.sha256(out).hexdigest()})

    hello_flags = [
        {"flags": 0x00, "accepts_control": True, "acks_enter": False},
        {"flags": 0x80, "accepts_control": False, "acks_enter": True},
        {"flags": 0x81, "accepts_control": True, "acks_enter": True},
        {"flags": 0x01, "accepts_control": True, "acks_enter": False},
    ]

    return {
        "$comment": "Generated by tools/wkm1_vectors.py from spec/wkm1.md. Do not edit by hand: change the spec and the generator, run `python3 tools/wkm1_vectors.py --write`, then make every implementation pass.",
        "protocol": "WKM1",
        "constants": {
            "magic": MAGIC,
            "version": VERSION,
            "version_sealed": VERSION_SEALED,
            "header_size": HEADER_SIZE,
            "default_port": DEFAULT_PORT,
            "max_clipboard_bytes": MAX_CLIPBOARD_BYTES,
            "sealed_nonce_size": NONCE_SIZE,
            "sealed_tag_size": TAG_SIZE,
            "sealed_trailer_size": TRAILER_SIZE,
            "sealed_max_skew_ms": MAX_SKEW_MS,
            "replay_window": REPLAY_WINDOW,
            "message_types": MSG,
        },
        "messages": messages,
        "header_errors": header_errors,
        "sealed": {
            "key_hex": VECTOR_KEY.hex(),
            "nonce_hex": VECTOR_NONCE.hex(),
            "wall_ms": VECTOR_WALL_MS,
            "cases": sealed_cases,
            "open_ok": open_ok,
            "open_errors": open_errors,
        },
        "replay": replay_sequences,
        "clipboard_truncation": truncation,
        "hello_flags": hello_flags,
    }


def render(data: Dict[str, Any]) -> str:
    return json.dumps(data, indent=1, ensure_ascii=True) + "\n"


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--write", action="store_true", help="rewrite spec/wkm1-vectors.json")
    args = parser.parse_args(argv)
    text = render(build())
    if args.write:
        VECTORS.write_text(text, encoding="utf-8", newline="\n")
        print(f"wrote {VECTORS.relative_to(ROOT).as_posix()}")
        return 0
    try:
        current = VECTORS.read_text(encoding="utf-8").replace("\r\n", "\n")
    except OSError as exc:
        print(f"wkm1_vectors: cannot read {VECTORS}: {exc}", file=sys.stderr)
        return 1
    if current != text:
        print("wkm1_vectors: spec/wkm1-vectors.json is out of date; run `python3 tools/wkm1_vectors.py --write`", file=sys.stderr)
        return 1
    print("spec/wkm1-vectors.json matches the reference encoder")
    return 0


if __name__ == "__main__":
    sys.exit(main())
