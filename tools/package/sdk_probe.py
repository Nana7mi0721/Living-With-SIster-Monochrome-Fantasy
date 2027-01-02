"""Local and CI toolchain checks. Report capabilities, never installation paths."""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
from pathlib import Path

from .platforms import PLATFORMS


def _supports(target: str, *, installed: bool) -> bool:
    args = ["rustup", "target", "list", "--installed"] if installed else ["rustc", "--print", "target-list"]
    try:
        result = subprocess.run(args, capture_output=True, timeout=20)
    except (OSError, subprocess.TimeoutExpired):
        return False
    return result.returncode == 0 and target.encode() in result.stdout.splitlines()


def _android_ndk(sdk: Path) -> bool:
    configured = os.getenv("ANDROID_NDK_HOME") or os.getenv("ANDROID_NDK_ROOT")
    roots = [Path(configured)] if configured else (sdk / "ndk").glob("*")
    return any(any(root.glob("toolchains/llvm/prebuilt/*/bin/clang*")) for root in roots)


def missing_tools(name: str, *, readiness: bool = False) -> list[str]:
    spec = PLATFORMS[name]
    required = ["cargo", "rustc"]
    if spec.builder:
        required.append("bash")
    if name in ("ios", "macos"):
        required.extend(["xcrun", "xcodebuild"])
    if name == "ios":
        required.append("xcodegen")
    if name == "android":
        required.append("java")
    missing = [tool for tool in required if shutil.which(tool) is None]
    if spec.target != "native" and not _supports(spec.target, installed=name != "ohos"):
        missing.append(spec.target)
    if name == "android":
        sdk = os.getenv("ANDROID_SDK_ROOT") or os.getenv("ANDROID_HOME")
        if not sdk or not any(Path(sdk).glob("platforms/android-*/android.jar")):
            missing.append("Android SDK")
        if not sdk or not _android_ndk(Path(sdk)):
            missing.append("Android NDK")
    if name == "ohos":
        sdk = os.getenv("OHOS_NDK_HOME")
        if sdk or not readiness:
            if not sdk or not any(Path(sdk).glob("llvm/bin/clang*")) or not (Path(sdk) / "sysroot").is_dir():
                missing.append("HarmonyOS native SDK")
    return missing


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("platform", choices=PLATFORMS)
    args = parser.parse_args()
    missing = missing_tools(args.platform, readiness=True)
    if missing:
        print("Missing: " + ", ".join(missing), file=sys.stderr)
        return 1
    if args.platform == "ohos" and not os.getenv("OHOS_NDK_HOME"):
        print("Rust target recognized; native SDK not configured, no HarmonyOS link check")
    else:
        print(f"{args.platform}: toolchain ready")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
