//! Bidirectional conversion of the stable WOLF variable subset to MV arrays.

use super::var_map;
use crate::model::SaveState;
use serde_json::{json, Value};

pub fn read_int(value: &Value) -> Option<i32> {
    value
        .as_i64()
        .and_then(|value| i32::try_from(value).ok())
        .or_else(|| {
            value
                .as_f64()
                .filter(|value| value.is_finite())
                .map(|value| value.trunc().clamp(i32::MIN as f64, i32::MAX as f64) as i32)
        })
}

pub fn variable_array(root: &Value) -> Option<&Vec<Value>> {
    root.get("variables")?.get("_data")?.as_array()
}

pub fn make_variables(state: &SaveState) -> Vec<Value> {
    let mut values = vec![Value::Null; var_map::HBOX_VARIABLE_SLOT_COUNT];
    for (wolf_id, value) in state.vars.iter().enumerate() {
        let wolf_id = wolf_id as i32;
        if let Some(hbox_id) = var_map::wolf_to_hbox(wolf_id) {
            if let Some(slot) = values.get_mut(hbox_id as usize) {
                *slot = json!(value);
            }
        }
    }
    values
}

pub fn apply_variables(state: &mut SaveState, values: &[Value]) {
    if state.vars.len() < 800 {
        state.vars.resize(800, 0);
    }
    for id in 1..519 {
        if var_map::is_direct_slot(id) {
            if let Some(value) = values.get(id as usize).and_then(read_int) {
                state.vars[id as usize] = value;
            }
        }
    }
    for &(wolf, hbox) in var_map::aliases() {
        if let Some(value) = values.get(hbox as usize).and_then(read_int) {
            state.vars[wolf as usize] = value;
        }
    }
}

pub fn build_slot_json(state: &SaveState) -> Value {
    let mut switches = vec![Value::Null; var_map::HBOX_SWITCH_SLOT_COUNT];
    if let Some(slot) = switches.get_mut(429) {
        *slot = Value::Bool(true);
    }
    json!({
        "system": { "@": "Game_System", "@c": 1, "_framesOnSave": state.play_frames.max(0) },
        "variables": { "@": "Game_Variables", "@c": 2, "_data": make_variables(state) },
        "switches": { "@": "Game_Switches", "@c": 3, "_data": switches },
        "party": { "@": "Game_Party", "@c": 4, "_gold": state.vars.get(7).copied().unwrap_or(0) },
        "map": { "@": "Game_Map", "@c": 5, "_mapId": state.map_id },
    })
}
