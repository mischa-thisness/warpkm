#!/usr/bin/env python3
"""Black-box conformance check for a WarpKM MCP/REST server (spec/mcp.md).

Replays spec/mcp-conformance.json against a running server and checks its tools/list,
resources/list and prompts/list against the contract in spec/mcp-tools.json:

    python3 tools/mcp_conformance.py --server python --base-url http://127.0.0.1:18433

By default only read-only cases run, so it is safe against a real installation. --isolated
also runs the cases that need the throwaway config described in the fixtures file ("seed_config")
and the ones that change config.json (they end by switching the server off with
agent_mcp_enabled=false). Use --isolated only against a server started on a temporary config.

`python3 mcp/warpkm_mcp.py --self-test` runs this in isolated mode against the Python server, and
peer/mcp_conformance_test.go replays the same fixtures against the Go server. Standard library only.
"""

from __future__ import annotations

import argparse
import json
import sys
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

ROOT = Path(__file__).resolve().parent.parent
FIXTURES = ROOT / "spec" / "mcp-conformance.json"
CONTRACT = ROOT / "spec" / "mcp-tools.json"
SERVERS = ("go", "python", "swift", "csharp")

_MISSING = object()


def load_json(path: Path) -> Any:
    return json.loads(path.read_text(encoding="utf-8"))


def lookup(doc: Any, path: str) -> Any:
    """Follow a dotted path through objects (and lists, by index); _MISSING when absent."""
    cur = doc
    for part in path.split("."):
        if isinstance(cur, dict) and part in cur:
            cur = cur[part]
        elif isinstance(cur, list) and part.isdigit() and int(part) < len(cur):
            cur = cur[int(part)]
        else:
            return _MISSING
    return cur


def match_value(actual: Any, expected: Any) -> bool:
    if isinstance(expected, dict) and "$len" in expected:
        return isinstance(actual, (list, dict, str)) and len(actual) == expected["$len"]
    if isinstance(expected, dict) and "$exists" in expected:
        return (actual is not _MISSING) == bool(expected["$exists"])
    if isinstance(expected, bool) or isinstance(actual, bool):
        return actual is expected
    return bool(actual == expected)


def check_tools_contract(tools: Any, contract: Dict[str, Any]) -> List[str]:
    """Differences between a tools/list result and spec/mcp-tools.json."""
    problems: List[str] = []
    if not isinstance(tools, list):
        return ["tools/list result.tools is not a list"]
    by_name = {t.get("name"): t for t in tools if isinstance(t, dict)}
    want = {t["name"]: t for t in contract["tools"]}
    for extra in sorted(set(by_name) - set(want)):
        problems.append(f"{extra}: not in spec/mcp-tools.json")
    for name, spec in want.items():
        tool = by_name.get(name)
        if tool is None:
            problems.append(f"{name}: missing")
            continue
        ann = tool.get("annotations") or {}
        for hint in ("readOnlyHint", "destructiveHint", "idempotentHint"):
            if ann.get(hint) is not spec[hint]:
                problems.append(f"{name}: annotations.{hint} = {ann.get(hint)!r}, contract {spec[hint]!r}")
        schema = tool.get("inputSchema") or {}
        props = schema.get("properties") or {}
        if sorted(schema.get("required") or []) != sorted(spec["required"]):
            problems.append(f"{name}: required = {schema.get('required')}, contract {spec['required']}")
        missing = [p for p in spec["properties"] if p not in props]
        if missing:
            problems.append(f"{name}: missing properties {missing}")
        if "actions" in spec:
            enum = (props.get("action") or {}).get("enum")
            if sorted(enum or []) != sorted(spec["actions"]):
                problems.append(f"{name}: action enum = {enum}, contract {spec['actions']}")
    return problems


def check_named_list(items: Any, key: str, expected: List[str], label: str) -> List[str]:
    if not isinstance(items, list):
        return [f"{label} is not a list"]
    got = sorted(str(i.get(key)) for i in items if isinstance(i, dict))
    return [] if got == sorted(expected) else [f"{label} = {got}, contract {sorted(expected)}"]


def http_request(base_url: str, req: Dict[str, Any], token: Optional[str]) -> Tuple[int, Dict[str, str], bytes]:
    headers = {"Accept": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    headers.update(req.get("headers") or {})
    data = None
    if "body" in req:
        data = json.dumps(req["body"]).encode("utf-8")
        headers["Content-Type"] = "application/json"
    r = urllib.request.Request(base_url.rstrip("/") + req["path"], data=data, headers=headers, method=req["method"])
    try:
        with urllib.request.urlopen(r, timeout=10.0) as resp:
            return resp.status, {k.lower(): v for k, v in resp.headers.items()}, resp.read()
    except urllib.error.HTTPError as e:
        return e.code, {k.lower(): v for k, v in e.headers.items()}, e.read()


def run_case(base_url: str, case: Dict[str, Any], contract: Dict[str, Any], token: Optional[str]) -> List[str]:
    """Problems with one fixture case; an empty list means it passed."""
    status, headers, raw = http_request(base_url, case["request"], None if case.get("no_token") else token)
    exp = case["expect"]
    problems: List[str] = []
    if status != exp["status"]:
        problems.append(f"status {status}, expected {exp['status']}")
    for name, value in (exp.get("headers") or {}).items():
        if headers.get(name.lower()) != value:
            problems.append(f"header {name} = {headers.get(name.lower())!r}, expected {value!r}")
    body: Any = None
    if raw.strip():
        try:
            body = json.loads(raw.decode("utf-8"))
        except ValueError:
            problems.append("body is not JSON")
    for path, want in (exp.get("json") or {}).items():
        got = lookup(body, path)
        if not match_value(got, want):
            problems.append(f"{path} = {None if got is _MISSING else got!r}, expected {want!r}")
    if exp.get("text_contains") and exp["text_contains"] not in raw.decode("utf-8", "replace"):
        problems.append(f"body does not contain {exp['text_contains']!r}")
    if exp.get("tools_contract"):
        problems += check_tools_contract(lookup(body, "result.tools"), contract)
    if exp.get("resources_contract"):
        problems += check_named_list(lookup(body, "result.resources"), "uri", contract["resources"], "resources")
    if exp.get("prompts_contract"):
        problems += check_named_list(lookup(body, "result.prompts"), "name", contract["prompts"], "prompts")
    return problems


def run(base_url: str, server: str, isolated: bool, token: Optional[str] = None, verbose: bool = True) -> List[str]:
    """Run every applicable fixture; returns 'case: problem' strings (empty when conformant)."""
    fixtures = load_json(FIXTURES)
    contract = load_json(CONTRACT)
    if token is None and isolated:
        # An isolated server runs on seed_config, whose token every caller must present.
        token = fixtures.get("seed_config", {}).get("agent_remote_token") or None
    failures: List[str] = []
    for case in fixtures["cases"]:
        if server not in case.get("servers", SERVERS):
            continue
        if (case.get("mutates") or case.get("needs_seed")) and not isolated:
            if verbose:
                print(f"[SKIP] {case['name']} (needs --isolated)")
            continue
        problems = run_case(base_url, case, contract, token)
        if verbose:
            print(f"[{'PASS' if not problems else 'FAIL'}] conformance: {case['name']}")
        failures += [f"{case['name']}: {p}" for p in problems]
    return failures


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--base-url", default="http://127.0.0.1:18433")
    parser.add_argument("--server", choices=SERVERS, required=True, help="which implementation is listening (selects server-specific cases)")
    parser.add_argument("--token", help="bearer token, when the server requires one")
    parser.add_argument("--isolated", action="store_true", help="also run cases that need a throwaway seeded config and that change it")
    args = parser.parse_args(argv)
    failures = run(args.base_url, args.server, args.isolated, args.token)
    for f in failures:
        print("  " + f)
    print("conformant" if not failures else f"{len(failures)} conformance problem(s)")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
