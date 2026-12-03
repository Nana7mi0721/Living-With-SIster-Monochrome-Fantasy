#!/usr/bin/env bash
# Export and build an unsigned iOS arm64 IPA (macOS + Xcode only).
# On Windows/CI-artifact workflows, build the engine-only IPA on macOS and
# inject local game_data/media.pak via tools/inject_ios_data.sh.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

# shellcheck source=tools/lib_release_common.sh
source "$ROOT/tools/lib_release_common.sh"

VERSION="0.1.0"
OUT_DIR=""
GAME_DATA_DIR=""
WORK_ALL_DIR=""
MEDIA_PAK_OPT=""
SLIM=false
LOSSLESS=false
BROTLI=false
FONT_OPT=""
TEMPLATE_OPT=""
OFFICIAL_TEMPLATE=false
GODOT_BIN="${GODOT_BIN:-${GODOT:-$(command -v godot 2>/dev/null || command -v Godot 2>/dev/null || true)}}"
DOTNET_BIN="${DOTNET_BIN:-${DOTNET:-$(command -v dotnet 2>/dev/null || true)}}"
PYTHON_BIN="${PYTHON_BIN:-${PYTHON:-$(command -v python3 2>/dev/null || command -v python 2>/dev/null || true)}}"
UNSIGNED=1
DRY_RUN=false
FORCE=false
ALLOW_PLACEHOLDER=false

usage() {
  cat <<'EOF'
Usage: tools/package_ios.sh [options]

  --version V        package version (default: 0.1.0)
  --out-dir DIR      output directory (default: dist/ios/<version>)
  --game-data DIR    optional game_data directory to inject after build
  --work-all DIR     optional work/all directory (requires --game-data)
  --media-pak FILE   optional prebuilt media.pak override when injecting data
  --lossless         repack media.pak with pixel-exact lossless WebP when injecting data
  --slim             repack media.pak with WebP slimming when injecting data
  --brotli           compress large game_data JSONs as .json.br when injecting data
  --font FILE        optional Lolita.ttf to place at <app>/work/all/Lolita.ttf
  --template FILE    optional custom iOS ios.zip export template (auto-detected if present)
  --official-template  force Godot's official iOS template even if a custom template exists
  --godot PATH       Godot 4.7.2 Mono executable
  --dotnet PATH      dotnet 8 executable
  --unsigned         build unsigned .app -> .ipa (default & required)
  --dry-run          check macOS toolchain & preset without exporting
  --force            replace existing output directory under dist/ios or work/out
  --allow-placeholder  allow placeholder launcher icons if _publish artwork is absent
  -h, --help         show this help
EOF
}

need_arg() {
  if [ "$#" -lt 2 ]; then
    echo "ERROR: option requires a value: $1" >&2
    exit 2
  fi
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version)   need_arg "$@"; VERSION="$2"; shift 2 ;;
    --out-dir)   need_arg "$@"; OUT_DIR="$2"; shift 2 ;;
    --game-data) need_arg "$@"; GAME_DATA_DIR="$2"; shift 2 ;;
    --work-all)  need_arg "$@"; WORK_ALL_DIR="$2"; shift 2 ;;
    --media-pak) need_arg "$@"; MEDIA_PAK_OPT="$2"; shift 2 ;;
    --lossless)  LOSSLESS=true; shift ;;
    --slim)      SLIM=true; shift ;;
    --brotli)    BROTLI=true; shift ;;
    --font)      need_arg "$@"; FONT_OPT="$2"; shift 2 ;;
    --template)  need_arg "$@"; TEMPLATE_OPT="$2"; shift 2 ;;
    --official-template) OFFICIAL_TEMPLATE=true; shift ;;
    --godot)     need_arg "$@"; GODOT_BIN="$2"; shift 2 ;;
    --dotnet)    need_arg "$@"; DOTNET_BIN="$2"; shift 2 ;;
    --unsigned)  UNSIGNED=1; shift ;;
    --dry-run)   DRY_RUN=true; shift ;;
    --force)     FORCE=true; shift ;;
    --allow-placeholder) ALLOW_PLACEHOLDER=true; shift ;;
    -h|--help)   usage; exit 0 ;;
    *) echo "ERROR: unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done

if [ "$SLIM" = true ] && [ "$LOSSLESS" = true ]; then
  echo "ERROR: --lossless and --slim are mutually exclusive" >&2
  exit 2
fi
if { [ "$SLIM" = true ] || [ "$LOSSLESS" = true ]; } && [ -n "$MEDIA_PAK_OPT" ]; then
  echo "ERROR: --slim/--lossless and --media-pak are mutually exclusive" >&2
  exit 2
fi
if [ -n "$MEDIA_PAK_OPT" ] && [ ! -f "$MEDIA_PAK_OPT" ]; then
  echo "ERROR: media.pak not found: $MEDIA_PAK_OPT" >&2
  exit 2
fi
if [ -n "$TEMPLATE_OPT" ] && [ "$OFFICIAL_TEMPLATE" = true ]; then
  echo "ERROR: --template and --official-template are mutually exclusive" >&2
  exit 2
fi
if [ -z "$TEMPLATE_OPT" ] && [ "$OFFICIAL_TEMPLATE" != true ] && [ "${LWSMF_OFFICIAL_TEMPLATE:-0}" != "1" ]; then
  for _tpl in \
    "$ROOT/work/out/templates/ios/ios.zip" \
    "$ROOT/dist/templates/ios/ios.zip"
  do
    if [ -s "$_tpl" ]; then
      TEMPLATE_OPT="$_tpl"
      echo "== auto-detected custom iOS template: $TEMPLATE_OPT =="
      break
    fi
  done
fi

HOST_OS="$(uname -s 2>/dev/null || echo unknown)"
if { [ -n "$GAME_DATA_DIR" ] && [ -z "$WORK_ALL_DIR" ]; } || { [ -z "$GAME_DATA_DIR" ] && [ -n "$WORK_ALL_DIR" ]; }; then
  echo "ERROR: --game-data and --work-all must be specified together" >&2
  exit 2
fi
if [ -z "$FONT_OPT" ] && [ -n "$WORK_ALL_DIR" ]; then
  if [ -n "${LWSMF_FONT_PATH:-}" ] && [ -f "$LWSMF_FONT_PATH" ]; then
    FONT_OPT="$LWSMF_FONT_PATH"
  else
    for dir in "$WORK_ALL_DIR" "$WORK_ALL_DIR/Data"; do
      for name in "Lolita.ttf" "LOLITA.TTF" "lolita.ttf"; do
        if [ -f "$dir/$name" ]; then
          FONT_OPT="$dir/$name"
          break 2
        fi
      done
    done
  fi
fi
if [ "$HOST_OS" != "Darwin" ]; then
  echo "ERROR: tools/package_ios.sh requires macOS with Xcode (current host: $HOST_OS)." >&2
  echo "       On Windows, trigger .github/workflows/ios-unsigned.yml for the engine IPA, then run:" >&2
  echo "         bash tools/inject_ios_data.sh <engine-only.ipa> --game-data game_data --work-all work/all [--out <full.ipa>]" >&2
  exit 1
fi

[ -n "$PYTHON_BIN" ] || { echo "ERROR: python3 not found" >&2; exit 2; }
[ -n "$OUT_DIR" ] || OUT_DIR="$ROOT/dist/ios/$VERSION"

if [ "$DRY_RUN" = true ]; then
  "$PYTHON_BIN" "$ROOT/tools/mobile/env_check.py" --target ios --strict
  echo "IOS_PACKAGE_DRY_RUN_OK out=$OUT_DIR"
  exit 0
fi

"$PYTHON_BIN" "$ROOT/tools/mobile/env_check.py" --target ios --strict
[ -n "$GODOT_BIN" ] && [ -x "$GODOT_BIN" ] || { echo "ERROR: Godot 4.7.2 Mono not found" >&2; exit 2; }
[ -n "$DOTNET_BIN" ] && [ -x "$DOTNET_BIN" ] || { echo "ERROR: dotnet 8 not found" >&2; exit 2; }
export DOTNET="$DOTNET_BIN"
export DOTNET_ROOT="$(dirname "$DOTNET_BIN")"
export PATH="$(dirname "$DOTNET_BIN"):$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export UseSharedCompilation=false
export MSBUILDDISABLENODEREUSE=1

"$PYTHON_BIN" - "$ROOT" "$OUT_DIR" <<'PY'
import sys
from pathlib import Path

root = Path(sys.argv[1]).resolve()
dest = Path(sys.argv[2])
if dest.is_symlink():
    print(f"ERROR: refusing symlink output dir: {dest}", file=sys.stderr)
    raise SystemExit(2)
resolved = dest.resolve()
allowed_roots = (
    (root / "dist" / "ios").resolve(),
    (root / "work" / "out").resolve(),
)

def is_child(path: Path, parent: Path) -> bool:
    try:
        path.relative_to(parent)
        return path != parent
    except ValueError:
        return False

if not any(is_child(resolved, base) for base in allowed_roots):
    print(f"ERROR: refusing --out-dir outside dist/ios or work/out: {dest}", file=sys.stderr)
    raise SystemExit(2)
PY

if [ -e "$OUT_DIR" ] && [ "$FORCE" != true ]; then
  echo "ERROR: output dir exists (pass --force): $OUT_DIR" >&2
  exit 2
fi
rm -rf -- "$OUT_DIR"
mkdir -p "$OUT_DIR"

SLN="$ROOT/godot/Lwsmf.sln"
SLN_CREATED=false
PRESET_FILE="$ROOT/godot/export_presets.cfg"
mkdir -p "$ROOT/work/out"
PRESET_BAK="$ROOT/work/out/export_presets.ios.$$.cfg"
ICON_OUT="$ROOT/work/out/release_icons.ios.$$"
ICON_STAGE="$ROOT/godot/assets/boot/generated"
ICON_STAGE_CREATED=false
CLEANED_UP=false
cleanup() {
  [ "$CLEANED_UP" = true ] && return 0
  CLEANED_UP=true
  set +e
  if [ -f "$PRESET_BAK" ]; then
    cp -f "$PRESET_BAK" "$PRESET_FILE"
    rm -f "$PRESET_BAK"
  fi
  if [ "$ICON_STAGE_CREATED" = true ]; then
    rm -rf "$ICON_STAGE"
  fi
  rm -rf "$ICON_OUT"
  cleanup_temp_solution
}
trap cleanup EXIT INT TERM

VERSION_CODE="$("$PYTHON_BIN" - "$VERSION" <<'PY'
import re
import sys

match = re.match(r"^(\d+)\.(\d+)\.(\d+)", sys.argv[1])
print(int(match.group(1)) * 10000 + int(match.group(2)) * 100 + int(match.group(3)) if match else 1)
PY
)"

echo "== preparing iOS icons =="
[ ! -d "$ICON_STAGE" ] && ICON_STAGE_CREATED=true
ICON_ARGS=(
  --platform ios
  --source-dir "${LWSMF_PUBLISH_DIR:-$ROOT/work/all/_publish}"
  --out-dir "$ICON_OUT"
  --stage-res "$ICON_STAGE"
)
if [ "$ALLOW_PLACEHOLDER" = true ] || [ "${LWSMF_ALLOW_PLACEHOLDER_ICONS:-0}" = "1" ]; then
  ICON_ARGS+=(--allow-placeholder)
fi
"$PYTHON_BIN" "$ROOT/tools/sync_release_icons.py" "${ICON_ARGS[@]}"

cp -f "$PRESET_FILE" "$PRESET_BAK"
PATCH_SETS=(
  --set "application/short_version=$VERSION"
  --set "application/version=$VERSION_CODE"
)
if [ -n "$TEMPLATE_OPT" ]; then
  [ -f "$TEMPLATE_OPT" ] || { echo "ERROR: custom iOS template not found: $TEMPLATE_OPT" >&2; exit 2; }
  PATCH_SETS+=(--set "custom_template/release=$(cd "$(dirname "$TEMPLATE_OPT")" && pwd)/$(basename "$TEMPLATE_OPT")")
fi
"$PYTHON_BIN" "$ROOT/tools/mobile/export_preset_template.py" \
  --preset-file "$PRESET_FILE" \
  --preset "iOS" \
  "${PATCH_SETS[@]}"

ensure_temp_solution

echo "== building C# core library (-c ExportRelease) =="
"$DOTNET_BIN" build "$ROOT/godot/Lwsmf.csproj" -c ExportRelease -v:minimal

# Godot's headless editor import discovers C# global classes from the Debug assembly.
echo "== building C# core library (-c Debug) for headless import =="
"$DOTNET_BIN" build "$ROOT/godot/Lwsmf.csproj" -c Debug -v:minimal

echo "== importing & exporting Godot iOS project =="
mkdir -p "$ROOT/work/out"
IOS_IMPORT_LOG="$ROOT/work/out/package_ios_import.log"
IOS_EXPORT_LOG="$ROOT/work/out/package_ios_export.log"
EXPORT_TARGET="$OUT_DIR/Lwsmf.xcodeproj"
"$PYTHON_BIN" "$ROOT/tools/run_godot_headless.py" \
  --godot "$GODOT_BIN" \
  --dotnet "$DOTNET" \
  --project "$ROOT/godot" \
  --mode import \
  --timeout 60 \
  --log "$IOS_IMPORT_LOG" \
  --quiet
"$PYTHON_BIN" "$ROOT/tools/run_godot_headless.py" \
  --godot "$GODOT_BIN" \
  --dotnet "$DOTNET" \
  --project "$ROOT/godot" \
  --mode export \
  --timeout 300 \
  --preserve-templates \
  --expect-file "$EXPORT_TARGET" \
  --log "$IOS_EXPORT_LOG" \
  -- --export-release "iOS" "$EXPORT_TARGET"

check_godot_export_log_fatal "$IOS_EXPORT_LOG" "iOS" || exit 1

XCODEPROJ="$(find "$OUT_DIR" -maxdepth 3 -type d -name '*.xcodeproj' | head -n1 || true)"
[ -n "$XCODEPROJ" ] || { echo "ERROR: .xcodeproj not found under $OUT_DIR" >&2; exit 1; }

IOS_PICKER_SRC="$ROOT/godot/platform/ios/LwsmfIosFilePicker.mm"
[ -f "$IOS_PICKER_SRC" ] || { echo "ERROR: iOS file picker source missing: $IOS_PICKER_SRC" >&2; exit 1; }
IOS_NATIVE_DIR="$OUT_DIR/native"
IOS_PICKER_OBJ="$IOS_NATIVE_DIR/LwsmfIosFilePicker.o"
IOS_PICKER_LIB="$IOS_NATIVE_DIR/liblwsmf_ios_picker.a"
mkdir -p "$IOS_NATIVE_DIR"
echo "== compiling iOS native file picker static library =="
xcrun -sdk iphoneos clang++ -arch arm64 -mios-version-min=15.0 -fobjc-arc -std=c++17 \
  -c "$IOS_PICKER_SRC" -o "$IOS_PICKER_OBJ"
xcrun -sdk iphoneos ar rcs "$IOS_PICKER_LIB" "$IOS_PICKER_OBJ"

echo "== patching Xcode project OTHER_LDFLAGS for static iOS picker =="
"$PYTHON_BIN" - "$XCODEPROJ/project.pbxproj" "$IOS_PICKER_LIB" <<'PY'
import re
import shlex
import sys
from pathlib import Path

pbxproj_path = Path(sys.argv[1])
picker_lib = sys.argv[2]
if not pbxproj_path.is_file():
    print(f"ERROR: project.pbxproj not found: {pbxproj_path}", file=sys.stderr)
    raise SystemExit(1)


def find_matching_delim(text: str, start_idx: int, open_ch: str, close_ch: str) -> int:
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


def pbx_quote(value: str) -> str:
    escaped = value.replace("\\", "\\\\").replace('"', '\\"')
    return f'"{escaped}"'


extra_items = [
    '"-force_load"',
    pbx_quote("$(PROJECT_DIR)/native/liblwsmf_ios_picker.a"),
    '"-framework"',
    '"UIKit"',
    '"-framework"',
    '"Foundation"',
    '"-framework"',
    '"UniformTypeIdentifiers"',
    '"-framework"',
    '"Network"',
]


def patch_build_settings(body: str) -> str:
    indent_match = re.search(r"(?m)^([ \t]+)[A-Za-z0-9_]+\s*=", body)
    indent = indent_match.group(1) if indent_match else "\t\t\t\t"
    item_indent = indent + "\t"
    formatted_extra = "\n".join(f"{item_indent}{item}," for item in extra_items)

    arr_match = re.search(r"(?m)^([ \t]*)OTHER_LDFLAGS\s*=\s*\(", body)
    if arr_match:
        open_paren = arr_match.end() - 1
        close_paren = find_matching_delim(body, open_paren, "(", ")")
        semi_match = re.match(r"\s*;", body[close_paren + 1 :])
        if not semi_match:
            raise ValueError("Malformed OTHER_LDFLAGS array in project.pbxproj")
        inner = body[open_paren + 1 : close_paren]
        stripped = inner.rstrip()
        if stripped:
            if not stripped.endswith(","):
                stripped += ","
            new_inner = f"{stripped}\n{formatted_extra}\n{arr_match.group(1)}"
        else:
            new_inner = f"\n{formatted_extra}\n{arr_match.group(1)}"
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
        all_items = [pbx_quote(tok) for tok in tokens] + extra_items
        items_block = "\n".join(f"{val_indent}{item}," for item in all_items)
        replacement = f"{key_indent}OTHER_LDFLAGS = (\n{items_block}\n{key_indent});"
        return body[: scalar_match.start()] + replacement + body[scalar_match.end() :]

    add_block = (
        f'{indent}OTHER_LDFLAGS = (\n'
        f'{item_indent}"$(inherited)",\n'
        f"{formatted_extra}\n"
        f"{indent});\n"
    )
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
    between = text[isa_match.end() : isa_match.end() + bs_match.start()]
    if "}" in between:
        continue
    open_brace = isa_match.end() + bs_match.end() - 1
    close_brace = find_matching_delim(text, open_brace, "{", "}")
    body = text[open_brace + 1 : close_brace]
    if not re.search(r"(?m)^\s*(?:INFOPLIST_FILE|PRODUCT_NAME)\s*=", body):
        continue
    replacements.append((open_brace + 1, close_brace, patch_build_settings(body)))

if not replacements:
    print(f"ERROR: matched 0 target XCBuildConfiguration blocks in {pbxproj_path}", file=sys.stderr)
    raise SystemExit(1)

out_parts: list[str] = []
cursor = 0
for start, end, new_body in replacements:
    out_parts.append(text[cursor:start])
    out_parts.append(new_body)
    cursor = end
out_parts.append(text[cursor:])
pbxproj_path.write_text("".join(out_parts), encoding="utf-8")
print(f"IOS_PBXPROJ_PATCH_OK configs={len(replacements)} lib={picker_lib}")
PY

echo "== patching iOS Info.plist & PrivacyInfo.xcprivacy =="
PRIVACY_STAGE_FILE="$OUT_DIR/.generated_PrivacyInfo.xcprivacy"
rm -f "$PRIVACY_STAGE_FILE"
"$PYTHON_BIN" - "$OUT_DIR" "$PRIVACY_STAGE_FILE" <<'PY'
import plistlib
import shutil
import subprocess
import sys
from pathlib import Path

out_dir = Path(sys.argv[1])
privacy_stage = Path(sys.argv[2])
excluded_suffixes = (".xcframework", ".framework", ".xcodeproj", ".xcassets")
plists = [
    p for p in out_dir.rglob("*.plist")
    if p.is_file() and (p.name == "Info.plist" or p.name.endswith("-Info.plist"))
    and "DerivedData" not in p.parts
    and not any(part.endswith(excluded_suffixes) for part in p.parts)
]
if not plists:
    print(f"ERROR: no Info.plist found under {out_dir}", file=sys.stderr)
    raise SystemExit(1)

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
managed_utis = {
    "com.lwsmf.remake.wolf-save",
    "com.lwsmf.remake.hbox-save",
}
managed_doc_content_types = managed_utis | {"public.zip-archive", "public.json"}
required_doc_types = [
    {
        "CFBundleTypeName": "WOLF RPG Save File",
        "LSHandlerRank": "Owner",
        "LSItemContentTypes": ["com.lwsmf.remake.wolf-save"],
    },
    {
        "CFBundleTypeName": "HBOX RPG Maker MV Save File",
        "LSHandlerRank": "Owner",
        "LSItemContentTypes": ["com.lwsmf.remake.hbox-save"],
    },
    {
        "CFBundleTypeName": "Save Archive (ZIP)",
        "LSHandlerRank": "Alternate",
        "LSItemContentTypes": ["public.zip-archive"],
    },
    {
        "CFBundleTypeName": "LWSMF Save JSON",
        "LSHandlerRank": "Alternate",
        "LSItemContentTypes": ["public.json"],
    },
]

for plist_path in plists:
    raw = plist_path.read_bytes()
    fmt = plistlib.FMT_BINARY if raw.startswith(b"bplist") else plistlib.FMT_XML
    data = plistlib.loads(raw)
    if not isinstance(data, dict):
        print(f"ERROR: plist root is not a dictionary: {plist_path}", file=sys.stderr)
        raise SystemExit(1)

    data["CFBundleDisplayName"] = "妹相随"
    data["CFBundleName"] = "妹相随"
    data["LSSupportsOpeningDocumentsInPlace"] = True
    data["UIFileSharingEnabled"] = True
    data["NSLocalNetworkUsageDescription"] = (
        "用于在局域网内启动临时存档传输服务，供您的电脑或其他设备扫码导入导出游戏存档。"
    )

    ats = data.get("NSAppTransportSecurity")
    if isinstance(ats, dict) and ats.get("NSAllowsArbitraryLoads") is True:
        print(f"ERROR: forbidden NSAllowsArbitraryLoads=True in {plist_path}", file=sys.stderr)
        raise SystemExit(1)

    existing_utis = [
        item for item in data.get("UTExportedTypeDeclarations", [])
        if isinstance(item, dict) and item.get("UTTypeIdentifier") not in managed_utis
    ]
    data["UTExportedTypeDeclarations"] = [wolf_uti, hbox_uti] + existing_utis

    existing_docs = []
    for item in data.get("CFBundleDocumentTypes", []):
        if not isinstance(item, dict):
            continue
        item_types = set(item.get("LSItemContentTypes") or [])
        if item_types & managed_doc_content_types:
            continue
        existing_docs.append(item)
    data["CFBundleDocumentTypes"] = required_doc_types + existing_docs

    plist_path.write_bytes(plistlib.dumps(data, fmt=fmt))
    if plutil_bin:
        subprocess.run([plutil_bin, "-lint", str(plist_path)], check=True)
    print(f"IOS_PLIST_PATCH_OK path={plist_path}")


def merge_privacy_dict(data: dict) -> dict:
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
    target_entry = None
    for entry in api_types:
        if isinstance(entry, dict) and entry.get("NSPrivacyAccessedAPIType") == target_cat:
            target_entry = entry
            break
    if target_entry is None:
        target_entry = {
            "NSPrivacyAccessedAPIType": target_cat,
            "NSPrivacyAccessedAPITypeReasons": [],
        }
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


existing_privacy = [
    p for p in out_dir.rglob("PrivacyInfo.xcprivacy")
    if p.is_file()
    and "DerivedData" not in p.parts
    and not any(part.endswith(excluded_suffixes) for part in p.parts)
]
if existing_privacy:
    for priv_path in existing_privacy:
        raw_priv = priv_path.read_bytes()
        fmt_priv = plistlib.FMT_BINARY if raw_priv.startswith(b"bplist") else plistlib.FMT_XML
        priv_data = plistlib.loads(raw_priv)
        if not isinstance(priv_data, dict):
            print(f"ERROR: PrivacyInfo.xcprivacy root is not a dictionary: {priv_path}", file=sys.stderr)
            raise SystemExit(1)
        merged = merge_privacy_dict(priv_data)
        priv_path.write_bytes(plistlib.dumps(merged, fmt=fmt_priv))
        if plutil_bin:
            subprocess.run([plutil_bin, "-lint", str(priv_path)], check=True)
        print(f"IOS_PRIVACY_MERGE_OK path={priv_path}")
else:
    target_priv = plists[0].parent / "PrivacyInfo.xcprivacy"
    merged = merge_privacy_dict({})
    payload = plistlib.dumps(merged, fmt=plistlib.FMT_XML)
    target_priv.write_bytes(payload)
    privacy_stage.write_bytes(payload)
    if plutil_bin:
        subprocess.run([plutil_bin, "-lint", str(target_priv)], check=True)
    print(f"IOS_PRIVACY_CREATE_OK path={target_priv}")
PY

echo "== registering PrivacyInfo.xcprivacy in Xcode project.pbxproj =="
"$PYTHON_BIN" - "$XCODEPROJ/project.pbxproj" "$OUT_DIR" <<'PY'
import hashlib
import re
import sys
from pathlib import Path

pbxproj_path = Path(sys.argv[1])
out_dir = Path(sys.argv[2]).resolve()
if not pbxproj_path.is_file():
    print(f"ERROR: project.pbxproj not found: {pbxproj_path}", file=sys.stderr)
    raise SystemExit(1)

excluded_suffixes = (".xcframework", ".framework", ".xcodeproj", ".xcassets")
privacy_files = sorted(
    p for p in out_dir.rglob("PrivacyInfo.xcprivacy")
    if p.is_file()
    and "DerivedData" not in p.parts
    and not any(part.endswith(excluded_suffixes) for part in p.parts)
)
if not privacy_files:
    print(f"ERROR: PrivacyInfo.xcprivacy not found under {out_dir}", file=sys.stderr)
    raise SystemExit(1)

project_root = pbxproj_path.parent.parent.resolve()
rel_path = privacy_files[0].resolve().relative_to(project_root).as_posix()
text = pbxproj_path.read_text(encoding="utf-8")


def find_matching_delim(src: str, start_idx: int, open_ch: str, close_ch: str) -> int:
    depth = 0
    i = start_idx
    n = len(src)
    in_quote = False
    while i < n:
        ch = src[i]
        if in_quote:
            if ch == "\\" and i + 1 < n:
                i += 2
                continue
            if ch == '"':
                in_quote = False
            i += 1
            continue
        if ch == "/" and i + 1 < n and src[i + 1] == "*":
            end_c = src.find("*/", i + 2)
            i = (end_c + 2) if end_c != -1 else n
            continue
        if ch == "/" and i + 1 < n and src[i + 1] == "/":
            end_l = src.find("\n", i + 2)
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


def pbx_quote(value: str) -> str:
    if re.fullmatch(r"[A-Za-z0-9_./-]+", value):
        return value
    escaped = value.replace("\\", "\\\\").replace('"', '\\"')
    return f'"{escaped}"'


def alloc_pbx_id(seed: str, existing_text: str) -> str:
    counter = 0
    while True:
        digest = hashlib.sha256(f"{seed}:{counter}".encode("utf-8")).hexdigest()[:24].upper()
        if digest not in existing_text:
            return digest
        counter += 1


changed = False

ref_match = re.search(
    r"(?m)^\s*([A-Za-z0-9_]+)(?:\s*/\*[^*]*\*/)?\s*=\s*\{[^}]*\bisa\s*=\s*PBXFileReference\b[^}]*PrivacyInfo\.xcprivacy",
    text,
)
if ref_match:
    fileref_id = ref_match.group(1)
else:
    fileref_id = alloc_pbx_id("lwsmf:PrivacyInfo.xcprivacy:fileref", text)
    sec_match = re.search(r"(?m)^/\* Begin PBXFileReference section \*/\r?\n", text)
    if not sec_match:
        print("ERROR: PBXFileReference section not found in project.pbxproj", file=sys.stderr)
        raise SystemExit(1)
    ref_line = (
        f"\t\t{fileref_id} /* PrivacyInfo.xcprivacy */ = "
        f"{{isa = PBXFileReference; lastKnownFileType = text.xml; name = PrivacyInfo.xcprivacy; "
        f"path = {pbx_quote(rel_path)}; sourceTree = SOURCE_ROOT; }};\n"
    )
    text = text[: sec_match.end()] + ref_line + text[sec_match.end() :]
    changed = True

    group_id_match = re.search(r"(?m)^\s*mainGroup\s*=\s*([A-Za-z0-9_]+)\b", text)
    group_inserted = False
    if group_id_match:
        mg_id = group_id_match.group(1)
        mg_match = re.search(rf"(?m)^\s*{re.escape(mg_id)}(?:\s*/\*[^*]*\*/)?\s*=\s*\{{", text)
        if mg_match:
            mg_open = mg_match.end() - 1
            mg_close = find_matching_delim(text, mg_open, "{", "}")
            mg_body = text[mg_open : mg_close + 1]
            ch_match = re.search(r"\bchildren\s*=\s*\(", mg_body)
            if ch_match:
                ch_open = mg_open + ch_match.end() - 1
                ch_close = find_matching_delim(text, ch_open, "(", ")")
                ch_inner = text[ch_open + 1 : ch_close]
                if fileref_id not in ch_inner:
                    child_line = f"\n\t\t\t\t{fileref_id} /* PrivacyInfo.xcprivacy */,"
                    text = text[: ch_open + 1] + child_line + text[ch_open + 1 :]
                group_inserted = True
    if not group_inserted:
        first_grp = re.search(r"isa\s*=\s*PBXGroup\s*;[^}]*\bchildren\s*=\s*\(", text)
        if first_grp:
            ch_open = first_grp.end() - 1
            ch_close = find_matching_delim(text, ch_open, "(", ")")
            ch_inner = text[ch_open + 1 : ch_close]
            if fileref_id not in ch_inner:
                child_line = f"\n\t\t\t\t{fileref_id} /* PrivacyInfo.xcprivacy */,"
                text = text[: ch_open + 1] + child_line + text[ch_open + 1 :]

bf_match = re.search(
    rf"(?m)^\s*([A-Za-z0-9_]+)(?:\s*/\*[^*]*\*/)?\s*=\s*\{{[^}}]*\bisa\s*=\s*PBXBuildFile\b[^}}]*\bfileRef\s*=\s*{re.escape(fileref_id)}\b",
    text,
)
if bf_match:
    build_id = bf_match.group(1)
else:
    build_id = alloc_pbx_id("lwsmf:PrivacyInfo.xcprivacy:buildfile", text)
    bf_sec = re.search(r"(?m)^/\* Begin PBXBuildFile section \*/\r?\n", text)
    if not bf_sec:
        print("ERROR: PBXBuildFile section not found in project.pbxproj", file=sys.stderr)
        raise SystemExit(1)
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
    between = text[res_match.end() : res_match.end() + files_match.start()]
    if "}" in between:
        continue
    files_open = res_match.end() + files_match.end() - 1
    files_close = find_matching_delim(text, files_open, "(", ")")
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
    pbxproj_path.write_text(text, encoding="utf-8")
print(f"IOS_PBXPROJ_PRIVACY_OK changed={int(changed)} rel={rel_path} phases={len(phase_updates)}")
PY

echo "== verifying iOS launch screen SplashImage.imageset =="
SPLASH_SET="$(find "$OUT_DIR" -type d -name 'SplashImage.imageset' | head -n1 || true)"
if [ -z "$SPLASH_SET" ]; then
  echo "ERROR: SplashImage.imageset missing in exported iOS project under $OUT_DIR; custom launch screen did not export." >&2
  exit 1
fi
"$PYTHON_BIN" - "$SPLASH_SET" "$ROOT/godot/assets/boot/splash_static.png" <<'PY'
import hashlib, sys
from pathlib import Path

imageset = Path(sys.argv[1])
expected_src = Path(sys.argv[2])
pngs = sorted(p for p in imageset.glob("*.png") if p.is_file() and p.stat().st_size > 0)
if not pngs:
    print(f"ERROR: SplashImage.imageset has no PNG files: {imageset}", file=sys.stderr)
    raise SystemExit(1)
if not expected_src.is_file():
    print(f"ERROR: custom splash source missing: {expected_src}", file=sys.stderr)
    raise SystemExit(1)

expected_sha = hashlib.sha256(expected_src.read_bytes()).hexdigest()
matched = [p.name for p in pngs if hashlib.sha256(p.read_bytes()).hexdigest() == expected_sha]

if not matched:
    # Godot's iOS exporter re-encodes splash PNGs through libpng, changing file bytes while preserving pixels.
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
                # Mean absolute channel diff across all pixels (0 = pixel-exact).
                total_vals = out_rgb.size[0] * out_rgb.size[1] * 3
                mean_diff = sum((i % 256) * count for i, count in enumerate(hist)) / max(1, total_vals)
                details.append(f"{p.name}({out_rgb.size[0]}x{out_rgb.size[1]},mad={mean_diff:.2f})")
                if mean_diff <= 4.0:
                    matched.append(p.name)
    if not matched:
        print(
            f"ERROR: SplashImage.imageset PNGs ({', '.join(details)}) do not match "
            f"{expected_src.name} ({src_rgb.size[0]}x{src_rgb.size[1]}); Godot default splash may have leaked.",
            file=sys.stderr,
        )
        raise SystemExit(1)

print(f"IOS_SPLASH_VERIFY_OK imageset={imageset} matched={','.join(matched)}")
PY

SCHEMES="$(xcodebuild -list -project "$XCODEPROJ" | awk '/Schemes:/{f=1;next} f&&/^[[:space:]]*$/{exit} f{gsub(/^[[:space:]]+|[[:space:]]+$/,""); if(length($0)) print}')"
SCHEME="$(printf '%s\n' "$SCHEMES" | grep -Fx "Lwsmf" || printf '%s\n' "$SCHEMES" | head -n1)"
[ -n "$SCHEME" ] || { echo "ERROR: no Xcode scheme detected" >&2; exit 1; }

DERIVED_DATA="$OUT_DIR/DerivedData"
echo "== building unsigned Release .app (scheme=$SCHEME) =="
xcodebuild \
  -project "$XCODEPROJ" \
  -scheme "$SCHEME" \
  -configuration Release \
  -sdk iphoneos \
  -derivedDataPath "$DERIVED_DATA" \
  CODE_SIGNING_ALLOWED=NO \
  CODE_SIGNING_REQUIRED=NO \
  CODE_SIGN_IDENTITY="" \
  DEVELOPMENT_TEAM="" \
  STRIP_INSTALLED_PRODUCT=YES \
  STRIP_STYLE=non-global \
  DEPLOYMENT_POSTPROCESSING=YES \
  COPY_PHASE_STRIP=YES \
  DEBUG_INFORMATION_FORMAT=dwarf \
  build

APP_SRC="$(find "$DERIVED_DATA/Build/Products" -type d -name '*.app' | head -n1 || true)"
[ -n "$APP_SRC" ] || { echo "ERROR: .app build output missing" >&2; exit 1; }

APP_BIN_NAME=""
if [ -x /usr/libexec/PlistBuddy ] && [ -f "$APP_SRC/Info.plist" ]; then
  APP_BIN_NAME="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$APP_SRC/Info.plist" 2>/dev/null || true)"
fi
[ -n "$APP_BIN_NAME" ] || APP_BIN_NAME="Lwsmf"
APP_BIN="$APP_SRC/$APP_BIN_NAME"
[ -f "$APP_BIN" ] || { echo "ERROR: .app executable missing: $APP_BIN" >&2; exit 1; }
# Write symbol dump to a file instead of piping into `grep -q` so large official-template
# symbol tables cannot trigger SIGPIPE (exit 141) under `set -o pipefail`.
IOS_EXPORT_SYMS_FILE="$OUT_DIR/.ios_export_syms.txt"
{ xcrun nm -gU "$APP_BIN" 2>/dev/null || true; xcrun dyld_info -exports "$APP_BIN" 2>/dev/null || true; } > "$IOS_EXPORT_SYMS_FILE"
for _sym in \
  lwsmf_ios_present_import_picker \
  lwsmf_ios_present_export_picker \
  lwsmf_ios_poll_picker_result \
  lwsmf_ios_poll_pending_batch \
  lwsmf_ios_ack_pending_batch \
  lwsmf_ios_trigger_local_network_privacy_alert \
  lwsmf_ios_get_classified_lan_ips; do
  if ! grep -Fq -- "$_sym" "$IOS_EXPORT_SYMS_FILE"; then
    rm -f "$IOS_EXPORT_SYMS_FILE"
    echo "ERROR: iOS binary missing exported picker symbol: $_sym ($APP_BIN)" >&2
    exit 1
  fi
done
rm -f "$IOS_EXPORT_SYMS_FILE"

"$PYTHON_BIN" - "$APP_SRC" "$OUT_DIR" <<'PY'
import plistlib
import sys
from pathlib import Path

app_src = Path(sys.argv[1])
out_dir = Path(sys.argv[2])
info_path = app_src / "Info.plist"
if not info_path.is_file():
    print(f"ERROR: built Info.plist missing: {info_path}", file=sys.stderr)
    raise SystemExit(1)
info = plistlib.loads(info_path.read_bytes())
if not isinstance(info.get("NSLocalNetworkUsageDescription"), str) or not info["NSLocalNetworkUsageDescription"].strip():
    print(f"ERROR: built Info.plist missing NSLocalNetworkUsageDescription: {info_path}", file=sys.stderr)
    raise SystemExit(1)
ats = info.get("NSAppTransportSecurity")
if isinstance(ats, dict) and ats.get("NSAllowsArbitraryLoads") is True:
    print(f"ERROR: built Info.plist must not enable NSAllowsArbitraryLoads: {info_path}", file=sys.stderr)
    raise SystemExit(1)
for ent_path in list(out_dir.rglob("*.entitlements")) + list(app_src.rglob("*.xcent")):
    if not ent_path.is_file():
        continue
    try:
        ent = plistlib.loads(ent_path.read_bytes())
    except Exception:
        continue
    if not isinstance(ent, dict):
        continue
    for forbidden_key in (
        "com.apple.developer.networking.multicast",
        "com.apple.developer.kernel.increased-memory-limit",
    ):
        if ent.get(forbidden_key) is True:
            print(f"ERROR: forbidden paid/sideload entitlement {forbidden_key}=True in {ent_path}", file=sys.stderr)
            raise SystemExit(1)
print(f"IOS_APP_SECURITY_VERIFY_OK app={app_src}")
PY

# PrivacyInfo.xcprivacy is registered in project.pbxproj for Xcode Archive; keep a post-build
# copy fallback in case a custom export template omits PBXResourcesBuildPhase.
if [ ! -f "$APP_SRC/PrivacyInfo.xcprivacy" ] && [ -f "$PRIVACY_STAGE_FILE" ]; then
  cp -f "$PRIVACY_STAGE_FILE" "$APP_SRC/PrivacyInfo.xcprivacy"
fi
rm -f "$PRIVACY_STAGE_FILE"
if [ ! -f "$APP_SRC/PrivacyInfo.xcprivacy" ]; then
  echo "ERROR: PrivacyInfo.xcprivacy missing from built .app: $APP_SRC" >&2
  exit 1
fi

STAGE_DIR="$OUT_DIR/ipa-stage"
rm -rf "$STAGE_DIR"
mkdir -p "$STAGE_DIR/Payload"
ditto "$APP_SRC" "$STAGE_DIR/Payload/$(basename "$APP_SRC")"

IPA_NAME="LWSMF-${VERSION}-ios-arm64.ipa"
IPA_PATH="$OUT_DIR/$IPA_NAME"
rm -f "$IPA_PATH"
(cd "$STAGE_DIR" && ditto -c -k --sequesterRsrc --keepParent "Payload" "$IPA_PATH")
rm -rf "$STAGE_DIR" "$DERIVED_DATA"

if [ -n "$GAME_DATA_DIR" ] && [ -n "$WORK_ALL_DIR" ]; then
  INJ_OUT="$OUT_DIR/LWSMF-${VERSION}-ios-arm64-full.ipa"
  INJ_ARGS=("$IPA_PATH" --game-data "$GAME_DATA_DIR" --work-all "$WORK_ALL_DIR" --out "$INJ_OUT" --force)
  if [ -n "$MEDIA_PAK_OPT" ]; then
    INJ_ARGS+=(--media-pak "$MEDIA_PAK_OPT")
  elif [ "$LOSSLESS" = true ]; then
    INJ_ARGS+=(--lossless)
  elif [ "$SLIM" = true ]; then
    SLIM_PAK="$OUT_DIR/media-slim.pak"
    SLIM_PACK_ARGS=(--from-pak "$WORK_ALL_DIR/media.pak" --out "$SLIM_PAK" --slim)
    SLIM_OVERLAY="$OUT_DIR/media-overlay"
    if [ -d "$WORK_ALL_DIR/SystemFile" ]; then
      rm -rf "$SLIM_OVERLAY"
      mkdir -p "$SLIM_OVERLAY/SystemFile"
      cp -a "$WORK_ALL_DIR/SystemFile/." "$SLIM_OVERLAY/SystemFile/"
      SLIM_PACK_ARGS+=(--extra-root "$SLIM_OVERLAY")
    fi
    "$PYTHON_BIN" "$ROOT/tools/pack_media.py" "${SLIM_PACK_ARGS[@]}"
    rm -rf "$SLIM_OVERLAY"
    INJ_ARGS+=(--media-pak "$SLIM_PAK")
  fi
  [ -n "$FONT_OPT" ] && INJ_ARGS+=(--font "$FONT_OPT")
  [ "$BROTLI" = true ] && INJ_ARGS+=(--brotli)
  "$PYTHON_BIN" "$ROOT/tools/mobile/ios_inject_data.py" "${INJ_ARGS[@]}"
  rm -f "$OUT_DIR/media-slim.pak" "$OUT_DIR/media-lossless.pak"
fi

(cd "$OUT_DIR" && shasum -a 256 *.ipa > SHA256SUMS.txt)
echo "IOS_PACKAGE_OK out=$OUT_DIR ipa=$IPA_PATH"
