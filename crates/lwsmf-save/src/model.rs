//! Canonical save DTOs. Field names mirror the C# save contract exactly.

use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeMap;

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct EventSelfVars {
    pub id: i32,
    #[serde(default)]
    pub nums: Vec<i32>,
    #[serde(default)]
    pub strings: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub num_map: Option<BTreeMap<i32, i32>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub str_map: Option<BTreeMap<i32, String>>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedLoop {
    pub block: i32,
    pub remaining: i64,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedInstance {
    pub id: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub parent_id: Option<i32>,
    pub event_id: i32,
    pub pc: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub return_to: Option<i32>,
    #[serde(default = "default_kind")]
    pub kind: String,
    #[serde(default = "minus_one")]
    pub page: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub is_parallel: Option<bool>,
    pub wait_kind: i32,
    pub wait_frames: u32,
    pub wait_block: i32,
    pub wait_child: i32,
    pub wait_key_target: i32,
    pub wait_key_mask: u32,
    #[serde(default)]
    pub loops: Vec<SavedLoop>,
    #[serde(default)]
    pub self_vars: EventSelfVars,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub self_policy: Option<i32>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedInputState {
    pub basic_move_deny: u32,
    pub basic_all_deny: u32,
    pub device_deny: bool,
    pub auto_keys: u32,
    pub auto_keys_ttl: i32,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedMapEvent {
    pub id: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub active: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub instance_id: Option<i32>,
    pub runs: bool,
    pub starts: i32,
    pub starts_on_page: i32,
    #[serde(default)]
    pub self_vars: EventSelfVars,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedPicture {
    pub number: i32,
    pub kind: i32,
    pub action: i32,
    #[serde(default)]
    pub file: String,
    #[serde(default)]
    pub text: String,
    #[serde(default)]
    pub args: Vec<i32>,
    pub anchor: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub flags: Option<BTreeMap<String, i32>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub animate: Option<Vec<i32>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub effects_290: Option<Value>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedAudio {
    pub channel: i32,
    #[serde(default)]
    pub file: String,
    pub volume: i32,
    #[serde(rename = "loop")]
    pub loop_: bool,
    pub loop_point: i32,
    #[serde(default = "default_tempo")]
    pub tempo: i32,
    pub position_ms: i32,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedDialogue {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
    #[serde(default)]
    pub choices: Vec<String>,
    #[serde(default = "default_allow_cancel")]
    pub allow_cancel: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pending_choice_index: Option<i32>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedDbNumCell {
    pub c: i32,
    pub t: i32,
    pub r: i32,
    pub k: i32,
    pub v: i32,
}
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedDbTextCell {
    pub c: i32,
    pub t: i32,
    pub r: i32,
    pub k: i32,
    #[serde(default)]
    pub v: String,
}
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedDbRowCount {
    pub c: i32,
    pub t: i32,
    pub n: i32,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SavedDbOverlays {
    #[serde(default)]
    pub row_counts: Vec<SavedDbRowCount>,
    #[serde(default)]
    pub nums: Vec<SavedDbNumCell>,
    #[serde(default)]
    pub texts: Vec<SavedDbTextCell>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct SaveLossManifest {
    #[serde(default)]
    pub categories: Vec<String>,
    #[serde(default)]
    pub details: Vec<String>,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct SaveState {
    pub schema: String,
    pub schema_version: i32,
    #[serde(default)]
    pub saved_at: String,
    #[serde(default)]
    pub play_frames: i64,
    #[serde(default)]
    pub map_id: i32,
    #[serde(default)]
    pub map_file: String,
    #[serde(default)]
    pub leader_x: i32,
    #[serde(default)]
    pub leader_y: i32,
    #[serde(default = "default_facing")]
    pub facing: i32,
    #[serde(default)]
    pub vars: Vec<i32>,
    #[serde(default)]
    pub str_vars: Vec<String>,
    #[serde(default)]
    pub sys_vars: Vec<i32>,
    #[serde(default)]
    pub sys_str_vars: Vec<String>,
    #[serde(default)]
    pub self_vars: Vec<EventSelfVars>,
    #[serde(default)]
    pub common_self: Vec<EventSelfVars>,
    #[serde(default)]
    pub rng_state: u32,
    #[serde(default)]
    pub rng_event_state: u32,
    #[serde(default)]
    pub rng_event_seed: u32,
    #[serde(default)]
    pub rng_draws: u64,
    #[serde(default)]
    pub map_events: Vec<SavedMapEvent>,
    #[serde(default)]
    pub instances: Vec<SavedInstance>,
    #[serde(default)]
    pub pictures: Vec<SavedPicture>,
    #[serde(default)]
    pub audio: Vec<SavedAudio>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dialogue: Option<SavedDialogue>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub db_overlays: Option<SavedDbOverlays>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub part1_bitmap_words: Option<Vec<u32>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub part2_trailer_base64: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source_format: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source_version: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub opaque_payload_base64: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub loss_manifest: Option<SaveLossManifest>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub input_state: Option<SavedInputState>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pending_auto_events: Option<Vec<i32>>,
}

impl Default for SaveState {
    fn default() -> Self {
        Self {
            schema: Self::SCHEMA.to_owned(),
            schema_version: Self::VERSION,
            saved_at: String::new(),
            play_frames: 0,
            map_id: 0,
            map_file: String::new(),
            leader_x: 0,
            leader_y: 0,
            facing: 2,
            vars: Vec::new(),
            str_vars: Vec::new(),
            sys_vars: Vec::new(),
            sys_str_vars: Vec::new(),
            self_vars: Vec::new(),
            common_self: Vec::new(),
            rng_state: 0,
            rng_event_state: 0,
            rng_event_seed: 0,
            rng_draws: 0,
            map_events: Vec::new(),
            instances: Vec::new(),
            pictures: Vec::new(),
            audio: Vec::new(),
            dialogue: None,
            db_overlays: None,
            part1_bitmap_words: None,
            part2_trailer_base64: None,
            source_format: None,
            source_version: None,
            opaque_payload_base64: None,
            loss_manifest: None,
            input_state: None,
            pending_auto_events: None,
        }
    }
}

impl SaveState {
    pub const SCHEMA: &'static str = "lwsmf.save";
    pub const VERSION: i32 = 3;
}
fn default_kind() -> String {
    "ce".to_owned()
}
fn minus_one() -> i32 {
    -1
}
fn default_facing() -> i32 {
    2
}
fn default_tempo() -> i32 {
    100
}
fn default_allow_cancel() -> bool {
    true
}
