"""Static policy for the repository's two-space block-style GitHub workflow."""

from __future__ import annotations

import re

from . import REPO

JOBS = {
    "check-and-test", "linux-check", "macos-check", "android-check",
    "ios-check", "ohos-check", "tooling-and-audit",
}
WORKFLOW = REPO / ".github/workflows/rust-ci.yml"


def job_blocks(text: str) -> dict[str, str]:
    jobs = {}
    in_jobs = False
    current = None
    for line in text.splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        if not line.startswith(" "):
            in_jobs = line == "jobs:"
            current = None
        elif in_jobs and not line.startswith("    "):
            match = re.fullmatch(r"  ([\w-]+):", line)
            if not match or match[1] in jobs:
                raise ValueError("invalid job declaration")
            current = match[1]
            jobs[current] = ""
        elif current:
            jobs[current] += line + "\n"
    return jobs


def workflow_errors(text: str) -> list[str]:
    errors = []
    if job_blocks(text).keys() != JOBS:
        errors.append("unexpected Rust CI job set")
    versions = re.findall(r"(?m)^\s*python-version:\s*(.+)$", text)
    if not versions or versions != ["'3.12'"] * text.count("uses: actions/setup-python@"):
        errors.append("Python must be pinned to 3.12")
    if "permissions:\n  contents: read\n" not in text or re.search(r":\s*write\b", text):
        errors.append("read-only permissions required")
    if re.search(r"(?i)\bsecrets\s*[.\[]|\b[\w-]*(?:token|password|secret|api[_-]?key)\s*[:=]"
                 r"|\b(?:printenv|set -x)\b|\$\{\{\s*toJSON\(github\)", text):
        errors.append("credential or environment disclosure not permitted")
    for action in re.findall(r"\buses:\s*(\S+)", text):
        if not re.fullmatch(r"[\w./-]+@[a-f0-9]{40}", action):
            errors.append("actions must be pinned to a full commit")
    return errors


if __name__ == "__main__":
    issues = workflow_errors(WORKFLOW.read_text(encoding="utf-8"))
    for issue in issues:
        print(issue)
    raise SystemExit(int(bool(issues)))
