"""Mobile host declarations and distribution boundaries."""

from __future__ import annotations

import json
import plistlib
import re
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import BadZipFile, ZipFile

ANDROID = "{http://schemas.android.com/apk/res/android}"
LANDSCAPE = {"landscape", "sensorLandscape", "userLandscape", "reverseLandscape"}
IOS_LANDSCAPE = {"UIInterfaceOrientationLandscapeLeft", "UIInterfaceOrientationLandscapeRight"}


def _android(path: Path) -> bool:
    app = ET.parse(path).find("application")
    if app is None:
        return False
    activities = app.findall("activity")
    return bool(activities) and all(
        activity.get(ANDROID + "screenOrientation") in LANDSCAPE for activity in activities
    )


def _ios(path: Path) -> bool:
    data = plistlib.loads(path.read_bytes())
    key = "UISupportedInterfaceOrientations"
    return key in data and all(
        isinstance(values, list) and values and set(values) <= IOS_LANDSCAPE
        for name, values in data.items() if name.split("~")[0] == key
    )


def _ohos(path: Path) -> bool:
    text = path.read_text(encoding="utf-8")
    quoted_or_comment = r'"(?:\\.|[^"\\])*"|//[^\n]*|/\*[\s\S]*?\*/'
    text = re.sub(quoted_or_comment, lambda match: match[0] if match[0][0] == '"' else "", text)
    data = json.loads(re.sub(r",\s*([}\]])", r"\1", text))
    abilities = data["module"]["abilities"]
    return bool(abilities) and all(
        ability.get("orientation") == "auto_rotation_landscape" for ability in abilities
    )


def ipa_has_assets(path: Path) -> bool:
    try:
        with ZipFile(path) as archive:
            files = {entry.filename for entry in archive.infolist() if entry.file_size}
            roots = [name.removesuffix("Info.plist") for name in files
                     if re.fullmatch(r"Payload/[^/]+\.app/Info\.plist", name)]
            if len(roots) != 1:
                return False
            root = roots[0]
            return (root + "game_data/manifest.json" in files
                    and any(root + "game_data/" + name in files
                            for name in ("programs.lwsbin", "programs.json", "programs.json.br"))
                    and any(root + "game_data/database.json" + ext in files for ext in ("", ".br"))
                    and root + "work/all/media.pak" in files)
    except (BadZipFile, OSError):
        return False


def audit_hosts(repo: Path) -> list[str]:
    root = repo / "platforms"
    if not root.exists():
        return []
    errors = []
    for name, filename, validate in (
        ("android", "AndroidManifest.xml", _android),
        ("ios", "Info.plist", _ios),
        ("ohos", "module.json5", _ohos),
    ):
        directory = root / name
        if name == "ohos" and (root / "harmony").exists():
            directory = root / "harmony"
        files = [path for path in directory.rglob(filename)
                 if not {"build", "Pods", "oh_modules", ".gradle"}.intersection(path.relative_to(root).parts)]
        try:
            valid = files and all(validate(path) for path in files)
        except (OSError, ValueError, KeyError, TypeError, AttributeError, ET.ParseError, plistlib.InvalidFileException):
            valid = False
        if not valid:
            errors.append(f"{name}: missing or invalid landscape lock in {filename}")
    for folder in (root / "ios", repo / "dist"):
        if any(not ipa_has_assets(path) for path in folder.rglob("*.ipa")):
            errors.append("ios: invalid or engine-only IPA; complete assets required")
    return errors
