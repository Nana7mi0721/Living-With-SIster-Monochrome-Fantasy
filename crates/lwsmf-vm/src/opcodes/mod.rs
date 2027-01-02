//! Ordinary instructions advance once. Branches and suspensions own the PC
//! update so that a blocked instruction is never dispatched twice.

mod control;
mod data;
mod media;

use crate::{program::Control, CompiledProgram, EventVm, Signal, Slot, WaitState};

impl EventVm {
    pub(crate) fn dispatch(
        &mut self,
        index: usize,
        program: &CompiledProgram,
        slot: &Slot,
    ) -> Option<Signal> {
        let control = program.control_map[self.instances[index].pc];
        if control != Control::None {
            return Some(self.control_flow(index, program, slot, control));
        }
        match slot.opcode {
            121..=126 | 220..=222 | 250 => Some(self.data(index, slot)),
            101 | 105 | 140 | 150 | 151 | 160..=162 | 290 | 1000 => {
                Some(self.media(index, program, slot))
            }
            _ => self.control(index, program, slot),
        }
    }
    fn advance(&mut self, index: usize) -> Signal {
        self.instances[index].pc += 1;
        Signal::None
    }
    fn suspend(&mut self, index: usize, wait: WaitState) -> Signal {
        self.instances[index].wait = wait;
        self.advance(index);
        Signal::Blocked
    }
}
