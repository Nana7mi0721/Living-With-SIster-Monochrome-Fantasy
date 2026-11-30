#!/usr/bin/env bash
# Package LWSMF (Godot 4.7.2 .NET) as an Android arm64 APK.
# Supports `--dry-run` preflight planning without running Godot export.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

VERSION="0.1.0"
APP_LABEL="妹相随"
SLIM=false
LOSSLESS=false
BROTLI=false
BUILD_MODE="debug"
KEYSTORE_OPT=""
KS_USER_OPT="androiddebugkey"
KS_PASS_OPT="${LWSMF_ANDROID_KS_PASS:-android}"
KEY_PASS_OPT="${LWSMF_ANDROID_KEY_PASS:-}"
FONT_OPT=""
TEMPLATE_OPT=""
OFFICIAL_TEMPLATE=false
MEDIA_PAK_OPT=""
OUT_DIR=""
DRY_RUN=false
FORCE=false
ALLOW_PLACEHOLDER=false

to_posix_path() {
  local input="$1"
  if [ -z "$input" ]; then
    return 0
  fi
  if command -v cygpath >/dev/null 2>&1; then
    cygpath -u "$input"
  elif [[ "$input" =~ ^([A-Za-z]):[/\\](.*)$ ]]; then
    local drive="${BASH_REMATCH[1],,}"
    local rest="${BASH_REMATCH[2]//\\//}"
    printf '/%s/%s' "$drive" "$rest"
  else
    printf '%s' "${input//\\//}"
  fi
}

to_win_path() {
  local input="$1"
  if [ -z "$input" ]; then
    return 0
  fi
  if [[ "$input" != /* && ! "$input" =~ ^[A-Za-z]:[/\\] ]]; then
    input="$ROOT/$input"
  fi
  if command -v cygpath >/dev/null 2>&1; then
    cygpath -m "$input"
  elif [[ "$input" =~ ^/([a-zA-Z])/(.*)$ ]]; then
    printf '%s:/%s' "${BASH_REMATCH[1]^^}" "${BASH_REMATCH[2]}"
  else
    printf '%s' "$input"
  fi
}

PYTHON_BIN="${PYTHON_BIN:-${PYTHON:-$(command -v python3 2>/dev/null || command -v python 2>/dev/null || true)}}"

_LOCAL_GODOT=""
_LOCAL_DOTNET=""
if [ -f "$ROOT/tools/local.env.sh" ]; then
  eval "$(
    # shellcheck disable=SC1090
    source "$ROOT/tools/local.env.sh" >/dev/null 2>&1 || true
    printf '_LOCAL_GODOT=%q\n_LOCAL_DOTNET=%q\n' "${GODOT:-}" "${DOTNET:-}"
  )"
fi

GODOT_BIN="$(to_posix_path "${GODOT_BIN:-${GODOT:-${_LOCAL_GODOT:-$(command -v godot 2>/dev/null || command -v Godot_v4.7.2-stable_mono_win64_console.exe 2>/dev/null || true)}}}")"
DOTNET_BIN="$(to_posix_path "${DOTNET_BIN:-${ANDROID_DOTNET:-}}")"
if [ -z "$DOTNET_BIN" ] && [ -n "$PYTHON_BIN" ] && command -v "$PYTHON_BIN" >/dev/null 2>&1; then
  DOTNET_BIN="$(to_posix_path "$("$PYTHON_BIN" - "$(to_win_path "$ROOT/tools")" "$(to_win_path "$_LOCAL_DOTNET")" <<'PY'
import os, shutil, sys
from pathlib import Path

sys.path.insert(0, str(Path(sys.argv[1]) / "mobile"))
import env_check

candidates = []
which_dn = shutil.which("dotnet")
if which_dn:
    candidates.append(which_dn)
local_dn = sys.argv[2].strip()
if local_dn:
    if os.name == "nt" and local_dn.startswith("/") and len(local_dn) > 2 and local_dn[2] == "/":
        local_dn = f"{local_dn[1].upper()}:/{local_dn[3:]}"
    parent = Path(local_dn).resolve().parent.parent
    for sibling in ("dotnet9", "dotnet10", "dotnet11"):
        for exe in ("dotnet.exe", "dotnet"):
            cand = parent / sibling / exe
            if cand.is_file():
                candidates.append(str(cand))

best = ""
seen = set()
for raw in candidates:
    p = Path(raw)
    if not p.is_file() and os.name == "nt" and not raw.lower().endswith(".exe"):
        p = Path(raw + ".exe")
    if not p.is_file():
        continue
    key = str(p.resolve()).lower()
    if key in seen:
        continue
    seen.add(key)
    vers, _ = env_check.dotnet_sdk_versions(str(p))
    majors = [int(v.split(".", 1)[0]) for v in vers]
    if 9 in majors:
        print(str(p))
        raise SystemExit(0)
    if any(m >= 9 for m in majors) and not best:
        best = str(p)
if best:
    print(best)
PY
  )")"
fi
if [ -z "$DOTNET_BIN" ]; then
  DOTNET_BIN="$(to_posix_path "$(command -v dotnet 2>/dev/null || true)")"
fi

usage() {
  cat <<'EOF'
Usage: tools/package_android.sh [options]

  --version V       package version (default: 0.1.0)
  --lossless        repack media.pak with pixel-exact lossless WebP (standard release name)
  --slim            repack media.pak with WebP slimming before APK staging
  --brotli          compress large game_data JSONs as .json.br
  --media-pak FILE  use a prebuilt (for example pruned) media.pak
  --debug           export debug APK with auto/supplied debug keystore (default)
  --release         export release APK (requires --keystore)
  --keystore FILE   Android keystore path (.keystore / .jks)
  --ks-user NAME    keystore alias (default: androiddebugkey)
  --ks-pass PASS    keystore password (default: android)
  --key-pass PASS   private-key password (default: same as --ks-pass)
  --font FILE       optional Lolita.ttf to bundle into mobile_data
  --template FILE   optional custom Android APK template (auto-detected if present)
  --official-template  force Godot's official Android template even if a custom template exists
  --out-dir DIR     output directory (default: dist/android/<ver> or dist/android-slim/<ver>)
  --dry-run         run preflight env check + payload plan only (no APK build)
  --force           replace existing output APK
  --allow-placeholder  allow placeholder launcher icons if _publish artwork is absent
  -h, --help        show this help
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
    --version)  need_arg "$@"; VERSION="$2"; shift 2 ;;
    --lossless) LOSSLESS=true; shift ;;
    --slim)     SLIM=true; shift ;;
    --brotli)   BROTLI=true; shift ;;
    --debug)    BUILD_MODE="debug"; shift ;;
    --release)  BUILD_MODE="release"; shift ;;
    --keystore) need_arg "$@"; KEYSTORE_OPT="$2"; shift 2 ;;
    --ks-user)  need_arg "$@"; KS_USER_OPT="$2"; shift 2 ;;
    --ks-pass)  need_arg "$@"; KS_PASS_OPT="$2"; shift 2 ;;
    --key-pass) need_arg "$@"; KEY_PASS_OPT="$2"; shift 2 ;;
    --font)     need_arg "$@"; FONT_OPT="$2"; shift 2 ;;
    --template) need_arg "$@"; TEMPLATE_OPT="$2"; shift 2 ;;
    --official-template) OFFICIAL_TEMPLATE=true; shift ;;
    --media-pak) need_arg "$@"; MEDIA_PAK_OPT="$2"; shift 2 ;;
    --out-dir)  need_arg "$@"; OUT_DIR="$2"; shift 2 ;;
    --dry-run)  DRY_RUN=true; shift ;;
    --force)    FORCE=true; shift ;;
    --allow-placeholder) ALLOW_PLACEHOLDER=true; shift ;;
    -h|--help)  usage; exit 0 ;;
    *) echo "ERROR: unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done

[ -n "$PYTHON_BIN" ] || { echo "ERROR: python not found" >&2; exit 2; }
if [ "$SLIM" = true ] && [ "$LOSSLESS" = true ]; then
  echo "ERROR: --slim and --lossless are mutually exclusive" >&2
  exit 2
fi
if [ -n "$TEMPLATE_OPT" ] && [ "$OFFICIAL_TEMPLATE" = true ]; then
  echo "ERROR: --template and --official-template are mutually exclusive" >&2
  exit 2
fi
if [ "$BUILD_MODE" = "debug" ] && [ -n "$TEMPLATE_OPT" ]; then
  case "$(basename "$TEMPLATE_OPT" | tr '[:upper:]' '[:lower:]')" in
    *release*)
      echo "ERROR: cannot pass release template ($TEMPLATE_OPT) in --debug mode; use --release or omit --template" >&2
      exit 2
      ;;
    *)
      echo "WARN: custom --template ($TEMPLATE_OPT) passed in --debug mode; ensure it matches target=template_debug" >&2
      ;;
  esac
fi
if [ "$BUILD_MODE" = "release" ] && [ -z "$TEMPLATE_OPT" ] && [ "$OFFICIAL_TEMPLATE" != true ] && [ "${LWSMF_OFFICIAL_TEMPLATE:-0}" != "1" ]; then
  for _tpl in \
    "$ROOT/work/out/templates/android/android_release.apk" \
    "$ROOT/work/out/android-mono-template/android_monoRelease.apk" \
    "$ROOT/dist/templates/android/android_release.apk"
  do
    if [ -s "$_tpl" ]; then
      TEMPLATE_OPT="$_tpl"
      echo "== auto-detected custom Android template: $TEMPLATE_OPT =="
      break
    fi
  done
fi
if { [ "$SLIM" = true ] || [ "$LOSSLESS" = true ]; } && [ -n "$MEDIA_PAK_OPT" ]; then
  echo "ERROR: --slim/--lossless and --media-pak are mutually exclusive" >&2
  exit 2
fi
if [ -n "$MEDIA_PAK_OPT" ] && [ ! -f "$(to_posix_path "$MEDIA_PAK_OPT")" ] && [ ! -f "$(to_win_path "$MEDIA_PAK_OPT")" ]; then
  echo "ERROR: media.pak not found: $MEDIA_PAK_OPT" >&2
  exit 2
fi

if [ -z "$FONT_OPT" ]; then
  if [ -n "${LWSMF_FONT_PATH:-}" ] && [ -f "$LWSMF_FONT_PATH" ]; then
    FONT_OPT="$LWSMF_FONT_PATH"
  else
    for dir in "$ROOT/work/all" "$ROOT/work/all/Data"; do
      for name in "Lolita.ttf" "LOLITA.TTF" "lolita.ttf"; do
        if [ -f "$dir/$name" ]; then
          FONT_OPT="$dir/$name"
          break 2
        fi
      done
    done
  fi
fi

if [ -z "$OUT_DIR" ]; then
  if [ "$SLIM" = true ]; then
    OUT_DIR="$ROOT/dist/android-slim/$VERSION"
  else
    OUT_DIR="$ROOT/dist/android/$VERSION"
  fi
fi

SUFFIX=""
[ "$SLIM" = true ] && SUFFIX="-slim"
APK_NAME="LWSMF-${VERSION}-android-arm64${SUFFIX}.apk"
APK_OUT="$OUT_DIR/$APK_NAME"
VERSION_CODE="$("$PYTHON_BIN" - "$VERSION" <<'PY'
import re
import sys

match = re.match(r"^(\d+)\.(\d+)\.(\d+)", sys.argv[1])
print(int(match.group(1)) * 10000 + int(match.group(2)) * 100 + int(match.group(3)) if match else 1)
PY
)"

STAGE_DIR="$ROOT/godot/mobile_data"
PRESET_FILE="$ROOT/godot/export_presets.cfg"
PRESET_BAK="$ROOT/work/out/export_presets.android.$$.cfg"
SLIM_PAK="$ROOT/work/out/android/media-slim.pak"
LOSSLESS_PAK="$ROOT/work/out/android/media-lossless.pak"
MEDIA_OVERLAY="$ROOT/work/out/android/media_overlay.$$"
ICON_OUT="$ROOT/work/out/release_icons.android.$$"
ICON_STAGE="$ROOT/godot/assets/boot/generated"
ICON_STAGE_CREATED=false
SLN="$ROOT/godot/Lwsmf.sln"
SLN_CREATED=false

CLEANED_UP=false
cleanup() {
  [ "$CLEANED_UP" = true ] && return 0
  CLEANED_UP=true
  set +e
  rm -rf "$STAGE_DIR"
  if [ -f "$PRESET_BAK" ]; then
    cp -f "$PRESET_BAK" "$PRESET_FILE"
    rm -f "$PRESET_BAK"
  fi
  if [ "$ICON_STAGE_CREATED" = true ]; then
    rm -rf "$ICON_STAGE"
  fi
  rm -rf "$ICON_OUT" "$MEDIA_OVERLAY"
  if [ "$SLN_CREATED" = true ]; then
    rm -f "$SLN" "$ROOT/godot/Lwsmf.slnx"
  fi
}
trap cleanup EXIT INT TERM

echo "== Android preflight check =="
GODOT_BIN="$(to_win_path "$GODOT_BIN")" DOTNET_BIN="$(to_win_path "$DOTNET_BIN")" \
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/env_check.py")" --target android

GD_WIN="$(to_win_path "$ROOT/game_data")"
WA_WIN="$(to_win_path "$ROOT/work/all")"

if [ "$DRY_RUN" = true ]; then
  echo "== Android data plan (--dry-run) =="
  PLAN_ARGS=(plan --game-data "$GD_WIN" --work-all "$WA_WIN")
  if [ "$SLIM" = true ]; then
    echo "NOTE: --slim --dry-run estimates from existing media.pak; pack_media.py --slim runs on full build."
  fi
  [ -n "$MEDIA_PAK_OPT" ] && PLAN_ARGS+=(--media-pak "$(to_win_path "$MEDIA_PAK_OPT")")
  [ -n "$FONT_OPT" ] && PLAN_ARGS+=(--font "$(to_win_path "$FONT_OPT")")
  [ "$BROTLI" = true ] && PLAN_ARGS+=(--brotli)
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/android_data.py")" "${PLAN_ARGS[@]}"
  echo "ANDROID_PACKAGE_DRY_RUN_OK out=$APK_OUT"
  exit 0
fi

# Strict full-build validation
GODOT_BIN="$(to_win_path "$GODOT_BIN")" DOTNET_BIN="$(to_win_path "$DOTNET_BIN")" \
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/env_check.py")" --target android --strict --setup-debug-keystore

[ -n "$GODOT_BIN" ] && [ -x "$GODOT_BIN" ] || { echo "ERROR: Godot 4.7.2 Mono console binary not found" >&2; exit 2; }
[ -n "$DOTNET_BIN" ] && [ -x "$DOTNET_BIN" ] || { echo "ERROR: .NET 9 SDK binary not found (set DOTNET_BIN)" >&2; exit 2; }
export DOTNET="$(to_win_path "$DOTNET_BIN")"
export DOTNET_ROOT="${ANDROID_DOTNET_ROOT:-$(to_win_path "$(dirname "$DOTNET_BIN")")}"
export PATH="$(dirname "$DOTNET_BIN"):$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export UseSharedCompilation=false
export MSBUILDDISABLENODEREUSE=1

if [ -e "$APK_OUT" ] && [ "$FORCE" != true ]; then
  echo "ERROR: APK already exists (pass --force): $APK_OUT" >&2
  exit 2
fi

PAK_ARG=()
if [ "$LOSSLESS" = true ] || [ "$SLIM" = true ]; then
  mkdir -p "$MEDIA_OVERLAY/SystemFile"
  if [ -d "$ROOT/work/all/SystemFile" ]; then
    cp -a "$ROOT/work/all/SystemFile/." "$MEDIA_OVERLAY/SystemFile/"
  fi
fi
if [ "$LOSSLESS" = true ]; then
  echo "== building true-lossless media.pak for Android =="
  mkdir -p "$(dirname "$LOSSLESS_PAK")"
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/pack_media.py")" \
    --from-pak "$WA_WIN/media.pak" \
    --out "$(to_win_path "$LOSSLESS_PAK")" \
    --lossless \
    --extra-root "$(to_win_path "$MEDIA_OVERLAY")"
  PAK_ARG=(--media-pak "$(to_win_path "$LOSSLESS_PAK")")
elif [ "$SLIM" = true ]; then
  echo "== building slim media.pak for Android =="
  mkdir -p "$(dirname "$SLIM_PAK")"
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/pack_media.py")" \
    --from-pak "$WA_WIN/media.pak" \
    --out "$(to_win_path "$SLIM_PAK")" \
    --slim \
    --extra-root "$(to_win_path "$MEDIA_OVERLAY")"
  PAK_ARG=(--media-pak "$(to_win_path "$SLIM_PAK")")
elif [ -n "$MEDIA_PAK_OPT" ]; then
  PAK_ARG=(--media-pak "$(to_win_path "$MEDIA_PAK_OPT")")
fi

echo "== staging godot/mobile_data =="
STAGE_ARGS=(stage --version "$VERSION" --game-data "$GD_WIN" --work-all "$WA_WIN" --dest "$(to_win_path "$STAGE_DIR")")
[ "${#PAK_ARG[@]}" -gt 0 ] && STAGE_ARGS+=("${PAK_ARG[@]}")
[ -n "$FONT_OPT" ] && STAGE_ARGS+=(--font "$(to_win_path "$FONT_OPT")")
[ "$BROTLI" = true ] && STAGE_ARGS+=(--brotli)
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/android_data.py")" "${STAGE_ARGS[@]}"

echo "== preparing Android icons =="
[ ! -d "$ICON_STAGE" ] && ICON_STAGE_CREATED=true
PUBLISH_SRC="${LWSMF_PUBLISH_DIR:-$ROOT/work/all/_publish}"
ICON_ARGS=(
  --platform android
  --source-dir "$(to_win_path "$PUBLISH_SRC")"
  --out-dir "$(to_win_path "$ICON_OUT")"
  --stage-res "$(to_win_path "$ICON_STAGE")"
)
if [ "$ALLOW_PLACEHOLDER" = true ] || [ "${LWSMF_ALLOW_PLACEHOLDER_ICONS:-0}" = "1" ] || { [ "$BUILD_MODE" = "debug" ] && [ ! -f "$PUBLISH_SRC/icon_mobile.jpg" ]; }; then
  ICON_ARGS+=(--allow-placeholder)
fi
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/sync_release_icons.py")" "${ICON_ARGS[@]}"

mkdir -p "$ROOT/work/out" "$OUT_DIR"
cp -f "$PRESET_FILE" "$PRESET_BAK"
PATCH_SETS=(
  --set "package/name=$APP_LABEL"
  --set "version/name=$VERSION"
  --set-raw "version/code=$VERSION_CODE"
)
[ -n "$TEMPLATE_OPT" ] && PATCH_SETS+=(--set "custom_template/${BUILD_MODE}=$(to_win_path "$TEMPLATE_OPT")")
if [ "$BUILD_MODE" = "debug" ]; then
  SIGN_KS="${KEYSTORE_OPT:-$ROOT/work/out/android/debug.keystore}"
  PATCH_SETS+=(--set "keystore/debug=$(to_win_path "$SIGN_KS")" --set "keystore/debug_user=$KS_USER_OPT" --set "keystore/debug_password=$KS_PASS_OPT")
else
  [ -n "$KEYSTORE_OPT" ] || { echo "ERROR: --release requires --keystore" >&2; exit 2; }
  SIGN_KS="$KEYSTORE_OPT"
  PATCH_SETS+=(--set "keystore/release=$(to_win_path "$SIGN_KS")" --set "keystore/release_user=$KS_USER_OPT" --set "keystore/release_password=$KS_PASS_OPT")
fi
if [ "${#PATCH_SETS[@]}" -gt 0 ]; then
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/export_preset_template.py")" --preset-file "$(to_win_path "$PRESET_FILE")" --preset "Android" "${PATCH_SETS[@]}"
fi

if [ ! -f "$SLN" ]; then
  "$DOTNET_BIN" new sln --format sln --name Lwsmf --output "$(to_win_path "$ROOT/godot")" >/dev/null 2>&1 \
    || "$DOTNET_BIN" new sln --name Lwsmf --output "$(to_win_path "$ROOT/godot")" >/dev/null
  SLN_CREATED=true
  "$DOTNET_BIN" sln "$(to_win_path "$SLN")" add "$(to_win_path "$ROOT/godot/Lwsmf.csproj")" >/dev/null
fi

echo "== exporting Android APK ($BUILD_MODE) =="
DOTNET_CFG="ExportDebug"
EXPORT_FLAG="--export-debug"
if [ "$BUILD_MODE" = "release" ]; then
  DOTNET_CFG="ExportRelease"
  EXPORT_FLAG="--export-release"
fi
"$DOTNET_BIN" build "$(to_win_path "$ROOT/godot/Lwsmf.csproj")" -c "$DOTNET_CFG" -p:GodotTargetPlatform=android -v:minimal
# Godot's headless editor import discovers C# global classes from the host Debug assembly.
"$DOTNET_BIN" build "$(to_win_path "$ROOT/godot/Lwsmf.csproj")" -c Debug -v:minimal
ANDROID_IMPORT_LOG="$ROOT/work/out/package_android_import.log"
ANDROID_EXPORT_LOG="$ROOT/work/out/package_android_export.log"
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/run_godot_headless.py")" \
  --godot "$(to_win_path "$GODOT_BIN")" \
  --dotnet "$DOTNET" \
  --project "$(to_win_path "$ROOT/godot")" \
  --mode import \
  --timeout 60 \
  --log "$(to_win_path "$ANDROID_IMPORT_LOG")" \
  --quiet
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/run_godot_headless.py")" \
  --godot "$(to_win_path "$GODOT_BIN")" \
  --dotnet "$DOTNET" \
  --project "$(to_win_path "$ROOT/godot")" \
  --mode export \
  --timeout 300 \
  --preserve-templates \
  --expect-file "$(to_win_path "$APK_OUT")" \
  --log "$(to_win_path "$ANDROID_EXPORT_LOG")" \
  -- "$EXPORT_FLAG" "Android" "$(to_win_path "$APK_OUT")"
if grep -qE "SCRIPT ERROR:|Parse Error:|no solution file was found|Sdk not found|Export \.NET Project: Failed" "$ANDROID_EXPORT_LOG"; then
  echo "ERROR: Android export log reports script/build errors (see $ANDROID_EXPORT_LOG)" >&2
  exit 1
fi

echo "== verifying exported APK =="
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/android_data.py")" verify-apk "$(to_win_path "$APK_OUT")"

echo "== trimming, aligning, and signing APK =="
POSTPROCESS_ARGS=(
  "$(to_win_path "$APK_OUT")"
  --keystore "$(to_win_path "$SIGN_KS")"
  --ks-user "$KS_USER_OPT"
)
LWSMF_ANDROID_KS_PASS="$KS_PASS_OPT" LWSMF_ANDROID_KEY_PASS="${KEY_PASS_OPT:-$KS_PASS_OPT}" \
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/postprocess_android_apk.py")" "${POSTPROCESS_ARGS[@]}"

echo "== verifying postprocessed APK =="
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/android_data.py")" verify-apk "$(to_win_path "$APK_OUT")"

"$PYTHON_BIN" - "$(to_win_path "$APK_OUT")" <<'PY'
import hashlib, sys
from pathlib import Path
apk = Path(sys.argv[1])
sha = hashlib.sha256()
with apk.open("rb") as handle:
    for chunk in iter(lambda: handle.read(4 * 1024 * 1024), b""):
        sha.update(chunk)
sha = sha.hexdigest()
(apk.parent / "SHA256SUMS.txt").write_text(f"{sha}  {apk.name}\n", encoding="utf-8")
print(f"ANDROID_PACKAGE_OK apk={apk} bytes={apk.stat().st_size} sha256={sha}")
PY
