mod magic_vars;
mod opcodes_control;
mod opcodes_data;
mod opcodes_media;
mod rng_text;
mod vm_lifecycle;

use lwsmf_vm::*;
use std::{cell::RefCell, rc::Rc, sync::Arc};

const VAR: i32 = Magic::VAR_BASE;
const STR: i32 = Magic::STR_BASE;
const SELF: i32 = 1_600_000;
const SYS: i32 = Magic::SYS_BASE;

fn slot(opcode: i32, params: &[i32], strings: &[&str]) -> Slot {
    Slot {
        opcode,
        params: params.to_vec(),
        strings: strings.iter().copied().map(Arc::from).collect(),
        branch_depth: 0,
        move_route: None,
    }
}
fn op(opcode: i32, params: &[i32]) -> Slot {
    slot(opcode, params, &[])
}
fn set(target: i32, value: i32) -> Slot {
    op(121, &[target, value, 0, 4])
}
fn add(target: i32, value: i32) -> Slot {
    op(121, &[target, value, 0, 0x100])
}
fn program(id: i32, slots: Vec<Slot>) -> Program {
    Program {
        id,
        title: format!("event{id}").into(),
        condition: RunCondition {
            trigger: 0,
            variable: 0,
            operator: 0,
            value: 0,
        },
        return_value_id: u32::MAX,
        self_base: 600,
        slots,
    }
}
fn instance() -> Instance {
    Instance::new(
        1,
        Arc::new(CompiledProgram::new(Arc::new(program(1, vec![])))),
    )
}
fn start(host: impl Host + 'static, slots: Vec<Slot>) -> EventVm {
    let mut vm = EventVm::new(host);
    vm.rng = WolfRng::default();
    vm.register_program(program(1, slots));
    assert_eq!(vm.create_instance(1), Some(1));
    vm
}
fn run(slots: Vec<Slot>) -> EventVm {
    let mut vm = start(NullHost, slots);
    vm.step_frame().unwrap();
    assert_eq!(vm.fault_reason, None);
    vm
}

#[derive(Default, Clone)]
struct Recorder(Rc<RefCell<Vec<String>>>);
impl Recorder {
    fn record(&self, message: impl Into<String>) {
        self.0.borrow_mut().push(message.into());
    }
    fn take(&self) -> Vec<String> {
        self.0.take()
    }
}
impl Host for Recorder {
    fn event_entered(&mut self, event: i32, root: bool) {
        self.record(format!("enter {event} {root}"));
    }
    fn common_event_call(&mut self, target: i32, args: &[i32], strings: &[String]) {
        self.record(format!("call {target} {args:?} {strings:?}"));
    }
    fn reserve(&mut self, target: i32, args: &[i32], strings: &[String]) {
        self.record(format!("reserve {target} {args:?} {strings:?}"));
    }
    fn log(&mut self, text: &str) {
        self.record(text);
    }
    fn wait(&mut self, frames: u32) {
        self.record(format!("wait {frames}"));
    }
    fn show_message(&mut self, text: &str, face: Option<i32>, keep_open: bool) {
        self.record(format!("message {text} {face:?} {keep_open}"));
    }
    fn close_message(&mut self) {
        self.record("close");
    }
    fn show_choices(&mut self, options: &[String], allow: bool) {
        self.record(format!("choices {options:?} {allow}"));
    }
    fn choice_made(&mut self) -> Option<ChoiceReply> {
        Some(ChoiceReply::Cancel)
    }
    fn db_text(&mut self, kind: i32, db_type: i32, row: i32, column: i32) -> String {
        self.record(format!("{kind}:{db_type}:{row}:{column}"));
        (1000 * kind + 100 * db_type + 10 * row + column).to_string()
    }
    fn file_exists(&mut self, path: &str) -> bool {
        path == "note"
    }
    fn read_text_file(&mut self, path: &str) -> Option<String> {
        (path == "note").then(|| "line".into())
    }
    fn key_code_auto(&mut self, mask: u32, auto: u32) -> i32 {
        KeyCodes::evaluate_poll(mask, 0, auto, 0, 0, 0, 0).0
    }
    fn party(&mut self, args: &[i32]) {
        self.record(format!("party {args:?}"));
    }
    fn scroll(&mut self, args: &[i32]) {
        self.record(format!("scroll {args:?}"));
    }
    fn change_color(&mut self, color: i32, frames: i32) {
        self.record(format!("color {color} {frames}"));
    }
    fn effect(&mut self, kind: i32, duration: i32, args: &[i32]) {
        self.record(format!("effect {kind} {duration} {args:?}"));
    }
    fn pro_feature(&mut self, kind: i32, ms: i32, path: &str) {
        self.record(format!("pro {kind} {ms} {path}"));
    }
    fn teleport(&mut self, target: i32, map: i32, pos_x: i32, pos_y: i32, options: i32) {
        self.record(format!("teleport {target} {map} {pos_x} {pos_y} {options}"));
    }
    fn move_route(&mut self, target: i32, route: &MoveRouteData) {
        self.record(format!(
            "route {target} {} {:?}",
            route.options,
            program::flattened(&route.commands[0])
        ));
    }
    fn transition(&mut self, kind: i32, flags: i32) {
        self.record(format!("transition {kind} {flags}"));
    }
    fn return_to_title(&mut self) {
        self.record("title");
    }
    fn end_game(&mut self) {
        self.record("end");
    }
    fn clear_debug(&mut self) {
        self.record("clear");
    }
}
