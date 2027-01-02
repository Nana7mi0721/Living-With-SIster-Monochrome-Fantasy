use crate::{
    auto_events::AutoEvents, battle_wiring::BattleWiring, map_runtime::MapRuntime,
    picture_state::PictureState, GameDatabase,
};
use lwsmf_vm::{
    ChoiceReply, DbOp, DbValue, Host, KeyCodes, MoveRoute, PictureAction, PictureCmd, SaveOp,
    SaveView, SoundAction, SoundChannel, SoundCmd,
};
use serde_json::{json, Value};
use std::{cell::RefCell, collections::VecDeque};

mod saves;
pub use saves::Snapshot;

#[derive(Clone, Default)]
pub struct Dialogue {
    pub message: Option<String>,
    pub choices: Vec<String>,
    pub allow_cancel: bool,
    dismissed: bool,
    reply: Option<ChoiceReply>,
}
impl Dialogue {
    pub fn cancel(&mut self) -> bool {
        if !self.choices.is_empty() {
            if !self.allow_cancel {
                return false;
            }
            self.reply = Some(ChoiceReply::Cancel);
            self.choices.clear();
        } else if self.message.is_none() {
            return false;
        }
        self.dismiss();
        true
    }

    pub fn pick(&mut self, index: i32) -> bool {
        if index as usize >= self.choices.len() {
            return false;
        }
        self.reply = Some(ChoiceReply::Select(index));
        self.choices.clear();
        self.dismiss();
        true
    }
    pub fn dismiss(&mut self) {
        self.message = None;
        self.dismissed = true;
    }
}

#[derive(Clone, Default)]
struct Button {
    held: bool,
    edge: bool,
    seen: bool,
    ttl: u8,
}
impl Button {
    fn update(&mut self, down: bool) {
        if down && !self.held {
            self.edge = true;
            self.seen = false;
            self.ttl = 2;
        } else if down && self.edge && !self.seen && self.ttl > 0 {
            self.ttl -= 1;
        } else {
            self.edge = false;
        }
        self.held = down;
    }
    fn poll(&mut self) -> i32 {
        self.seen = true;
        if self.edge {
            2
        } else {
            self.held as i32
        }
    }
}

#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub enum Phase {
    #[default]
    Boot,
    Title,
    NewGame,
    Bedroom,
}

#[derive(Clone)]
pub struct World {
    pub phase: Phase,
    pub leader: (i32, i32),
    pub facing: i32,
    pub map: Option<MapRuntime>,
    pub database: GameDatabase,
    pub pictures: PictureState,
    pub audio: [Option<SoundCmd>; 3],
    pub dialogue: Dialogue,
    pub auto_events: AutoEvents,
    pub battle: BattleWiring,
    pub(crate) reserved: VecDeque<(i32, Vec<i32>, Vec<String>)>,
    pub(crate) refresh: std::rc::Rc<std::cell::Cell<bool>>,
}
impl World {
    pub fn new(database: GameDatabase) -> Self {
        Self {
            phase: Phase::Boot,
            leader: (0, 0),
            facing: 2,
            map: None,
            database,
            pictures: PictureState::default(),
            audio: Default::default(),
            dialogue: Dialogue::default(),
            auto_events: AutoEvents::default(),
            battle: BattleWiring::default(),
            reserved: VecDeque::new(),
            refresh: Default::default(),
        }
    }
    pub fn map_id(&self) -> i32 {
        self.map.as_ref().map_or(-1, |map| map.map.id)
    }
}

pub struct SessionHost {
    pub world: World,
    pub pointer: (i32, i32),
    pub key_down: bool,
    buttons: [Button; 3],
    pub(crate) teleports: Vec<(i32, i32, i32, i32)>,
    pub(crate) moves: Vec<(i32, MoveRoute)>,
    saves: saves::Store,
    pub(crate) effects: Option<RefCell<Vec<Value>>>,
}
impl SessionHost {
    pub fn new(database: GameDatabase) -> Self {
        Self {
            world: World::new(database),
            pointer: (-1, -1),
            key_down: true,
            buttons: Default::default(),
            teleports: Vec::new(),
            moves: Vec::new(),
            saves: Default::default(),
            effects: None,
        }
    }
    pub fn begin_input(&mut self, pointer: (i32, i32), buttons: [bool; 3], key_down: bool) {
        self.pointer = pointer;
        self.key_down = key_down;
        for (button, down) in self.buttons.iter_mut().zip(buttons) {
            button.update(down);
        }
    }
    fn record(&self, effect: impl FnOnce() -> Value) {
        if let Some(effects) = &self.effects {
            effects.borrow_mut().push(effect());
        }
    }
    pub fn query_picture(&self, number: i32, field: i32) -> Option<i32> {
        self.world.pictures.query(number, field, self.pointer)
    }
}

impl Host for SessionHost {
    fn show_message(&mut self, text: &str, _face: Option<i32>, keep: bool) {
        self.world.refresh.set(false);
        self.world.dialogue.message = Some(text.into());
        self.world.dialogue.dismissed = keep;
    }
    fn message_dismissed(&mut self) -> bool {
        self.world.dialogue.dismissed
    }
    fn close_message(&mut self) {
        self.world.dialogue.dismiss();
    }
    fn show_choices(&mut self, options: &[String], allow_cancel: bool) {
        self.world.refresh.set(false);
        self.record(|| json!({"kind":"choice","options":options,"selected":0}));
        let dialogue = &mut self.world.dialogue;
        dialogue.choices = options.to_vec();
        dialogue.reply = None;
        dialogue.allow_cancel = allow_cancel;
    }
    fn choice_made(&mut self) -> Option<ChoiceReply> {
        self.world.dialogue.reply.take()
    }
    fn common_event_call(&mut self, target: i32, args: &[i32], _strings: &[String]) {
        self.record(|| json!({"kind":"call","target_event_id":target,"args":args}));
    }
    fn picture(&mut self, cmd: PictureCmd) {
        self.record(|| {
            let action=match cmd.action {PictureAction::Draw=>"draw",PictureAction::Move=>"move",PictureAction::Erase=>"erase",PictureAction::DelayReset=>"hide",PictureAction::Set=>"set"};
            json!({"kind":"picture","action":action,"slot":cmd.number,"file":cmd.file,"args":cmd.args})
        });
        self.world.pictures.apply(cmd);
    }
    fn picture_state(&mut self, number: i32, field: i32) -> Option<i32> {
        self.query_picture(number, field)
    }
    fn sound(&mut self, cmd: SoundCmd) {
        let (index, channel) = match cmd.channel {
            SoundChannel::Bgm => (0, "bgm"),
            SoundChannel::Bgs => (1, "bgs"),
            SoundChannel::Se => (2, "se"),
        };
        let play = cmd.action == SoundAction::Play;
        self.record(||json!({"kind":"sound","action":if play {"play"} else {"stop"},"type":channel,"file":cmd.file,"vol":cmd.volume,"frames":cmd.frames}));
        self.world.audio[index] = play.then_some(cmd);
    }
    fn database(&mut self, op: DbOp) -> Option<DbValue> {
        self.record(||json!({"kind":"database","type":op.db_type,"data":op.data_id,"item":op.item_id,"value":match op.source { Some(DbValue::Num(value))=>value,_=>0 }}));
        self.world.database.execute(&op)
    }
    fn db_text(&mut self, kind: i32, ty: i32, row: i32, column: i32) -> String {
        self.world.database.db_text(kind, ty, row, column)
    }
    fn teleport(&mut self, target: i32, map: i32, x: i32, y: i32, options: i32) {
        self.record(|| json!({"kind":"teleport","map_id":map,"x":x,"y":y,"direction":options}));
        if self.teleports.len() < 64 {
            self.teleports.push((target, map, x, y));
        }
    }
    fn reserve(&mut self, target: i32, args: &[i32], strings: &[String]) {
        if self.world.reserved.len() < 64 {
            self.world
                .reserved
                .push_back((target, args.to_vec(), strings.to_vec()));
        }
    }
    fn move_route(&mut self, target: i32, route: &MoveRoute) {
        if self.moves.len() < 64 {
            self.moves.push((target, route.clone()));
        }
    }
    fn effect(&mut self, kind: i32, duration: i32, args: &[i32]) {
        self.record(|| json!({"kind":"effect","type":kind,"duration":duration,"args":args}));
    }
    fn save_load_with_state(&mut self, op: &mut SaveOp, view: SaveView<'_>) -> Option<i32> {
        self.saves.execute(op, view, &self.world)
    }
    fn key_code(&mut self, _mask: u32) -> i32 {
        if self.key_down {
            KeyCodes::CODE_OK
        } else {
            KeyCodes::CODE_NONE
        }
    }
    fn character_state(&mut self, target: i32, field: i32) -> Option<i32> {
        let ((x, y), direction, id) = if target == -2 {
            (self.world.leader, self.world.facing, -1)
        } else {
            if target < 0 {
                return None;
            }
            let event = self.world.map.as_ref()?.find(target)?;
            ((event.x, event.y), event.direction, event.id)
        };
        Some(match field {
            0 => x,
            1 => y,
            2 => x.wrapping_mul(2),
            3 => y.wrapping_mul(2),
            4 => 0,
            5 => direction,
            6 | 8 => x.wrapping_mul(16).wrapping_add(8),
            7 | 9 => y.wrapping_add(1).wrapping_mul(16),
            10 => id,
            _ => return None,
        })
    }
    fn engine_state(&mut self, field: i32) -> Option<i32> {
        match field {
            0 | 10..=12 => Some(0),
            1 => Some(-1),
            7..=9 => Some(self.buttons[(field - 7) as usize].poll()),
            20 => Some(self.pointer.0),
            21 => Some(self.pointer.1),
            _ => None,
        }
    }
}
