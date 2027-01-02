//! Instruction budgets are shared across resume passes. A step observes the
//! original PC before dispatch; children appended during a pass may run in it.

use crate::{
    ChoiceReply, CompiledProgram, CoreRuntimeConfig, Host, Instance, Magic, NullHost, Program,
    SelfBankPolicy, SelfVars, TextExpander, Variables, WaitState, WolfRng,
};
use std::{
    any::Any,
    collections::{HashMap, HashSet},
    sync::Arc,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Signal {
    None,
    Continue,
    Blocked,
    Finished,
    Call,
    ReturnToTitle,
    EndGame,
}

#[derive(Debug, thiserror::Error, PartialEq, Eq)]
pub enum VmError {
    #[error("{0}")]
    Fault(String),
    #[error("invalid or duplicate instance id {0}")]
    InvalidInstance(i32),
    #[error("instance limit reached")]
    InstanceLimit,
}

pub type StepHook = Box<dyn FnMut(&EventVm, &Instance, usize)>;
pub type ParallelGate = Box<dyn Fn(&Instance) -> bool>;
pub type CallFilter = Box<dyn Fn(&Instance, i32) -> bool>;
pub type FinishHook = Box<dyn FnMut(&mut EventVm, &Instance)>;

#[derive(Default)]
pub(crate) struct Transition {
    pub kind: i32,
    pub flags: i32,
    pub prepared: bool,
    pub phase: i32,
}

pub struct EventVm {
    pub vars: Variables,
    pub rng: WolfRng,
    pub host: Box<dyn Host>,
    pub(crate) instances: Vec<Instance>,
    programs: HashMap<i32, Arc<CompiledProgram>>,
    titles: HashMap<Arc<str>, i32>,
    pub(crate) common_self: HashMap<i32, SelfVars>,
    pub frame: u64,
    pub strict_mode: bool,
    pub lenient_unknown_opcode: bool,
    pub unhandled_opcode_count: u64,
    pub rejected_spawn_count: u64,
    pub fault_reason: Option<String>,
    pub block_on_key_wait: bool,
    pub relative_common_calls: bool,
    pub resume_on_child_return: bool,
    pub step_hook: Option<StepHook>,
    pub can_step_parallel_instance: Option<ParallelGate>,
    pub should_skip_call: Option<CallFilter>,
    pub on_instance_finished: Option<FinishHook>,
    pub end_game_requested: bool,
    pub return_to_title_requested: bool,
    pub(crate) transition: Transition,
    pub(crate) unknown_sounds: HashSet<(i32, usize, i32)>,
    pub(crate) auto_keys: u32,
    pub(crate) auto_keys_ttl: i32,
    pub(crate) delivered: HashSet<i32>,
    pub(crate) basic_move_deny: u32,
    pub(crate) basic_all_deny: u32,
    pub(crate) device_deny: bool,
    next_id: i32,
    entered: HashSet<i32>,
    run_cursor: usize,
}

impl Default for EventVm {
    fn default() -> Self {
        Self::new(NullHost)
    }
}

impl EventVm {
    pub const MAX_INSTANCES: usize = 4096;
    pub const MAX_CALL_DEPTH: usize = 64;
    pub const FRAME_BUDGET: usize = 200_000;
    pub const PER_INSTANCE_FRAME_BUDGET: usize = 50_000;
    pub const MAX_STRING_CHARS: usize = crate::MAX_STRING_CHARS;

    pub fn new(host: impl Host + 'static) -> Self {
        Self {
            vars: Variables::default(),
            rng: WolfRng::from_environment(),
            host: Box::new(host),
            instances: Vec::new(),
            programs: HashMap::new(),
            titles: HashMap::new(),
            common_self: HashMap::new(),
            frame: 0,
            strict_mode: false,
            lenient_unknown_opcode: false,
            unhandled_opcode_count: 0,
            rejected_spawn_count: 0,
            fault_reason: None,
            block_on_key_wait: false,
            relative_common_calls: false,
            resume_on_child_return: false,
            step_hook: None,
            can_step_parallel_instance: None,
            should_skip_call: None,
            on_instance_finished: None,
            end_game_requested: false,
            return_to_title_requested: false,
            transition: Transition::default(),
            unknown_sounds: HashSet::new(),
            auto_keys: 0,
            auto_keys_ttl: 0,
            delivered: HashSet::new(),
            basic_move_deny: 0,
            basic_all_deny: 0,
            device_deny: false,
            next_id: 1,
            entered: HashSet::new(),
            run_cursor: 0,
        }
    }
    pub fn host_downcast_ref<T: 'static>(&self) -> Option<&T> {
        let host: &dyn Any = self.host.as_ref();
        host.downcast_ref()
    }

    pub fn host_downcast_mut<T: 'static>(&mut self) -> Option<&mut T> {
        let host: &mut dyn Any = self.host.as_mut();
        host.downcast_mut()
    }

    pub fn swap_host(&mut self, host: Box<dyn Host>) -> Box<dyn Host> {
        std::mem::replace(&mut self.host, host)
    }

    pub fn set_legacy_oracle_compat_mode(&mut self, legacy: bool) {
        self.block_on_key_wait = !legacy;
        self.relative_common_calls = !legacy;
        self.resume_on_child_return = !legacy;
    }
    pub fn transition_phase(&self) -> i32 {
        self.transition.phase
    }
    pub fn transition_prepared(&self) -> bool {
        self.transition.prepared
    }
    pub fn entered_instance_count(&self) -> usize {
        self.entered.len()
    }
    pub fn state_version(&self) -> u64 {
        self.vars.state_version()
    }
    pub fn invalidate_auto_events(&mut self) {
        self.vars.invalidate();
    }
    pub fn total_string_chars(&self) -> usize {
        Variables::MAX_TOTAL_STRING_CHARS - self.vars.remaining_string_chars()
    }
    pub fn faulted(&self) -> bool {
        self.fault_reason.is_some()
    }
    pub fn reset_diagnostics(&mut self) {
        self.fault_reason = None;
        self.unhandled_opcode_count = 0;
        self.rejected_spawn_count = 0;
    }
    pub fn register_program(&mut self, program: impl Into<Arc<Program>>) {
        self.register_compiled(Arc::new(CompiledProgram::new(program.into())));
    }
    pub fn register_compiled(&mut self, program: Arc<CompiledProgram>) {
        if !program.title.is_empty() {
            self.titles
                .entry(program.title.clone())
                .or_insert(program.id);
        }
        self.programs.insert(program.id, program);
        self.vars.invalidate();
    }
    pub fn get_program(&self, id: i32) -> Option<&Arc<CompiledProgram>> {
        self.programs.get(&id)
    }
    pub fn get_program_by_title(&self, title: &str) -> Option<&Arc<CompiledProgram>> {
        self.programs.get(self.titles.get(title)?)
    }
    pub fn programs(&self) -> &HashMap<i32, Arc<CompiledProgram>> {
        &self.programs
    }
    pub fn instances(&self) -> &[Instance] {
        &self.instances
    }
    pub fn common_self(&self) -> &HashMap<i32, SelfVars> {
        &self.common_self
    }
    pub fn set_common_self(&mut self, id: i32, mut bank: SelfVars) {
        self.common_self.remove(&id);
        bank.attach(&self.vars);
        self.common_self.insert(id, bank);
    }
    pub fn remove_common_self(&mut self, id: i32) -> bool {
        self.common_self.remove(&id).is_some()
    }
    pub fn clear_common_self(&mut self) {
        self.common_self.clear();
    }
    pub fn find_instance(&self, id: i32) -> Option<&Instance> {
        self.instances.iter().find(|inst| inst.id == id)
    }
    pub fn find_instance_mut(&mut self, id: i32) -> Option<&mut Instance> {
        self.instances.iter_mut().find(|inst| inst.id == id)
    }
    pub fn has_event(&self, event_id: i32) -> bool {
        self.instances.iter().any(|inst| inst.event_id == event_id)
    }
    pub fn has_common_event(&self, event_id: i32) -> bool {
        self.instances
            .iter()
            .any(|inst| inst.event_id == event_id && inst.is_common_event())
    }
    pub fn has_save_ui_131(&self) -> bool {
        self.has_common_event(131)
    }
    pub fn foreground_busy(&self) -> bool {
        self.foreground_event_id().is_some()
    }
    pub(crate) fn foreground_event_id(&self) -> Option<i32> {
        self.instances
            .iter()
            .rev()
            .find(|inst| !inst.is_parallel && !inst.finished())
            .map(|inst| {
                if inst.is_common_event() {
                    inst.event_id.wrapping_add(500_000)
                } else {
                    inst.event_id
                }
            })
    }
    pub fn call_depth(&self, inst: &Instance) -> usize {
        let mut seen = [0; Self::MAX_CALL_DEPTH + 1];
        let mut depth = 0;
        let mut parent = inst.parent_id;
        while let Some(id) = parent {
            if depth > Self::MAX_CALL_DEPTH || seen[..depth].contains(&id) {
                break;
            }
            let Some(caller) = self.find_instance(id) else {
                break;
            };
            seen[depth] = id;
            depth += 1;
            parent = caller.parent_id;
        }
        depth
    }
    pub fn resolve_call_target(raw: i32, caller_event_id: i32, relative_600: bool) -> Option<i32> {
        let target = match raw {
            500_000..600_000 => raw - 500_000,
            600_000..700_000 if relative_600 => caller_event_id.wrapping_add(raw - 600_100),
            600_000..700_000 => raw - 600_000,
            _ => raw,
        };
        (target >= 0).then_some(target)
    }
    pub fn restore_instance(&mut self, mut inst: Instance) -> Result<(), VmError> {
        if !(1..i32::MAX).contains(&inst.id) || self.find_instance(inst.id).is_some() {
            return Err(VmError::InvalidInstance(inst.id));
        }
        if self.instances.len() >= Self::MAX_INSTANCES {
            return Err(VmError::InstanceLimit);
        }
        self.next_id = self.next_id.max(inst.id + 1);
        inst.self_vars.attach(&self.vars);
        self.instances.push(inst);
        self.vars.invalidate();
        Ok(())
    }
    fn allocate_id(&mut self) -> i32 {
        loop {
            let id = if self.next_id == i32::MAX {
                1
            } else {
                self.next_id
            };
            self.next_id = if id == i32::MAX - 1 { 1 } else { id + 1 };
            if self.find_instance(id).is_none() {
                return id;
            }
        }
    }
    pub fn create_instance(&mut self, event_id: i32) -> Option<i32> {
        self.spawn(event_id, None, None, SelfBankPolicy::PersistentAll)
    }
    pub fn create_fresh_instance(&mut self, event_id: i32) -> Option<i32> {
        self.spawn(event_id, None, None, SelfBankPolicy::Ephemeral)
    }
    pub fn spawn(
        &mut self,
        event_id: i32,
        parent: Option<i32>,
        return_to: Option<i32>,
        policy: SelfBankPolicy,
    ) -> Option<i32> {
        let Some(program) = self.programs.get(&event_id).cloned() else {
            self.rejected_spawn_count += 1;
            self.host
                .log(&format!("unknown common event id {event_id}; call dropped"));
            return None;
        };
        self.spawn_program(program, parent, return_to, policy)
    }
    pub fn spawn_program(
        &mut self,
        program: Arc<CompiledProgram>,
        parent: Option<i32>,
        return_to: Option<i32>,
        policy: SelfBankPolicy,
    ) -> Option<i32> {
        if self.instances.len() >= Self::MAX_INSTANCES {
            self.rejected_spawn_count += 1;
            self.host.log(&format!(
                "instance limit reached; start dropped (event {})",
                program.id
            ));
            return None;
        }
        let id = self.allocate_id();
        let mut inst = Instance::new(id, program);
        inst.parent_id = parent;
        inst.return_to = return_to;
        inst.self_policy = policy;
        inst.self_vars.attach(&self.vars);
        if policy != SelfBankPolicy::Ephemeral && inst.is_common_event() {
            if let Some(saved) = self.common_self.get(&inst.event_id) {
                inst.self_vars.copy_from(saved);
            }
        }
        self.instances.push(inst);
        self.vars.invalidate();
        Some(id)
    }
    pub fn start_event_with_args(
        &mut self,
        event_id: i32,
        args: &[i32],
        strings: &[String],
        parallel: bool,
    ) -> Option<i32> {
        let id = self.create_instance(event_id)?;
        let inst = self.instances.last_mut()?;
        inst.is_parallel = parallel;
        inst.bind_call_args(args, strings);
        Some(id)
    }

    fn release_self(&mut self, index: usize, forced: bool) {
        let inst = &mut self.instances[index];
        inst.self_vars.detach();
        if !inst.is_common_event()
            || inst.self_policy == SelfBankPolicy::Ephemeral
            || (forced && inst.self_policy == SelfBankPolicy::PersistentOnFinishOnly)
        {
            return;
        }
        let event = inst.event_id;
        let id = inst.id;
        let bank = inst.self_vars.clone();
        if CoreRuntimeConfig::from_environment().trace_auto_events {
            for other in &self.instances {
                if other.id != id
                    && other.event_id == event
                    && other.is_common_event()
                    && other.self_policy != SelfBankPolicy::Ephemeral
                {
                    self.host.log(&format!("[EventVm] concurrent CommonSelf write on event {event}: persisting instance {id} while instance {} is still active",other.id));
                    break;
                }
            }
        }
        self.set_common_self(event, bank);
    }
    fn remove_instance(&mut self, index: usize) -> Instance {
        let inst = self.instances.remove(index);
        self.entered.remove(&inst.id);
        self.delivered.remove(&inst.id);
        self.vars.invalidate();
        inst
    }
    pub fn stop_instance(&mut self, id: i32) {
        if self.find_instance(id).is_some() {
            self.stop_set(HashSet::from([id]));
        }
    }
    pub fn stop_common_events(&mut self, event_id: i32) {
        self.stop_set(
            self.instances
                .iter()
                .filter(|inst| inst.event_id == event_id && inst.is_common_event())
                .map(|inst| inst.id)
                .collect(),
        );
    }
    fn stop_set(&mut self, mut doomed: HashSet<i32>) {
        if doomed.is_empty() {
            return;
        }
        let mut children: HashMap<i32, Vec<i32>> = HashMap::new();
        for inst in &self.instances {
            if let Some(parent) = inst.parent_id {
                children.entry(parent).or_default().push(inst.id);
            }
        }
        let mut frontier: Vec<_> = doomed.iter().copied().collect();
        while let Some(parent) = frontier.pop() {
            if let Some(ids) = children.remove(&parent) {
                frontier.extend(ids.into_iter().filter(|id| doomed.insert(*id)));
            }
        }
        for index in 0..self.instances.len() {
            if doomed.contains(&self.instances[index].id) {
                self.release_self(index, true);
            }
        }
        for index in (0..self.instances.len()).rev() {
            if doomed.contains(&self.instances[index].id) {
                self.remove_instance(index);
            }
        }
        for inst in &mut self.instances {
            if matches!(inst.wait,WaitState::Child(id) if doomed.contains(&id)) {
                inst.wait = WaitState::None;
                inst.just_resumed_from_child = true;
            }
        }
    }
    pub fn stop_all(&mut self) {
        self.end_game_requested = false;
        self.return_to_title_requested = false;
        self.clear_instances_state();
    }
    pub(crate) fn clear_instances_state(&mut self) {
        self.transition = Transition::default();
        self.entered.clear();
        self.delivered.clear();
        self.run_cursor = 0;
        self.instances.clear();
        self.vars.invalidate();
    }

    pub fn reap_finished(&mut self) -> usize {
        let mut finished = Vec::new();
        for index in (0..self.instances.len()).rev() {
            let inst = &self.instances[index];
            if !inst.finished() || inst.retain_after_finish {
                continue;
            }
            let parent = inst
                .parent_id
                .and_then(|id| self.instances.iter().position(|item| item.id == id));
            if let (Some(parent), Some(dest)) = (parent, inst.return_to) {
                if inst.program.return_value_id != crate::program::NO_RETURN_VALUE {
                    let value = inst.self_vars.get(
                        Magic::SELF_ARG_BASE.wrapping_add(inst.program.return_value_id as i32),
                    );
                    self.store_num_at(parent, dest, value);
                }
            }
            self.release_self(index, false);
            finished.push(self.remove_instance(index));
        }
        let mut woken = 0;
        for inst in finished {
            if let Some(mut hook) = self.on_instance_finished.take() {
                hook(self, &inst);
                self.on_instance_finished = Some(hook);
            }
            if let Some(parent) = inst.parent_id.and_then(|id| self.find_instance_mut(id)) {
                if parent.wait == WaitState::Child(inst.id) {
                    parent.wait = WaitState::None;
                    parent.just_resumed_from_child = true;
                    woken += 1;
                }
            }
        }
        woken
    }

    pub fn expand(&mut self, text: &str, inst: &Instance) -> String {
        TextExpander::expand(text, inst, &self.vars, Some(self.host.as_mut()))
    }

    fn instance_index(&self, id: i32) -> Result<usize, VmError> {
        self.instances
            .iter()
            .position(|inst| inst.id == id)
            .ok_or(VmError::InvalidInstance(id))
    }

    pub fn expand_for_instance(&mut self, id: i32, text: &str) -> Result<String, VmError> {
        Ok(self.expand_at(self.instance_index(id)?, text))
    }

    pub fn eval_num(&self, id: i32, raw: i32) -> Result<i32, VmError> {
        Ok(self.num(self.instance_index(id)?, raw))
    }

    pub fn eval_str(&self, id: i32, raw: i32) -> Result<String, VmError> {
        Ok(self.string(self.instance_index(id)?, raw))
    }

    pub fn store_num(&mut self, id: i32, raw: i32, value: i32) -> Result<(), VmError> {
        self.store_num_at(self.instance_index(id)?, raw, value);
        Ok(())
    }

    pub fn store_str(&mut self, id: i32, raw: i32, value: &str) -> Result<(), VmError> {
        self.store_str_at(self.instance_index(id)?, raw, value);
        Ok(())
    }

    pub(crate) fn expand_at(&mut self, index: usize, text: &str) -> String {
        TextExpander::expand(
            text,
            &self.instances[index],
            &self.vars,
            Some(self.host.as_mut()),
        )
    }
    pub(crate) fn num(&self, index: usize, raw: i32) -> i32 {
        self.vars.eval_num(raw, &self.instances[index].self_vars)
    }
    pub(crate) fn string(&self, index: usize, raw: i32) -> String {
        self.vars.eval_str(raw, &self.instances[index].self_vars)
    }
    pub(crate) fn store_num_at(&mut self, index: usize, raw: i32, value: i32) {
        self.vars
            .store_num(raw, &mut self.instances[index].self_vars, value);
    }
    pub(crate) fn store_str_at(&mut self, index: usize, raw: i32, value: &str) {
        self.vars
            .store_str(raw, &mut self.instances[index].self_vars, value);
    }

    pub fn step_frame(&mut self) -> Result<(), VmError> {
        self.frame = self.frame.wrapping_add(1);
        for inst in &mut self.instances {
            inst.just_resumed_from_child = false;
        }
        self.poll_waits();
        let mut budget = Self::FRAME_BUDGET;
        let mut exhausted = HashSet::new();
        let passes = if self.resume_on_child_return { 16 } else { 1 };
        for _ in 0..passes {
            self.run_pass(&mut budget, &mut exhausted)?;
            if self.reap_finished() == 0
                || self.return_to_title_requested
                || self.end_game_requested
                || budget == 0
            {
                break;
            }
        }
        if self.auto_keys_ttl > 0 {
            self.auto_keys_ttl -= 1;
        }
        if self.auto_keys_ttl == 0 {
            self.auto_keys = 0;
            self.delivered.clear();
        }
        Ok(())
    }

    pub fn poll_waits(&mut self) {
        for index in 0..self.instances.len() {
            let inst = &mut self.instances[index];
            match inst.wait {
                WaitState::Frames(frames) => {
                    inst.wait = if frames <= 1 {
                        WaitState::None
                    } else {
                        WaitState::Frames(frames - 1)
                    };
                }
                WaitState::Message if self.host.message_dismissed() => {
                    self.host.close_message();
                    inst.wait = WaitState::None;
                }
                WaitState::Choice(block) => {
                    if let Some(reply) = self.host.choice_made() {
                        inst.pc = inst.program.blocks.get(block).map_or(
                            inst.program.slots.len(),
                            |block| {
                                match reply {
                                    ChoiceReply::Cancel => block.cancel_pc,
                                    ChoiceReply::Select(choice) => {
                                        block.case_target(choice.wrapping_add(2))
                                    }
                                }
                                .unwrap_or(block.end_target)
                            },
                        );
                        inst.wait = WaitState::None;
                    }
                }
                WaitState::KeyInput {
                    target,
                    mask,
                    require_release,
                } => self.poll_key(index, target, mask, require_release, false),
                _ => (),
            }
        }
    }
    pub fn run_instances(&mut self, budget: &mut usize) -> Result<(), VmError> {
        self.run_pass(budget, &mut HashSet::new())
    }
    fn run_pass(
        &mut self,
        budget: &mut usize,
        exhausted: &mut HashSet<i32>,
    ) -> Result<(), VmError> {
        if self.instances.is_empty() {
            self.run_cursor = 0;
            return Ok(());
        }
        let start = self.run_cursor % self.instances.len();
        self.run_cursor = 0;
        for (mut index, limit) in [(start, usize::MAX), (0, start)] {
            while index < self.instances.len() && index < limit {
                if self.return_to_title_requested || self.end_game_requested {
                    return Ok(());
                }
                if *budget == 0 {
                    self.run_cursor = index;
                    return Ok(());
                }
                let inst = &self.instances[index];
                if inst.is_runnable()
                    && !exhausted.contains(&inst.id)
                    && !(inst.is_parallel
                        && inst.pc == 0
                        && self
                            .can_step_parallel_instance
                            .as_ref()
                            .is_some_and(|gate| !gate(inst)))
                {
                    if !inst.is_parallel && self.entered.insert(inst.id) {
                        self.host
                            .event_entered(inst.event_id, inst.parent_id.is_none());
                    }
                    let allowed = (*budget).min(Self::PER_INSTANCE_FRAME_BUDGET);
                    let mut left = allowed;
                    let result = self.execute(index, &mut left);
                    *budget -= allowed - left;
                    result?;
                    if allowed == Self::PER_INSTANCE_FRAME_BUDGET && left == 0 {
                        if let Some(inst) =
                            self.instances.get(index).filter(|inst| inst.is_runnable())
                        {
                            exhausted.insert(inst.id);
                            self.host.log(&format!(
                                "Event {} (pc={}) hit per-instance frame budget ({})",
                                inst.event_id,
                                inst.pc,
                                Self::PER_INSTANCE_FRAME_BUDGET
                            ));
                        }
                    }
                }
                index += 1;
            }
        }
        Ok(())
    }
    pub fn step_instance(&mut self, id: i32, budget: &mut usize) -> Result<Signal, VmError> {
        let index = self.instance_index(id)?;
        self.execute(index, budget)
    }
    fn execute(&mut self, index: usize, budget: &mut usize) -> Result<Signal, VmError> {
        let program = self.instances[index].program.clone();
        while self.instances[index].pc < program.slots.len() {
            if *budget == 0 {
                return Ok(Signal::Continue);
            }
            *budget -= 1;
            let inst = &self.instances[index];
            let pc = inst.pc;
            let event = inst.event_id;
            let slot = &program.slots[pc];
            if let Some(mut hook) = self.step_hook.take() {
                hook(self, inst, pc);
                self.step_hook = Some(hook);
            }
            if let Some(signal) = self.dispatch(index, &program, slot) {
                if signal != Signal::None {
                    return Ok(signal);
                }
            } else {
                self.unhandled_opcode_count += 1;
                let opcode = slot.opcode;
                if self.lenient_unknown_opcode {
                    self.host.log(&format!(
                        "[EventVm] lenient skip unknown opcode {opcode} at event {event} pc {pc}"
                    ));
                } else {
                    let reason = format!("unhandled opcode {opcode} at event {event} pc {pc}");
                    self.host.log(&reason);
                    let first = self.fault_reason.get_or_insert(reason);
                    if self.strict_mode {
                        return Err(VmError::Fault(first.clone()));
                    }
                }
                self.instances[index].pc += 1;
            }
        }
        Ok(Signal::Finished)
    }
}
