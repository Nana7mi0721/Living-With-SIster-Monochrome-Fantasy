//! Calls suspend the caller by instance ID, not by event ID. Simultaneous
//! invocations of the same program never share mutable execution state.

use crate::{program::COMMON_SELF_BASE, CompiledProgram, Magic, SelfVars};
use std::sync::Arc;

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub enum WaitState {
    #[default]
    None,
    Frames(u32),
    Message,
    Choice(usize),
    Child(i32),
    KeyInput {
        target: i32,
        mask: u32,
        require_release: bool,
    },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LoopCtx {
    pub block: usize,
    pub remaining: i64,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub enum SelfBankPolicy {
    #[default]
    PersistentAll,
    PersistentOnFinishOnly,
    Ephemeral,
}

#[derive(Debug, Clone)]
pub struct Instance {
    pub id: i32,
    pub parent_id: Option<i32>,
    pub event_id: i32,
    pub program: Arc<CompiledProgram>,
    pub pc: usize,
    pub self_vars: SelfVars,
    pub wait: WaitState,
    pub loops: Vec<LoopCtx>,
    pub return_to: Option<i32>,
    pub self_policy: SelfBankPolicy,
    pub retain_after_finish: bool,
    pub is_parallel: bool,
    pub just_resumed_from_child: bool,
}

impl Instance {
    pub fn new(id: i32, program: Arc<CompiledProgram>) -> Self {
        Self {
            id,
            parent_id: None,
            event_id: program.id,
            program,
            pc: 0,
            self_vars: SelfVars::default(),
            wait: WaitState::None,
            loops: Vec::new(),
            return_to: None,
            self_policy: SelfBankPolicy::default(),
            retain_after_finish: false,
            is_parallel: false,
            just_resumed_from_child: false,
        }
    }
    pub fn is_runnable(&self) -> bool {
        self.wait == WaitState::None
    }
    pub fn is_common_event(&self) -> bool {
        self.program.self_base == COMMON_SELF_BASE
    }
    pub fn finished(&self) -> bool {
        self.is_runnable() && self.pc >= self.program.slots.len()
    }
    pub fn bind_call_args(&mut self, args: &[i32], strings: &[String]) {
        for (index, &value) in args.iter().take(SelfVars::TOTAL_SLOTS).enumerate() {
            self.self_vars
                .set(Magic::SELF_ARG_BASE + index as i32, value);
        }
        for (index, value) in strings.iter().take(SelfVars::TOTAL_SLOTS).enumerate() {
            self.self_vars
                .set_str(Magic::SELF_ARG_BASE + 5 + index as i32, value);
        }
    }
}
