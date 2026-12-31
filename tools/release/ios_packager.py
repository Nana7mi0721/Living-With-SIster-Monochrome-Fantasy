#!/usr/bin/env python3
"""Export and build an unsigned iOS arm64 IPA (macOS + Xcode only)."""
from __future__ import annotations

import argparse
import ctypes
import hashlib
import os
import platform
import plistlib
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path
from typing import Sequence

TOOLS_DIR = Path(__file__).resolve().parent.parent
MOBILE_DIR = TOOLS_DIR / "mobile"
for _p in (str(TOOLS_DIR), str(MOBILE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import ios_inject_data  # noqa: E402
from release.common import (  # noqa: E402
    APP_LABEL_DEFAULT,
    REPO_ROOT,
    backup_files,
    check_godot_export_log_fatal,
    make_dotnet_env,
    normalize_cli_path,
    patch_export_preset,
    resolve_custom_template,
    resolve_dotnet_bin,
    resolve_font_path,
    resolve_godot_bin,
    run_step,
    sha256_file,
    temp_solution,
    to_godot_path,
    validate_semver_version,
    write_bytes_atomic,
    write_text_atomic,
)

EXCLUDED_SUFFIXES = (".xcframework", ".framework", ".xcodeproj", ".xcassets")
REQUIRED_PICKER_SYMBOLS = (
    "lwsmf_ios_present_import_picker",
    "lwsmf_ios_present_export_picker",
    "lwsmf_ios_poll_picker_result",
    "lwsmf_ios_poll_pending_batch",
    "lwsmf_ios_ack_pending_batch",
    "lwsmf_ios_trigger_local_network_privacy_alert",
    "lwsmf_ios_get_classified_lan_ips",
    "lwsmf_ios_get_max_refresh_rate_hz",
)
PRESERVED_PICKER_SYMBOLS = REQUIRED_PICKER_SYMBOLS + (
    "lwsmf_ios_present_mod_import_picker",
    "lwsmf_ios_get_last_picker_error",
    "lwsmf_ios_handle_open_url",
)
FORBIDDEN_ENTITLEMENTS = (
    "com.apple.developer.networking.multicast",
    "com.apple.developer.kernel.increased-memory-limit",
)


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="python -m release.ios_packager",
        description="Export and build an unsigned iOS arm64 IPA (macOS + Xcode only).",
    )
    parser.add_argument("--version", default="0.1.2", help="Strict SemVer package version (default: 0.1.2).")
    parser.add_argument("--out-dir", default="", help="Output directory (default: dist/ios/<version>).")
    parser.add_argument("--game-data", default="", help="Optional game_data directory to inject after build.")
    parser.add_argument("--work-all", default="", help="Optional work/all directory (requires --game-data).")
    parser.add_argument("--media-pak", default="", help="Optional prebuilt media.pak override when injecting data.")
    parser.add_argument("--lossless", action="store_true", default=None, help="Repack media.pak with lossless WebP (default).")
    parser.add_argument("--delta", action="store_true", default=None, help="Enable WOLFDLT2 delta compression (default).")
    parser.add_argument("--brotli", action="store_true", default=None, help="Compress large game_data JSONs as .json.br (default).")
    parser.add_argument("--font", default="", help="Optional Lolita.ttf path.")
    parser.add_argument("--template", default="", help="Optional custom iOS ios.zip export template.")
    parser.add_argument("--godot", default="", help="Godot 4.7.2 Mono executable.")
    parser.add_argument("--dotnet", default="", help="dotnet 8 executable.")
    parser.add_argument("--unsigned", action="store_true", default=True, help="Build unsigned .app -> .ipa (default & required).")
    parser.add_argument("--dry-run", action="store_true", help="Check macOS toolchain and preset without exporting.")
    parser.add_argument("--force", action="store_true", help="Replace existing output directory under dist/ios or work/out.")
    parser.add_argument("--allow-placeholder", action="store_true", help="Allow placeholder launcher icons.")
    return parser.parse_args(argv)


def _version_code_from_semver(version: str) -> int:
    match = re.match(r"^(\d+)\.(\d+)\.(\d+)", version)
    return int(match.group(1)) * 10000 + int(match.group(2)) * 100 + int(match.group(3)) if match else 1


def _find_matching_delim(text: str, start_idx: int, open_ch: str, close_ch: str) -> int:
    depth = 0
    i = start_idx
    n = len(text)
    in_quote = False
    while i < n:
        ch = text[i]
        if in_quote:
            if ch == "\\" and i + 1 < n:
                i += 2
                continue
            if ch == '"':
                in_quote = False
            i += 1
            continue
        if ch == "/" and i + 1 < n and text[i + 1] == "*":
            end_c = text.find("*/", i + 2)
            i = (end_c + 2) if end_c != -1 else n
            continue
        if ch == "/" and i + 1 < n and text[i + 1] == "/":
            end_l = text.find("\n", i + 2)
            i = (end_l + 1) if end_l != -1 else n
            continue
        if ch == '"':
            in_quote = True
        elif ch == open_ch:
            depth += 1
        elif ch == close_ch:
            depth -= 1
            if depth == 0:
                return i
        i += 1
    raise ValueError(f"Unclosed {open_ch} starting at {start_idx}")


def _pbx_quote_always(value: str) -> str:
    escaped = value.replace("\\", "\\\\").replace('"', '\\"')
    return f'"{escaped}"'


def _pbx_quote_if_needed(value: str) -> str:
    if re.fullmatch(r"[A-Za-z0-9_./-]+", value):
        return value
    return _pbx_quote_always(value)


def _alloc_pbx_id(seed: str, existing_text: str) -> str:
    counter = 0
    while True:
        digest = hashlib.sha256(f"{seed}:{counter}".encode("utf-8")).hexdigest()[:24].upper()
        if digest not in existing_text:
            return digest
        counter += 1


def _validate_out_dir_under_allowed_roots(repo_root: Path, out_dir: Path) -> None:
    if out_dir.is_symlink():
        raise RuntimeError(f"refusing symlink output dir: {out_dir}")
    resolved = out_dir.resolve()
    allowed_roots = (
        (repo_root / "dist/ios").resolve(),
        (repo_root / "work/out").resolve(),
    )
    if not any(resolved.is_relative_to(base) and resolved != base for base in allowed_roots):
        raise RuntimeError(f"refusing --out-dir outside dist/ios or work/out: {out_dir}")


def patch_pbxproj_ldflags(pbxproj_path: Path, picker_lib: Path) -> int:
    if not pbxproj_path.is_file():
        raise RuntimeError(f"project.pbxproj not found: {pbxproj_path}")

    required_pairs = (
        ("-force_load", "$(PROJECT_DIR)/native/liblwsmf_ios_picker.a"),
        ("-framework", "UIKit"),
        ("-framework", "Foundation"),
        ("-framework", "UniformTypeIdentifiers"),
        ("-framework", "Network"),
    )
    # Dead-strip roots keep the picker reachable without restricting other global exports.
    roots = [f"-Wl,-u,_{sym}" for sym in PRESERVED_PICKER_SYMBOLS]

    def missing_items(flags: list[str]) -> list[str]:
        pairs = set(zip(flags, flags[1:]))
        missing = [] if "$(inherited)" in flags else ["$(inherited)"]
        for pair in required_pairs:
            if pair not in pairs:
                missing.extend(pair)
        missing.extend(root for root in roots if root not in flags)
        return [_pbx_quote_always(flag) for flag in missing]

    def patch_build_settings(body: str) -> str:
        indent_match = re.search(r"(?m)^([ \t]+)[A-Za-z0-9_]+\s*=", body)
        indent = indent_match.group(1) if indent_match else "\t\t\t\t"
        item_indent = indent + "\t"

        arr_match = re.search(r"(?m)^([ \t]*)OTHER_LDFLAGS\s*=\s*\(", body)
        if arr_match:
            open_paren = arr_match.end() - 1
            close_paren = _find_matching_delim(body, open_paren, "(", ")")
            if not re.match(r"\s*;", body[close_paren + 1 :]):
                raise ValueError("Malformed OTHER_LDFLAGS array in project.pbxproj")
            stripped = body[open_paren + 1 : close_paren].rstrip()
            lexer = shlex.shlex(stripped, posix=True)
            lexer.whitespace += ","
            lexer.whitespace_split = True
            lexer.commenters = ""
            extra_items = missing_items(list(lexer))
            if not extra_items:
                return body
            formatted_extra = "\n".join(f"{item_indent}{item}," for item in extra_items)
            if stripped and not stripped.endswith(","):
                stripped += ","
            new_inner = f"{stripped}\n{formatted_extra}\n{arr_match.group(1)}"
            return body[: open_paren + 1] + new_inner + body[close_paren:]

        scalar_match = re.search(r"(?m)^([ \t]*)OTHER_LDFLAGS\s*=\s*([^\n;]+);", body)
        if scalar_match:
            key_indent = scalar_match.group(1)
            val_indent = key_indent + "\t"
            raw_val = scalar_match.group(2).strip()
            if len(raw_val) >= 2 and raw_val.startswith('"') and raw_val.endswith('"'):
                unquoted = raw_val[1:-1].replace('\\"', '"').replace("\\\\", "\\")
            else:
                unquoted = raw_val
            tokens = shlex.split(unquoted) if unquoted else []
            all_items = [_pbx_quote_always(tok) for tok in tokens] + missing_items(tokens)
            items_block = "\n".join(f"{val_indent}{item}," for item in all_items)
            replacement = f"{key_indent}OTHER_LDFLAGS = (\n{items_block}\n{key_indent});"
            return body[: scalar_match.start()] + replacement + body[scalar_match.end() :]

        items_block = "\n".join(f"{item_indent}{item}," for item in missing_items([]))
        add_block = f"{indent}OTHER_LDFLAGS = (\n{items_block}\n{indent});\n"
        tail_match = re.search(r"[ \t]*$", body)
        insert_at = tail_match.start() if tail_match else len(body)
        prefix = body[:insert_at]
        if prefix and not prefix.endswith("\n"):
            prefix += "\n"
        return prefix + add_block + body[insert_at:]

    text = pbxproj_path.read_text(encoding="utf-8")
    replacements: list[tuple[int, int, str]] = []
    for isa_match in re.finditer(r"isa\s*=\s*XCBuildConfiguration\s*;", text):
        bs_match = re.search(r"buildSettings\s*=\s*\{", text[isa_match.end() :])
        if not bs_match:
            continue
        if "}" in text[isa_match.end() : isa_match.end() + bs_match.start()]:
            continue
        open_brace = isa_match.end() + bs_match.end() - 1
        close_brace = _find_matching_delim(text, open_brace, "{", "}")
        body = text[open_brace + 1 : close_brace]
        if not re.search(r"(?m)^\s*(?:INFOPLIST_FILE|PRODUCT_NAME)\s*=", body):
            continue
        replacements.append((open_brace + 1, close_brace, patch_build_settings(body)))

    if not replacements:
        raise RuntimeError(f"matched 0 target XCBuildConfiguration blocks in {pbxproj_path}")

    out_parts: list[str] = []
    cursor = 0
    for start, end, new_body in replacements:
        out_parts.append(text[cursor:start])
        out_parts.append(new_body)
        cursor = end
    out_parts.append(text[cursor:])
    write_text_atomic(pbxproj_path, "".join(out_parts))
    print(f"IOS_PBXPROJ_PATCH_OK configs={len(replacements)} lib={picker_lib}", flush=True)
    return len(replacements)


def _merge_privacy_dict(data: dict) -> dict:
    if "NSPrivacyTracking" not in data:
        data["NSPrivacyTracking"] = False
    if not isinstance(data.get("NSPrivacyTrackingDomains"), list):
        data["NSPrivacyTrackingDomains"] = []
    if not isinstance(data.get("NSPrivacyCollectedDataTypes"), list):
        data["NSPrivacyCollectedDataTypes"] = []
    api_types = data.get("NSPrivacyAccessedAPITypes")
    if not isinstance(api_types, list):
        api_types = []
    target_cat = "NSPrivacyAccessedAPICategoryFileTimestamp"
    target_entry = next(
        (e for e in api_types if isinstance(e, dict) and e.get("NSPrivacyAccessedAPIType") == target_cat),
        None,
    )
    if target_entry is None:
        target_entry = {"NSPrivacyAccessedAPIType": target_cat, "NSPrivacyAccessedAPITypeReasons": []}
        api_types.append(target_entry)
    reasons = target_entry.get("NSPrivacyAccessedAPITypeReasons")
    if not isinstance(reasons, list):
        reasons = []
    for code in ("C617.1", "3B52.1"):
        if code not in reasons:
            reasons.append(code)
    target_entry["NSPrivacyAccessedAPITypeReasons"] = reasons
    data["NSPrivacyAccessedAPITypes"] = api_types
    return data


def patch_info_plists_and_privacy(out_dir: Path, privacy_stage: Path) -> None:
    plists = [
        p
        for p in out_dir.rglob("*.plist")
        if p.is_file()
        and (p.name == "Info.plist" or p.name.endswith("-Info.plist"))
        and "DerivedData" not in p.parts
        and not any(part.endswith(EXCLUDED_SUFFIXES) for part in p.parts)
    ]
    if not plists:
        raise RuntimeError(f"no Info.plist found under {out_dir}")

    plutil_bin = shutil.which("plutil")
    wolf_uti = {
        "UTTypeIdentifier": "com.lwsmf.remake.wolf-save",
        "UTTypeDescription": "WOLF RPG Save File",
        "UTTypeConformsTo": ["public.data"],
        "UTTypeTagSpecification": {
            "public.filename-extension": ["sav"],
            "public.mime-type": ["application/octet-stream"],
        },
    }
    hbox_uti = {
        "UTTypeIdentifier": "com.lwsmf.remake.hbox-save",
        "UTTypeDescription": "HBOX RPG Maker MV Save File",
        "UTTypeConformsTo": ["public.data"],
        "UTTypeTagSpecification": {
            "public.filename-extension": ["rpgsave"],
            "public.mime-type": ["application/octet-stream"],
        },
    }
    managed_utis = {"com.lwsmf.remake.wolf-save", "com.lwsmf.remake.hbox-save"}
    managed_doc_types = managed_utis | {"public.zip-archive", "public.json"}
    required_doc_types = [
        {"CFBundleTypeName": "WOLF RPG Save File", "LSHandlerRank": "Owner", "LSItemContentTypes": ["com.lwsmf.remake.wolf-save"]},
        {"CFBundleTypeName": "HBOX RPG Maker MV Save File", "LSHandlerRank": "Owner", "LSItemContentTypes": ["com.lwsmf.remake.hbox-save"]},
        {"CFBundleTypeName": "Save Archive (ZIP)", "LSHandlerRank": "Alternate", "LSItemContentTypes": ["public.zip-archive"]},
        {"CFBundleTypeName": "LWSMF Save JSON", "LSHandlerRank": "Alternate", "LSItemContentTypes": ["public.json"]},
    ]

    for plist_path in plists:
        raw = plist_path.read_bytes()
        fmt = plistlib.FMT_BINARY if raw.startswith(b"bplist") else plistlib.FMT_XML
        data = plistlib.loads(raw)
        if not isinstance(data, dict):
            raise RuntimeError(f"plist root is not a dictionary: {plist_path}")
        data["CFBundleDisplayName"] = APP_LABEL_DEFAULT
        data["CFBundleName"] = APP_LABEL_DEFAULT
        data["LSSupportsOpeningDocumentsInPlace"] = True
        data["UIFileSharingEnabled"] = True
        data["CADisableMinimumFrameDurationOnPhone"] = True
        data["NSLocalNetworkUsageDescription"] = (
            "用于在局域网内启动临时存档传输服务，供您的电脑或其他设备扫码导入导出游戏存档。"
        )
        ats = data.get("NSAppTransportSecurity")
        if isinstance(ats, dict) and ats.get("NSAllowsArbitraryLoads") is True:
            raise RuntimeError(f"forbidden NSAllowsArbitraryLoads=True in {plist_path}")
        existing_utis = [
            item
            for item in data.get("UTExportedTypeDeclarations", [])
            if isinstance(item, dict) and item.get("UTTypeIdentifier") not in managed_utis
        ]
        data["UTExportedTypeDeclarations"] = [wolf_uti, hbox_uti] + existing_utis
        existing_docs = [
            item
            for item in data.get("CFBundleDocumentTypes", [])
            if isinstance(item, dict) and not (set(item.get("LSItemContentTypes") or []) & managed_doc_types)
        ]
        data["CFBundleDocumentTypes"] = required_doc_types + existing_docs
        write_bytes_atomic(plist_path, plistlib.dumps(data, fmt=fmt))
        if plutil_bin:
            run_step([plutil_bin, "-lint", str(plist_path)])
        print(f"IOS_PLIST_PATCH_OK path={plist_path}", flush=True)

    existing_privacy = [
        p
        for p in out_dir.rglob("PrivacyInfo.xcprivacy")
        if p.is_file() and "DerivedData" not in p.parts and not any(part.endswith(EXCLUDED_SUFFIXES) for part in p.parts)
    ]
    if existing_privacy:
        for priv_path in existing_privacy:
            raw_priv = priv_path.read_bytes()
            fmt_priv = plistlib.FMT_BINARY if raw_priv.startswith(b"bplist") else plistlib.FMT_XML
            priv_data = plistlib.loads(raw_priv)
            if not isinstance(priv_data, dict):
                raise RuntimeError(f"PrivacyInfo.xcprivacy root is not a dictionary: {priv_path}")
            write_bytes_atomic(priv_path, plistlib.dumps(_merge_privacy_dict(priv_data), fmt=fmt_priv))
            if plutil_bin:
                run_step([plutil_bin, "-lint", str(priv_path)])
            print(f"IOS_PRIVACY_MERGE_OK path={priv_path}", flush=True)
    else:
        target_priv = plists[0].parent / "PrivacyInfo.xcprivacy"
        payload = plistlib.dumps(_merge_privacy_dict({}), fmt=plistlib.FMT_XML)
        write_bytes_atomic(target_priv, payload)
        write_bytes_atomic(privacy_stage, payload)
        if plutil_bin:
            run_step([plutil_bin, "-lint", str(target_priv)])
        print(f"IOS_PRIVACY_CREATE_OK path={target_priv}", flush=True)


def register_privacy_in_pbxproj(pbxproj_path: Path, out_dir: Path) -> None:
    if not pbxproj_path.is_file():
        raise RuntimeError(f"project.pbxproj not found: {pbxproj_path}")
    privacy_files = sorted(
        p
        for p in out_dir.rglob("PrivacyInfo.xcprivacy")
        if p.is_file() and "DerivedData" not in p.parts and not any(part.endswith(EXCLUDED_SUFFIXES) for part in p.parts)
    )
    if not privacy_files:
        raise RuntimeError(f"PrivacyInfo.xcprivacy not found under {out_dir}")

    project_root = pbxproj_path.parent.parent.resolve()
    rel_path = privacy_files[0].resolve().relative_to(project_root).as_posix()
    text = pbxproj_path.read_text(encoding="utf-8")
    changed = False

    ref_match = re.search(
        r"(?m)^\s*([A-Za-z0-9_]+)(?:\s*/\*[^*]*\*/)?\s*=\s*\{[^}]*\bisa\s*=\s*PBXFileReference\b[^}]*PrivacyInfo\.xcprivacy",
        text,
    )
    if ref_match:
        fileref_id = ref_match.group(1)
    else:
        fileref_id = _alloc_pbx_id("lwsmf:PrivacyInfo.xcprivacy:fileref", text)
        sec_match = re.search(r"(?m)^/\* Begin PBXFileReference section \*/\r?\n", text)
        if not sec_match:
            raise RuntimeError("PBXFileReference section not found in project.pbxproj")
        ref_line = (
            f"\t\t{fileref_id} /* PrivacyInfo.xcprivacy */ = "
            f"{{isa = PBXFileReference; lastKnownFileType = text.xml; name = PrivacyInfo.xcprivacy; "
            f"path = {_pbx_quote_if_needed(rel_path)}; sourceTree = SOURCE_ROOT; }};\n"
        )
        text = text[: sec_match.end()] + ref_line + text[sec_match.end() :]
        changed = True

        group_id_match = re.search(r"(?m)^\s*mainGroup\s*=\s*([A-Za-z0-9_]+)\b", text)
        inserted = False
        if group_id_match:
            mg_id = group_id_match.group(1)
            mg_match = re.search(rf"(?m)^\s*{re.escape(mg_id)}(?:\s*/\*[^*]*\*/)?\s*=\s*\{{", text)
            if mg_match:
                mg_open = mg_match.end() - 1
                mg_close = _find_matching_delim(text, mg_open, "{", "}")
                ch_match = re.search(r"\bchildren\s*=\s*\(", text[mg_open : mg_close + 1])
                if ch_match:
                    ch_open = mg_open + ch_match.end() - 1
                    ch_close = _find_matching_delim(text, ch_open, "(", ")")
                    if fileref_id not in text[ch_open + 1 : ch_close]:
                        text = text[: ch_open + 1] + f"\n\t\t\t\t{fileref_id} /* PrivacyInfo.xcprivacy */," + text[ch_open + 1 :]
                    inserted = True
        if not inserted:
            first_grp = re.search(r"isa\s*=\s*PBXGroup\s*;[^}]*\bchildren\s*=\s*\(", text)
            if first_grp:
                ch_open = first_grp.end() - 1
                ch_close = _find_matching_delim(text, ch_open, "(", ")")
                if fileref_id not in text[ch_open + 1 : ch_close]:
                    text = text[: ch_open + 1] + f"\n\t\t\t\t{fileref_id} /* PrivacyInfo.xcprivacy */," + text[ch_open + 1 :]

    bf_match = re.search(
        rf"(?m)^\s*([A-Za-z0-9_]+)(?:\s*/\*[^*]*\*/)?\s*=\s*\{{[^}}]*\bisa\s*=\s*PBXBuildFile\b[^}}]*\bfileRef\s*=\s*{re.escape(fileref_id)}\b",
        text,
    )
    if bf_match:
        build_id = bf_match.group(1)
    else:
        build_id = _alloc_pbx_id("lwsmf:PrivacyInfo.xcprivacy:buildfile", text)
        bf_sec = re.search(r"(?m)^/\* Begin PBXBuildFile section \*/\r?\n", text)
        if not bf_sec:
            raise RuntimeError("PBXBuildFile section not found in project.pbxproj")
        bf_line = (
            f"\t\t{build_id} /* PrivacyInfo.xcprivacy in Resources */ = "
            f"{{isa = PBXBuildFile; fileRef = {fileref_id} /* PrivacyInfo.xcprivacy */; }};\n"
        )
        text = text[: bf_sec.end()] + bf_line + text[bf_sec.end() :]
        changed = True

    phase_updates: list[tuple[int, str]] = []
    for res_match in re.finditer(r"isa\s*=\s*PBXResourcesBuildPhase\s*;", text):
        files_match = re.search(r"\bfiles\s*=\s*\(", text[res_match.end() :])
        if not files_match:
            continue
        if "}" in text[res_match.end() : res_match.end() + files_match.start()]:
            continue
        files_open = res_match.end() + files_match.end() - 1
        files_close = _find_matching_delim(text, files_open, "(", ")")
        files_inner = text[files_open + 1 : files_close]
        if build_id in files_inner or "PrivacyInfo.xcprivacy" in files_inner:
            continue
        indent_match = re.search(r"(?m)^([ \t]+)[A-Za-z0-9_]+", files_inner)
        entry_indent = indent_match.group(1) if indent_match else "\t\t\t\t"
        prefix = "" if files_inner.endswith("\n") else "\n"
        phase_updates.append((files_close, f"{prefix}{entry_indent}{build_id} /* PrivacyInfo.xcprivacy in Resources */,\n"))

    if phase_updates:
        parts: list[str] = []
        cursor = 0
        for insert_at, snippet in phase_updates:
            parts.append(text[cursor:insert_at])
            parts.append(snippet)
            cursor = insert_at
        parts.append(text[cursor:])
        text = "".join(parts)
        changed = True

    if changed:
        write_text_atomic(pbxproj_path, text)
    print(f"IOS_PBXPROJ_PRIVACY_OK changed={int(changed)} rel={rel_path} phases={len(phase_updates)}", flush=True)


def verify_launch_splash(out_dir: Path, expected_src: Path) -> None:
    imageset = next((p for p in out_dir.rglob("SplashImage.imageset") if p.is_dir()), None)
    if imageset is None:
        raise RuntimeError(f"SplashImage.imageset missing in exported iOS project under {out_dir}")
    pngs = sorted(p for p in imageset.glob("*.png") if p.is_file() and p.stat().st_size > 0)
    if not pngs:
        raise RuntimeError(f"SplashImage.imageset has no PNG files: {imageset}")
    if not expected_src.is_file():
        raise RuntimeError(f"custom splash source missing: {expected_src}")

    expected_sha = sha256_file(expected_src)
    matched = [p.name for p in pngs if sha256_file(p) == expected_sha]
    if not matched:
        from PIL import Image, ImageChops

        resampling = getattr(Image, "Resampling", Image).LANCZOS
        with Image.open(expected_src) as src_im:
            src_rgb = src_im.convert("RGB")
            details = []
            for p in pngs:
                with Image.open(p) as out_im:
                    out_rgb = out_im.convert("RGB")
                    ref = src_rgb if out_rgb.size == src_rgb.size else src_rgb.resize(out_rgb.size, resampling)
                    diff = ImageChops.difference(out_rgb, ref)
                    hist = diff.histogram()
                    total_vals = out_rgb.size[0] * out_rgb.size[1] * 3
                    mean_diff = sum((i % 256) * count for i, count in enumerate(hist)) / max(1, total_vals)
                    details.append(f"{p.name}({out_rgb.size[0]}x{out_rgb.size[1]},mad={mean_diff:.2f})")
                    if mean_diff <= 4.0:
                        matched.append(p.name)
        if not matched:
            raise RuntimeError(
                f"SplashImage.imageset PNGs ({', '.join(details)}) do not match {expected_src.name} ({src_rgb.size[0]}x{src_rgb.size[1]})"
            )
    print(f"IOS_SPLASH_VERIFY_OK imageset={imageset} matched={','.join(matched)}", flush=True)


def verify_exported_picker_symbols(syms_text: str, app_bin: Path | str) -> None:
    for sym in REQUIRED_PICKER_SYMBOLS:
        if not re.search(rf"(?<![A-Za-z0-9_])_?{re.escape(sym)}(?![A-Za-z0-9_])", syms_text):
            raise RuntimeError(f"iOS binary missing exported picker symbol: {sym} ({Path(app_bin).name})")


def verify_app_security(app_src: Path, out_dir: Path) -> None:
    info_path = app_src / "Info.plist"
    if not info_path.is_file():
        raise RuntimeError(f"built Info.plist missing: {info_path}")
    info = plistlib.loads(info_path.read_bytes())
    if not isinstance(info.get("NSLocalNetworkUsageDescription"), str) or not info["NSLocalNetworkUsageDescription"].strip():
        raise RuntimeError(f"built Info.plist missing NSLocalNetworkUsageDescription: {info_path}")
    ats = info.get("NSAppTransportSecurity")
    if isinstance(ats, dict) and ats.get("NSAllowsArbitraryLoads") is True:
        raise RuntimeError(f"built Info.plist must not enable NSAllowsArbitraryLoads: {info_path}")
    for ent_path in list(out_dir.rglob("*.entitlements")) + list(app_src.rglob("*.xcent")):
        if not ent_path.is_file():
            continue
        try:
            ent = plistlib.loads(ent_path.read_bytes())
        except Exception as exc:
            raise RuntimeError(f"failed to parse entitlements plist {ent_path}: {exc}") from exc
        if not isinstance(ent, dict):
            continue
        for key in FORBIDDEN_ENTITLEMENTS:
            if ent.get(key) is True:
                raise RuntimeError(f"forbidden paid/sideload entitlement {key}=True in {ent_path}")
    print(f"IOS_APP_SECURITY_VERIFY_OK app={app_src}", flush=True)


def _publish_ios_directory(stage: Path, destination: Path, *, force: bool) -> None:
    # Darwin can exchange two nonempty directories in one operation on the same volume.
    rename_swap = 0x00000002
    rename_excl = 0x00000004
    flags = rename_excl
    if force and destination.exists():
        if destination.is_symlink() or not destination.is_dir():
            raise RuntimeError("Refusing to replace a non-directory or symlink")
        flags = rename_swap
    rename = ctypes.CDLL(None, use_errno=True).renamex_np
    rename.argtypes = [ctypes.c_char_p, ctypes.c_char_p, ctypes.c_uint]
    rename.restype = ctypes.c_int
    if rename(os.fsencode(stage), os.fsencode(destination), flags) != 0:
        err = ctypes.get_errno()
        raise OSError(err, os.strerror(err))


def package_ios(args: argparse.Namespace, repo_root: Path = REPO_ROOT) -> int:
    try:
        validate_semver_version(args.version)
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr, flush=True)
        return 2

    if not args.unsigned:
        preset_text = (repo_root / "godot/export_presets.cfg").read_text(encoding="utf-8") if (repo_root / "godot/export_presets.cfg").is_file() else ""
        if 'application/app_store_team_id="XXXXXXXXXX"' in preset_text or 'application/app_store_team_id=""' in preset_text:
            print("ERROR: iOS app_store_team_id in godot/export_presets.cfg must be set before signed export", file=sys.stderr, flush=True)
            return 2

    media_pak_path = normalize_cli_path(args.media_pak, repo_root) if args.media_pak.strip() else None
    lossless = True if args.lossless is None else bool(args.lossless)
    delta = True if args.delta is None else bool(args.delta)
    brotli = True if args.brotli is None else bool(args.brotli)
    if media_pak_path is not None:
        if args.lossless is True:
            print("ERROR: --lossless and --media-pak are mutually exclusive", file=sys.stderr, flush=True)
            return 2
        if args.delta is True:
            print("ERROR: --delta requires --lossless", file=sys.stderr, flush=True)
            return 2
        lossless = False
        delta = False

    if delta and not lossless:
        print("ERROR: --delta requires --lossless", file=sys.stderr, flush=True)
        return 2

    if media_pak_path is not None and not media_pak_path.is_file():
        print(f"ERROR: media.pak not found: {args.media_pak}", file=sys.stderr, flush=True)
        return 2

    template_path = resolve_custom_template(repo_root, "ios", args.template)
    if template_path is None:
        print(
            "ERROR: custom iOS 2D Mono template is required; use --template FILE or place it under work/out/templates/ios/",
            file=sys.stderr,
            flush=True,
        )
        return 2
    if not args.template.strip():
        print(f"== auto-detected custom iOS template: {template_path} ==", flush=True)

    has_gd = bool(args.game_data.strip())
    has_wa = bool(args.work_all.strip())
    if has_gd != has_wa:
        print("ERROR: --game-data and --work-all must be specified together", file=sys.stderr, flush=True)
        return 2

    if platform.system() != "Darwin":
        print(f"ERROR: tools/package_ios.sh requires macOS with Xcode (current host: {platform.system()}).", file=sys.stderr, flush=True)
        print("       On Windows, trigger .github/workflows/ios-unsigned.yml for the engine IPA, then run:", file=sys.stderr, flush=True)
        print("         bash tools/inject_ios_data.sh <engine-only.ipa> --game-data game_data --work-all work/all [--out <full.ipa>]", file=sys.stderr, flush=True)
        return 1

    out_dir = normalize_cli_path(args.out_dir, repo_root) if args.out_dir.strip() else repo_root / "dist/ios" / args.version
    if args.dry_run:
        run_step([sys.executable, str(repo_root / "tools/mobile/env_check.py"), "--target", "ios", "--strict"], cwd=repo_root)
        print(f"IOS_PACKAGE_DRY_RUN_OK out={out_dir}", flush=True)
        return 0

    run_step([sys.executable, str(repo_root / "tools/mobile/env_check.py"), "--target", "ios", "--strict"], cwd=repo_root)
    godot_bin = args.godot.strip() or resolve_godot_bin(repo_root)
    dotnet_bin = args.dotnet.strip() or resolve_dotnet_bin(repo_root)
    if not godot_bin or not Path(godot_bin).is_file():
        print("ERROR: Godot 4.7.2 Mono not found", file=sys.stderr, flush=True)
        return 2
    if not dotnet_bin or not Path(dotnet_bin).is_file():
        print("ERROR: dotnet 8 not found", file=sys.stderr, flush=True)
        return 2

    env = make_dotnet_env(dotnet_bin)
    try:
        _validate_out_dir_under_allowed_roots(repo_root, out_dir)
    except RuntimeError as exc:
        print(f"ERROR: {exc}", file=sys.stderr, flush=True)
        return 2

    if out_dir.exists() and not args.force:
        print(f"ERROR: output dir exists (pass --force): {out_dir}", file=sys.stderr, flush=True)
        return 2

    preset_file = repo_root / "godot/export_presets.cfg"
    icon_out = repo_root / f"work/out/release_icons.ios.{os.getpid()}"
    icon_stage = repo_root / "godot/assets/boot/generated"
    icon_stage_created = not icon_stage.is_dir()
    version_code = _version_code_from_semver(args.version)
    out_dir.parent.mkdir(parents=True, exist_ok=True)
    staging = Path(tempfile.mkdtemp(prefix=f".{out_dir.name}.stage-", dir=out_dir.parent))
    privacy_stage = staging / ".generated_PrivacyInfo.xcprivacy"

    try:
        with backup_files((preset_file,)), temp_solution(repo_root, dotnet_bin, env=env):
            print("== preparing iOS icons ==", flush=True)
            publish_src = normalize_cli_path(os.environ.get("LWSMF_PUBLISH_DIR", "work/all/_publish"), repo_root)
            icon_cmd = [
                sys.executable,
                str(repo_root / "tools/sync_release_icons.py"),
                "--platform",
                "ios",
                "--source-dir",
                str(publish_src),
                "--out-dir",
                str(icon_out),
                "--stage-res",
                str(icon_stage),
            ]
            if args.allow_placeholder or os.environ.get("LWSMF_ALLOW_PLACEHOLDER_ICONS") == "1":
                icon_cmd.append("--allow-placeholder")
            run_step(icon_cmd, cwd=repo_root, env=env)

            if not template_path.is_file():
                print(f"ERROR: custom iOS template not found: {template_path}", file=sys.stderr, flush=True)
                return 2
            patch_export_preset(
                preset_file,
                "iOS",
                [
                    ("application/short_version", args.version),
                    ("application/version", str(version_code)),
                    ("custom_template/release", to_godot_path(template_path)),
                ],
                repo_root=repo_root,
            )

            print("== building C# core library (-c ExportRelease) ==", flush=True)
            run_step([dotnet_bin, "build", str(repo_root / "godot/Lwsmf.csproj"), "-c", "ExportRelease", "-v:minimal"], cwd=repo_root, env=env)
            print("== building C# core library (-c Debug) for headless import ==", flush=True)
            run_step([dotnet_bin, "build", str(repo_root / "godot/Lwsmf.csproj"), "-c", "Debug", "-v:minimal"], cwd=repo_root, env=env)

            print("== importing & exporting Godot iOS project ==", flush=True)
            import_log = repo_root / "work/out/package_ios_import.log"
            export_log = repo_root / "work/out/package_ios_export.log"
            export_target = staging / "Lwsmf.xcodeproj"
            run_step(
                [
                    sys.executable,
                    str(repo_root / "tools/run_godot_headless.py"),
                    "--godot",
                    godot_bin,
                    "--dotnet",
                    dotnet_bin,
                    "--project",
                    str(repo_root / "godot"),
                    "--mode",
                    "import",
                    "--timeout",
                    "60",
                    "--log",
                    str(import_log),
                    "--quiet",
                ],
                cwd=repo_root,
                env=env,
            )
            run_step(
                [
                    sys.executable,
                    str(repo_root / "tools/run_godot_headless.py"),
                    "--godot",
                    godot_bin,
                    "--dotnet",
                    dotnet_bin,
                    "--project",
                    str(repo_root / "godot"),
                    "--mode",
                    "export",
                    "--timeout",
                    "900",
                    "--preserve-templates",
                    "--expect-file",
                    str(export_target),
                    "--log",
                    str(export_log),
                    "--",
                    "--export-release",
                    "iOS",
                    str(export_target),
                ],
                cwd=repo_root,
                env=env,
            )
            check_godot_export_log_fatal(export_log, "iOS")

            xcodeproj = next((p for p in sorted(staging.rglob("*.xcodeproj")) if p.is_dir() and len(p.relative_to(staging).parts) <= 3), None)
            if xcodeproj is None:
                raise RuntimeError(f".xcodeproj not found under {staging}")

            ios_picker_src = repo_root / "godot/platform/ios/LwsmfIosFilePicker.mm"
            if not ios_picker_src.is_file():
                raise RuntimeError(f"iOS file picker source missing: {ios_picker_src}")
            ios_native_dir = staging / "native"
            ios_native_dir.mkdir(parents=True, exist_ok=True)
            ios_picker_obj = ios_native_dir / "LwsmfIosFilePicker.o"
            ios_picker_lib = ios_native_dir / "liblwsmf_ios_picker.a"
            print("== compiling iOS native file picker static library ==", flush=True)
            run_step(
                ["xcrun", "-sdk", "iphoneos", "clang++", "-arch", "arm64", "-mios-version-min=15.0", "-fobjc-arc", "-std=c++17", "-c", str(ios_picker_src), "-o", str(ios_picker_obj)],
                cwd=repo_root,
                env=env,
            )
            run_step(["xcrun", "-sdk", "iphoneos", "ar", "rcs", str(ios_picker_lib), str(ios_picker_obj)], cwd=repo_root, env=env)

            print("== patching Xcode project OTHER_LDFLAGS for static iOS picker ==", flush=True)
            pbxproj = xcodeproj / "project.pbxproj"
            patch_pbxproj_ldflags(pbxproj, ios_picker_lib)

            print("== patching iOS Info.plist & PrivacyInfo.xcprivacy ==", flush=True)
            patch_info_plists_and_privacy(staging, privacy_stage)

            print("== registering PrivacyInfo.xcprivacy in Xcode project.pbxproj ==", flush=True)
            register_privacy_in_pbxproj(pbxproj, staging)

            print("== verifying iOS launch screen SplashImage.imageset ==", flush=True)
            verify_launch_splash(staging, repo_root / "godot/assets/boot/splash_static.png")

            list_proc = subprocess.run(["xcodebuild", "-list", "-project", str(xcodeproj)], capture_output=True, text=True, timeout=60, check=True)
            schemes: list[str] = []
            in_schemes = False
            for line in list_proc.stdout.splitlines():
                if line.strip() == "Schemes:":
                    in_schemes = True
                    continue
                if in_schemes:
                    if not line.strip():
                        break
                    schemes.append(line.strip())
            scheme = "Lwsmf" if "Lwsmf" in schemes else (schemes[0] if schemes else "")
            if not scheme:
                raise RuntimeError("no Xcode scheme detected")

            derived_data = staging / "DerivedData"
            print(f"== building unsigned Release .app (scheme={scheme}) ==", flush=True)
            run_step(
                [
                    "xcodebuild",
                    "-project",
                    str(xcodeproj),
                    "-scheme",
                    scheme,
                    "-configuration",
                    "Release",
                    "-sdk",
                    "iphoneos",
                    "-derivedDataPath",
                    str(derived_data),
                    "CODE_SIGNING_ALLOWED=NO",
                    "CODE_SIGNING_REQUIRED=NO",
                    "CODE_SIGN_IDENTITY=",
                    "DEVELOPMENT_TEAM=",
                    "STRIP_INSTALLED_PRODUCT=YES",
                    "STRIP_STYLE=non-global",
                    "DEPLOYMENT_POSTPROCESSING=YES",
                    "COPY_PHASE_STRIP=YES",
                    "DEBUG_INFORMATION_FORMAT=dwarf",
                    "build",
                ],
                cwd=repo_root,
                env=env,
            )

            app_src = next((p for p in sorted((derived_data / "Build/Products").rglob("*.app")) if p.is_dir()), None)
            if app_src is None:
                raise RuntimeError(".app build output missing")

            app_bin_name = "Lwsmf"
            app_info = app_src / "Info.plist"
            if app_info.is_file():
                try:
                    app_bin_name = str(plistlib.loads(app_info.read_bytes()).get("CFBundleExecutable") or "Lwsmf")
                except Exception:
                    app_bin_name = "Lwsmf"
            app_bin = app_src / app_bin_name
            if not app_bin.is_file():
                raise RuntimeError(f".app executable missing: {app_bin}")

            nm_res = subprocess.run(["xcrun", "nm", "-gU", str(app_bin)], capture_output=True, text=True, timeout=60, check=False)
            dyld_res = subprocess.run(["xcrun", "dyld_info", "-exports", str(app_bin)], capture_output=True, text=True, timeout=60, check=False)
            if nm_res.returncode != 0 and nm_res.stderr:
                print(f"WARN: xcrun nm exited {nm_res.returncode}: {nm_res.stderr.strip()}", file=sys.stderr, flush=True)
            if dyld_res.returncode != 0 and dyld_res.stderr:
                print(f"WARN: xcrun dyld_info exited {dyld_res.returncode}: {dyld_res.stderr.strip()}", file=sys.stderr, flush=True)
            verify_exported_picker_symbols(nm_res.stdout + "\n" + dyld_res.stdout, app_bin)

            verify_app_security(app_src, staging)

            if not (app_src / "PrivacyInfo.xcprivacy").is_file() and privacy_stage.is_file():
                shutil.copy2(privacy_stage, app_src / "PrivacyInfo.xcprivacy")
            privacy_stage.unlink(missing_ok=True)
            if not (app_src / "PrivacyInfo.xcprivacy").is_file():
                raise RuntimeError(f"PrivacyInfo.xcprivacy missing from built .app: {app_src}")
            write_text_atomic(app_src / "lwsmf_template.txt", "custom-2d-gles3-mono\n")

            stage_dir = staging / "ipa-stage"
            if stage_dir.exists():
                shutil.rmtree(stage_dir)
            (stage_dir / "Payload").mkdir(parents=True, exist_ok=True)
            run_step(["ditto", str(app_src), str(stage_dir / "Payload" / app_src.name)], cwd=repo_root, env=env)

            ipa_path = staging / f"LWSMF-{args.version}-ios-arm64.ipa"
            _tmp_fd, _tmp_ipa_name = tempfile.mkstemp(prefix=f".{ipa_path.name}.", suffix=".tmp", dir=str(staging))
            os.close(_tmp_fd)
            tmp_ipa = Path(_tmp_ipa_name)
            try:
                run_step(
                    ["ditto", "-c", "-k", "--sequesterRsrc", "--keepParent", "Payload", str(tmp_ipa)],
                    cwd=stage_dir,
                    env=env,
                )
                os.replace(tmp_ipa, ipa_path)
            finally:
                tmp_ipa.unlink(missing_ok=True)
            shutil.rmtree(stage_dir, ignore_errors=True)
            shutil.rmtree(derived_data, ignore_errors=True)

            issues = ios_inject_data.validate_custom_engine_ipa(ipa_path)
            if issues:
                raise RuntimeError("; ".join(issues))
            with zipfile.ZipFile(ipa_path) as engine:
                if engine.testzip() is not None:
                    raise RuntimeError("Engine IPA failed CRC verification")
            ipas = [ipa_path]
            if has_gd and has_wa:
                inj_out = staging / f"LWSMF-{args.version}-ios-arm64-full.ipa"
                inj_cmd = [
                    sys.executable,
                    str(repo_root / "tools/mobile/ios_inject_data.py"),
                    str(ipa_path),
                    "--game-data",
                    str(normalize_cli_path(args.game_data, repo_root)),
                    "--work-all",
                    str(normalize_cli_path(args.work_all, repo_root)),
                    "--out",
                    str(inj_out),
                    "--force",
                ]
                if media_pak_path is not None:
                    inj_cmd.extend(["--media-pak", str(media_pak_path)])
                elif lossless:
                    inj_cmd.append("--lossless")
                    if delta:
                        inj_cmd.append("--delta")
                font_path = resolve_font_path(repo_root, args.font)
                if font_path is not None:
                    inj_cmd.extend(["--font", str(font_path)])
                for icon_candidate in (publish_src / "icon_mobile.jpg", icon_out / "ios_icon_1024.png"):
                    if icon_candidate.is_file():
                        inj_cmd.extend(["--icon", str(icon_candidate)])
                        break
                if brotli:
                    inj_cmd.append("--brotli")
                run_step(inj_cmd, cwd=repo_root, env=env)
                if not zipfile.is_zipfile(inj_out):
                    raise RuntimeError("Missing or invalid injected IPA")
                with zipfile.ZipFile(inj_out) as injected_zf:
                    bad_member = injected_zf.testzip()
                    if bad_member is not None:
                        raise RuntimeError(f"Injected IPA failed CRC verification: {bad_member}")
                ipas.append(inj_out)
                (staging / "media-lossless.pak").unlink(missing_ok=True)

            write_text_atomic(staging / "SHA256SUMS.txt", "\n".join(f"{sha256_file(p)}  {p.name}" for p in sorted(ipas)) + "\n")
        _publish_ios_directory(staging, out_dir, force=args.force)
    except (RuntimeError, OSError, zipfile.BadZipFile) as exc:
        print(f"ERROR: {exc}", file=sys.stderr, flush=True)
        return 1
    finally:
        # After a swap the staging name owns the previous release.
        shutil.rmtree(staging, ignore_errors=True)
        if icon_stage_created and icon_stage.exists():
            shutil.rmtree(icon_stage, ignore_errors=True)
        shutil.rmtree(icon_out, ignore_errors=True)
    print(f"IOS_PACKAGE_OK out={out_dir} ipa={out_dir / ipa_path.name}", flush=True)
    return 0


def main(argv: Sequence[str] | None = None) -> int:
    return package_ios(parse_args(argv), REPO_ROOT)


if __name__ == "__main__":
    raise SystemExit(main())
