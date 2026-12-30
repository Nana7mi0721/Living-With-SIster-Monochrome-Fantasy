#!/usr/bin/env python3
"""Render core retail-save and presentation scenes in OpenGL3 into a contact sheet.

Requires Godot binary (resolved via GODOT / tools/local.env.sh / PATH) and PIL/Pillow.
Generates individual PNG captures and visual_contact_sheet.png under work/out/visual/
(or --out-dir), using temporary isolated LWsmf_SAVE_DIR so user saves stay untouched.
"""
from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import run_godot_test  # noqa: E402

try:
    from PIL import Image, ImageDraw
except ImportError:
    Image = None  # type: ignore[assignment]
    ImageDraw = None  # type: ignore[assignment]

GD_SCRIPT = """extends SceneTree

func _init() -> void:
\tcall_deferred("_run")

func _find_sav(root_dir: String, retail_dir: String, filename: String) -> String:
\tvar candidates := PackedStringArray([
\t\troot_dir.path_join("work/all/save").path_join(filename),
\t\troot_dir.path_join("work/retail_backup/Save").path_join(filename),
\t])
\tif retail_dir != "":
\t\tcandidates.append(retail_dir.path_join(filename))
\tfor p in candidates:
\t\tif FileAccess.file_exists(p):
\t\t\treturn p
\treturn ""

func _step_settled(game, count: int) -> void:
\tfor _i in range(count):
\t\tgame._process(game.STEP)

func _run() -> void:
\tvar out_dir := OS.get_environment("LWsmf_VISUAL_OUT")
\tvar root_dir := OS.get_environment("LWsmf_REPO_ROOT")
\tvar retail_dir := OS.get_environment("LWsmf_RETAIL_SAVE_DIR")
\tvar vp := SubViewport.new()
\tvar vp_spec := OS.get_environment("LWsmf_VISUAL_VIEWPORT")
\tif vp_spec != "":
\t\tvar parts := vp_spec.split("x")
\t\tvp.size = Vector2i(int(parts[0]), int(parts[1]))
\t\t# SubViewport ignores the project's canvas_items stretch; size_2d_override mirrors it so
\t\t# a 2048x1152 capture renders 1024x576 logical content at 2x instead of leaving black bands.
\t\tvp.size_2d_override = Vector2i(1024, 576)
\t\tvp.size_2d_override_stretch = true
\telse:
\t\tvp.size = Vector2i(1024, 576)
\tvp.render_target_update_mode = SubViewport.UPDATE_ALWAYS
\troot.add_child(vp)

\tvar game = load("res://presentation_gd/GameRoot.gd").new()
\tvp.add_child(game)

\tif game.phase in ["setup", "failed", "faulted", "bootstrap"] or game.faulted or game.assets == null:
\t\tpush_error("VISUAL_REGRESSION_ABORT phase=%s faulted=%s" % [str(game.phase), str(game.faulted)])
\t\tquit(1)
\t\treturn

\tfor _i in range(1500):
\t\tgame._process(game.STEP)
\t\tif game.choice != null and game.choice.is_open:
\t\t\tbreak
\t\tif game.message != null and game.message.is_open():
\t\t\tgame.message.confirm()
\t\t\tgame._process(game.STEP)

\tawait process_frame
\tawait process_frame
\tif not _capture(vp, out_dir, "01_title_menu.png"):
\t\tquit(1)
\t\treturn

\t# Scenario 2: Live Nameplate + Message + Choice on Title
\tgame._on_message_options_changed(0, 0, 0, "妹妹", "")
\tgame._on_message("早上好！今天的早餐已经做好了，要现在吃吗？", 0)
\tgame._sync_active_nameplate()
\tif game.message != null:
\t\tgame.message.revealed = 1e9
\t\tgame.message.finished = true
\t\tgame.message.waiting_for_confirm = true
\tawait process_frame
\tawait process_frame
\tif not _capture(vp, out_dir, "02_dialog_nameplate.png"):
\t\tquit(1)
\t\treturn
\tgame._reset_presentation_transient_state()

\t# Scenario 3: Retail SaveData01.sav Evening Bedroom (HUD + Sprite + Icons)
\tvar sav1 := _find_sav(root_dir, retail_dir, "SaveData01.sav")
\tif sav1 != "":
\t\tgame.session.LoadRetailSave(sav1, 0)
\t\tfor _i in range(80):
\t\t\tgame._process(game.STEP)
\t\t\tif game.message != null and game.message.is_open():
\t\t\t\tgame.message.confirm()
\t\t\t\tgame._process(game.STEP)
\t\tawait process_frame
\t\tawait process_frame
\t\tif not _capture(vp, out_dir, "03_retail_save01_bedroom.png"):
\t\t\tquit(1)
\t\t\treturn

\t\t# Scenario 4: Save/Load Screen (CE94 + SaveData01 thumbnail / clean empty cards)
\t\tgame.vm.StartEventAt(94, 0)
\t\tfor _i in range(60):
\t\t\tgame._process(game.STEP)
\t\t\tif game.stage.picture_rect(12050).size.x > 0.0:
\t\t\t\t_step_settled(game, 25)
\t\t\t\tbreak
\t\tawait process_frame
\t\tawait process_frame
\t\tif not _capture(vp, out_dir, "04_save_load_ce94.png"):
\t\t\tquit(1)
\t\t\treturn

\t# Scenario 5: Retail SaveData08.sav Late-Game State
\tvar sav8 := _find_sav(root_dir, retail_dir, "SaveData08.sav")
\tif sav8 != "":
\t\tgame.session.LoadRetailSave(sav8, 0)
\t\t_step_settled(game, 40)
\t\tawait process_frame
\t\tawait process_frame
\t\tif not _capture(vp, out_dir, "05_retail_save08_late.png"):
\t\t\tquit(1)
\t\t\treturn

\t# Scenario 6: Retail DLC-Stage Save (var 558 > 0) when retail save directory is available
\tif retail_dir != "" and DirAccess.dir_exists_absolute(retail_dir):
\t\tvar files := Array(DirAccess.get_files_at(retail_dir))
\t\tfiles.sort()
\t\tfor fname in files:
\t\t\tvar sname := String(fname)
\t\t\tif not (sname.begins_with("SaveData") and sname.ends_with(".sav")):
\t\t\t\tcontinue
\t\t\tvar p := retail_dir.path_join(sname)
\t\t\tif not game.session.LoadRetailSave(p, 0):
\t\t\t\tcontinue
\t\t\tvar dlc_val := int(game.vm.GetVar(558))
\t\t\tif dlc_val > 0:
\t\t\t\t_step_settled(game, 40)
\t\t\t\tawait process_frame
\t\t\t\tawait process_frame
\t\t\t\tprint("DLC_SAVE_LOADED file=%s day=%d clear=%d dlc=%d" % [sname, int(game.vm.GetVar(3)), int(game.vm.GetVar(492)), dlc_val])
\t\t\t\tif not _capture(vp, out_dir, "06_retail_dlc_stage.png"):
\t\t\t\t\tquit(1)
\t\t\t\t\treturn
\t\t\t\tbreak

\tprint("ASSETS_CHECK cache_misses=%d unresolved=%d faulted=%s miss_paths=%s" % [game.assets.misses, game.assets.miss_paths.size(), str(game.faulted), str(game.assets.miss_paths)])
\tif game.faulted or game.phase in ["setup", "failed", "faulted", "bootstrap"] or game.assets.miss_paths.size() > 0:
\t\tquit(1)
\t\treturn
\tprint("VISUAL_REGRESSION_CAPTURE_OK")
\tquit(0)

func _capture(vp: SubViewport, out_dir: String, name: String) -> bool:
\tvar img := vp.get_texture().get_image()
\tif img == null:
\t\tpush_error("CAPTURE_NULL " + name)
\t\treturn false
\tvar err := img.save_png(out_dir.path_join(name))
\tif err != OK:
\t\tpush_error("CAPTURE_SAVE_FAILED %s err=%d" % [name, err])
\t\treturn false
\treturn true
"""


CAPTURE_NAMES = (
    "01_title_menu.png",
    "02_dialog_nameplate.png",
    "03_retail_save01_bedroom.png",
    "04_save_load_ce94.png",
    "05_retail_save08_late.png",
    "06_retail_dlc_stage.png",
)


def find_retail_save_dir(repo_root: Path, explicit: str = "") -> Path | None:
    """Locate retail Save/ directory via explicit arg, env var, Steam registry, or repo fallback."""
    candidates: list[Path] = []
    if explicit:
        candidates.append(Path(explicit))
    env_dir = os.environ.get("LWsmf_RETAIL_SAVE_DIR", "")
    if env_dir:
        candidates.append(Path(env_dir))
    if sys.platform == "win32":
        import winreg

        steam_roots: list[Path] = []
        for reg_root, subkey, val_name in (
            (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
        ):
            try:
                with winreg.OpenKey(reg_root, subkey) as key:
                    val, _ = winreg.QueryValueEx(key, val_name)
                    if val:
                        steam_roots.append(Path(str(val)))
            except OSError:
                pass
        lib_roots: list[Path] = list(steam_roots)
        for s_root in steam_roots:
            vdf = s_root / "steamapps" / "libraryfolders.vdf"
            if vdf.is_file():
                raw = vdf.read_text(encoding="utf-8", errors="ignore")
                for match in re.findall(r'"path"\s+"([^"]+)"', raw):
                    lib_roots.append(Path(match.replace("\\\\", "\\")))
        for lib in lib_roots:
            candidates.append(lib / "steamapps" / "common" / "Living With SIster Monochrome Fantasy" / "Save")
    candidates.extend([
        repo_root / "work" / "retail_backup" / "Save",
        repo_root / "work" / "all" / "save",
    ])
    for cand in candidates:
        if cand.is_dir() and any(cand.glob("SaveData*.sav")):
            return cand
    return None


def _normalize_exe_path(raw: str) -> str:
    if sys.platform == "win32" and re.match(r"^/[a-zA-Z]/", raw):
        return f"{raw[1].upper()}:{raw[2:]}"
    return raw


def find_godot(repo_root: Path) -> str:
    for var in ("GODOT", "GODOT_BIN"):
        val = _normalize_exe_path(os.environ.get(var, ""))
        if val and Path(val).exists():
            return val
    local_env = repo_root / "tools" / "local.env.sh"
    if local_env.is_file():
        for line in local_env.read_text(encoding="utf-8", errors="ignore").splitlines():
            if line.strip().startswith("export GODOT=") or line.strip().startswith("GODOT="):
                raw = _normalize_exe_path(line.split("=", 1)[1].strip().strip('"').strip("'"))
                if Path(raw).exists():
                    return raw
    for name in ("godot", "Godot_v4.7.2-stable_mono_win64_console.exe"):
        found = shutil.which(name)
        if found:
            return found
    raise FileNotFoundError("Godot executable not found; set GODOT env var or tools/local.env.sh")


def build_contact_sheet(images: list[tuple[str, Path]], dest: Path) -> None:
    if Image is None or ImageDraw is None:
        raise RuntimeError("Pillow (PIL) is required; install with: pip install pillow")
    thumb_w, thumb_h = 512, 288
    pad = 16
    cols = 2
    rows = max(1, (len(images) + cols - 1) // cols)
    sheet = Image.new("RGB", (cols * (thumb_w + pad) + pad, rows * (thumb_h + 28 + pad) + pad), (28, 28, 32))
    draw = ImageDraw.Draw(sheet)
    for idx, (label, path) in enumerate(images):
        r, c = divmod(idx, cols)
        x = pad + c * (thumb_w + pad)
        y = pad + r * (thumb_h + 28 + pad)
        with Image.open(path) as opened:
            im = opened.convert("RGB").resize((thumb_w, thumb_h), Image.Resampling.LANCZOS)
        sheet.paste(im, (x, y))
        draw.text((x + 4, y + thumb_h + 4), label, fill=(235, 235, 240))
    sheet.save(dest)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Capture OpenGL3 retail-save screenshots into a contact sheet")
    parser.add_argument("--out-dir", default="work/out/visual", help="output directory for screenshots and contact sheet")
    parser.add_argument("--retail-save-dir", default="", help="explicit retail Save/ directory (optional; auto-discovers Steam)")
    parser.add_argument("--viewport", default="1024x576", help="capture viewport, e.g. 2048x1152 for the HD layer")
    parser.add_argument("--hd-pak", default="", help="optional media_hd.pak to exercise the 2x asset layer")
    args = parser.parse_args(argv)

    if Image is None or ImageDraw is None:
        print("ERROR: Pillow (PIL) is required for visual_regression.py. Install via: pip install pillow", file=sys.stderr)
        return 2

    repo_root = Path(__file__).resolve().parent.parent
    out_dir = (repo_root / args.out_dir).resolve()
    godot = find_godot(repo_root)
    retail_save_dir = find_retail_save_dir(repo_root, args.retail_save_dir)

    out_dir.mkdir(parents=True, exist_ok=True)
    with (
        tempfile.TemporaryDirectory() as tmp,
        tempfile.TemporaryDirectory(prefix=".visual-", dir=out_dir) as stage,
    ):
        capture_dir = Path(stage)
        tmp_path = Path(tmp)
        script_path = tmp_path / "capture_sheet.gd"
        script_path.write_text(GD_SCRIPT, encoding="utf-8")
        save_dir = tmp_path / "save"
        save_dir.mkdir()
        env = run_godot_test.prepare_isolated_user_env(tmp_path / "godot_user", os.environ, scrub_live_rng=True)
        env["LWsmf_VISUAL_OUT"] = str(capture_dir)
        env["LWsmf_REPO_ROOT"] = str(repo_root)
        env["LWsmf_SAVE_DIR"] = str(save_dir)
        env["LWsmf_QUIET_HUD"] = "1"
        env["LWsmf_VISUAL_VIEWPORT"] = args.viewport
        if args.hd_pak:
            env["LWsmf_HD_PAK"] = str((repo_root / args.hd_pak).resolve() if not Path(args.hd_pak).is_absolute() else Path(args.hd_pak))
        if retail_save_dir is not None:
            env["LWsmf_RETAIL_SAVE_DIR"] = str(retail_save_dir)
        popen_kwargs: dict[str, object] = {}
        if os.name == "nt":
            popen_kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        else:
            popen_kwargs["start_new_session"] = True
        proc = subprocess.Popen(
            [godot, "--path", str(repo_root / "godot"), "--rendering-driver", "opengl3", "-s", str(script_path)],
            env=env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            **popen_kwargs,
        )
        try:
            stdout, stderr = proc.communicate(timeout=90)
        except subprocess.TimeoutExpired as exc:
            run_godot_test._kill_process_tree(proc)
            print(f"ERROR: Godot visual regression timed out after {exc.timeout}s", file=sys.stderr)
            if exc.stdout:
                print(exc.stdout)
            if exc.stderr:
                print(exc.stderr, file=sys.stderr)
            return 1
        except BaseException:
            run_godot_test._kill_process_tree(proc)
            raise
        if proc.returncode != 0 or "VISUAL_REGRESSION_CAPTURE_OK" not in stdout:
            print(stdout)
            print(stderr, file=sys.stderr)
            return 1
        for line in stdout.splitlines():
            if line.startswith(("DLC_SAVE_LOADED", "ASSETS_CHECK")):
                print(line)

        paths = [capture_dir / name for name in CAPTURE_NAMES]
        captured = [(p.stem, p) for p in paths if p.is_file() and not p.is_symlink()]
        if not captured:
            print("No screenshots captured", file=sys.stderr)
            return 1
        sheet_path = out_dir / "visual_contact_sheet.png"
        staged_sheet = capture_dir / sheet_path.name
        build_contact_sheet(captured, staged_sheet)
        for _, path in captured:
            path.replace(out_dir / path.name)
        staged_sheet.replace(sheet_path)
        for name in set(CAPTURE_NAMES) - {path.name for _, path in captured}:
            (out_dir / name).unlink(missing_ok=True)
    print(f"VISUAL_CONTACT_SHEET_OK count={len(captured)} sheet={sheet_path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
