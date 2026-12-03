#!/usr/bin/env python3
"""One entry point for WarpKM's checks, tests and builds. CI runs exactly these commands.

    python3 tools/dev.py check    # static checks: go vet, Python syntax, WKM1 vectors, example config, hygiene scan
    python3 tools/dev.py test     # go test -race, Python MCP self-test, swift test, dotnet test
    python3 tools/dev.py build    # every artifact, into dist/ and bin/ only (nothing is installed)
    python3 tools/dev.py all      # check + test + build
    python3 tools/dev.py lint     # formatters and linters: gofmt, staticcheck, errcheck, ruff, mypy, swift-format

Limit a run to some components with --only (comma separated):

    python3 tools/dev.py all --only go,python

Components: go (peer/), dotnet (windows/), swift (macos/), python (mcp/, tools/), repo
(example config, shell syntax, personal-path and secret scan).

`lint` needs extra tools and is not part of `all`:
    go:     go install honnef.co/go/tools/cmd/staticcheck@v0.8.2 github.com/kisielk/errcheck@v1.30.0
    python: python3 -m pip install -r tools/requirements-dev.txt
    swift:  Xcode 16 or newer (ships `swift format`)
The .NET analyzers need no lint step: windows/Directory.Build.props runs them in every build.

Without --only, components whose toolchain is not installed on this machine are skipped
and listed in the summary. A component named in --only must be runnable, which is how CI
makes sure nothing is skipped silently. Nothing here installs software or touches
/Applications, scheduled tasks or the user's WarpKM config.

Standard library only; runs on Windows, macOS and Linux.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from typing import Callable, Dict, List, Optional, Sequence, Tuple

ROOT = Path(__file__).resolve().parent.parent
PEER = ROOT / "peer"
MACOS = ROOT / "macos"
WINDOWS_SLN = ROOT / "windows" / "WarpKM.sln"
MCP = ROOT / "mcp" / "warpkm_mcp.py"
WKM1_VECTORS = ROOT / "tools" / "wkm1_vectors.py"
DIST = ROOT / "dist"

COMPONENTS = ("go", "dotnet", "swift", "python", "repo")
COMMANDS = ("check", "test", "build", "all", "lint")


class Skip(Exception):
    """The component cannot run on this machine (toolchain missing or wrong OS)."""


class Failed(Exception):
    """A step ran and failed."""


# --------------------------------------------------------------------------- helpers


def _display(arg: object, is_program: bool) -> str:
    """Short form of an argument for the echoed command line (paths relative to the repo)."""
    text = str(arg)
    if is_program:
        return Path(text).stem if os.path.isabs(text) else text
    try:
        return Path(text).relative_to(ROOT).as_posix() if os.path.isabs(text) else text
    except ValueError:
        return text


def run(cmd: Sequence[str], cwd: Path = ROOT, env: Optional[Dict[str, str]] = None, quiet: bool = False) -> None:
    """Run one command, echoing it first; raise Failed on a non-zero exit."""
    shown = " ".join(shlex.quote(_display(c, i == 0)) for i, c in enumerate(cmd))
    extra = " ".join(f"{k}={v}" for k, v in sorted((env or {}).items()))
    print(f"  $ {extra + ' ' if extra else ''}{shown}", flush=True)
    full_env = dict(os.environ)
    full_env.update(env or {})
    result = subprocess.run(
        [str(c) for c in cmd],
        cwd=str(cwd),
        env=full_env,
        stdout=subprocess.DEVNULL if quiet else None,
    )
    if result.returncode != 0:
        raise Failed(f"exit code {result.returncode}: {shown}")


def run_parallel(jobs: Sequence[Tuple[Sequence[str], Dict[str, str]]], cwd: Path) -> None:
    """Run independent commands concurrently; raise Failed if any of them failed."""
    errors: List[str] = []

    def one(job: Tuple[Sequence[str], Dict[str, str]]) -> None:
        try:
            run(job[0], cwd=cwd, env=job[1])
        except Failed as exc:
            errors.append(str(exc))

    with ThreadPoolExecutor(max_workers=max(1, len(jobs))) as pool:
        list(pool.map(one, jobs))
    if errors:
        raise Failed("; ".join(errors))


def need(tool: str, hint: str = "") -> str:
    path = shutil.which(tool)
    if not path:
        raise Skip(f"'{tool}' is not installed{(' (' + hint + ')') if hint else ''}")
    return path


def need_macos() -> None:
    if sys.platform != "darwin":
        raise Skip("needs macOS with the Xcode command line tools")


def need_windows() -> None:
    if os.name != "nt":
        raise Skip("the WPF app only builds on Windows")


def dotnet_extra_args() -> List[str]:
    """Extra MSBuild arguments from WARPKM_DOTNET_ARGS, applied to restore, build and test.

    The app targets .NET 10. WARPKM_DOTNET_ARGS=-p:TargetFramework=net8.0-windows compile-checks
    it on a machine that only has an older SDK; CI and releases never set it.
    """
    return shlex.split(os.environ.get("WARPKM_DOTNET_ARGS", ""))


def dotnet_restore(dotnet: str) -> None:
    # Restored explicitly, then built with --no-restore: the restore that `dotnet build` and
    # `dotnet test` run implicitly drops a TargetFramework given on the command line.
    run([dotnet, "restore", str(WINDOWS_SLN), *dotnet_extra_args()])


# --------------------------------------------------------------------------- go (peer/)

# (label, environment, extra `go vet` flags, extra build tags)
GO_CONFIGS: Tuple[Tuple[str, Dict[str, str], List[str], List[str]], ...] = (
    ("linux/amd64", {"GOOS": "linux", "GOARCH": "amd64"}, [], []),
    # unsafeptr is off for the Windows build only: win32_windows.go converts OS-owned
    # pointers (hook lParam, GlobalLock memory) that the check cannot tell apart from
    # Go-heap pointers. Every other analyzer stays on.
    ("windows/amd64", {"GOOS": "windows", "GOARCH": "amd64"}, ["-unsafeptr=false"], []),
    ("android-uhid/arm64", {"GOOS": "linux", "GOARCH": "arm64"}, [], ["-tags", "android_uhid"]),
    ("darwin/arm64", {"GOOS": "darwin", "GOARCH": "arm64"}, [], []),
)

# (output name, environment, ldflags, extra build args) - the same artifacts macos/build.sh --with-peers makes.
GO_BUILDS: Tuple[Tuple[str, Dict[str, str], str, List[str]], ...] = (
    ("warpkm-win.exe", {"GOOS": "windows", "GOARCH": "amd64"}, "-s -w -H=windowsgui", []),
    ("warpkm-linux", {"GOOS": "linux", "GOARCH": "amd64"}, "-s -w", []),
    ("warpkm-android", {"GOOS": "linux", "GOARCH": "arm64"}, "-s -w", ["-tags", "android_uhid"]),
    ("warpkm-darwin", {"GOOS": "darwin", "GOARCH": "arm64"}, "-s -w", []),
)


def go_check() -> None:
    go = need("go", "https://go.dev/dl/")
    for _label, env, vet_flags, tags in GO_CONFIGS:
        run([go, "vet", *vet_flags, *tags, "./..."], cwd=PEER, env=env)


def go_race_supported(go: str) -> bool:
    """-race needs cgo, and on Windows a C compiler on PATH."""
    out = subprocess.run([go, "env", "CGO_ENABLED"], cwd=str(PEER), capture_output=True, text=True)
    if out.stdout.strip() != "1":
        return False
    return os.name != "nt" or shutil.which("gcc") is not None


def go_test() -> None:
    go = need("go", "https://go.dev/dl/")
    if go_race_supported(go):
        run([go, "test", "-v", "-race", "./..."], cwd=PEER)
    else:
        print("  note: cgo or a C compiler is unavailable, running without -race (CI runs with -race)")
        run([go, "test", "-v", "./..."], cwd=PEER)


def go_build() -> None:
    go = need("go", "https://go.dev/dl/")
    DIST.mkdir(exist_ok=True)
    jobs = []
    for name, env, ldflags, extra in GO_BUILDS:
        full_env = dict(env)
        full_env["CGO_ENABLED"] = "0"
        jobs.append(([go, "build", *extra, "-ldflags", ldflags, "-o", str(DIST / name), "."], full_env))
    run_parallel(jobs, cwd=PEER)


def go_tool(go: str, name: str, install: str) -> str:
    """Find a `go install`ed tool on PATH or in GOPATH/bin."""
    found = shutil.which(name)
    if found:
        return found
    gopath = subprocess.run([go, "env", "GOPATH"], capture_output=True, text=True).stdout.strip()
    for candidate in (Path(gopath) / "bin" / name, Path(gopath) / "bin" / (name + ".exe")):
        if gopath and candidate.is_file():
            return str(candidate)
    raise Skip(f"'{name}' is not installed (go install {install})")


def go_lint() -> None:
    go = need("go", "https://go.dev/dl/")
    gofmt = need("gofmt", "ships with Go")
    staticcheck = go_tool(go, "staticcheck", "honnef.co/go/tools/cmd/staticcheck@v0.8.2")
    errcheck = go_tool(go, "errcheck", "github.com/kisielk/errcheck@v1.30.0")
    problems: List[str] = []

    print("  $ gofmt -l .")
    listed = subprocess.run([gofmt, "-l", "."], cwd=str(PEER), capture_output=True, text=True)
    unformatted = [line for line in listed.stdout.splitlines() if line.strip()]
    if listed.returncode != 0 or unformatted:
        print("\n".join("    not gofmt-formatted: peer/" + name for name in unformatted) or listed.stderr)
        problems.append(f"gofmt: {len(unformatted)} file(s) need `gofmt -w peer/`")

    for label, env, _vet_flags, tags in GO_CONFIGS:
        for tool, cmd in (("staticcheck", [staticcheck, *tags, "./..."]), ("errcheck", [errcheck, *tags, "./..."])):
            try:
                run(cmd, cwd=PEER, env=env)
            except Failed:
                problems.append(f"{tool} ({label})")
    if problems:
        raise Failed("; ".join(problems))


# --------------------------------------------------------------------------- dotnet (windows/)


def dotnet_build() -> None:
    need_windows()
    dotnet = need("dotnet", "https://dotnet.microsoft.com/download")
    dotnet_restore(dotnet)
    run([dotnet, "build", str(WINDOWS_SLN), "--no-restore", "-c", "Release", "-warnaserror", *dotnet_extra_args()])


def dotnet_test() -> None:
    need_windows()
    dotnet = need("dotnet", "https://dotnet.microsoft.com/download")
    # Runs every test project in the solution. Until one exists this only builds.
    dotnet_restore(dotnet)
    run([dotnet, "test", str(WINDOWS_SLN), "--no-restore", "-c", "Release", *dotnet_extra_args()])


# --------------------------------------------------------------------------- swift (macos/)


def swift_build() -> None:
    need_macos()
    need("swiftc", "xcode-select --install")
    # Build-only: writes dist/ (or WARPKM_BUILD_DIR), never /Applications or ~/.local/bin.
    run(["bash", str(MACOS / "build.sh"), "build"])
    run(["swift", "build"], cwd=MACOS)


def swift_test() -> None:
    need_macos()
    need("swift", "xcode-select --install")
    run(["swift", "test"], cwd=MACOS)


def swift_lint() -> None:
    need_macos()
    swift = need("swift", "xcode-select --install")
    # Configuration: .swift-format at the repository root.
    run([swift, "format", "lint", "--strict", "--recursive", "Sources", "Tests", "Package.swift"], cwd=MACOS)


# --------------------------------------------------------------------------- python (mcp/, tools/)


def python_check() -> None:
    for path in (MCP, Path(__file__).resolve(), WKM1_VECTORS, ROOT / "tools" / "mcp_conformance.py"):
        run([sys.executable, "-m", "py_compile", str(path)])
    # spec/wkm1-vectors.json must be exactly what the reference encoder generates.
    run([sys.executable, str(WKM1_VECTORS)])


def python_test() -> None:
    # --self-test uses a temporary config (WARPKM_CONFIG_PATH) and loopback ephemeral ports only.
    run([sys.executable, str(MCP), "--self-test"])
    # Unit and stdio-transport tests (mcp/tests, stdlib unittest): same isolation rules.
    run([sys.executable, "-m", "unittest", "discover", "-s", str(MCP.parent / "tests"), "-v"])
    for client in ("http", "vscode", "claude"):
        run([sys.executable, str(MCP), "--print-config", client], quiet=True)


def python_lint() -> None:
    for module in ("ruff", "mypy"):
        if importlib.util.find_spec(module) is None:
            raise Skip(f"'{module}' is not installed (python3 -m pip install -r tools/requirements-dev.txt)")
    this = Path(__file__).resolve()
    # Configuration: ruff.toml and mypy.ini at the repository root.
    run([sys.executable, "-m", "ruff", "check", "mcp", "tools"])
    run([sys.executable, "-m", "mypy", str(MCP), str(this)])
    run([sys.executable, "-m", "mypy", "--strict", str(this)])


# --------------------------------------------------------------------------- repo hygiene

# Matched case-insensitively against every text file in the repository. Docs, tests and
# fixtures must use placeholders (~, %USERPROFILE%, RFC 5737 / RFC 6598 addresses).
HYGIENE_PATTERNS = (
    # Per-user home directories (Windows with either slash, macOS) and tailnet hostnames.
    r"[A-Za-z]:[\\/]Users[\\/][A-Za-z0-9_.-]+",
    r"/Users/[A-Za-z0-9_.-]+",
    r"[a-z0-9-]+\.ts\.net",
    # Private keys and common credential formats.
    r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY",
    r"AKIA[0-9A-Z]{16}",
    r"gh[opusr]_[A-Za-z0-9]{20,}",
    r"github_pat_[A-Za-z0-9_]{22,}",
    r"glpat-[A-Za-z0-9_-]{20,}",
    r"xox[abprs]-[A-Za-z0-9-]{10,}",
    r"\bsk-(?:ant-|proj-)[A-Za-z0-9_-]{20,}",
    r"AIza[0-9A-Za-z_-]{35}",
    r"tskey-[a-z]+-[A-Za-z0-9-]{8,}",
    # Exact models of a contributor's own hardware fingerprint them (SEC-25): use generic labels
    # such as "Mac", "PC", "Android phone" or "keyboard" in code, UI and docs.
    r"\bPixel \d+ Pro\b",
    r"\bKeychron Q\d+\b",
    r"\bUltra-Link 8K\b",
    r"\bLegion (?:Pro|Slim|Go|\d)",
    r"\bMacBook (?:Pro|Air) \d",
)
HYGIENE_RE = re.compile("|".join(HYGIENE_PATTERNS), re.I)
BINARY_SUFFIXES = (".png", ".ico", ".icns", ".exe", ".dll", ".pdb")
WALK_EXCLUDES = {".git", "bin", "obj", "publish", "publish_stage", "dist", ".build", ".swiftpm", "__pycache__"}


def repo_files() -> List[Path]:
    """Tracked files plus untracked files that are not git-ignored (so new files are scanned too)."""
    git = shutil.which("git")
    if git:
        out = subprocess.run(
            [git, "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
            cwd=str(ROOT),
            capture_output=True,
        )
        if out.returncode == 0:
            names = [n for n in out.stdout.decode("utf-8", "replace").split("\0") if n]
            return [ROOT / n for n in names if (ROOT / n).is_file()]
    files: List[Path] = []
    for dirpath, dirnames, filenames in os.walk(ROOT):
        dirnames[:] = [d for d in dirnames if d not in WALK_EXCLUDES]
        # A linked git worktree has a .git *file*; it is not repository content.
        files.extend(Path(dirpath) / f for f in filenames if f != ".git")
    return files


def scan_hygiene(files: Sequence[Path]) -> List[str]:
    hits: List[str] = []
    for path in files:
        if path.suffix.lower() in BINARY_SUFFIXES:
            continue
        try:
            raw = path.read_bytes()
        except OSError:
            continue
        # Windows tools (PowerShell 5 `>`, Notepad "Unicode") write UTF-16 with a BOM; read as
        # UTF-8 its NUL bytes would hide every match.
        encoding = "utf-16" if raw[:2] in (b"\xff\xfe", b"\xfe\xff") else "utf-8"
        text = raw.decode(encoding, errors="ignore")
        for lineno, line in enumerate(text.splitlines(), 1):
            if HYGIENE_RE.search(line):
                try:
                    shown = path.relative_to(ROOT).as_posix()
                except ValueError:
                    shown = path.name
                hits.append(f"{shown}:{lineno}: {line.strip()[:160]}")
    return hits


def repo_check() -> None:
    print("  example config: config/config.example.json parses as JSON")
    try:
        with open(ROOT / "config" / "config.example.json", encoding="utf-8") as fh:
            json.load(fh)
    except (OSError, ValueError) as exc:
        raise Failed(f"config/config.example.json: {exc}") from exc
    print("  config schema: config/schema.json parses and names every example key")
    try:
        with open(ROOT / "config" / "schema.json", encoding="utf-8") as fh:
            schema = json.load(fh)
        with open(ROOT / "config" / "config.example.json", encoding="utf-8") as fh:
            example = json.load(fh)
    except (OSError, ValueError) as exc:
        raise Failed(f"config/schema.json: {exc}") from exc
    unknown = sorted(set(example) - set(schema.get("properties", {})))
    if unknown:
        raise Failed(f"config/config.example.json keys missing from config/schema.json: {', '.join(unknown)}")

    bash = shutil.which("bash")
    if bash:
        # Fed through stdin with CRs stripped so a CRLF checkout on Windows parses too.
        print("  $ bash -n macos/build.sh")
        script = (MACOS / "build.sh").read_bytes().replace(b"\r\n", b"\n")
        if subprocess.run([bash, "-n"], input=script).returncode != 0:
            raise Failed("macos/build.sh has a shell syntax error")
    else:
        print("  note: bash not found, skipping the macos/build.sh syntax check")

    files = repo_files()
    print(f"  hygiene scan: personal paths, tailnet hostnames, device models, private keys and tokens in {len(files)} files")
    hits = scan_hygiene(files)
    if hits:
        print("\n".join("    " + h for h in hits))
        raise Failed(f"{len(hits)} personal path, tailnet, device model or credential leak(s) found")


# --------------------------------------------------------------------------- driver

STEPS: Dict[str, Dict[str, Callable[[], None]]] = {
    "check": {"go": go_check, "python": python_check, "repo": repo_check},
    "test": {"go": go_test, "dotnet": dotnet_test, "swift": swift_test, "python": python_test},
    "build": {"go": go_build, "dotnet": dotnet_build, "swift": swift_build},
    "lint": {"go": go_lint, "swift": swift_lint, "python": python_lint},
}


def parse_only(value: Optional[str]) -> Optional[List[str]]:
    if not value:
        return None
    names = [v.strip().lower() for v in value.split(",") if v.strip()]
    unknown = [n for n in names if n not in COMPONENTS]
    if unknown:
        raise SystemExit(f"dev.py: unknown component(s): {', '.join(unknown)} (choose from {', '.join(COMPONENTS)})")
    return names


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = argparse.ArgumentParser(
        prog="dev.py",
        description="Run WarpKM's checks, tests and builds the same way CI does.",
        epilog="Components: " + ", ".join(COMPONENTS) + ". See the module docstring for details.",
    )
    parser.add_argument("command", choices=COMMANDS)
    parser.add_argument("--only", metavar="COMPONENTS", help="comma-separated components; each one must be runnable")
    args = parser.parse_args(argv)

    only = parse_only(args.only)
    phases = ["check", "test", "build"] if args.command == "all" else [args.command]

    passed: List[str] = []
    skipped: List[str] = []
    failed: List[str] = []
    for phase in phases:
        for component in COMPONENTS:
            step = STEPS[phase].get(component)
            if step is None or (only is not None and component not in only):
                continue
            label = f"{phase}:{component}"
            print(f"==> {label}", flush=True)
            try:
                step()
                passed.append(label)
            except Skip as exc:
                if only is not None:
                    print(f"  FAILED: {exc} (required by --only)")
                    failed.append(label)
                else:
                    print(f"  skipped: {exc}")
                    skipped.append(f"{label} ({exc})")
            except Failed as exc:
                print(f"  FAILED: {exc}")
                failed.append(label)

    print("\n==> Summary")
    print(f"  passed : {', '.join(passed) or '-'}")
    if skipped:
        print("  skipped: " + "; ".join(skipped))
    if failed:
        print(f"  FAILED : {', '.join(failed)}")
        return 1
    if not passed and not skipped:
        print("  nothing ran: no selected component has a step for this command")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
