"""Workspace policies independent of the installed Rust toolchain."""

from __future__ import annotations

import re
from pathlib import Path

try:
    import tomllib
except ModuleNotFoundError:
    import tomli as tomllib

from .host_audit import audit_hosts
from .redact import redact

CORE = {f"lwsmf-{suffix}" for suffix in (
    "format", "vfs", "vm", "game", "save", "audio", "render", "lan", "cli",
)}
SHELL = "lwsmf-shell"


def _toml(path: Path, label: str, errors: list[str]) -> dict:
    try:
        with path.open("rb") as stream:
            return tomllib.load(stream)
    except (OSError, ValueError):
        errors.append(f"{label}: missing or invalid Cargo.toml")
        return {}


def _unpacked(value: object) -> bool:
    if isinstance(value, dict):
        return value.get("split-debuginfo") == "unpacked" or any(map(_unpacked, value.values()))
    return isinstance(value, list) and any(map(_unpacked, value))


_TOKEN = re.compile(
    r'//[^\n]*|/\*|\br(\#*)"[\s\S]*?"\1|"(?:\\[\s\S]|[^"\\])*"|\'(?:\\.|[^\'\n\\])\''
)
_COMMENT = re.compile(r"/\*|\*/")


def _rust_source(text: str) -> tuple[str, set[int]]:
    code = []
    justified = set()
    offset = 0
    while match := _TOKEN.search(text, offset):
        code.append(text[offset:match.start()])
        end = match.end()
        if match[0] == "/*":
            depth = 1
            for mark in _COMMENT.finditer(text, end):
                depth += 1 if mark[0] == "/*" else -1
                if not depth:
                    end = mark.end()
                    break
            else:
                end = len(text)
        elif re.match(r"//\s*SAFETY:\s*\S", match[0]):
            justified.add(text.count("\n", 0, match.start()) + 1)
        code.append(" " + "\n" * text.count("\n", match.start(), end))
        offset = end
    code.append(text[offset:])
    return "".join(code), justified


def _check_crate(directory: Path, errors: list[str]) -> None:
    name = directory.name
    manifest = _toml(directory / "Cargo.toml", name, errors)
    source = directory / "src"
    library = manifest.get("lib", {})
    if (source / "lib.rs").is_file() or "lib" in manifest:
        if library.get("doctest") is not False:
            errors.append(f"{name}: require [lib] doctest = false")
    tests = directory / "tests"
    entries = {path.relative_to(tests).as_posix() for pattern in ("*.rs", "*/main.rs")
               for path in tests.glob(pattern)}
    for target in manifest.get("test", []):
        entries.add(target.get("path", "").removeprefix("tests/"))
    if len(entries) > 1 or entries - {"integration/main.rs", "commands.rs"}:
        errors.append(f"{name}: use a single integration test entry (tests/integration/main.rs or tests/commands.rs)")
    if name not in CORE and name != SHELL:
        return
    roots = {path for path in (source / "lib.rs", source / "main.rs") if path.is_file()}
    lint = "deny" if name == SHELL else "forbid"
    attribute = rf"(?m)^\s*#!\s*\[\s*{lint}\s*\(\s*unsafe_code\s*,?\s*\)\s*\]"
    if not roots:
        errors.append(f"{name}: missing crate root with #![{lint}(unsafe_code)]")
    files = sorted(directory.rglob("*.rs")) if name == SHELL else sorted(roots)
    for path in files:
        code, justified = _rust_source(path.read_text(encoding="utf-8"))
        if path in roots and not re.search(attribute, code):
            errors.append(f"{name}/{path.name}: require #![{lint}(unsafe_code)]")
        if name == SHELL:
            for block in re.finditer(r"\bunsafe\s*\{", code):
                line = code.count("\n", 0, block.start()) + 1
                if line not in justified and line - 1 not in justified:
                    errors.append(f"{name}/{path.name}:{line}: unsafe block needs // SAFETY: justification")


def audit_rust(repo: Path) -> list[str]:
    repo = Path(repo)
    errors = []
    try:
        root = _toml(repo / "Cargo.toml", "workspace", errors)
        profiles = root.get("profile", {})
        dev = profiles.get("dev", {})
        if type(dev.get("opt-level")) is not int or dev["opt-level"] != 1:
            errors.append("[profile.dev] must set opt-level = 1")
        if dev.get("package", {}).get("*", {}).get("debug") is not False:
            errors.append('[profile.dev.package."*"] must set debug = false')
        if _unpacked(profiles):
            errors.append('split-debuginfo = "unpacked" is not allowed')
        members = root.get("workspace", {}).get("members", [])
        crates = repo / "crates"
        names = {path.name for path in crates.iterdir() if path.is_dir()}
        for name in sorted(CORE | ({SHELL} if f"crates/{SHELL}" in members else set())):
            if name not in names:
                errors.append(f"{name}: missing required crate")
            elif f"crates/{name}" not in members and "crates/*" not in members:
                errors.append(f"{name}: missing workspace member")
        for name in sorted(names):
            if name in CORE or name == SHELL or (crates / name / "Cargo.toml").is_file():
                _check_crate(crates / name, errors)
        errors.extend(audit_hosts(repo))
    except (OSError, ValueError, TypeError, AttributeError):
        errors.append("workspace: unreadable or malformed audit input")
    return [redact(error) for error in errors]
