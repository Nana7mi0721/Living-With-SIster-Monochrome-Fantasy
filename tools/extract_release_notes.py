#!/usr/bin/env python3
"""Extract release notes for a semver tag from CHANGELOG.md and render GitHub Release body."""
from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

PLAYER_GUIDE_URL = (
    "https://github.com/Nana7mi0721/Living-With-SIster-Monochrome-Fantasy/blob/master/PLAYER_GUIDE.md"
)
PRERELEASE_RE = re.compile(r"-(?:pre|rc|beta|alpha)(?:[.\-_]?\d+)?$", re.I)
VERSION_HEADER_RE = re.compile(r"^##\s+\[([^\]]+)\](?:\s*-\s*(.*))?$")


def normalize_version(tag: str) -> str:
    clean = tag.strip()
    if clean.lower().startswith("v"):
        clean = clean[1:]
    return clean


def is_prerelease_tag(tag: str) -> bool:
    return bool(PRERELEASE_RE.search(normalize_version(tag)))


def extract_changelog_section(changelog_text: str, version: str) -> str:
    """Return the markdown body under `## [<version>]`, falling back to base semver."""
    candidates = [version]
    base = PRERELEASE_RE.sub("", version)
    if base and base != version:
        candidates.append(base)

    lines = changelog_text.splitlines()
    for target in candidates:
        collecting = False
        body: list[str] = []
        for line in lines:
            m = VERSION_HEADER_RE.match(line.strip())
            if m:
                if collecting:
                    break
                if m.group(1).strip().lower() == target.lower():
                    collecting = True
                continue
            if collecting:
                if line.strip() == "---":
                    break
                body.append(line)
        extracted = "\n".join(body).strip()
        if extracted:
            return extracted
    return ""


def render_release_notes(tag: str, changelog_text: str) -> str:
    version = normalize_version(tag)
    prerelease = is_prerelease_tag(tag)
    section = extract_changelog_section(changelog_text, version)
    if not section:
        section = "- 详见仓库 `CHANGELOG.md` 与提交记录。"

    parts = [
        f"> 📖 **完整三端安装、键鼠/触控手势、跨端传档与 Mod 使用指南，请直接查阅仓库文档：[玩家操作说明（PLAYER_GUIDE.md）]({PLAYER_GUIDE_URL})**（发行包内不再重复附带离线说明文本）。",
        "",
    ]
    if prerelease:
        parts.extend([
            f"> ⚠️ **预发布版本（`{tag}`）**：本版本为测试/预发布构建，升级前请先通过游戏内「存档导入 / 导出」备份重要存档。",
            "",
        ])
    else:
        parts.extend([
            "> ⚠️ **升级提示**：升级或尝试脚本类 Mod 前，请先通过游戏内「存档导入 / 导出」备份重要存档。",
            "",
        ])

    parts.extend([
        f"### ✨ 更新内容（{tag}）",
        "",
        section,
        "",
        "### 📦 发行包说明",
        "",
        "| 平台 | 文件名 | 说明 |",
        "| :--- | :--- | :--- |",
        f"| **Windows x64** | `LWSMF-{version}-windows-x64.zip` / `LWSMF-{version}-windows-x64-setup.exe` | 便携压缩包（请解压至纯英文路径）或一键安装程序 |",
        f"| **Android (arm64-v8a)** | `LWSMF-{version}-android-arm64.apk` | 支持直接覆盖安装升级旧版（Android 7.0+） |",
        f"| **iOS (arm64)** | `LWSMF-{version}-ios-arm64-full.ipa` | 无签名完整包，需通过 AltStore / SideStore 等自签侧载（iOS 15.0+） |",
        "| **校验清单** | `SHA256SUMS.txt` | 请使用 `sha256sum -c SHA256SUMS.txt` 或 PowerShell `Get-FileHash` 校验安装包完整性 |",
        "",
        "### 🔎 反馈与排障",
        f"如遇到画面、触控或 Mod 异常，请按 `Shift+F12`（或在移动端快捷菜单点击「导出诊断日志」）一键复制并导出脱敏诊断报告（按 `F10` 可导出完整画布诊断快照），附带复现步骤提交 Issue。详细操作见 [玩家操作说明（PLAYER_GUIDE.md）]({PLAYER_GUIDE_URL})。",
    ])
    return "\n".join(parts).strip() + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Extract CHANGELOG section and build Draft Release notes.")
    parser.add_argument("--tag", required=True, help="Release git tag, e.g. v0.1.2 or v0.1.2-rc1")
    parser.add_argument("--changelog", default="CHANGELOG.md", help="Path to CHANGELOG.md")
    parser.add_argument("--output", default="", help="Output markdown file path (stdout if omitted)")
    parser.add_argument("--github-output", default="", help="Optional GITHUB_OUTPUT path to emit metadata")
    args = parser.parse_args(argv)

    changelog_path = Path(args.changelog)
    changelog_text = changelog_path.read_text(encoding="utf-8") if changelog_path.is_file() else ""
    rendered = render_release_notes(args.tag, changelog_text)
    prerelease = is_prerelease_tag(args.tag)

    if args.output:
        out_path = Path(args.output)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(rendered, encoding="utf-8", newline="\n")
    else:
        sys.stdout.write(rendered)

    if args.github_output:
        with Path(args.github_output).open("a", encoding="utf-8", newline="\n") as fh:
            fh.write(f"version={normalize_version(args.tag)}\n")
            fh.write(f"is_prerelease={'true' if prerelease else 'false'}\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
