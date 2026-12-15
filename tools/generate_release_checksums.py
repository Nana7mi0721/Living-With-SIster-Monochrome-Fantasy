#!/usr/bin/env python3
"""Generate or verify SHA256SUMS.txt for locally built LWSMF release artifacts."""
from __future__ import annotations

import argparse
import hashlib
import re
import sys
from pathlib import Path, PurePosixPath, PureWindowsPath

ARTIFACT_EXTS = {".zip", ".exe", ".apk", ".ipa", ".dmg", ".tar", ".gz", ".xz"}
SKIP_NAMES = {"sha256sums.txt"}


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        while True:
            chunk = fh.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def collect_artifacts(inputs: list[Path]) -> list[Path]:
    found: list[Path] = []
    seen: set[str] = set()
    for item in inputs:
        if item.is_dir():
            candidates = sorted(p for p in item.iterdir() if p.is_file())
        elif item.is_file():
            candidates = [item]
        else:
            raise FileNotFoundError(f"artifact path not found: {item}")
        for cand in candidates:
            lower_name = cand.name.lower()
            if lower_name in SKIP_NAMES or lower_name.endswith(".sha256"):
                continue
            if item.is_dir() and cand.suffix.lower() not in ARTIFACT_EXTS:
                continue
            key = str(cand.resolve())
            if key not in seen:
                seen.add(key)
                found.append(cand)
    found.sort(key=lambda p: p.name.lower())
    return found


def generate_checksums(artifacts: list[Path], output_path: Path) -> list[tuple[str, str]]:
    rows: list[tuple[str, str]] = []
    for path in artifacts:
        rows.append((sha256_file(path), path.name))
    lines = [f"{digest}  {name}" for digest, name in rows]
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text("\n".join(lines) + ("\n" if lines else ""), encoding="utf-8", newline="\n")
    return rows


def verify_checksums(sums_path: Path, base_dir: Path) -> list[str]:
    errors: list[str] = []
    base_resolved = base_dir.resolve()
    checked = 0
    for lineno, raw in enumerate(sums_path.read_text(encoding="utf-8").splitlines(), 1):
        line = raw.strip()
        if not line:
            continue
        parts = line.split(None, 1)
        if len(parts) != 2:
            errors.append(f"{sums_path.name}:{lineno}: malformed checksum line")
            continue
        expected, name = parts[0].lower(), parts[1].strip().lstrip("*")
        if not re.fullmatch(r"[0-9a-f]{64}", expected):
            errors.append(f"{sums_path.name}:{lineno}: invalid sha256 digest '{expected}'")
            continue
        norm_name = name.replace("\\", "/")
        if (
            not name
            or name.startswith(("/", "\\"))
            or PurePosixPath(norm_name).is_absolute()
            or PureWindowsPath(name).is_absolute()
            or PureWindowsPath(name).drive
            or ".." in PurePosixPath(norm_name).parts
        ):
            errors.append(f"{sums_path.name}:{lineno}: unsafe artifact path '{name}'")
            continue
        target = base_dir / name
        if target.is_symlink():
            errors.append(f"{sums_path.name}:{lineno}: refusing symlink artifact '{name}'")
            continue
        resolved = target.resolve()
        if not resolved.is_relative_to(base_resolved) or resolved == base_resolved:
            errors.append(f"{sums_path.name}:{lineno}: artifact escapes base directory '{name}'")
            continue
        checked += 1
        if not target.is_file():
            errors.append(f"missing artifact: {name}")
            continue
        actual = sha256_file(target).lower()
        if actual != expected:
            errors.append(f"checksum mismatch for {name}: expected {expected}, got {actual}")
    if checked == 0 and not errors:
        errors.append(f"{sums_path.name}: empty checksum manifest")
    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Generate or verify SHA256SUMS.txt for release artifacts.")
    parser.add_argument("inputs", nargs="+", help="Release artifact files or directories containing them")
    parser.add_argument("--output", default="SHA256SUMS.txt", help="Output checksum file path")
    parser.add_argument("--verify", action="store_true", help="Verify an existing SHA256SUMS.txt against inputs[0]")
    args = parser.parse_args(argv)

    if args.verify:
        base_dir = Path(args.inputs[0])
        sums_path = Path(args.output)
        if not sums_path.is_file():
            print(f"SHA256_VERIFY_FAIL missing {sums_path}", file=sys.stderr)
            return 1
        errors = verify_checksums(sums_path, base_dir)
        if errors:
            print("SHA256_VERIFY_FAIL", file=sys.stderr)
            for err in errors:
                print(f"- {err}", file=sys.stderr)
            return 1
        print(f"SHA256_VERIFY_OK file={sums_path}")
        return 0

    artifacts = collect_artifacts([Path(p) for p in args.inputs])
    if not artifacts:
        print("SHA256_GENERATE_FAIL no release artifacts found", file=sys.stderr)
        return 1
    out_path = Path(args.output)
    rows = generate_checksums(artifacts, out_path)
    print(f"SHA256_GENERATE_OK count={len(rows)} output={out_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
