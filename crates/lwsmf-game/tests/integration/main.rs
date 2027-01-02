#![forbid(unsafe_code)]

mod database;
mod map_terrain;
mod patches;
mod session_route;

use lwsmf_game::ProgramLoader;
use serde_json::{json, Value};

fn loader(common: Value, maps: Value) -> ProgramLoader {
    ProgramLoader::from_json(
        &serde_json::to_vec(&json!({"common_events":common,"maps":maps})).unwrap(),
    )
    .unwrap()
}
