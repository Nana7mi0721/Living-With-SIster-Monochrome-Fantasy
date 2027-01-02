#![deny(unsafe_code)]

mod bench_and_ffi;
mod flight_recorder;
mod input_timers;
mod overlays;
mod scene_and_render;

use lwsmf_game::{GameSession, ProgramLoader};
use lwsmf_save::SaveSlotStore;
use lwsmf_shell::overlays::{ModManagerOverlay, OverlayStack, SaveSlotOverlay};
use std::path::Path;

fn session() -> GameSession {
    let loader = ProgramLoader::from_json(br#"{"common_events":[],"maps":[]}"#).unwrap();
    GameSession::new(loader, Default::default(), Default::default(), true).unwrap()
}

fn stack(root: &Path) -> OverlayStack {
    let saves = SaveSlotOverlay::new(SaveSlotStore::new(root)).unwrap();
    let (mods, _) = ModManagerOverlay::open(&root.join("Mods"), false).unwrap();
    OverlayStack::new(Default::default(), saves, mods)
}
