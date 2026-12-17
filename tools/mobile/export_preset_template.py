#!/usr/bin/env python3
"""Patch one Godot export preset option atomically in godot/export_presets.cfg.

Godot has no CLI flag to override custom_template/release or keystore values per
invocation. Packaging scripts back up export_presets.cfg, patch cleanly, and
restore the original on EXIT.
"""
from __future__ import annotations

import argparse
import os
import sys
import tempfile
from pathlib import Path


def fail(message: str) -> None:
    print(f"error: {message}", file=sys.stderr)
    raise SystemExit(1)


def _preset_sections(lines: list[str]) -> list[tuple[int, int, str]]:
    sections: list[tuple[int, int, str]] = []
    start = -1
    name = ""
    for i, line in enumerate(lines):
        if line.startswith("[") and line.rstrip().endswith("]"):
            if start >= 0:
                sections.append((start, i, name))
            start = i
            name = line.strip()[1:-1]
    if start >= 0:
        sections.append((start, len(lines), name))
    return sections


def _find_options_range(lines: list[str], path: Path, preset_name: str) -> tuple[int, int]:
    sections = _preset_sections(lines)

    preset_header = ""
    for start, end, header in sections:
        if header.startswith("preset.") and not header.endswith(".options"):
            if any(line.strip() == f'name="{preset_name}"' for line in lines[start:end]):
                preset_header = header
                break
    if not preset_header:
        fail(f"export preset not found in {path}: {preset_name}")

    options_header = f"{preset_header}.options"
    for start, end, header in sections:
        if header == options_header:
            return start, end
    fail(f"missing [{options_header}] section in {path}")
    raise AssertionError("unreachable")


def _write_lines_atomic(path: Path, lines: list[str]) -> None:
    fd, tmp_name = tempfile.mkstemp(
        prefix=f".{path.name}.",
        suffix=".tmp",
        dir=str(path.parent),
    )
    tmp = Path(tmp_name)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as f:
            f.write("".join(lines))
        os.replace(tmp, path)
    except BaseException:
        tmp.unlink(missing_ok=True)
        raise


def patch_option(path: Path, preset_name: str, key: str, value: str, *, raw: bool = False) -> None:
    lines = path.read_text(encoding="utf-8").splitlines(keepends=True)
    opt_start, opt_end = _find_options_range(lines, path, preset_name)

    if "\n" in value or "\r" in value:
        fail(f"value for {key} cannot contain newlines")

    if raw:
        replacement = f"{key}={value}\n"
    else:
        escaped = value.replace("\\", "\\\\").replace('"', '\\"')
        replacement = f'{key}="{escaped}"\n'
    for idx in range(opt_start + 1, opt_end):
        if lines[idx].lstrip().startswith(f"{key}="):
            lines[idx] = replacement
            break
    else:
        lines.insert(opt_end, replacement)

    _write_lines_atomic(path, lines)


def unset_option(path: Path, preset_name: str, key: str) -> None:
    cleaned = key.strip()
    if not cleaned:
        fail("--unset key cannot be empty")
    lines = path.read_text(encoding="utf-8").splitlines(keepends=True)
    opt_start, opt_end = _find_options_range(lines, path, preset_name)
    prefix = f"{cleaned}="
    filtered = [line for line in lines[opt_start + 1 : opt_end] if not line.lstrip().startswith(prefix)]
    if len(filtered) == (opt_end - (opt_start + 1)):
        return
    _write_lines_atomic(path, lines[: opt_start + 1] + filtered + lines[opt_end:])


def _apply_assignments(target: Path, preset: str, items: list[str], *, raw: bool) -> None:
    for item in items:
        if "=" not in item:
            fail(f"expected KEY=VALUE, got: {item}")
        key, val = item.split("=", 1)
        patch_option(target, preset, key.strip(), val.strip(), raw=raw)


def _apply_env_assignments(target: Path, preset: str, items: list[str]) -> None:
    for item in items:
        if "=" not in item:
            fail(f"expected KEY=ENV_VAR, got: {item}")
        key, env_var = item.split("=", 1)
        env_name = env_var.strip()
        if not env_name or env_name not in os.environ:
            fail(f"environment variable not set for --set-from-env {key.strip()}: {env_name}")
        patch_option(target, preset, key.strip(), os.environ[env_name], raw=False)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--preset-file", required=True, type=Path)
    parser.add_argument("--preset", required=True)
    parser.add_argument("--set", dest="assignments", action="append", default=[], metavar="KEY=VALUE")
    parser.add_argument("--set-raw", dest="raw_assignments", action="append", default=[], metavar="KEY=VALUE")
    parser.add_argument("--set-from-env", dest="env_assignments", action="append", default=[], metavar="KEY=ENV_VAR")
    parser.add_argument("--unset", dest="unsets", action="append", default=[], metavar="KEY")
    args = parser.parse_args(argv)

    if not args.assignments and not args.raw_assignments and not args.env_assignments and not args.unsets:
        fail("at least one --set, --set-raw, --set-from-env, or --unset operation is required")

    target = args.preset_file.resolve()
    for key in args.unsets:
        unset_option(target, args.preset, key)
    _apply_assignments(target, args.preset, args.assignments, raw=False)
    _apply_assignments(target, args.preset, args.raw_assignments, raw=True)
    _apply_env_assignments(target, args.preset, args.env_assignments)
    return 0


if __name__ == "__main__":
    sys.exit(main())
