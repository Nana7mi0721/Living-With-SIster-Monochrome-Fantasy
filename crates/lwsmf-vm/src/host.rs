//! Only the host performs I/O. Save requests expose the synchronous capture
//! point without allowing callbacks to mutate the running instance list.

pub use crate::program::MoveRoute as MoveRouteData;
use crate::{Instance, SelfVars, Variables, WolfRng};
use std::collections::HashMap;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PictureAction {
    Draw,
    Move,
    Erase,
    DelayReset,
    Set,
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PictureCmd {
    pub number: i32,
    pub kind: u8,
    pub action: PictureAction,
    pub file: String,
    pub text: String,
    pub args: Vec<i32>,
    pub anchor: u8,
    pub animate: Vec<i32>,
    pub scale_mode: u8,
    pub blend_mode: u8,
    pub keep_shift: bool,
    pub relative: bool,
    pub has_span: bool,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SoundChannel {
    Bgm,
    Bgs,
    Se,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SoundAction {
    Play,
    Stop,
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SoundCmd {
    pub channel: SoundChannel,
    pub action: SoundAction,
    pub file: String,
    pub volume: i32,
    pub frames: i32,
    pub loop_point: i32,
    pub tempo: i32,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ChoiceReply {
    Select(i32),
    Cancel,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DbContainer {
    CData,
    Sys,
    Data,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DbDirection {
    Write,
    Read,
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum DbValue {
    Num(i32),
    Str(String),
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DbOp {
    pub container: DbContainer,
    pub direction: DbDirection,
    pub op: u8,
    pub db_type: i32,
    pub data_id: i32,
    pub item_id: i32,
    pub flags: i32,
    pub destination: Option<i32>,
    pub source: Option<DbValue>,
    pub type_label: Option<String>,
    pub field_label: Option<String>,
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SaveTarget {
    Slot(i32),
    Path(String),
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SaveOp {
    pub opcode: u8,
    pub mode: i32,
    pub file: SaveTarget,
    pub destination: i32,
    pub address: i32,
    pub value: i32,
    pub string_value: Option<String>,
    pub is_string: bool,
    pub flag: i32,
    pub owner: i32,
    pub owner_is_common: bool,
    pub loaded_string: Option<String>,
}
pub struct SaveView<'vm> {
    pub vars: &'vm Variables,
    pub rng: &'vm WolfRng,
    pub frame: u64,
    pub instances: &'vm [Instance],
    pub common_self: &'vm HashMap<i32, SelfVars>,
    pub basic_move_deny: u32,
    pub basic_all_deny: u32,
    pub device_deny: bool,
    pub auto_keys: u32,
    pub auto_keys_ttl: i32,
}

pub trait Host: std::any::Any {
    fn wait(&mut self, _frames: u32) {}
    fn show_message(&mut self, _text: &str, _face: Option<i32>, _keep_open: bool) {}
    fn message_dismissed(&mut self) -> bool {
        true
    }
    fn close_message(&mut self) {}
    fn show_choices(&mut self, _options: &[String], _allow_cancel: bool) {}
    fn choice_made(&mut self) -> Option<ChoiceReply> {
        Some(ChoiceReply::Select(0))
    }
    fn common_event_call(&mut self, _target: i32, _args: &[i32], _strings: &[String]) {}
    fn picture(&mut self, _cmd: PictureCmd) {}
    fn sound(&mut self, _cmd: SoundCmd) {}
    fn database(&mut self, _op: DbOp) -> Option<DbValue> {
        None
    }
    fn db_text(&mut self, _kind: i32, _db_type: i32, _row: i32, _column: i32) -> String {
        String::new()
    }
    fn teleport(&mut self, _target: i32, _map: i32, _x: i32, _y: i32, _options: i32) {}
    fn transition(&mut self, _kind: i32, _flags: i32) {}
    fn save_load(&mut self, _op: &mut SaveOp) -> Option<i32> {
        None
    }
    fn save_load_with_state(&mut self, op: &mut SaveOp, _view: SaveView<'_>) -> Option<i32> {
        self.save_load(op)
    }
    fn picture_state(&mut self, _number: i32, _field: i32) -> Option<i32> {
        None
    }
    fn character_state(&mut self, _target: i32, _field: i32) -> Option<i32> {
        None
    }
    fn engine_state(&mut self, _field: i32) -> Option<i32> {
        None
    }
    fn key_code(&mut self, _mask: u32) -> i32 {
        0
    }
    fn key_code_auto(&mut self, mask: u32, _auto_keys: u32) -> i32 {
        self.key_code(mask)
    }
    fn effect(&mut self, _kind: i32, _duration: i32, _args: &[i32]) {}
    fn reserve(&mut self, _target: i32, _args: &[i32], _strings: &[String]) {}
    fn move_route(&mut self, _target: i32, _route: &MoveRouteData) {}
    fn party(&mut self, _args: &[i32]) {}
    fn scroll(&mut self, _args: &[i32]) {}
    fn change_color(&mut self, _color: i32, _frames: i32) {}
    fn clear_debug(&mut self) {}
    fn return_to_title(&mut self) {}
    fn end_game(&mut self) {}
    fn pro_feature(&mut self, _kind: i32, _milliseconds: i32, _path: &str) {}
    fn event_entered(&mut self, _event_id: i32, _is_root: bool) {}
    fn file_exists(&mut self, _path: &str) -> bool {
        false
    }
    fn read_text_file(&mut self, _path: &str) -> Option<String> {
        None
    }
    fn log(&mut self, _message: &str) {}
}

#[derive(Default)]
pub struct NullHost;
impl Host for NullHost {}
