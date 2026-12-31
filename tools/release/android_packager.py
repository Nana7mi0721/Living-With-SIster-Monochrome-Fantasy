#!/usr/bin/env python3
"""Package LWSMF (Godot 4.7.2 .NET) as an Android arm64 APK via Gradle v2 plugin track."""
from __future__ import annotations

import argparse
import hashlib
import io
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import uuid
import zipfile
from pathlib import Path, PurePosixPath
from typing import Sequence
from urllib.parse import urlparse

TOOLS_DIR = Path(__file__).resolve().parent.parent
MOBILE_DIR = TOOLS_DIR / "mobile"
for _p in (str(TOOLS_DIR), str(MOBILE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import env_check  # noqa: E402
import toolchain_env  # noqa: E402
from release.common import (  # noqa: E402
    APP_LABEL_DEFAULT,
    REPO_ROOT,
    backup_files,
    build_media_overlay,
    check_godot_export_log_fatal,
    make_dotnet_env,
    move_dir_with_retry,
    normalize_cli_path,
    patch_export_preset,
    resolve_android_source_zip,
    resolve_custom_template,
    resolve_dotnet_bin,
    resolve_font_path,
    resolve_godot_bin,
    run_step,
    sha256_file,
    temp_solution,
    to_godot_path,
    validate_semver_version,
    write_text_atomic,
)

SAFE_PROXY_HOST_RE = re.compile(r"^(?:[A-Za-z0-9.-]+|\[?[0-9a-fA-F:]+\]?)$")
SAFE_MIRROR_URL_RE = re.compile(r"^https://[A-Za-z0-9._~:/?#@!()*+,;=%&-]+$")

REQUIRED_APK_PERMS = (
    "android.permission.INTERNET",
    "android.permission.ACCESS_NETWORK_STATE",
)
FORBIDDEN_APK_PERMS = (
    "android.permission.MANAGE_EXTERNAL_STORAGE",
    "android.permission.QUERY_ALL_PACKAGES",
)
REQUIRED_MANIFEST_TOKENS = (
    "com.lwsmf.remake.importer.LwsmfSaveFileProvider",
    ".saveshare.fileprovider",
    "android.intent.action.CREATE_DOCUMENT",
)
FORBIDDEN_OEM_PACKAGES = (
    "com.android.fileexplorer",
    "com.mi.android.globalFileexplorer",
    "com.huawei.filemanager",
    "com.hihonor.filemanager",
    "com.coloros.filemanager",
    "com.android.filemanager",
    "com.sec.android.app.myfiles",
)


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="python -m release.android_packager",
        description="Package LWSMF as an Android arm64 APK with Gradle v2 LwsmfAndroidImporter plugin.",
    )
    parser.add_argument("--version", default="0.1.2", help="Strict SemVer package version (default: 0.1.2).")
    parser.add_argument("--lossless", action="store_true", default=None, help="Repack media.pak with lossless WebP (default).")
    parser.add_argument("--delta", action="store_true", default=None, help="Enable WOLFDLT2 delta compression (default).")
    parser.add_argument("--android-astc", action="store_true", help="Use ASTC for eligible textures when building media.pak.")
    parser.add_argument("--astcenc", help="Path to astcenc for --android-astc (default: LWSMF_ASTCENC or PATH).")
    parser.add_argument("--brotli", action="store_true", default=None, help="Compress large game_data JSONs as .json.br (default).")
    parser.add_argument("--media-pak", default="", help="Prebuilt media.pak path.")
    parser.add_argument("--release", action="store_true", default=True, help="Export release APK (always enabled; retained for compatibility).")
    parser.add_argument("--keystore", default="", help="Android keystore path (.keystore / .jks).")
    parser.add_argument("--ks-user", default="androiddebugkey", help="Keystore alias.")
    parser.add_argument("--ks-pass", default=None, help="Disabled; pass keystore password via LWSMF_KS_PASS / LWSMF_ANDROID_KS_PASS or *_FILE.")
    parser.add_argument("--key-pass", default=None, help="Disabled; pass key password via LWSMF_KEY_PASS / LWSMF_ANDROID_KEY_PASS or *_FILE.")
    parser.add_argument("--font", default="", help="Optional Lolita.ttf path.")
    parser.add_argument("--template", default="", help="Custom Android release APK template path (auto-detected by default).")
    parser.add_argument("--gradle-build", action="store_true", default=True, help="Gradle build (always enabled).")
    parser.add_argument("--build-android-plugin", action="store_true", help="Compile LwsmfAndroidImporter AARs + run Kotlin tests, then exit.")
    parser.add_argument("--skip-plugin-build", action="store_true", help="Reuse prebuilt AARs in godot/addons/lwsmf_android_importer/bin/.")
    parser.add_argument("--out-dir", default="", help="Output directory (default: dist/android/<version>).")
    parser.add_argument("--dry-run", action="store_true", help="Run preflight check and payload plan only.")
    parser.add_argument("--force", action="store_true", help="Replace existing output APK.")
    parser.add_argument("--allow-placeholder", action="store_true", help="Allow placeholder launcher icons.")
    return parser.parse_args(argv)


def _version_code_from_semver(version: str) -> int:
    match = re.match(r"^(\d+)\.(\d+)\.(\d+)", version)
    return int(match.group(1)) * 10000 + int(match.group(2)) * 100 + int(match.group(3)) if match else 1


def _java_major(java_exe: Path) -> int:
    try:
        proc = subprocess.run([str(java_exe), "-version"], capture_output=True, text=True, timeout=10, check=False)
        text = (proc.stderr or "") + "\n" + (proc.stdout or "")
        match = re.search(r'version\s+"(\d+)(?:\.(\d+))?', text)
        if not match:
            return 0
        major = int(match.group(1))
        if major == 1 and match.group(2):
            major = int(match.group(2))
        return major
    except (OSError, subprocess.SubprocessError):
        return 0


def find_gradle_java_home() -> Path | None:
    candidates = env_check.jdk_home_candidates(REPO_ROOT)
    for tool_name in ("java", "javac"):
        which_bin = shutil.which(tool_name)
        if which_bin:
            candidates.append(Path(which_bin).resolve().parent.parent)
    fallback: Path | None = None
    seen: set[str] = set()
    exe_name = "java.exe" if os.name == "nt" else "java"
    for cand in candidates:
        key = str(cand).lower()
        if key in seen:
            continue
        seen.add(key)
        exe = cand / "bin" / exe_name
        if not exe.is_file():
            continue
        major = _java_major(exe)
        if 17 <= major <= 23:
            return cand
        if major >= 17 and fallback is None:
            fallback = cand
    return fallback


def _collect_proxy_pairs() -> list[tuple[str, str, int]]:
    pairs: list[tuple[str, str, int]] = []
    for scheme, env_keys in (("http", ("HTTP_PROXY", "http_proxy")), ("https", ("HTTPS_PROXY", "https_proxy"))):
        raw_proxy = next((os.environ.get(k, "").strip() for k in env_keys if os.environ.get(k, "").strip()), "")
        if not raw_proxy:
            continue
        parsed = urlparse(raw_proxy if "://" in raw_proxy else f"{scheme}://{raw_proxy}")
        if parsed.hostname and parsed.port:
            host = parsed.hostname
            port = int(parsed.port)
            if not SAFE_PROXY_HOST_RE.fullmatch(host) or not (1 <= port <= 65535):
                raise RuntimeError(f"invalid {scheme} proxy host/port: {host!r}:{port}")
            pairs.append((scheme, host, port))
    return pairs


def _build_android_importer_plugin(repo_root: Path, bootstrap_dir: Path) -> None:
    print("== building LwsmfAndroidImporter Android v2 plugin (Gradle + Kotlin tests) ==", flush=True)
    android_src_zip = resolve_android_source_zip(repo_root)
    if android_src_zip is None:
        raise RuntimeError("android_source.zip not found under work/out/templates/android/ or Godot export templates dir")

    sdk_dir = env_check.find_android_sdk()
    if not sdk_dir:
        raise RuntimeError("Android SDK not found (set ANDROID_HOME)")

    gradle_java = find_gradle_java_home()
    if gradle_java is None:
        raise RuntimeError("JDK 17+ not found for Gradle plugin build")

    exe_name = "java.exe" if os.name == "nt" else "java"
    java_exe = gradle_java / "bin" / exe_name
    major = _java_major(java_exe)
    print(f"  plugin Gradle JAVA_HOME: {gradle_java} (JDK {major})", flush=True)
    if not (17 <= major <= 23):
        print(f"WARN: Gradle 8.11.1 supports JDK 17..23; detected JDK {major} may fail.", file=sys.stderr, flush=True)

    bootstrap_dir.mkdir(parents=True, exist_ok=True)
    members = (
        "gradlew",
        "gradlew.bat",
        "gradle/wrapper/gradle-wrapper.jar",
        "gradle/wrapper/gradle-wrapper.properties",
        "libs/release/godot-lib.template_release.aar",
    )
    with zipfile.ZipFile(android_src_zip, "r") as zf:
        for member in members:
            dst = bootstrap_dir / member
            dst.parent.mkdir(parents=True, exist_ok=True)
            dst.write_bytes(zf.read(member))
            if member == "gradlew":
                dst.chmod(0o755)

    plugin_dir = repo_root / "godot/addons/lwsmf_android_importer"
    plugin_gradle_dir = plugin_dir / "android_plugin"
    rel_aar = bootstrap_dir / "libs/release/godot-lib.template_release.aar"
    wrapper_jar = bootstrap_dir / "gradle/wrapper/gradle-wrapper.jar"
    extra_opts = shlex.split(os.environ.get("GRADLE_OPTS", ""), posix=(os.name != "nt"))
    gradle_cli_args = shlex.split(os.environ.get("LWSMF_GRADLE_ARGS", ""), posix=(os.name != "nt"))

    proxy_init_lines = []
    for scheme, host, port in _collect_proxy_pairs():
        proxy_init_lines.append(f'System.setProperty("{scheme}.proxyHost", "{host}")')
        proxy_init_lines.append(f'System.setProperty("{scheme}.proxyPort", "{port}")')
    if proxy_init_lines:
        init_script = bootstrap_dir / "proxy.init.gradle"
        write_text_atomic(init_script, "\n".join(proxy_init_lines) + "\n")
        gradle_cli_args.extend(["--init-script", str(init_script)])

    env = os.environ.copy()
    env["JAVA_HOME"] = str(gradle_java)
    env["ANDROID_HOME"] = str(sdk_dir)
    env["ANDROID_SDK_ROOT"] = str(sdk_dir)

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
        str(plugin_gradle_dir),
        f"-PgodotLibAar={rel_aar}",
        "--console=plain",
        *gradle_cli_args,
        "testReleaseUnitTest",
        "assembleRelease",
        "--no-daemon",
    ]
    run_step(cmd, cwd=bootstrap_dir, env=env)

    aar_out_dir = plugin_gradle_dir / "build/outputs/aar"
    rel_out_aar = next((p for p in sorted(aar_out_dir.glob("*-release.aar")) if p.is_file()), None)
    if rel_out_aar is None:
        raise RuntimeError(f"expected release AAR missing in {aar_out_dir}")

    (plugin_dir / "bin/release").mkdir(parents=True, exist_ok=True)
    shutil.copy2(rel_out_aar, plugin_dir / "bin/release/lwsmf_android_importer-release.aar")
    print("  staged AARs: bin/release/lwsmf_android_importer-release.aar", flush=True)


def _enable_android_importer_in_project_godot(project_file: Path) -> None:
    cfg = "res://addons/lwsmf_android_importer/plugin.cfg"
    text = project_file.read_text(encoding="utf-8")
    if cfg in text:
        return
    if "[editor_plugins]" in text:
        match = re.search(r"(?m)^enabled=PackedStringArray\(([^)]*)\)", text)
        if match:
            inner = match.group(1).strip()
            new_inner = f'{inner}, "{cfg}"' if inner else f'"{cfg}"'
            text = text[: match.start(1)] + new_inner + text[match.end(1) :]
        else:
            text = text.replace("[editor_plugins]\n", f'[editor_plugins]\n\nenabled=PackedStringArray("{cfg}")\n', 1)
    else:
        text = text.rstrip("\n") + f'\n\n[editor_plugins]\n\nenabled=PackedStringArray("{cfg}")\n'
    write_text_atomic(project_file, text)


def _safe_extract_zip(zip_path: Path, dest_dir: Path) -> None:
    """Extract a ZIP archive after rejecting traversal, drive prefixes, backslashes, and symlinks."""
    dest_root = dest_dir.resolve()
    with zipfile.ZipFile(zip_path, "r") as zf:
        for info in zf.infolist():
            name = info.filename
            if not name or "\\" in name or name.startswith("/") or ":" in name:
                raise RuntimeError(f"unsafe ZIP member path: {name!r}")
            parts = PurePosixPath(name).parts
            if any(part in ("..", "") for part in parts):
                raise RuntimeError(f"ZIP member path traversal: {name!r}")
            unix_mode = (info.external_attr >> 16) & 0o170000
            if unix_mode == 0o120000:
                raise RuntimeError(f"refusing symlink in ZIP archive: {name!r}")
            target = (dest_root / Path(*parts)).resolve()
            try:
                target.relative_to(dest_root)
            except ValueError as exc:
                raise RuntimeError(f"ZIP member escapes destination root: {name!r}") from exc
        zf.extractall(dest_root)


def _prepare_gradle_android_source_zip(
    base_zip: Path,
    custom_tpl_apk: Path | None,
    out_zip: Path,
    gradle_jdk: Path | None,
) -> None:
    out_zip.parent.mkdir(parents=True, exist_ok=True)
    tmp_fd, tmp_name = tempfile.mkstemp(prefix=f".{out_zip.name}.", suffix=".tmp", dir=str(out_zip.parent))
    os.close(tmp_fd)
    tmp_zip = Path(tmp_name)

    custom_so: bytes | None = None
    if custom_tpl_apk and custom_tpl_apk.is_file():
        with zipfile.ZipFile(custom_tpl_apk, "r") as apk_zf:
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
    if gradle_jdk is not None:
        extra_props.append(f"org.gradle.java.home={str(gradle_jdk).replace(chr(92), '/')}")
    for scheme, host, port in _collect_proxy_pairs():
        extra_props.append(f"systemProp.{scheme}.proxyHost={host}")
        extra_props.append(f"systemProp.{scheme}.proxyPort={port}")

    mirror_repos = [r.strip() for r in os.environ.get("LWSMF_GRADLE_MIRROR_REPOS", "").split("|") if r.strip()]
    for repo in mirror_repos:
        if not SAFE_MIRROR_URL_RE.fullmatch(repo):
            raise RuntimeError(f"invalid LWSMF_GRADLE_MIRROR_REPOS entry: {repo!r}")
    mirror_groovy = "\n".join(f'        maven {{ url "{repo}" }}' for repo in mirror_repos)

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
        tmp_zip.unlink(missing_ok=True)


def _find_aapt2() -> Path:
    sdk_dir = env_check.find_android_sdk()
    if not sdk_dir:
        raise RuntimeError("Android SDK not found; cannot locate aapt2 for APK manifest check.")
    build_tools = Path(sdk_dir) / "build-tools"
    if not build_tools.is_dir():
        raise RuntimeError(f"build-tools directory missing under {sdk_dir}")
    exe_name = "aapt2.exe" if os.name == "nt" else "aapt2"
    candidates = [p for p in build_tools.iterdir() if p.is_dir() and (p / exe_name).is_file()]
    candidates.sort(
        key=lambda p: tuple(int(tok) for tok in re.split(r"[^0-9]+", p.name) if tok),
        reverse=True,
    )
    if not candidates:
        raise RuntimeError(f"{exe_name} not found under {build_tools}")
    return candidates[0] / exe_name


def _verify_apk_manifest_with_aapt2(apk_path: Path) -> None:
    print("== verifying APK manifest & permissions via aapt2 ==", flush=True)
    aapt2 = _find_aapt2()
    perms_proc = subprocess.run(
        [str(aapt2), "dump", "permissions", str(apk_path)],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=60,
        check=False,
    )
    if perms_proc.returncode != 0:
        raise RuntimeError(f"aapt2 dump permissions failed ({perms_proc.returncode}): {perms_proc.stderr}")

    perms_out = perms_proc.stdout
    for perm in REQUIRED_APK_PERMS:
        if perm not in perms_out:
            raise RuntimeError(f"required permission missing from APK: {perm}")
    for perm in FORBIDDEN_APK_PERMS:
        if perm in perms_out:
            raise RuntimeError(f"forbidden permission present in APK: {perm}")

    xml_proc = subprocess.run(
        [str(aapt2), "dump", "xmltree", str(apk_path), "--file", "AndroidManifest.xml"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=60,
        check=False,
    )
    if xml_proc.returncode != 0:
        raise RuntimeError(f"aapt2 dump xmltree failed ({xml_proc.returncode}): {xml_proc.stderr}")
    manifest_tree = xml_proc.stdout
    for token in REQUIRED_MANIFEST_TOKENS:
        if token not in manifest_tree:
            raise RuntimeError(f"Gradle APK AndroidManifest missing required entry: {token}")
    for pkg in FORBIDDEN_OEM_PACKAGES:
        if pkg in manifest_tree:
            raise RuntimeError(f"hardcoded OEM package query forbidden in APK manifest: {pkg}")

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
        raise RuntimeError("Gradle APK AndroidManifest missing ShareTrampolineActivity node")
    for block in share_blocks:
        if "android:screenOrientation" in block:
            raise RuntimeError("ShareTrampolineActivity must not declare android:screenOrientation")

    print(f"AAPT2_VERIFY_OK aapt2={aapt2} gradle_build=true", flush=True)


def _publish_apk(tmp_apk: Path, apk_out: Path) -> None:
    sha = sha256_file(tmp_apk)
    size = tmp_apk.stat().st_size
    # The APK and its checksum are separate atomic writes. Keep the old APK until both succeed.
    previous = tmp_apk.with_suffix(".previous") if apk_out.exists() else None
    if previous is not None:
        try:
            os.link(apk_out, previous)
        except OSError:
            # Removable filesystems such as exFAT do not support hard links.
            previous.touch(exist_ok=False)
            try:
                shutil.copy2(apk_out, previous)
            except BaseException:
                previous.unlink()
                raise
    try:
        os.replace(tmp_apk, apk_out)
    except BaseException:
        if previous is not None:
            previous.unlink()
        raise
    try:
        write_text_atomic(apk_out.parent / "SHA256SUMS.txt", f"{sha}  {apk_out.name}\n")
    except BaseException:
        if previous is not None:
            os.replace(previous, apk_out)
        else:
            os.replace(apk_out, tmp_apk)
        raise
    if previous is not None:
        previous.unlink()
    print(f"ANDROID_PACKAGE_OK apk={apk_out} bytes={size} sha256={sha}", flush=True)


def package_android(args: argparse.Namespace, repo_root: Path = REPO_ROOT) -> int:
    try:
        validate_semver_version(args.version)
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr, flush=True)
        return 2

    media_pak_path = normalize_cli_path(args.media_pak, repo_root) if args.media_pak.strip() else None
    lossless = True if args.lossless is None else bool(args.lossless)
    delta = True if args.delta is None else bool(args.delta)
    brotli = True if args.brotli is None else bool(args.brotli)
    if args.astcenc and not args.android_astc:
        print("ERROR: --astcenc requires --android-astc", file=sys.stderr, flush=True)
        return 2
    if media_pak_path is not None:
        if args.android_astc:
            print("ERROR: --android-astc and --media-pak are mutually exclusive", file=sys.stderr, flush=True)
            return 2
        if args.lossless is True:
            print("ERROR: --lossless and --media-pak are mutually exclusive", file=sys.stderr, flush=True)
            return 2
        if args.delta is True:
            print("ERROR: --delta requires --lossless", file=sys.stderr, flush=True)
            return 2
        lossless = False
        delta = False

    astc_args: list[str] = []
    if args.android_astc:
        from pack_media import ASTCENC_REQUIRED, find_astcenc

        encoder = find_astcenc(args.astcenc)
        if not encoder:
            print(f"ERROR: {ASTCENC_REQUIRED}", file=sys.stderr, flush=True)
            return 2
        astc_args = ["--android-astc", "--astcenc", str(Path(encoder).resolve())]

    if delta and not lossless:
        print("ERROR: --delta requires --lossless", file=sys.stderr, flush=True)
        return 2

    if media_pak_path is not None and not media_pak_path.is_file():
        print(f"ERROR: media.pak not found: {args.media_pak}", file=sys.stderr, flush=True)
        return 2

    font_path = resolve_font_path(repo_root, args.font)
    out_dir = normalize_cli_path(args.out_dir, repo_root) if args.out_dir.strip() else repo_root / "dist/android" / args.version
    apk_name = f"LWSMF-{args.version}-android-arm64.apk"
    apk_out = out_dir / apk_name
    tmp_apk: Path | None = None
    version_code = _version_code_from_semver(args.version)

    tag = f"{os.getpid()}.{uuid.uuid4().hex[:8]}"
    stage_dir = repo_root / "godot/mobile_data"
    mobile_data_staged = False
    preset_file = repo_root / "godot/export_presets.cfg"
    project_file = repo_root / "godot/project.godot"
    plugin_dir = repo_root / "godot/addons/lwsmf_android_importer"
    plugin_bootstrap_dir = repo_root / f"work/out/android/plugin_gradle_bootstrap.{tag}"
    custom_android_src_zip = repo_root / f"work/out/android/custom_android_source.{tag}.zip"
    android_build_dir = repo_root / "godot/android"
    android_build_stage = android_build_dir.with_name(f".{android_build_dir.name}.stage.{tag}")
    android_build_bak = repo_root / f"work/out/android/android_dir.bak.{tag}"
    android_build_created = False
    lossless_pak = repo_root / f"work/out/android/media-lossless.{tag}.pak"
    media_overlay = repo_root / f"work/out/android/media_overlay.{tag}"
    icon_out = repo_root / f"work/out/release_icons.android.{tag}"
    icon_stage = repo_root / "godot/assets/boot/generated"
    icon_stage_created = not icon_stage.is_dir()

    try:
        if args.build_android_plugin:
            _build_android_importer_plugin(repo_root, plugin_bootstrap_dir)
            print("ANDROID_PLUGIN_BUILD_OK", flush=True)
            return 0

        template_path = resolve_custom_template(repo_root, "android", args.template)
        if template_path is None or not template_path.is_file():
            print(
                "ERROR: custom Android release 2D Mono template is required; use --template FILE or place it under work/out/templates/android/",
                file=sys.stderr,
                flush=True,
            )
            return 2
        if not args.template.strip():
            print(f"== auto-detected custom Android template: {template_path} ==", flush=True)

        godot_bin = resolve_godot_bin(repo_root)
        dotnet_bin = resolve_dotnet_bin(repo_root, min_major=9)
        preflight_env = os.environ.copy()
        if godot_bin:
            preflight_env["GODOT_BIN"] = godot_bin
        if dotnet_bin:
            preflight_env["DOTNET_BIN"] = dotnet_bin

        print("== Android preflight check ==", flush=True)
        run_step([sys.executable, str(repo_root / "tools/mobile/env_check.py"), "--target", "android"], cwd=repo_root, env=preflight_env)

        if args.dry_run:
            print("== Android data plan (--dry-run) ==", flush=True)
            print("  track=gradle+lwsmf_android_importer", flush=True)
            jdk = find_gradle_java_home()
            print(f"  gradle_jdk={jdk if jdk else 'none'}", flush=True)
            plan_cmd = [
                sys.executable,
                str(repo_root / "tools/mobile/android_data.py"),
                "plan",
                "--game-data",
                str(repo_root / "game_data"),
                "--work-all",
                str(repo_root / "work/all"),
            ]
            if media_pak_path is not None:
                plan_cmd.extend(["--media-pak", str(media_pak_path)])
            if font_path is not None:
                plan_cmd.extend(["--font", str(font_path)])
            if brotli:
                plan_cmd.append("--brotli")
            run_step(plan_cmd, cwd=repo_root, env=preflight_env)
            print(f"ANDROID_PACKAGE_DRY_RUN_OK out={apk_out}", flush=True)
            return 0

        run_step(
            [sys.executable, str(repo_root / "tools/mobile/env_check.py"), "--target", "android", "--strict"],
            cwd=repo_root,
            env=preflight_env,
        )
        if not godot_bin:
            print("ERROR: Godot 4.7.2 Mono console binary not found", file=sys.stderr, flush=True)
            return 2
        if not dotnet_bin:
            print("ERROR: .NET 9 SDK binary not found (set DOTNET_BIN)", file=sys.stderr, flush=True)
            return 2

        env = make_dotnet_env(dotnet_bin, preflight_env)
        if os.environ.get("ANDROID_DOTNET_ROOT"):
            env["DOTNET_ROOT"] = os.environ["ANDROID_DOTNET_ROOT"]

        if apk_out.exists() and not args.force:
            print(f"ERROR: APK already exists (pass --force): {apk_out}", file=sys.stderr, flush=True)
            return 2

        if media_pak_path is not None:
            effective_pak = media_pak_path
        else:
            build_media_overlay(repo_root, media_overlay)
            if args.android_astc:
                print("== building ASTC media.pak for Android (delta=true) ==", flush=True)
            else:
                print("== building true-lossless media.pak for Android (delta=true) ==", flush=True)
            lossless_pak.parent.mkdir(parents=True, exist_ok=True)
            run_step(
                [
                    sys.executable,
                    str(repo_root / "tools/pack_media.py"),
                    "--from-pak",
                    str(repo_root / "work/all/media.pak"),
                    "--out",
                    str(lossless_pak),
                    "--lossless",
                    "--delta",
                    *astc_args,
                    "--extra-root",
                    str(media_overlay),
                ],
                cwd=repo_root,
                env=env,
            )
            effective_pak = lossless_pak

        print("== staging godot/mobile_data ==", flush=True)
        stage_cmd = [
            sys.executable,
            str(repo_root / "tools/mobile/android_data.py"),
            "stage",
            "--version",
            args.version,
            "--game-data",
            str(repo_root / "game_data"),
            "--work-all",
            str(repo_root / "work/all"),
            "--dest",
            str(stage_dir),
            "--media-pak",
            str(effective_pak),
        ]
        if font_path is not None:
            stage_cmd.extend(["--font", str(font_path)])
        if brotli:
            stage_cmd.append("--brotli")
        try:
            stage_dir.mkdir()
        except FileExistsError as exc:
            raise RuntimeError("Refusing to replace existing godot/mobile_data") from exc
        mobile_data_staged = True
        run_step(stage_cmd, cwd=repo_root, env=env)

        print("== preparing Android icons ==", flush=True)
        publish_src = normalize_cli_path(os.environ.get("LWSMF_PUBLISH_DIR", "work/all/_publish"), repo_root)
        icon_cmd = [
            sys.executable,
            str(repo_root / "tools/sync_release_icons.py"),
            "--platform",
            "android",
            "--source-dir",
            str(publish_src),
            "--out-dir",
            str(icon_out),
            "--stage-res",
            str(icon_stage),
        ]
        if args.allow_placeholder or os.environ.get("LWSMF_ALLOW_PLACEHOLDER_ICONS") == "1":
            icon_cmd.append("--allow-placeholder")
        elif not (publish_src / "icon_mobile.jpg").is_file():
            print(
                f"ERROR: {publish_src / 'icon_mobile.jpg'} not found in --release mode (pass --allow-placeholder for non-release builds)",
                file=sys.stderr,
                flush=True,
            )
            return 2
        run_step(icon_cmd, cwd=repo_root, env=env)

        out_dir.mkdir(parents=True, exist_ok=True)
        if args.skip_plugin_build:
            plugin_aar = plugin_dir / "bin/release/lwsmf_android_importer-release.aar"
            if not plugin_aar.is_file():
                print(f"ERROR: prebuilt plugin AAR not found (--skip-plugin-build): {plugin_aar}", file=sys.stderr, flush=True)
                return 2
        else:
            _build_android_importer_plugin(repo_root, plugin_bootstrap_dir)

        gradle_jdk = find_gradle_java_home()
        if gradle_jdk is not None:
            env["JAVA_HOME"] = str(gradle_jdk)
        gradle_sdk_dir = env_check.find_android_sdk()
        if gradle_sdk_dir:
            env["ANDROID_HOME"] = str(gradle_sdk_dir)
            env["ANDROID_SDK_ROOT"] = str(gradle_sdk_dir)

        def _read_secret_file(env_name: str) -> str:
            raw_path = os.environ.get(env_name, "").strip()
            if not raw_path:
                return ""
            secret_path = Path(raw_path).expanduser()
            if not secret_path.is_file():
                raise RuntimeError(f"{env_name} does not point to a readable file: {secret_path}")
            if os.name != "nt":
                mode = secret_path.stat().st_mode & 0o777
                if (mode & 0o077) != 0:
                    raise RuntimeError(f"{env_name} file permissions too broad ({oct(mode)}); require 0600")
            return secret_path.read_text(encoding="utf-8").rstrip("\r\n")

        if args.ks_pass is not None or args.key_pass is not None:
            print("ERROR: --ks-pass / --key-pass CLI flags are disabled; use LWSMF_KS_PASS / LWSMF_ANDROID_KS_PASS or *_FILE", file=sys.stderr, flush=True)
            return 2
        sign_ks = normalize_cli_path(args.keystore, repo_root) if args.keystore.strip() else repo_root / "work/out/android/debug.keystore"
        ks_pass = (
            os.environ.get("LWSMF_KS_PASS")
            or os.environ.get("LWSMF_ANDROID_KS_PASS")
            or _read_secret_file("LWSMF_KS_PASS_FILE")
        )
        if not ks_pass:
            if sign_ks.name.lower() == "debug.keystore" and args.ks_user == "androiddebugkey":
                ks_pass = "android"
            else:
                print("ERROR: release keystore password is required via LWSMF_KS_PASS, LWSMF_ANDROID_KS_PASS, or LWSMF_KS_PASS_FILE", file=sys.stderr, flush=True)
                return 2
        key_pass = (
            os.environ.get("LWSMF_KEY_PASS")
            or os.environ.get("LWSMF_ANDROID_KEY_PASS")
            or _read_secret_file("LWSMF_KEY_PASS_FILE")
            or ks_pass
        )

        with backup_files((preset_file, project_file)), temp_solution(repo_root, dotnet_bin, env=env):
            _enable_android_importer_in_project_godot(project_file)
            # Preserve exact raw typing via export_preset_template.py.
            preset_cmd = [
                sys.executable,
                str(repo_root / "tools/mobile/export_preset_template.py"),
                "--preset-file",
                str(preset_file),
                "--preset",
                "Android",
                "--set",
                f"package/name={APP_LABEL_DEFAULT}",
                "--set-from-env",
                "version/name=LWSMF_PRESET_VERSION_NAME",
                "--set-raw",
                f"version/code={version_code}",
                "--set-raw",
                "gradle_build/use_gradle_build=true",
                "--set-raw",
                "gradle_build/export_format=0",
                "--set-raw",
                "gradle_build/compress_native_libraries=false",
                "--set-raw",
                "gradle_build/min_sdk=24",
                "--set-raw",
                "gradle_build/target_sdk=36",
            ]

            android_src_zip = resolve_android_source_zip(repo_root)
            if android_src_zip is not None and android_src_zip.is_file():
                custom_tpl_for_zip = template_path
                if custom_tpl_for_zip is not None:
                    print("== synthesizing custom android_source.zip with D-85 template ==", flush=True)
                _prepare_gradle_android_source_zip(android_src_zip, custom_tpl_for_zip, custom_android_src_zip, gradle_jdk)
                preset_cmd.extend(["--set", f"gradle_build/android_source_template={to_godot_path(custom_android_src_zip)}"])

                if android_build_dir.is_dir():
                    print("== backing up pre-existing godot/android before refreshing Gradle template ==", flush=True)
                    android_build_bak.parent.mkdir(parents=True, exist_ok=True)
                    shutil.rmtree(android_build_bak, ignore_errors=True)
                    move_dir_with_retry(android_build_dir, android_build_bak)
                    android_build_created = False
                else:
                    android_build_created = True

                print("== installing temporary Android Gradle build template into godot/android/build ==", flush=True)
                shutil.rmtree(android_build_stage, ignore_errors=True)
                stage_dest = android_build_stage / "build"
                stage_dest.mkdir(parents=True, exist_ok=True)
                _safe_extract_zip(custom_android_src_zip, stage_dest)
                gw = stage_dest / "gradlew"
                if gw.is_file():
                    gw.chmod(0o755)
                # Godot 4.7.2 EditorExportPlatformAndroid verifies .build_version with FileAccess::get_md5(); this is non-security version matching, not integrity hashing.
                md5_h = hashlib.md5(usedforsecurity=False)
                with custom_android_src_zip.open("rb") as _zf:
                    for _chunk in iter(lambda: _zf.read(1 << 20), b""):
                        md5_h.update(_chunk)
                md5_hex = md5_h.hexdigest()
                write_text_atomic(android_build_stage / ".build_version", f"{to_godot_path(custom_android_src_zip)} [{md5_hex}]\n")
                move_dir_with_retry(android_build_stage, android_build_dir)

            preset_cmd.extend(["--set-raw", "package/signed=false"])
            preset_env = dict(env)
            preset_env["LWSMF_PRESET_VERSION_NAME"] = args.version
            for secret_name in (
                "LWSMF_KS_PASS",
                "LWSMF_ANDROID_KS_PASS",
                "LWSMF_KEY_PASS",
                "LWSMF_ANDROID_KEY_PASS",
                "LWSMF_PRESET_KS_PASS",
            ):
                preset_env.pop(secret_name, None)
            run_step(preset_cmd, cwd=repo_root, env=preset_env)

            print("== exporting Android APK (release) ==", flush=True)
            run_step(
                [dotnet_bin, "build", str(repo_root / "godot/Lwsmf.csproj"), "-c", "ExportRelease", "-p:GodotTargetPlatform=android", "-v:minimal"],
                cwd=repo_root,
                env=env,
            )
            run_step([dotnet_bin, "build", str(repo_root / "godot/Lwsmf.csproj"), "-c", "Debug", "-v:minimal"], cwd=repo_root, env=env)

            import_log = repo_root / "work/out/package_android_import.log"
            export_log = repo_root / "work/out/package_android_export.log"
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
            with tempfile.NamedTemporaryFile(
                dir=apk_out.parent, prefix=f".{apk_out.stem}.", suffix=".apk", delete=False,
            ) as tmp:
                tmp_apk = Path(tmp.name)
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
                    "300",
                    "--preserve-templates",
                    "--expect-file",
                    str(tmp_apk),
                    "--log",
                    str(export_log),
                    "--",
                    "--export-release",
                    "Android",
                    str(tmp_apk),
                ],
                cwd=repo_root,
                env=env,
            )
            check_godot_export_log_fatal(export_log, "Android export")

        print("== verifying exported APK ==", flush=True)
        verify_cmd = [sys.executable, str(repo_root / "tools/mobile/android_data.py"), "verify-apk", str(tmp_apk)]
        run_step(verify_cmd, cwd=repo_root, env=env)

        print("== trimming, aligning, and signing APK ==", flush=True)
        post_cmd = [
            sys.executable,
            str(repo_root / "tools/mobile/postprocess_android_apk.py"),
            str(tmp_apk),
            "--keystore",
            str(sign_ks),
            "--ks-user",
            args.ks_user,
        ]
        post_env = dict(env)
        post_env["LWSMF_ANDROID_KS_PASS"] = ks_pass
        post_env["LWSMF_ANDROID_KEY_PASS"] = key_pass
        run_step(post_cmd, cwd=repo_root, env=post_env)

        print("== verifying postprocessed APK ==", flush=True)
        run_step(verify_cmd, cwd=repo_root, env=env)
        _verify_apk_manifest_with_aapt2(tmp_apk)
        _publish_apk(tmp_apk, apk_out)
        return 0
    except (RuntimeError, OSError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr, flush=True)
        return 1
    finally:
        if tmp_apk is not None:
            tmp_apk.unlink(missing_ok=True)
            Path(f"{tmp_apk}.idsig").unlink(missing_ok=True)
        if mobile_data_staged:
            shutil.rmtree(stage_dir, ignore_errors=True)
        for leftover in (repo_root / "godot").glob(".mobile_data.*"):
            if leftover.is_dir():
                shutil.rmtree(leftover, ignore_errors=True)
        shutil.rmtree(android_build_stage, ignore_errors=True)
        if android_build_bak.is_dir():
            stale_dir = android_build_dir.with_name(f".{android_build_dir.name}.stale.{tag}")
            try:
                if android_build_dir.exists():
                    move_dir_with_retry(android_build_dir, stale_dir)
                move_dir_with_retry(android_build_bak, android_build_dir)
            except OSError as exc:
                print(f"ERROR: failed to restore pre-existing godot/android from backup: {exc}", file=sys.stderr, flush=True)
            finally:
                shutil.rmtree(stale_dir, ignore_errors=True)
        elif android_build_created and android_build_dir.exists():
            shutil.rmtree(android_build_dir, ignore_errors=True)
        if icon_stage_created and icon_stage.exists():
            shutil.rmtree(icon_stage, ignore_errors=True)
        shutil.rmtree(icon_out, ignore_errors=True)
        shutil.rmtree(media_overlay, ignore_errors=True)
        custom_android_src_zip.unlink(missing_ok=True)
        lossless_pak.unlink(missing_ok=True)
        shutil.rmtree(plugin_bootstrap_dir, ignore_errors=True)


def main(argv: Sequence[str] | None = None) -> int:
    return package_android(parse_args(argv), REPO_ROOT)


if __name__ == "__main__":
    raise SystemExit(main())
