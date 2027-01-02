"""Build and staging contracts for the Rust hosts and the native verifier."""

from __future__ import annotations

import os
from dataclasses import dataclass

from . import REPO
from .redact import ReleaseError

HARMONY_HOST = "ohos" if (REPO / "platforms/ohos").is_dir() and not (REPO / "platforms/harmony").exists() else "harmony"


@dataclass(frozen=True)
class Platform:
    target: str
    artifact: str
    builder: str = ""

    def command(self) -> list[str]:
        if self.builder:
            return ["bash", self.builder]
        command = ["cargo", "build", "--locked", "--profile", "release-dist"]
        if self.target != "native":
            command.extend(["--target", self.target])
        return command + ["-p", "lwsmf-cli" if self.target == "native" else "lwsmf-shell"]


PLATFORMS = {
    "windows": Platform("x86_64-pc-windows-msvc", "lwsmf.exe"),
    "macos": Platform("aarch64-apple-darwin", "lwsmf.app.zip", "platforms/macos/bundle_app.sh"),
    "linux": Platform("x86_64-unknown-linux-gnu", "lwsmf"),
    "android": Platform("aarch64-linux-android", "lwsmf.apk", "platforms/android/package.sh"),
    "ios": Platform("aarch64-apple-ios", "lwsmf.ipa", "platforms/ios/package.sh"),
    "ohos": Platform("aarch64-unknown-linux-ohos", "lwsmf.hap", f"platforms/{HARMONY_HOST}/package.sh"),
    "cli": Platform("native", "lwsmf-cli.exe" if os.name == "nt" else "lwsmf-cli"),
}


def select_platforms(value: str) -> tuple[str, ...]:
    names = [item.strip() for item in value.split(",")]
    if set(names) - PLATFORMS.keys() or len(names) != len(set(names)):
        raise ReleaseError("select distinct platforms from " + ",".join(PLATFORMS))
    return tuple(name for name in PLATFORMS if name in names)
