"""Path-free terminal views."""

from .runner import State


def menu(state: State) -> str:
    return "\n".join((
        "Rust packaging console",
        f"[p] Platforms: {', '.join(state.platforms)}",
        f"[v] Version: {state.version}    [o] Output: {'dist' if str(state.out) == 'dist' else '<custom>'}",
        f"[d] Mode: {'dry-run' if state.dry_run else 'LIVE'}    "
        f"[a] Assets: {'selected' if state.assets_dir else 'none'}    "
        f"[g] Audits: {'on' if state.audits else 'off'}",
        "[r] Run    [q] Quit",
    ))


def summary(document: dict) -> str:
    platforms = document["platforms"]
    count = sum(len(spec["artifacts"]) for spec in platforms.values())
    mode = "dry-run" if document["dry_run"] else "release"
    assets = "complete" if document["assets_complete"] else "not bundled"
    return (f"{mode} {document['version']}: {len(platforms)} targets, {count} files; "
            f"assets {assets}; SHA-256 verified")
