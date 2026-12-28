#!/usr/bin/env python3
"""Mechanically enforce repository hygiene, license, encoding, comment, and patch-sync rules.

Replaces prose guardrails formerly maintained only in AGENTS.md:
  1. No open-source license files or affirmative OSS license claims in public docs.
  2. No unauthorized commercial assets (.wolf, .sav, work/, game_data/) or stray temp files.
  3. UTF-8 without BOM and LF line endings on tracked text files (honoring .gitattributes CRLF types).
  4. Comment hygiene: no review/milestone IDs or past-tense refactor narratives in code comments.
  5. Sequential PATCH-NN registry validation in godot/core_cs/GameSpecificPatches.cs.
  6. No raw `godot --headless` invocations in scripts outside approved test/packaging wrappers.
  7. AGENTS.md and .github/workflows/ci.yml keep the critical verification commands aligned.
  8. Non-test C#/GDScript source files stay within line-count caps (LEGACY_LINE_CAPS may only shrink).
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
    ".pak", ".mps", ".dat", ".project", ".apk", ".ipa",
    ".keystore", ".jks", ".p12", ".pfx", ".p8", ".mobileprovision", ".pem", ".key",
    ".rpgsave", ".rvdata2", ".rxdata",
}
FORBIDDEN_DOUBLE_SUFFIXES = (".sav.prev",)
ALLOWED_PAK_PREFIXES = ("godot/tests/fixtures/",)
FORBIDDEN_PREFIXES = (
    "work/",
    "game_data/",
    "godot/mobile_data/",
    "dist/",
    "release/",
    ".recon/",
    "_wolfref/",
    "mod/",
)
FORBIDDEN_EXACT_NAMES = {"output.txt"}
VENDOR_DOC_EXTS = {".md", ".txt", ".rst"}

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
    r"\b(?:R\d+-P\d+-\d+|R\d+-[A-Z]\d+|R\d+-\d+|W\d+-[A-Z]\d+(?:-\d+)?|"
    r"S[1-8]-\d{2}|WO-\d+|BUG-\d+|round[-_ ]?\d+|audit[-_ ]+[0-9a-f]{6,})\b",
    re.I,
)
DECORATIVE_BANNER_RE = re.compile(r"[-=*~#]{8,}")
PAST_NARRATIVE_RE = re.compile(
    r"\b(?:previously\s+(?:was|were|did|had|used|returned|stored)|"
    r"used\s+to\s+(?:be|have|do|return|store|hold|run)|"
    r"refactored\s+from)\b",
    re.I,
)
PATCH_ID_RE = re.compile(r"\bPATCH-(\d{2,})\b")
RAW_GODOT_HEADLESS_RE = re.compile(r"\bgodot(?:4)?(?:\.exe)?\s+[^\n]*--headless\b", re.I)

SOURCE_LINE_SCAN_ROOTS = (
    "godot/core_cs/",
    "godot/presentation/",
    "godot/presentation_gd/",
)
SOURCE_LINE_EXTS = {".cs", ".gd"}
MAX_SOURCE_LINES = 1800
# Newly added helper files should stay at or below 1200 lines.
LEGACY_LINE_CAPS: dict[str, int] = {
    "godot/core_cs/GameSession.cs": 2104,
    "godot/core_cs/RetailSaveTransfer.cs": 1944,
    "godot/presentation/MediaPakReader.cs": 1975,
    "godot/presentation_gd/AssetDB.gd": 2156,
    "godot/presentation_gd/GameRoot.gd": 4127,
    "godot/presentation_gd/PictureStage.gd": 2317,
}

AGENTS_CI_REQUIRED_SNIPPETS = (
    "lint_repo_hygiene.py",
    "lint_decisions.py",
    "release_audit.py --repo-scan",
    "compileall -q tools converter oracle",
    "find tools -name '*.sh'",
    "unittest discover -s converter/tests",
    "unittest discover -s tools",
    "unittest discover -s tools/mobile",
    "dotnet build godot/Lwsmf.csproj",
    "dotnet test godot/core_cs.Tests/CoreCs.Tests.csproj",
)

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
            if rel.startswith((".git/", ".godot/", "godot/.godot/")):
                continue
            out.append(rel)
        return sorted(out)


def _is_vendor_doc_text(rel: str) -> bool:
    if not rel.startswith("docs/vendor/"):
        return False
    p = Path(rel)
    ext = p.suffix.lower()
    if ext in VENDOR_DOC_EXTS:
        return True
    return ext == "" and p.name.upper().startswith(("LICENSE", "COPYING", "NOTICE"))


def check_no_oss_license(repo_root: Path, rel_files: list[str]) -> list[str]:
    errors: list[str] = []
    for rel in rel_files:
        if _is_vendor_doc_text(rel):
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
        p = Path(rel)
        ext = p.suffix.lower()
        if any(rel.startswith(prefix) for prefix in FORBIDDEN_PREFIXES):
            errors.append(f"forbidden runtime/unpacked path tracked: {rel}")
        elif ext in FORBIDDEN_EXTS or p.name.lower().endswith(FORBIDDEN_DOUBLE_SUFFIXES):
            if ext == ".pak" and any(rel.startswith(prefix) for prefix in ALLOWED_PAK_PREFIXES):
                continue
            errors.append(f"forbidden asset/temp extension tracked: {rel}")
        elif p.name in FORBIDDEN_EXACT_NAMES:
            errors.append(f"forbidden temp artifact tracked: {rel}")
    return errors


def check_encoding_and_eol(repo_root: Path, rel_files: list[str]) -> list[str]:
    errors: list[str] = []
    for rel in rel_files:
        if _is_vendor_doc_text(rel):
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
        if rel in COMMENT_EXCLUDED_FILES or rel.startswith("docs/"):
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
            m_banner = DECORATIVE_BANNER_RE.search(stripped)
            if m_banner:
                errors.append(f"{rel}:{lineno}: decorative ASCII banner in comment ({m_banner.group(0)})")
    return errors


def check_agents_ci_consistency(repo_root: Path) -> list[str]:
    agents_path = repo_root / "AGENTS.md"
    ci_path = repo_root / ".github/workflows/ci.yml"
    if not agents_path.is_file():
        return ["missing agent instructions: AGENTS.md"]
    if not ci_path.is_file():
        return ["missing CI workflow: .github/workflows/ci.yml"]

    agents_text = agents_path.read_text(encoding="utf-8", errors="ignore")
    ci_text = ci_path.read_text(encoding="utf-8", errors="ignore")
    errors: list[str] = []
    for snippet in AGENTS_CI_REQUIRED_SNIPPETS:
        if snippet not in agents_text:
            errors.append(f"AGENTS.md missing CI-aligned command fragment: {snippet}")
        if snippet not in ci_text:
            errors.append(f".github/workflows/ci.yml missing required command fragment: {snippet}")
    return errors


def check_deviations_patch_sync(repo_root: Path) -> list[str]:
    errors: list[str] = []
    cs_path = repo_root / "godot/core_cs/GameSpecificPatches.cs"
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


def _count_file_lines(path: Path) -> int:
    with path.open("rb") as fh:
        return sum(1 for _ in fh)


def _is_line_cap_target(rel: str) -> bool:
    if not any(rel.startswith(prefix) for prefix in SOURCE_LINE_SCAN_ROOTS):
        return False
    p = Path(rel)
    if p.suffix.lower() not in SOURCE_LINE_EXTS:
        return False
    return not p.stem.endswith(("Test", "Tests"))


def check_source_line_caps(
    repo_root: Path,
    rel_files: list[str],
    max_lines: int = MAX_SOURCE_LINES,
    legacy_caps: dict[str, int] | None = None,
) -> list[str]:
    caps = LEGACY_LINE_CAPS if legacy_caps is None else legacy_caps
    errors: list[str] = []
    seen: set[str] = set()
    for rel in rel_files:
        if not _is_line_cap_target(rel):
            continue
        seen.add(rel)
        full = repo_root / rel
        if not full.is_file():
            continue
        count = _count_file_lines(full)
        limit = caps.get(rel, max_lines)
        if count > limit:
            kind = "legacy line cap" if rel in caps else "max source line limit"
            errors.append(f"{rel}: {count} lines exceeds {kind} ({limit})")
    for rel in sorted(caps):
        full = repo_root / rel
        if not full.is_file():
            errors.append(f"LEGACY_LINE_CAPS entry points to missing file: {rel}")
        elif rel not in seen:
            count = _count_file_lines(full)
            if count > caps[rel]:
                errors.append(f"{rel}: {count} lines exceeds legacy line cap ({caps[rel]})")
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
    errors.extend(check_agents_ci_consistency(repo_root))
    errors.extend(check_source_line_caps(repo_root, rel_files))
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
