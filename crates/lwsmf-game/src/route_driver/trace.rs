//! Attribute writes to the previous instruction and its own coroutine, even
//! when the next step belongs to a different event. Never diff two self banks.
use crate::{session_host::SessionHost, Error, Result};
use lwsmf_vm::{EventVm, Instance, SelfVars, Variables};
use serde::Serialize;
use serde_json::Value;
use std::{cell::RefCell, collections::BTreeMap, io::Write, rc::Rc};

const TRACE_LIMIT: usize = 512 * 1024 * 1024;

#[derive(Serialize)]
struct Step<'a> {
    step: usize,
    frame: u64,
    map_id: i32,
    event_id: i32,
    pc: usize,
    op: i32,
    vars: BTreeMap<usize, i32>,
    str_vars: BTreeMap<usize, &'a str>,
    effects: &'a [Value],
}

struct Pending {
    frame: u64,
    map_id: i32,
    event_id: i32,
    pc: usize,
    op: i32,
    id: i32,
    bank: SelfVars,
}
#[derive(Default)]
pub(super) struct Trace {
    bytes: Vec<u8>,
    count: usize,
    previous: Option<Pending>,
    nums: Vec<i32>,
    sys: Vec<i32>,
    strings: Vec<String>,
    sys_strings: Vec<String>,
}

fn address(index: usize, base: usize) -> usize {
    base + (index / 100) * 100_000 + index % 100
}
fn numbers(changes: &mut BTreeMap<usize, i32>, before: &[i32], after: &[i32], base: usize) {
    if before == after {
        return;
    }
    for index in 0..before.len().max(after.len()) {
        let value = after.get(index).copied().unwrap_or_default();
        if before.get(index).copied().unwrap_or_default() != value {
            changes.insert(base + index, value);
        }
    }
}
fn strings<'a>(
    changes: &mut BTreeMap<usize, &'a str>,
    before: &[String],
    after: &'a [String],
    base: usize,
) {
    for index in 0..before.len().max(after.len()) {
        let value = after.get(index).map_or("", String::as_str);
        if before.get(index).map_or("", String::as_str) != value {
            changes.insert(base + index, value);
        }
    }
}

impl Trace {
    pub fn attach(vm: &mut EventVm, route: &str) -> Rc<RefCell<Self>> {
        let mut trace = Self::default();
        write!(
            trace.bytes,
            "{{\"schema\":\"wolf.route\",\"schema_version\":1,\"route\":\"{route}\",\"steps\":["
        )
        .unwrap();
        let trace = Rc::new(RefCell::new(trace));
        let recorder = trace.clone();
        vm.host_downcast_mut::<SessionHost>().unwrap().effects = Some(RefCell::default());
        vm.step_hook = Some(Box::new(move |vm, inst, pc| {
            recorder.borrow_mut().begin(vm, inst, pc)
        }));
        trace
    }
    fn capture(&mut self, vars: &Variables) {
        vars.nums().clone_into(&mut self.nums);
        vars.sys_nums().clone_into(&mut self.sys);
        vars.strings().clone_into(&mut self.strings);
        vars.sys_strings().clone_into(&mut self.sys_strings);
    }
    fn begin(&mut self, vm: &EventVm, inst: &Instance, pc: usize) {
        self.finish(vm);
        self.capture(&vm.vars);
        self.previous = Some(Pending {
            frame: vm.frame,
            map_id: vm
                .host_downcast_ref::<SessionHost>()
                .unwrap()
                .world
                .map_id(),
            event_id: inst.event_id,
            pc,
            op: inst.program.slots[pc].opcode,
            id: inst.id,
            bank: inst.self_vars.clone(),
        });
    }
    fn finish(&mut self, vm: &EventVm) {
        let Some(before) = self.previous.take() else {
            return;
        };
        let mut effects = vm
            .host_downcast_ref::<SessionHost>()
            .unwrap()
            .effects
            .as_ref()
            .unwrap()
            .borrow_mut();
        if self.bytes.len() >= TRACE_LIMIT {
            effects.clear();
            return;
        }
        let mut vars = BTreeMap::new();
        let mut str_vars = BTreeMap::new();
        numbers(&mut vars, &self.nums, vm.vars.nums(), 0);
        numbers(&mut vars, &self.sys, vm.vars.sys_nums(), 9_000_000);
        strings(&mut str_vars, &self.strings, vm.vars.strings(), 3_000_000);
        strings(
            &mut str_vars,
            &self.sys_strings,
            vm.vars.sys_strings(),
            4_000_000,
        );
        if let Some(inst) = vm.find_instance(before.id) {
            let bank = &inst.self_vars;
            if !std::ptr::eq(bank.nums(), before.bank.nums()) {
                for (index, (&new, &old)) in bank.nums().iter().zip(before.bank.nums()).enumerate()
                {
                    if new != old {
                        vars.insert(address(index, 1_000_000), new);
                    }
                }
            }
            if !std::ptr::eq(bank.strings(), before.bank.strings()) {
                for (index, (new, old)) in
                    bank.strings().iter().zip(before.bank.strings()).enumerate()
                {
                    if new != old {
                        str_vars.insert(address(index, 2_000_000), new);
                    }
                }
            }
        }
        if self.count > 0 {
            self.bytes.push(b',');
        }
        self.count += 1;
        let step = Step {
            step: self.count,
            frame: before.frame,
            map_id: before.map_id,
            event_id: before.event_id,
            pc: before.pc,
            op: before.op,
            vars,
            str_vars,
            effects: &effects,
        };
        serde_json::to_writer(&mut self.bytes, &step).unwrap();
        effects.clear();
    }
    pub fn end_frame(&mut self, vm: &EventVm, full: bool) -> Result<()> {
        if full {
            self.finish(vm);
        }
        if self.bytes.len() >= TRACE_LIMIT {
            return Err(Error::Invalid("trace size limit"));
        }
        Ok(())
    }
    pub fn close(&mut self, vm: &mut EventVm) -> Result<(usize, Vec<u8>)> {
        self.finish(vm);
        vm.step_hook = None;
        vm.host_downcast_mut::<SessionHost>().unwrap().effects = None;
        if self.bytes.len() >= TRACE_LIMIT {
            return Err(Error::Invalid("trace size limit"));
        }
        write!(
            self.bytes,
            "],\"frames\":{},\"total_steps\":{}}}",
            vm.frame, self.count
        )
        .unwrap();
        Ok((self.count, std::mem::take(&mut self.bytes)))
    }
}
