import argparse
import os
from pathlib import Path
import shutil
import tempfile


def stage(destination: Path, allow_empty: bool) -> None:
    base = Path(__file__).resolve().parent
    target = destination.resolve()
    if not any(target.is_relative_to(base / host / "build") for host in ("android/app", "ios", "macos", "linux")):
        raise ValueError
    if target.name != "game" or destination.is_symlink():
        raise ValueError
    source = os.environ.get("LWSMF_ASSETS")
    if not source and not allow_empty:
        raise ValueError
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as scratch:
        staged = Path(scratch) / "game"
        staged.mkdir()
        if source:
            root = Path(source).resolve(strict=True)
            if target.is_relative_to(root) or root.is_relative_to(target):
                raise ValueError
            for item in root.rglob("*"):
                if item.is_symlink() or item.name.startswith(".") or item.name.casefold() == "save":
                    raise ValueError
                output = staged / item.relative_to(root)
                if item.is_dir():
                    output.mkdir(exist_ok=True)
                elif item.is_file() and item.suffix.lower() not in {
                    ".sav", ".rpgsave", ".keystore", ".jks", ".pem", ".p12", ".pfx", ".key", ".env",
                }:
                    shutil.copyfile(item, output)
                else:
                    raise ValueError
            pak = staged / "media.pak"
            if not pak.is_file() or not pak.stat().st_size:
                raise ValueError
        if target.exists():
            shutil.rmtree(target)
        staged.rename(target)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("destination", type=Path)
    parser.add_argument("--allow-empty-assets", action="store_true")
    args = parser.parse_args()
    try:
        stage(args.destination, args.allow_empty_assets)
    except (ValueError, OSError):
        parser.error("expected isolated LWSMF_ASSETS with nonempty media.pak, no saves, links or private files")
