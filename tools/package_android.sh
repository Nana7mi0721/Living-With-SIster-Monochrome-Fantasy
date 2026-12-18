#!/usr/bin/env bash
# Package LWSMF (Godot 4.7.2 .NET) as an Android arm64 APK.
# Supports `--dry-run` preflight planning without running Godot export.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

# shellcheck source=tools/lib_release_common.sh
source "$ROOT/tools/lib_release_common.sh"

VERSION="0.1.2"
APP_LABEL="妹相随"
LOSSLESS=false
DELTA=false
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
GRADLE_BUILD=false
if [ "${LWSMF_ANDROID_GRADLE_BUILD:-0}" = "1" ]; then
  GRADLE_BUILD=true
fi
BUILD_PLUGIN_ONLY=false
SKIP_PLUGIN_BUILD=false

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

  --version V       package version (default: 0.1.2)
  --lossless        repack media.pak with pixel-exact lossless WebP (standard release name)
  --delta           enable WOLFDLT2 lossless delta compression (requires --lossless)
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
  --gradle-build    enable Godot Gradle build and bundle LwsmfAndroidImporter v2 plugin
  --build-android-plugin  compile LwsmfAndroidImporter AARs + run Kotlin JVM unit tests, then exit
  --skip-plugin-build     reuse prebuilt AARs in godot/addons/lwsmf_android_importer/bin/
  --out-dir DIR     output directory (default: dist/android/<ver>)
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
    --delta)    DELTA=true; shift ;;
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
    --gradle-build) GRADLE_BUILD=true; shift ;;
    --build-android-plugin) BUILD_PLUGIN_ONLY=true; shift ;;
    --skip-plugin-build) SKIP_PLUGIN_BUILD=true; shift ;;
    --media-pak) need_arg "$@"; MEDIA_PAK_OPT="$2"; shift 2 ;;
    --out-dir)  need_arg "$@"; OUT_DIR="$2"; shift 2 ;;
    --dry-run)  DRY_RUN=true; shift ;;
    --force)    FORCE=true; shift ;;
    --allow-placeholder) ALLOW_PLACEHOLDER=true; shift ;;
    -h|--help)  usage; exit 0 ;;
    *) echo "ERROR: unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done

validate_semver_version "$VERSION" || exit 2

[ -n "$PYTHON_BIN" ] || { echo "ERROR: python not found" >&2; exit 2; }
if [ "$DELTA" = true ] && [ "$LOSSLESS" != true ]; then
  echo "ERROR: --delta requires --lossless" >&2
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
if [ "$LOSSLESS" = true ] && [ -n "$MEDIA_PAK_OPT" ]; then
  echo "ERROR: --lossless and --media-pak are mutually exclusive" >&2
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
  OUT_DIR="$ROOT/dist/android/$VERSION"
fi

APK_NAME="LWSMF-${VERSION}-android-arm64.apk"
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
PROJECT_FILE="$ROOT/godot/project.godot"
PROJECT_BAK="$ROOT/work/out/project.android.$$.godot"
PLUGIN_DIR="$ROOT/godot/addons/lwsmf_android_importer"
PLUGIN_GRADLE_DIR="$PLUGIN_DIR/android_plugin"
PLUGIN_BOOTSTRAP_DIR="$ROOT/work/out/android/plugin_gradle_bootstrap.$$.$RANDOM"
CUSTOM_ANDROID_SRC_ZIP="$ROOT/work/out/android/custom_android_source.$$.$RANDOM.zip"
ANDROID_BUILD_DIR="$ROOT/godot/android"
ANDROID_BUILD_CREATED=false
ANDROID_BUILD_BAK="$ROOT/work/out/android/android_dir.bak.$$.$RANDOM"
LOSSLESS_PAK="$ROOT/work/out/android/media-lossless.$$.$RANDOM.pak"
COPY_PAK="$ROOT/work/out/android/media-copy.$$.$RANDOM.pak"
MEDIA_OVERLAY="$ROOT/work/out/android/media_overlay.$$.$RANDOM"
ICON_OUT="$ROOT/work/out/release_icons.android.$$.$RANDOM"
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
  if [ -f "$PROJECT_BAK" ]; then
    cp -f "$PROJECT_BAK" "$PROJECT_FILE"
    rm -f "$PROJECT_BAK"
  fi
  if [ -d "$ANDROID_BUILD_BAK" ]; then
    rm -rf "$ANDROID_BUILD_DIR"
    mv "$ANDROID_BUILD_BAK" "$ANDROID_BUILD_DIR"
  elif [ "$ANDROID_BUILD_CREATED" = true ]; then
    rm -rf "$ANDROID_BUILD_DIR"
  fi
  if [ "$ICON_STAGE_CREATED" = true ]; then
    rm -rf "$ICON_STAGE"
  fi
  rm -rf "$ICON_OUT" "$MEDIA_OVERLAY" "$CUSTOM_ANDROID_SRC_ZIP" "$COPY_PAK" "$LOSSLESS_PAK" "$PLUGIN_BOOTSTRAP_DIR"
  cleanup_temp_solution
}
trap cleanup EXIT INT TERM

find_gradle_java_home() {
  "$PYTHON_BIN" - <<'PY'
import os, re, shutil, subprocess
from pathlib import Path

def java_major(java_exe: Path) -> int:
    try:
        proc = subprocess.run([str(java_exe), "-version"], capture_output=True, text=True, timeout=10, check=False)
        text = (proc.stderr or "") + "\n" + (proc.stdout or "")
        m = re.search(r'version\s+"(\d+)(?:\.(\d+))?', text)
        if not m:
            return 0
        major = int(m.group(1))
        if major == 1 and m.group(2):
            major = int(m.group(2))
        return major
    except Exception:
        return 0

candidates: list[Path] = []
for env_name in ("GRADLE_JAVA_HOME", "JAVA_HOME"):
    raw = os.environ.get(env_name, "").strip()
    if raw:
        candidates.append(Path(raw))

for root_str in (
    "D:/Program Files/Java",
    "C:/Program Files/Java",
    "C:/Program Files/Eclipse Adoptium",
    "D:/Program/Java",
    "/usr/lib/jvm",
    "/Library/Java/JavaVirtualMachines",
):
    root = Path(root_str)
    if root.is_dir():
        for child in sorted(root.iterdir(), reverse=True):
            candidates.append(child / "Contents/Home" if (child / "Contents/Home").is_dir() else child)

which_java = shutil.which("java")
if which_java:
    candidates.append(Path(which_java).resolve().parent.parent)

fallback = ""
seen: set[str] = set()
for cand in candidates:
    key = str(cand).lower()
    if key in seen:
        continue
    seen.add(key)
    exe = cand / "bin" / ("java.exe" if os.name == "nt" else "java")
    if not exe.is_file():
        continue
    maj = java_major(exe)
    if 17 <= maj <= 23:
        print(str(cand))
        raise SystemExit(0)
    if maj >= 17 and not fallback:
        fallback = str(cand)

if fallback:
    print(fallback)
PY
}

build_android_importer_plugin() {
  echo "== building LwsmfAndroidImporter Android v2 plugin (Gradle + Kotlin tests) =="
  local tpl_dir
  tpl_dir="$("$PYTHON_BIN" - "$(to_win_path "$ROOT/tools/mobile")" <<'PY'
import sys
sys.path.insert(0, sys.argv[1])
import env_check
tpl = env_check.godot_templates_dir()
print(str(tpl) if tpl else "")
PY
)"
  local android_src_zip="$tpl_dir/android_source.zip"
  [ -f "$(to_posix_path "$android_src_zip")" ] || [ -f "$android_src_zip" ] || {
    echo "ERROR: Godot android_source.zip not found under templates dir ($tpl_dir)" >&2
    exit 2
  }

  local sdk_dir
  sdk_dir="$("$PYTHON_BIN" - "$(to_win_path "$ROOT/tools/mobile")" <<'PY'
import sys
sys.path.insert(0, sys.argv[1])
import env_check
sdk = env_check.find_android_sdk()
print(sdk or "")
PY
)"
  [ -n "$sdk_dir" ] || { echo "ERROR: Android SDK not found (set ANDROID_HOME)" >&2; exit 2; }

  local gradle_java
  gradle_java="$(find_gradle_java_home)"
  [ -n "$gradle_java" ] || { echo "ERROR: JDK 17+ not found for Gradle plugin build" >&2; exit 2; }

  local java_ver_ok
  java_ver_ok="$("$PYTHON_BIN" - "$gradle_java" <<'PY'
import os, re, subprocess, sys
from pathlib import Path
exe = Path(sys.argv[1]) / "bin" / ("java.exe" if os.name == "nt" else "java")
proc = subprocess.run([str(exe), "-version"], capture_output=True, text=True, check=False)
m = re.search(r'version\s+"(\d+)', (proc.stderr or "") + (proc.stdout or ""))
maj = int(m.group(1)) if m else 0
print(f"{maj}:{'ok' if 17 <= maj <= 23 else 'warn'}")
PY
)"
  echo "  plugin Gradle JAVA_HOME: $gradle_java (JDK ${java_ver_ok%%:*})"
  if [ "${java_ver_ok#*:}" != "ok" ]; then
    echo "WARN: Gradle 8.11.1 supports JDK 17..23; detected JDK ${java_ver_ok%%:*} may fail." >&2
  fi

  "$PYTHON_BIN" - "$(to_win_path "$android_src_zip")" "$(to_win_path "$PLUGIN_BOOTSTRAP_DIR")" <<'PY'
import sys, zipfile
from pathlib import Path

src = Path(sys.argv[1])
out = Path(sys.argv[2])
out.mkdir(parents=True, exist_ok=True)
members = (
    "gradlew",
    "gradlew.bat",
    "gradle/wrapper/gradle-wrapper.jar",
    "gradle/wrapper/gradle-wrapper.properties",
    "libs/debug/godot-lib.template_debug.aar",
    "libs/release/godot-lib.template_release.aar",
)
with zipfile.ZipFile(src, "r") as zf:
    for m in members:
        dst = out / m
        dst.parent.mkdir(parents=True, exist_ok=True)
        dst.write_bytes(zf.read(m))
        if m == "gradlew":
            dst.chmod(0o755)
PY

  local rel_aar="$PLUGIN_BOOTSTRAP_DIR/libs/release/godot-lib.template_release.aar"
  "$PYTHON_BIN" - \
    "$(to_win_path "$gradle_java")" \
    "$(to_win_path "$sdk_dir")" \
    "$(to_win_path "$PLUGIN_BOOTSTRAP_DIR")" \
    "$(to_win_path "$PLUGIN_GRADLE_DIR")" \
    "$(to_win_path "$rel_aar")" <<'PY'
import os, re, shlex, subprocess, sys
from pathlib import Path
from urllib.parse import urlparse

SAFE_PROXY_HOST_RE = re.compile(r"^(?:[A-Za-z0-9.-]+|\[?[0-9a-fA-F:]+\]?)$")

java_home = Path(sys.argv[1])
sdk_dir = sys.argv[2]
bootstrap_dir = Path(sys.argv[3])
plugin_dir = sys.argv[4]
rel_aar = sys.argv[5]

java_exe = java_home / "bin" / ("java.exe" if os.name == "nt" else "java")
wrapper_jar = bootstrap_dir / "gradle" / "wrapper" / "gradle-wrapper.jar"
extra_opts = shlex.split(os.environ.get("GRADLE_OPTS", ""))
gradle_cli_args = shlex.split(os.environ.get("LWSMF_GRADLE_ARGS", ""))

proxy_init_lines = []
for scheme, env_keys in (("http", ("HTTP_PROXY", "http_proxy")), ("https", ("HTTPS_PROXY", "https_proxy"))):
    raw_proxy = next((os.environ.get(k, "").strip() for k in env_keys if os.environ.get(k, "").strip()), "")
    if raw_proxy:
        parsed = urlparse(raw_proxy if "://" in raw_proxy else f"{scheme}://{raw_proxy}")
        if parsed.hostname and parsed.port:
            host = parsed.hostname
            port = int(parsed.port)
            if not SAFE_PROXY_HOST_RE.fullmatch(host) or not (1 <= port <= 65535):
                raise SystemExit(f"ERROR: invalid {scheme} proxy host/port: {host!r}:{port}")
            proxy_init_lines.append(f'System.setProperty("{scheme}.proxyHost", "{host}")')
            proxy_init_lines.append(f'System.setProperty("{scheme}.proxyPort", "{port}")')
if proxy_init_lines:
    init_script = bootstrap_dir / "proxy.init.gradle"
    init_script.write_text("\n".join(proxy_init_lines) + "\n", encoding="utf-8")
    gradle_cli_args.extend(["--init-script", str(init_script)])

env = os.environ.copy()
env["JAVA_HOME"] = str(java_home)
env["ANDROID_HOME"] = sdk_dir
env["ANDROID_SDK_ROOT"] = sdk_dir

cmd = [
    str(java_exe),
    "-Xmx64m",
    "-Xms64m",
    *extra_opts,
    "-Dorg.gradle.appname=gradlew",
    "-classpath",
    str(wrapper_jar),
    "org.gradle.wrapper.GradleWrapperMain",
    "-p",
    plugin_dir,
    f"-PgodotLibAar={rel_aar}",
    "--console=plain",
    *gradle_cli_args,
    "test",
    "assembleDebug",
    "assembleRelease",
    "--no-daemon",
]
rc = subprocess.call(cmd, cwd=str(bootstrap_dir), env=env)
if rc != 0:
    raise SystemExit(rc)
PY

  mkdir -p "$PLUGIN_DIR/bin/debug" "$PLUGIN_DIR/bin/release"
  local aar_out_dir="$PLUGIN_GRADLE_DIR/build/outputs/aar"
  local dbg_aar="" rel_out_aar=""
  for cand in "$aar_out_dir"/*-debug.aar; do [ -f "$cand" ] && dbg_aar="$cand" && break; done
  for cand in "$aar_out_dir"/*-release.aar; do [ -f "$cand" ] && rel_out_aar="$cand" && break; done
  [ -n "$dbg_aar" ] && [ -n "$rel_out_aar" ] || {
    echo "ERROR: expected debug/release AARs missing in $aar_out_dir" >&2
    exit 2
  }
  cp -f "$dbg_aar" "$PLUGIN_DIR/bin/debug/lwsmf_android_importer-debug.aar"
  cp -f "$rel_out_aar" "$PLUGIN_DIR/bin/release/lwsmf_android_importer-release.aar"
  echo "  staged AARs: bin/debug/lwsmf_android_importer-debug.aar, bin/release/lwsmf_android_importer-release.aar"
}

enable_android_importer_in_project_godot() {
  "$PYTHON_BIN" - "$(to_win_path "$PROJECT_FILE")" <<'PY'
import re, sys
from pathlib import Path

cfg = "res://addons/lwsmf_android_importer/plugin.cfg"
p = Path(sys.argv[1])
text = p.read_text(encoding="utf-8")
if cfg in text:
    raise SystemExit(0)

if "[editor_plugins]" in text:
    m = re.search(r'(?m)^enabled=PackedStringArray\(([^)]*)\)', text)
    if m:
        inner = m.group(1).strip()
        new_inner = f'{inner}, "{cfg}"' if inner else f'"{cfg}"'
        text = text[:m.start(1)] + new_inner + text[m.end(1):]
    else:
        text = text.replace("[editor_plugins]\n", f'[editor_plugins]\n\nenabled=PackedStringArray("{cfg}")\n', 1)
else:
    text = text.rstrip("\n") + f'\n\n[editor_plugins]\n\nenabled=PackedStringArray("{cfg}")\n'
p.write_text(text, encoding="utf-8", newline="\n")
PY
}

prepare_gradle_android_source_zip() {
  local base_zip="$1"
  local custom_tpl_apk="$2"
  local out_zip="$3"
  local gradle_jdk="$4"
  "$PYTHON_BIN" - "$(to_win_path "$base_zip")" "$(to_win_path "$custom_tpl_apk")" "$(to_win_path "$out_zip")" "$(to_win_path "$gradle_jdk")" <<'PY'
import io, os, re, sys, tempfile, zipfile
from pathlib import Path
from urllib.parse import urlparse

SAFE_PROXY_HOST_RE = re.compile(r"^(?:[A-Za-z0-9.-]+|\[?[0-9a-fA-F:]+\]?)$")
SAFE_MIRROR_URL_RE = re.compile(r"^https?://[A-Za-z0-9._~:/?#@!()*+,;=%&-]+$")

base_zip = Path(sys.argv[1])
custom_apk = Path(sys.argv[2]) if sys.argv[2] else None
out_zip = Path(sys.argv[3])
gradle_jdk = sys.argv[4].replace("\\", "/")
out_zip.parent.mkdir(parents=True, exist_ok=True)
tmp_fd, tmp_name = tempfile.mkstemp(prefix=f".{out_zip.name}.", suffix=".tmp", dir=str(out_zip.parent))
os.close(tmp_fd)
tmp_zip = Path(tmp_name)

custom_so = None
if custom_apk and custom_apk.is_file():
    with zipfile.ZipFile(custom_apk, "r") as apk_zf:
        custom_so = apk_zf.read("lib/arm64-v8a/libgodot_android.so")

def patch_godot_aar(aar_bytes: bytes) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(io.BytesIO(aar_bytes), "r") as ain, zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED) as aout:
        for info in ain.infolist():
            data = custom_so if (custom_so is not None and info.filename == "jni/arm64-v8a/libgodot_android.so") else ain.read(info)
            aout.writestr(info, data)
    return buf.getvalue()

extra_props = [
    "android.suppressUnsupportedCompileSdk=36",
    "org.gradle.daemon=false",
    "org.gradle.vfs.watch=false",
]
if gradle_jdk:
    extra_props.append(f"org.gradle.java.home={gradle_jdk}")
for scheme, env_keys in (("http", ("HTTP_PROXY", "http_proxy")), ("https", ("HTTPS_PROXY", "https_proxy"))):
    raw_proxy = next((os.environ.get(k, "").strip() for k in env_keys if os.environ.get(k, "").strip()), "")
    if raw_proxy:
        parsed = urlparse(raw_proxy if "://" in raw_proxy else f"{scheme}://{raw_proxy}")
        if parsed.hostname and parsed.port:
            host = parsed.hostname
            port = int(parsed.port)
            if not SAFE_PROXY_HOST_RE.fullmatch(host) or not (1 <= port <= 65535):
                raise SystemExit(f"ERROR: invalid {scheme} proxy host/port: {host!r}:{port}")
            extra_props.append(f"systemProp.{scheme}.proxyHost={host}")
            extra_props.append(f"systemProp.{scheme}.proxyPort={port}")

mirror_repos = [r.strip() for r in os.environ.get("LWSMF_GRADLE_MIRROR_REPOS", "").split("|") if r.strip()]
for r in mirror_repos:
    if not SAFE_MIRROR_URL_RE.fullmatch(r):
        raise SystemExit(f"ERROR: invalid LWSMF_GRADLE_MIRROR_REPOS entry: {r!r}")
mirror_groovy = "\n".join(f'        maven {{ url "{r}" }}' for r in mirror_repos)

try:
    with zipfile.ZipFile(base_zip, "r") as zin, zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED) as zout:
        for info in zin.infolist():
            data = zin.read(info)
            if custom_so is not None and info.filename == "libs/release/godot-lib.template_release.aar":
                data = patch_godot_aar(data)
            elif info.filename == "gradle.properties":
                text = data.decode("utf-8", errors="replace").rstrip("\n")
                data = (text + "\n" + "\n".join(extra_props) + "\n").encode("utf-8")
            elif info.filename == "build.gradle":
                text = data.decode("utf-8", errors="replace")
                if "noCompress" not in text:
                    text = text.replace("aaptOptions {\n", "aaptOptions {\n            noCompress 'cfb'\n", 1)
                if mirror_groovy:
                    text = text.replace("repositories {\n", f"repositories {{\n{mirror_groovy}\n")
                data = text.encode("utf-8")
            elif mirror_groovy and info.filename == "settings.gradle":
                text = data.decode("utf-8", errors="replace")
                text = text.replace("repositories {\n", f"repositories {{\n{mirror_groovy}\n")
                data = text.encode("utf-8")
            zout.writestr(info, data)
    os.replace(tmp_zip, out_zip)
finally:
    if tmp_zip.exists():
        tmp_zip.unlink(missing_ok=True)
PY
}

if [ "$BUILD_PLUGIN_ONLY" = true ]; then
  build_android_importer_plugin
  echo "ANDROID_PLUGIN_BUILD_OK"
  exit 0
fi

echo "== Android preflight check =="
GODOT_BIN="$(to_win_path "$GODOT_BIN")" DOTNET_BIN="$(to_win_path "$DOTNET_BIN")" \
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/env_check.py")" --target android

GD_WIN="$(to_win_path "$ROOT/game_data")"
WA_WIN="$(to_win_path "$ROOT/work/all")"

if [ "$DRY_RUN" = true ]; then
  echo "== Android data plan (--dry-run) =="
  echo "  track=$([ "$GRADLE_BUILD" = true ] && echo "gradle+lwsmf_android_importer" || echo "zero-gradle-template")"
  echo "  gradle_jdk=$(find_gradle_java_home || echo "none")"
  PLAN_ARGS=(plan --game-data "$GD_WIN" --work-all "$WA_WIN")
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

if [ -e "$APK_OUT" ]; then
  if [ "$FORCE" != true ]; then
    echo "ERROR: APK already exists (pass --force): $APK_OUT" >&2
    exit 2
  fi
  rm -f "$APK_OUT"
fi

PAK_ARG=()
if [ "$LOSSLESS" = true ] || { [ -z "$MEDIA_PAK_OPT" ] && [ -d "$ROOT/work/all/SystemFile" ]; }; then
  mkdir -p "$MEDIA_OVERLAY/SystemFile"
  if [ -d "$ROOT/work/all/SystemFile" ]; then
    cp -a "$ROOT/work/all/SystemFile/." "$MEDIA_OVERLAY/SystemFile/"
  fi
fi
if [ "$LOSSLESS" = true ]; then
  echo "== building true-lossless media.pak for Android (delta=$DELTA) =="
  mkdir -p "$(dirname "$LOSSLESS_PAK")"
  DELTA_ARGS=()
  if [ "$DELTA" = true ]; then
    DELTA_ARGS=(--delta)
  fi
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/pack_media.py")" \
    --from-pak "$WA_WIN/media.pak" \
    --out "$(to_win_path "$LOSSLESS_PAK")" \
    --lossless \
    "${DELTA_ARGS[@]}" \
    --extra-root "$(to_win_path "$MEDIA_OVERLAY")"
  PAK_ARG=(--media-pak "$(to_win_path "$LOSSLESS_PAK")")
elif [ -n "$MEDIA_PAK_OPT" ]; then
  PAK_ARG=(--media-pak "$(to_win_path "$MEDIA_PAK_OPT")")
elif [ -d "$ROOT/work/all/SystemFile" ]; then
  echo "== merging SystemFile overlay into copy-mode media.pak for Android =="
  mkdir -p "$(dirname "$COPY_PAK")"
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/pack_media.py")" \
    --from-pak "$WA_WIN/media.pak" \
    --out "$(to_win_path "$COPY_PAK")" \
    --extra-root "$(to_win_path "$MEDIA_OVERLAY")"
  PAK_ARG=(--media-pak "$(to_win_path "$COPY_PAK")")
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
if [ "$ALLOW_PLACEHOLDER" = true ] || [ "${LWSMF_ALLOW_PLACEHOLDER_ICONS:-0}" = "1" ]; then
  ICON_ARGS+=(--allow-placeholder)
elif [ "$BUILD_MODE" = "debug" ] && [ ! -f "$PUBLISH_SRC/icon_mobile.jpg" ]; then
  echo "WARN: $PUBLISH_SRC/icon_mobile.jpg not found in --debug mode; falling back to placeholder icons" >&2
  ICON_ARGS+=(--allow-placeholder)
elif [ "$BUILD_MODE" = "release" ] && [ ! -f "$PUBLISH_SRC/icon_mobile.jpg" ]; then
  echo "ERROR: $PUBLISH_SRC/icon_mobile.jpg not found in --release mode (pass --allow-placeholder for non-release builds)" >&2
  exit 2
fi
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/sync_release_icons.py")" "${ICON_ARGS[@]}"

mkdir -p "$ROOT/work/out" "$OUT_DIR"
cp -f "$PRESET_FILE" "$PRESET_BAK"
PATCH_SETS=(
  --set "package/name=$APP_LABEL"
  --set "version/name=$VERSION"
  --set-raw "version/code=$VERSION_CODE"
)
if [ "$GRADLE_BUILD" = true ]; then
  if [ "$SKIP_PLUGIN_BUILD" = true ]; then
    PLUGIN_AAR="$PLUGIN_DIR/bin/${BUILD_MODE}/lwsmf_android_importer-${BUILD_MODE}.aar"
    [ -f "$PLUGIN_AAR" ] || { echo "ERROR: prebuilt plugin AAR not found (--skip-plugin-build): $PLUGIN_AAR" >&2; exit 2; }
  else
    build_android_importer_plugin
  fi
  cp -f "$PROJECT_FILE" "$PROJECT_BAK"
  enable_android_importer_in_project_godot
  GRADLE_JDK="$(find_gradle_java_home || true)"
  [ -n "$GRADLE_JDK" ] && export JAVA_HOME="$(to_win_path "$GRADLE_JDK")"
  GRADLE_SDK_DIR="$("$PYTHON_BIN" - "$(to_win_path "$ROOT/tools/mobile")" <<'PY'
import sys
sys.path.insert(0, sys.argv[1])
import env_check
print(env_check.find_android_sdk() or "")
PY
)"
  if [ -n "$GRADLE_SDK_DIR" ]; then
    export ANDROID_HOME="$(to_win_path "$GRADLE_SDK_DIR")"
    export ANDROID_SDK_ROOT="$(to_win_path "$GRADLE_SDK_DIR")"
  fi
  PATCH_SETS+=(
    --set-raw "gradle_build/use_gradle_build=true"
    --set-raw "gradle_build/export_format=0"
    --set-raw "gradle_build/compress_native_libraries=false"
    --set-raw "gradle_build/min_sdk=24"
    --set-raw "gradle_build/target_sdk=36"
  )
  TPL_DIR="$("$PYTHON_BIN" - "$(to_win_path "$ROOT/tools/mobile")" <<'PY'
import sys
sys.path.insert(0, sys.argv[1])
import env_check
tpl = env_check.godot_templates_dir()
print(str(tpl) if tpl else "")
PY
)"
  if [ -n "$TPL_DIR" ] && [ -f "$TPL_DIR/android_source.zip" ]; then
    CUSTOM_TPL_FOR_ZIP=""
    if [ "$BUILD_MODE" = "release" ] && [ -n "$TEMPLATE_OPT" ] && [ "$OFFICIAL_TEMPLATE" != true ]; then
      echo "== synthesizing custom android_source.zip with D-85 template =="
      CUSTOM_TPL_FOR_ZIP="$TEMPLATE_OPT"
    fi
    prepare_gradle_android_source_zip "$TPL_DIR/android_source.zip" "$CUSTOM_TPL_FOR_ZIP" "$CUSTOM_ANDROID_SRC_ZIP" "${GRADLE_JDK:-}"
    PATCH_SETS+=(--set "gradle_build/android_source_template=$(to_win_path "$CUSTOM_ANDROID_SRC_ZIP")")
    if [ -d "$ANDROID_BUILD_DIR" ]; then
      echo "== backing up pre-existing godot/android before refreshing Gradle template =="
      mkdir -p "$(dirname "$ANDROID_BUILD_BAK")"
      rm -rf "$ANDROID_BUILD_BAK"
      mv "$ANDROID_BUILD_DIR" "$ANDROID_BUILD_BAK"
      ANDROID_BUILD_CREATED=false
    else
      ANDROID_BUILD_CREATED=true
    fi
    echo "== installing temporary Android Gradle build template into godot/android/build =="
    "$PYTHON_BIN" - "$(to_win_path "$CUSTOM_ANDROID_SRC_ZIP")" "$(to_win_path "$ANDROID_BUILD_DIR/build")" <<'PY'
import hashlib, sys, zipfile
from pathlib import Path

src_zip = Path(sys.argv[1])
dest_dir = Path(sys.argv[2])
dest_dir.mkdir(parents=True, exist_ok=True)
with zipfile.ZipFile(src_zip, "r") as zf:
    zf.extractall(dest_dir)
gw = dest_dir / "gradlew"
if gw.is_file():
    gw.chmod(0o755)
md5_hex = hashlib.md5(src_zip.read_bytes()).hexdigest()
zip_fwd = str(src_zip).replace("\\", "/")
(dest_dir.parent / ".build_version").write_text(f"{zip_fwd} [{md5_hex}]\n", encoding="utf-8", newline="\n")
PY
  fi
else
  PATCH_SETS+=(
    --set-raw "gradle_build/use_gradle_build=false"
    --unset "gradle_build/min_sdk"
    --unset "gradle_build/target_sdk"
  )
  [ -n "$TEMPLATE_OPT" ] && PATCH_SETS+=(--set "custom_template/${BUILD_MODE}=$(to_win_path "$TEMPLATE_OPT")")
fi
export LWSMF_PRESET_KS_PASS="$KS_PASS_OPT"
if [ "$BUILD_MODE" = "debug" ]; then
  SIGN_KS="${KEYSTORE_OPT:-$ROOT/work/out/android/debug.keystore}"
  PATCH_SETS+=(
    --set "keystore/debug=$(to_win_path "$SIGN_KS")"
    --set "keystore/debug_user=$KS_USER_OPT"
    --set-from-env "keystore/debug_password=LWSMF_PRESET_KS_PASS"
  )
  if [ -n "$KEY_PASS_OPT" ] && [ "$KEY_PASS_OPT" != "$KS_PASS_OPT" ]; then
    PATCH_SETS+=(--set-raw "package/signed=false")
  fi
else
  [ -n "$KEYSTORE_OPT" ] || { echo "ERROR: --release requires --keystore" >&2; exit 2; }
  SIGN_KS="$KEYSTORE_OPT"
  PATCH_SETS+=(
    --set "keystore/release=$(to_win_path "$SIGN_KS")"
    --set "keystore/release_user=$KS_USER_OPT"
  )
  if [ -n "$KEY_PASS_OPT" ] && [ "$KEY_PASS_OPT" != "$KS_PASS_OPT" ]; then
    PATCH_SETS+=(--set-raw "package/signed=false")
  else
    PATCH_SETS+=(--set-from-env "keystore/release_password=LWSMF_PRESET_KS_PASS")
  fi
fi
if [ "${#PATCH_SETS[@]}" -gt 0 ]; then
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/export_preset_template.py")" --preset-file "$(to_win_path "$PRESET_FILE")" --preset "Android" "${PATCH_SETS[@]}"
fi
unset LWSMF_PRESET_KS_PASS

ensure_temp_solution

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
check_godot_export_log_fatal "$ANDROID_EXPORT_LOG" "Android export" || exit 1

echo "== verifying exported APK =="
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/android_data.py")" verify-apk "$(to_win_path "$APK_OUT")"

echo "== trimming, aligning, and signing APK =="
POSTPROCESS_ARGS=(
  "$(to_win_path "$APK_OUT")"
  --keystore "$(to_win_path "$SIGN_KS")"
  --ks-user "$KS_USER_OPT"
)
if [ "$BUILD_MODE" = "debug" ]; then
  POSTPROCESS_ARGS+=(--debug-keystore)
fi
LWSMF_ANDROID_KS_PASS="$KS_PASS_OPT" LWSMF_ANDROID_KEY_PASS="${KEY_PASS_OPT:-$KS_PASS_OPT}" \
  "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/postprocess_android_apk.py")" "${POSTPROCESS_ARGS[@]}"

echo "== verifying postprocessed APK =="
"$PYTHON_BIN" "$(to_win_path "$ROOT/tools/mobile/android_data.py")" verify-apk "$(to_win_path "$APK_OUT")"

echo "== verifying APK manifest & permissions via aapt2 =="
"$PYTHON_BIN" - "$(to_win_path "$APK_OUT")" "$(to_win_path "$ROOT/tools/mobile")" "$GRADLE_BUILD" <<'PY'
import os
import re
import subprocess
import sys
from pathlib import Path

apk_path = Path(sys.argv[1])
tools_mobile = Path(sys.argv[2])
gradle_build = sys.argv[3] == "true"

sys.path.insert(0, str(tools_mobile))
import env_check  # noqa: E402


def find_aapt2() -> Path:
    sdk_dir = env_check.find_android_sdk()
    if not sdk_dir:
        raise SystemExit("ERROR: Android SDK not found; cannot locate aapt2 for APK manifest check.")
    build_tools = Path(sdk_dir) / "build-tools"
    if not build_tools.is_dir():
        raise SystemExit(f"ERROR: build-tools directory missing under {sdk_dir}")
    exe_name = "aapt2.exe" if os.name == "nt" else "aapt2"
    candidates = [p for p in build_tools.iterdir() if p.is_dir() and (p / exe_name).is_file()]
    candidates.sort(
        key=lambda p: tuple(int(tok) for tok in re.split(r"[^0-9]+", p.name) if tok),
        reverse=True,
    )
    if not candidates:
        raise SystemExit(f"ERROR: {exe_name} not found under {build_tools}")
    return candidates[0] / exe_name


aapt2 = find_aapt2()
perms_proc = subprocess.run(
    [str(aapt2), "dump", "permissions", str(apk_path)],
    capture_output=True,
    text=True,
    encoding="utf-8",
    errors="replace",
    check=False,
)
if perms_proc.returncode != 0:
    raise SystemExit(f"ERROR: aapt2 dump permissions failed ({perms_proc.returncode}): {perms_proc.stderr}")

perms_out = perms_proc.stdout
required_perms = (
    "android.permission.INTERNET",
    "android.permission.ACCESS_NETWORK_STATE",
)
for perm in required_perms:
    if perm not in perms_out:
        raise SystemExit(f"ERROR: required permission missing from APK: {perm}")

forbidden_perms = (
    "android.permission.MANAGE_EXTERNAL_STORAGE",
    "android.permission.QUERY_ALL_PACKAGES",
)
for perm in forbidden_perms:
    if perm in perms_out:
        raise SystemExit(f"ERROR: forbidden permission present in APK: {perm}")

if gradle_build:
    xml_proc = subprocess.run(
        [str(aapt2), "dump", "xmltree", str(apk_path), "--file", "AndroidManifest.xml"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )
    if xml_proc.returncode != 0:
        raise SystemExit(f"ERROR: aapt2 dump xmltree failed ({xml_proc.returncode}): {xml_proc.stderr}")
    manifest_tree = xml_proc.stdout
    for required_token in (
        "com.lwsmf.remake.importer.LwsmfSaveFileProvider",
        ".saveshare.fileprovider",
        "android.intent.action.CREATE_DOCUMENT",
    ):
        if required_token not in manifest_tree:
            raise SystemExit(f"ERROR: Gradle APK AndroidManifest missing required entry: {required_token}")
    forbidden_oem_pkgs = (
        "com.android.fileexplorer",
        "com.mi.android.globalFileexplorer",
        "com.huawei.filemanager",
        "com.hihonor.filemanager",
        "com.coloros.filemanager",
        "com.android.filemanager",
        "com.sec.android.app.myfiles",
    )
    for pkg in forbidden_oem_pkgs:
        if pkg in manifest_tree:
            raise SystemExit(f"ERROR: hardcoded OEM package query forbidden in APK manifest: {pkg}")

    activity_blocks: list[list[str]] = []
    cur_block: list[str] | None = None
    cur_indent = -1
    for line in manifest_tree.splitlines():
        stripped = line.lstrip(" ")
        indent = len(line) - len(stripped)
        if cur_block is not None and stripped and indent <= cur_indent:
            activity_blocks.append(cur_block)
            cur_block = None
            cur_indent = -1
        if stripped.startswith("E: activity "):
            cur_block = [line]
            cur_indent = indent
        elif cur_block is not None:
            cur_block.append(line)
    if cur_block is not None:
        activity_blocks.append(cur_block)

    share_blocks = [
        "\n".join(blk)
        for blk in activity_blocks
        if "com.lwsmf.remake.importer.ShareTrampolineActivity" in "\n".join(blk)
    ]
    if not share_blocks:
        raise SystemExit("ERROR: Gradle APK AndroidManifest missing ShareTrampolineActivity node")
    for share_block in share_blocks:
        if "android:screenOrientation" in share_block:
            raise SystemExit("ERROR: ShareTrampolineActivity must not declare android:screenOrientation")

print(f"AAPT2_VERIFY_OK aapt2={aapt2} gradle_build={gradle_build}")
PY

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
