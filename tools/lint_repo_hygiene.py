#!/usr/bin/env python3
"""Mechanically enforce repository hygiene, license, encoding, comment, and patch-sync rules.

Replaces prose guardrails formerly maintained only in AGENTS.md / docs/godot/DEVIATIONS.md:
  1. No open-source license files or affirmative OSS license claims in public docs.
  2. No unauthorized commercial assets (.wolf, .sav, work/, game_data/) or stray temp files.
  3. UTF-8 without BOM and LF line endings on tracked text files (honoring .gitattributes CRLF types).
  4. Comment hygiene: no review/milestone IDs or past-tense refactor narratives in code comments.
  5. Bidirectional PATCH-NN sync between godot/core_cs/GameSpecificPatches.cs and docs/godot/DEVIATIONS.md.
  6. No raw `godot --headless` invocations in scripts outside approved test/packaging wrappers.
"""
from __future__ import annotations

import os
import re
import subprocess
import sys
from pathlib import Path

CRLF_ALLOWED_EXTS = {".bat", ".cmd", ".ps1", ".iss", ".tmpl", ".ct", ".csv"}
TEXT_CHECK_EXTS = {
    ".py", ".cs", ".gd", ".sh", ".md", ".yml", ".yaml", ".json",
    ".cfg", ".toml", ".csproj", ".editorconfig", ".gitattributes",
    ".kt", ".kts", ".mm", ".m", ".h", ".xml",
}
CODE_COMMENT_EXTS = {".py", ".cs", ".gd", ".sh", ".kt", ".mm"}

FORBIDDEN_EXTS = {
    ".wolf", ".sav", ".dump", ".tmp", ".bak",
    ".keystore", ".jks", ".p12", ".mobileprovision", ".pem", ".key",
}
FORBIDDEN_PREFIXES = ("work/", "game_data/")
FORBIDDEN_EXACT_NAMES = {"output.txt"}

PUBLIC_DOCS_NO_OSS = {
    "README.md",
    "README_EN.md",
    "CONTRIBUTING.md",
    "DISCLAIMER.md",
    "AGENTS.md",
}

OSS_CLAIM_RE = re.compile(
    r"\b(?:licensed under(?: the)?\s+(?:MIT|Apache|GPL|LGPL|BSD|MPL|ISC)|"
    r"MIT License|Apache License\s+2\.0|GNU General Public License)\b",
    re.I,
)
NEGATION_CONTEXT_RE = re.compile(
    r"(?:严禁|禁止|不得|未授予|无开源|not\s+licensed|no\s+open[- ]source|without\s+an?\s+open[- ]source|do\s+not\s+add)",
    re.I,
)

REVIEW_TAG_RE = re.compile(
    r"\b(?:R\d+-P\d+-\d+|R\d+-[A-Z]\d+|W\d+-[A-Z]\d+(?:-\d+)?|round[-_ ]?\d+|audit[-_ ]+[0-9a-f]{6,})\b",
    re.I,
)
PAST_NARRATIVE_RE = re.compile(
    r"\b(?:previously\s+(?:was|were|did|had|used|returned|stored)|"
    r"used\s+to\s+(?:be|have|do|return|store|hold|run)|"
    r"refactored\s+from)\b",
    re.I,
)
PATCH_ID_RE = re.compile(r"\bPATCH-(\d{2,})\b")
RAW_GODOT_HEADLESS_RE = re.compile(r"\bgodot(?:4)?(?:\.exe)?\s+[^\n]*--headless\b", re.I)

RAW_GODOT_ALLOWED_FILES = {
    "tools/run_godot_headless.py",
    "tools/run_godot_test.py",
    "tools/godot_check.sh",
    "tools/package_release.sh",
    "tools/package_android.sh",
    "tools/package_ios.sh",
    "tools/release_tui.py",
    "tools/lint_repo_hygiene.py",
    "tools/test_lint_repo_hygiene.py",
    "tools/test_release_tui.py",
}

COMMENT_EXCLUDED_FILES = {
    "tools/lint_decisions.py",
    "tools/lint_repo_hygiene.py",
    "tools/test_lint_repo_hygiene.py",
}

GIT_CONFIG_ENV_KEYS = ("GIT_CONFIG_KEY_", "GIT_CONFIG_VALUE_")


def git_env() -> dict[str, str]:
    """Return a child environment without the ambient git command-line config block.

    An incomplete GIT_CONFIG_COUNT/KEY/VALUE trio makes every git invocation abort
    with "missing config value", and Windows drops empty-valued variables when a
    process rewrites its environment. The file listing must not depend on it.
    """
    env = dict(os.environ)
    for key in list(env):
        if key == "GIT_CONFIG_COUNT" or key.startswith(GIT_CONFIG_ENV_KEYS):
            env.pop(key)
    return env


def list_repo_files(repo_root: Path) -> list[str]:
    try:
        proc = subprocess.run(
            ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
            cwd=repo_root,
            capture_output=True,
            check=True,
            env=git_env(),
        )
        return sorted(
            item.decode("utf-8", errors="replace")
            for item in proc.stdout.split(b"\0")
            if item
        )
    except (OSError, subprocess.CalledProcessError):
        out: list[str] = []
        for path in repo_root.rglob("*"):
            if not path.is_file():
                continue
            rel = path.relative_to(repo_root).as_posix()
            if rel.startswith(
                (".git/", ".godot/", ".recon/", "mod/", "work/", "dist/", "game_data/")
            ):
                continue
            out.append(rel)
        return sorted(out)


def check_no_oss_license(repo_root: Path, rel_files: list[str]) -> list[str]:
    errors: list[str] = []
    for rel in rel_files:
        if rel.startswith("docs/vendor/"):
            continue
        name_upper = Path(rel).name.upper()
        if name_upper.startswith(("LICENSE", "COPYING")):
            errors.append(f"forbidden open-source license file: {rel}")
        if rel in PUBLIC_DOCS_NO_OSS:
            path = repo_root / rel
            if not path.is_file():
                continue
            for lineno, line in enumerate(path.read_text(encoding="utf-8", errors="ignore").splitlines(), 1):
                if OSS_CLAIM_RE.search(line) and not NEGATION_CONTEXT_RE.search(line):
                    errors.append(f"{rel}:{lineno}: affirmative OSS license claim forbidden")
    return errors


def check_no_forbidden_assets(rel_files: list[str]) -> list[str]:
    errors: list[str] = []
    for rel in rel_files:
        if rel.startswith("docs/vendor/"):
            continue
        p = Path(rel)
        if any(rel.startswith(prefix) for prefix in FORBIDDEN_PREFIXES):
            errors.append(f"forbidden runtime/unpacked path tracked: {rel}")
        elif p.suffix.lower() in FORBIDDEN_EXTS:
            errors.append(f"forbidden asset/temp extension tracked: {rel}")
        elif p.name in FORBIDDEN_EXACT_NAMES:
            errors.append(f"forbidden temp artifact tracked: {rel}")
    return errors


def check_encoding_and_eol(repo_root: Path, rel_files: list[str]) -> list[str]:
    errors: list[str] = []
    for rel in rel_files:
        if rel.startswith("docs/vendor/"):
            continue
        p = Path(rel)
        ext = p.suffix.lower()
        if ext not in TEXT_CHECK_EXTS and p.name not in (".editorconfig", ".gitattributes"):
            continue
        full = repo_root / rel
        if not full.is_file():
            continue
        raw = full.read_bytes()
        if raw.startswith(b"\xef\xbb\xbf"):
            errors.append(f"{rel}: UTF-8 BOM not allowed")
        try:
            raw.decode("utf-8")
        except UnicodeDecodeError as exc:
            errors.append(f"{rel}: invalid UTF-8 ({exc})")
        if ext not in CRLF_ALLOWED_EXTS and b"\r\n" in raw:
            errors.append(f"{rel}: CRLF line endings not allowed (expected LF)")
    return errors


def check_comment_hygiene(repo_root: Path, rel_files: list[str]) -> list[str]:
    errors: list[str] = []
    for rel in rel_files:
        if rel in COMMENT_EXCLUDED_FILES or rel.startswith(("docs/", "godot/tests/")):
            continue
        if Path(rel).suffix.lower() not in CODE_COMMENT_EXTS:
            continue
        full = repo_root / rel
        if not full.is_file():
            continue
        for lineno, line in enumerate(full.read_text(encoding="utf-8", errors="ignore").splitlines(), 1):
            stripped = line.strip()
            if not stripped.startswith(("#", "//", "///")):
                continue
            m_tag = REVIEW_TAG_RE.search(stripped)
            if m_tag:
                errors.append(f"{rel}:{lineno}: review/milestone tag in comment ({m_tag.group(0)})")
            m_past = PAST_NARRATIVE_RE.search(stripped)
            if m_past:
                errors.append(f"{rel}:{lineno}: past-tense refactor narrative in comment ({m_past.group(0)})")
    return errors


def check_deviations_patch_sync(repo_root: Path) -> list[str]:
    errors: list[str] = []
    cs_path = repo_root / "godot/core_cs/GameSpecificPatches.cs"
    md_path = repo_root / "docs/godot/DEVIATIONS.md"
    if not cs_path.is_file():
        return [f"missing authoritative patch registry: {cs_path.relative_to(repo_root).as_posix()}"]

    cs_ids = sorted(set(PATCH_ID_RE.findall(cs_path.read_text(encoding="utf-8"))))
    if not cs_ids:
        errors.append("GameSpecificPatches.cs defines no PATCH-NN entries")
    else:
        nums = sorted(int(n) for n in cs_ids)
        expected = list(range(1, len(nums) + 1))
        if nums != expected:
            errors.append(f"PATCH-NN numbering in GameSpecificPatches.cs not sequential: {nums}")

    if not md_path.is_file():
        return errors

    md_ids = sorted(set(PATCH_ID_RE.findall(md_path.read_text(encoding="utf-8"))))
    # Filter out example placeholders in prose (like PATCH-05/06 in boundary notes)
    md_table_ids: list[str] = []
    for line in md_path.read_text(encoding="utf-8").splitlines():
        if line.strip().startswith("|"):
            m = re.match(r"^\|\s*`?PATCH-(\d{2,})`?\s*\|", line.strip())
            if m:
                md_table_ids.append(m.group(1))
    md_ids = sorted(set(md_table_ids)) if md_table_ids else md_ids
    cs_set = {f"PATCH-{n}" for n in cs_ids}
    md_set = {f"PATCH-{n}" for n in md_ids}
    for missing in sorted(cs_set - md_set):
        errors.append(f"GameSpecificPatches.cs defines {missing} missing from docs/godot/DEVIATIONS.md")
    for extra in sorted(md_set - cs_set):
        errors.append(f"docs/godot/DEVIATIONS.md lists {extra} missing from GameSpecificPatches.cs")
    return errors


def check_no_raw_godot_headless(repo_root: Path, rel_files: list[str]) -> list[str]:
    errors: list[str] = []
    for rel in rel_files:
        if rel in RAW_GODOT_ALLOWED_FILES or rel.startswith("docs/"):
            continue
        if Path(rel).suffix.lower() not in {".py", ".sh"}:
            continue
        full = repo_root / rel
        if not full.is_file():
            continue
        for lineno, line in enumerate(full.read_text(encoding="utf-8", errors="ignore").splitlines(), 1):
            if line.strip().startswith("#"):
                continue
            if RAW_GODOT_HEADLESS_RE.search(line):
                errors.append(f"{rel}:{lineno}: raw 'godot --headless' call; use tools/run_godot_test.py or tools/godot_check.sh")
    return errors


def run_all_checks(repo_root: Path) -> list[str]:
    rel_files = list_repo_files(repo_root)
    errors: list[str] = []
    errors.extend(check_no_oss_license(repo_root, rel_files))
    errors.extend(check_no_forbidden_assets(rel_files))
    errors.extend(check_encoding_and_eol(repo_root, rel_files))
    errors.extend(check_comment_hygiene(repo_root, rel_files))
    errors.extend(check_deviations_patch_sync(repo_root))
    errors.extend(check_no_raw_godot_headless(repo_root, rel_files))
    return errors


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    errors = run_all_checks(repo_root)
    if errors:
        print("REPO_HYGIENE_LINT_FAIL")
        for err in errors:
            print(f"- {err}")
        return 1
    print("REPO_HYGIENE_LINT_OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
