#!/usr/bin/env python3
"""Lint authoritative repository docs, optional decisions ledger, Markdown links, and review-ID comments."""
from __future__ import annotations

import json
import re
import subprocess
import sys
from pathlib import Path
from urllib.parse import unquote

try:
    from tools.lint_repo_hygiene import git_env as sanitized_git_env
except ImportError:  # pragma: no cover - direct script execution under tools/
    from lint_repo_hygiene import git_env as sanitized_git_env

AUTHORITATIVE_DOCS = (
    "README.md",
    "AGENTS.md",
    "CONTRIBUTING.md",
    "DISCLAIMER.md",
    "PLAYER_GUIDE.md",
    "docs/BASELINE.json",
)

ROW_RE = re.compile(r"^\|\s*`?(D-(\d+))`?\s*\|")
MD_LINK_RE = re.compile(r"\[[^\]]+\]\(([^)]+)\)")
INLINE_CODE_RE = re.compile(r"``.*?``|`[^`]+`")
LINK_TITLE_RE = re.compile(r'^(\S+)\s+["\'].*["\']$')
REVIEW_ID_RE = re.compile(r"\bR\d+-P\d+-\d+\b")

EXCLUDED_PREFIXES = (
    "docs/archive/",
    ".godot/",
    "work/",
    "dist/",
)
REVIEW_SCAN_EXCLUDED_PREFIXES = (
    "docs/review/",
    "docs/archive/",
    ".git/",
    ".godot/",
    "work/",
    "dist/",
    "target/",
)
REVIEW_SCAN_EXTENSIONS = {
    ".cs", ".gd", ".py", ".sh", ".ps1", ".cfg", ".godot", ".csproj",
    ".yml", ".yaml", ".bat", ".tscn", ".rs", ".kt", ".kts", ".xml",
    ".properties", ".pro", ".mm", ".m", ".h", ".toml", ".json",
}


def lint_decisions(decisions_path: Path) -> list[str]:
    errors: list[str] = []
    if not decisions_path.is_file():
        return [f"missing decisions file: {decisions_path}"]
    section = ""
    seen: dict[str, int] = {}
    prev_num = 0
    prev_id = ""
    fence_char = ""
    for lineno, line in enumerate(decisions_path.read_text(encoding="utf-8").splitlines(), 1):
        stripped = line.strip()
        if stripped.startswith("```") or stripped.startswith("~~~"):
            ch = stripped[0]
            if not fence_char:
                fence_char = ch
            elif fence_char == ch:
                fence_char = ""
            continue
        if fence_char:
            continue
        if stripped.startswith("## "):
            section = stripped
            continue
        m = ROW_RE.match(stripped)
        if not m:
            continue
        did = m.group(1)
        dnum = int(m.group(2))
        if not section.startswith("## 1."):
            errors.append(f"{decisions_path.name}:{lineno}: {did} placed under '{section}' instead of '## 1.'")
        if did in seen:
            errors.append(f"{decisions_path.name}:{lineno}: duplicate decision id {did} (first at line {seen[did]})")
        else:
            seen[did] = lineno
        if dnum <= prev_num:
            errors.append(f"{decisions_path.name}:{lineno}: decision id {did} out of order after {prev_id}")
        prev_num = dnum
        prev_id = did
    return errors


def _is_excluded_rel(rel_posix: str) -> bool:
    return any(rel_posix.startswith(prefix) for prefix in EXCLUDED_PREFIXES)


def collect_active_markdown_files(repo_root: Path) -> list[Path]:
    """Return tracked and non-ignored active Markdown files under repo_root."""
    candidates: list[Path] = []
    try:
        proc = subprocess.run(
            ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "*.md"],
            cwd=repo_root,
            capture_output=True,
            check=True,
            env=sanitized_git_env(),
            timeout=30,
        )
        raw_items = [item.decode("utf-8", errors="replace") for item in proc.stdout.split(b"\0") if item]
        for rel_posix in raw_items:
            if _is_excluded_rel(rel_posix):
                continue
            path = repo_root / rel_posix
            if path.is_file():
                candidates.append(path)
    except (OSError, subprocess.CalledProcessError):
        for path in repo_root.rglob("*.md"):
            rel_posix = path.relative_to(repo_root).as_posix()
            if rel_posix.startswith(".git/") or _is_excluded_rel(rel_posix):
                continue
            if path.is_file():
                candidates.append(path)
    return sorted(set(candidates))


def lint_markdown_links(md_path: Path, repo_root: Path | None = None) -> list[str]:
    errors: list[str] = []
    if not md_path.is_file():
        return [f"missing {md_path}"]
    label = md_path.relative_to(repo_root).as_posix() if repo_root is not None else md_path.name
    fence_char = ""
    for lineno, line in enumerate(md_path.read_text(encoding="utf-8").splitlines(), 1):
        stripped = line.strip()
        if stripped.startswith("```") or stripped.startswith("~~~"):
            ch = stripped[0]
            if not fence_char:
                fence_char = ch
            elif fence_char == ch:
                fence_char = ""
            continue
        if fence_char:
            continue
        scrubbed = INLINE_CODE_RE.sub("", line)
        for raw_target in MD_LINK_RE.findall(scrubbed):
            target = raw_target.strip()
            if target.startswith("<") and target.endswith(">"):
                target = target[1:-1].strip()
            else:
                m_title = LINK_TITLE_RE.match(target)
                if m_title:
                    target = m_title.group(1)
            clean = target.split("#", 1)[0].strip()
            if not clean or "://" in clean or clean.startswith(("mailto:", "javascript:", "data:")):
                continue
            resolved = (md_path.parent / unquote(clean)).resolve()
            if not resolved.exists():
                errors.append(f"{label}:{lineno}: broken link '{raw_target}' -> {resolved}")
    return errors


def lint_readme_links(readme_path: Path) -> list[str]:
    return lint_markdown_links(readme_path)


def lint_review_ids(repo_root: Path) -> list[str]:
    """Reject milestone/review IDs in source and config comments."""
    errors: list[str] = []
    try:
        proc = subprocess.run(
            ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
            cwd=repo_root,
            capture_output=True,
            check=True,
            env=sanitized_git_env(),
            timeout=30,
        )
        candidates = [
            item.decode("utf-8", errors="replace")
            for item in proc.stdout.split(b"\0")
            if item
        ]
    except (OSError, subprocess.CalledProcessError):
        candidates = [
            path.relative_to(repo_root).as_posix()
            for path in repo_root.rglob("*")
            if path.is_file()
        ]

    for rel_posix in candidates:
        if any(rel_posix.startswith(prefix) for prefix in REVIEW_SCAN_EXCLUDED_PREFIXES):
            continue
        if Path(rel_posix).suffix.lower() not in REVIEW_SCAN_EXTENSIONS:
            continue
        path = repo_root / rel_posix
        if not path.is_file():
            continue
        try:
            lines = path.read_text(encoding="utf-8", errors="ignore").splitlines()
        except OSError as exc:
            errors.append(f"{rel_posix}: unreadable: {exc}")
            continue
        for lineno, line in enumerate(lines, 1):
            match = REVIEW_ID_RE.search(line)
            if match:
                errors.append(f"{rel_posix}:{lineno}: review id {match.group(0)}")
    return errors


def lint_authoritative_docs(repo_root: Path) -> list[str]:
    """Verify authoritative repository docs and docs/BASELINE.json exist and are readable."""
    errors: list[str] = []
    for rel in AUTHORITATIVE_DOCS:
        p = repo_root / rel
        if not p.is_file():
            errors.append(f"missing authoritative doc: {rel}")
    baseline = repo_root / "docs" / "BASELINE.json"
    if baseline.is_file():
        try:
            parsed = json.loads(baseline.read_text(encoding="utf-8"))
            if not isinstance(parsed, dict):
                errors.append("docs/BASELINE.json: top-level JSON value must be an object")
        except (OSError, ValueError) as exc:
            errors.append(f"docs/BASELINE.json: invalid JSON ({exc})")
    return errors


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    errors = lint_authoritative_docs(repo_root)
    md_files = collect_active_markdown_files(repo_root)
    if not md_files:
        errors.append("no active Markdown files discovered for link validation")
    for md_path in md_files:
        errors.extend(lint_markdown_links(md_path, repo_root=repo_root))
    if errors:
        print("DECISIONS_LINT_FAIL")
        for err in errors:
            print(f"- {err}")
        return 1
    review_errors = lint_review_ids(repo_root)
    if review_errors:
        print("REVIEW_ID_LINT_FAIL")
        for err in review_errors:
            print(f"- {err}")
        return 1
    print("DECISIONS_LINT_OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
