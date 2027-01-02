//! Case numbers are one-based for comparisons, two-based for choices.
//! Arguments are evaluated in the caller before binding a private child bank.

use crate::{
    program::{BlockKind, Control, Operands},
    wolf_ids, CompiledProgram, EventVm, LoopCtx, Magic, SelfBankPolicy, Signal, Slot, WaitState,
};

impl EventVm {
    pub fn compare(left: i32, right: i32, operation: i32) -> bool {
        match operation {
            0 => left > right,
            1 => left >= right,
            2 => left == right,
            3 => left <= right,
            4 => left < right,
            5 => left != right,
            6 => left & right != 0,
            _ => left == right,
        }
    }

    fn match_case(&mut self, index: usize, slot: &Slot) -> Option<i32> {
        let count = (slot.arg(0) & 15) as usize;
        let mut extra = 1 + count;
        for case in 0..count {
            let matched = if slot.opcode == 112 {
                let arg = slot.arg(case + 1);
                let left = self.string(index, arg & 0xff_ffff);
                let right = if arg & 0x0100_0000 != 0 {
                    let value = self.string(index, slot.arg(extra) & 0xff_ffff);
                    extra += 1;
                    value
                } else {
                    self.expand_at(index, slot.text(case))
                };
                match (arg as u32) >> 28 {
                    1 => left != right,
                    2 => left.contains(&right),
                    3 => left.starts_with(&right),
                    _ => left == right,
                }
            } else {
                let offset = 1 + case * 3;
                let args = slot.params.get(offset..offset + 3)?;
                Self::compare(self.num(index, args[0]), self.num(index, args[1]), args[2])
            };
            if matched {
                return Some(case as i32 + 1);
            }
        }
        None
    }

    pub(super) fn control_flow(
        &mut self,
        index: usize,
        program: &CompiledProgram,
        slot: &Slot,
        control: Control,
    ) -> Signal {
        match control {
            Control::Block(block_id) => {
                let block = &program.blocks[block_id];
                match block.kind {
                    BlockKind::Condition => {
                        let matched = self
                            .match_case(index, slot)
                            .and_then(|case| block.case_target(case));
                        let use_else = slot.opcode != 112 || slot.arg(0) & 0x10 != 0;
                        self.instances[index].pc = matched
                            .or(block.else_pc.filter(|_| use_else))
                            .unwrap_or(block.end_target);
                    }
                    BlockKind::Loop => {
                        let remaining = if slot.opcode == 179 {
                            let count = self.num(index, slot.arg(0));
                            if count <= 0 {
                                self.instances[index].pc = block.end_target;
                                return Signal::None;
                            }
                            i64::from(count)
                        } else {
                            -1
                        };
                        self.instances[index].loops.push(LoopCtx {
                            block: block_id,
                            remaining,
                        });
                        return self.advance(index);
                    }
                    BlockKind::Choices => {
                        let options: Vec<_> = slot
                            .strings
                            .iter()
                            .map(|text| self.expand_at(index, text))
                            .collect();
                        self.host.show_choices(&options, slot.arg(0) & 0x10 == 0);
                        return self.suspend(index, WaitState::Choice(block_id));
                    }
                }
            }
            Control::Case(block) => self.instances[index].pc = program.blocks[block].end_target,
            Control::LoopEnd(block) => self.close_loop(index, program, block),
            Control::LabelJump => {
                let name = self.expand_at(index, slot.text(0));
                let inst = &mut self.instances[index];
                inst.pc = program
                    .labels
                    .get(name.as_str())
                    .copied()
                    .unwrap_or(program.slots.len());
                while let Some(frame) = inst.loops.last() {
                    if program
                        .blocks
                        .get(frame.block)
                        .is_some_and(|block| inst.pc > block.head && inst.pc < block.end_target)
                    {
                        break;
                    }
                    inst.loops.pop();
                }
            }
            Control::None => unreachable!(),
        }
        Signal::None
    }

    fn close_loop(&mut self, index: usize, program: &CompiledProgram, block_id: usize) {
        let inst = &mut self.instances[index];
        let Some(pos) = inst.loops.iter().rposition(|frame| frame.block == block_id) else {
            inst.pc += 1;
            return;
        };
        let Some(block) = program.blocks.get(block_id) else {
            inst.loops.truncate(pos);
            inst.pc += 1;
            return;
        };
        let frame = &mut inst.loops[pos];
        if frame.remaining < 0 || frame.remaining > 1 {
            if frame.remaining > 1 {
                frame.remaining -= 1;
            }
            inst.pc = block.head + 1;
        } else {
            inst.loops.truncate(pos);
            inst.pc = block.end_target;
        }
    }

    pub(super) fn control(
        &mut self,
        index: usize,
        program: &CompiledProgram,
        slot: &Slot,
    ) -> Option<Signal> {
        match slot.opcode {
            0 | 99 | 103 | 104 | 111 | 212 | 213 | 401 | 402 | 420 | 421 | 498 | 499 => (),
            106 => {
                let text = self.expand_at(index, slot.text(0));
                self.host.log(&text);
            }
            107 => self.host.clear_debug(),
            130 => {
                self.host.teleport(
                    slot.arg(0),
                    slot.arg(3),
                    slot.arg(1),
                    slot.arg(2),
                    slot.arg(4),
                );
                return Some(self.suspend(index, WaitState::Frames(1)));
            }
            171 => {
                if let Some(frame) = self.instances[index].loops.pop() {
                    self.instances[index].pc = program
                        .blocks
                        .get(frame.block)
                        .map_or(program.slots.len(), |block| block.end_target);
                    return Some(Signal::None);
                }
            }
            172 | 173 => {
                self.instances[index].pc = program.slots.len();
                return Some(Signal::Finished);
            }
            174 => {
                self.return_to_title_requested = true;
                self.clear_instances_state();
                return Some(Signal::ReturnToTitle);
            }
            175 => {
                self.end_game_requested = true;
                self.host.end_game();
                self.clear_instances_state();
                return Some(Signal::EndGame);
            }
            176 => {
                let inst = &self.instances[index];
                if let Some(frame) = inst.loops.last() {
                    self.close_loop(index, program, frame.block);
                    return Some(Signal::None);
                }
                self.host.log(&format!(
                    "[EventVm] continue-loop 176 without a loop at event {} pc {}",
                    inst.event_id, inst.pc
                ));
            }
            180 => {
                let frames = self.num(index, slot.arg(0)).max(1) as u32;
                self.host.wait(frames);
                return Some(self.suspend(index, WaitState::Frames(frames)));
            }
            201 => {
                if let Some(route) = &slot.move_route {
                    self.host.move_route(slot.arg(0), route);
                }
            }
            210 | 211 | 300 => return Some(self.call(index, slot)),
            270 => self.host.party(&slot.params),
            281 => self.host.scroll(&slot.params),
            _ => return None,
        }
        Some(self.advance(index))
    }

    fn call_args(&self, index: usize, slot: &Slot) -> (Vec<i32>, Vec<String>, Option<i32>) {
        let status = slot.arg(1);
        let nums = (status & 15) as usize;
        let raw_strings = ((status >> 4) & 15) as usize;
        let args = (0..nums)
            .map(|offset| self.num(index, slot.arg(2 + offset)))
            .collect();
        let strings = (0..raw_strings.min(4))
            .map(|offset| {
                let word = slot.arg(2 + nums + offset);
                if word == 0 || status & (1 << (12 + offset)) != 0 {
                    slot.text(1 + offset).to_owned()
                } else {
                    self.string(index, word)
                }
            })
            .collect();
        let dest = slot
            .params
            .get(2 + nums + raw_strings)
            .copied()
            .filter(|_| status & 0x0100_0000 != 0);
        (args, strings, dest)
    }

    fn call(&mut self, index: usize, slot: &Slot) -> Signal {
        let mut called_title = None;
        let target = if slot.opcode == 300 {
            let name = self.expand_at(index, slot.text(0));
            let Some(program) = self.get_program_by_title(&name) else {
                self.rejected_spawn_count += 1;
                self.host
                    .log(&format!("300 CallByName: no event titled {name}"));
                return self.advance(index);
            };
            called_title = Some(name);
            program.id
        } else {
            let raw = slot.arg(0);
            let raw = if Magic::decode(raw).is_storage() {
                self.num(index, raw)
            } else {
                raw
            };
            let caller = &self.instances[index];
            let resolved =
                Self::resolve_call_target(raw, caller.event_id, self.relative_common_calls);
            if slot.opcode == 211 {
                let (args, strings, _) = self.call_args(index, slot);
                self.host
                    .reserve(resolved.unwrap_or(raw.max(0)), &args, &strings);
                return self.advance(index);
            }
            let Some(target) = resolved else {
                self.rejected_spawn_count += 1;
                self.host
                    .log(&format!("210 CallCommonEvent: unsupported target {raw}"));
                return self.advance(index);
            };
            if self
                .should_skip_call
                .as_ref()
                .is_some_and(|filter| filter(caller, target))
            {
                return self.advance(index);
            }
            target
        };
        let caller = &self.instances[index];
        if self.call_depth(caller) >= Self::MAX_CALL_DEPTH {
            self.rejected_spawn_count += 1;
            let label = if let Some(title) = called_title {
                format!("titled {title}")
            } else {
                target.to_string()
            };
            self.host.log(&format!(
                "max call depth {} reached; call dropped (event {label})",
                Self::MAX_CALL_DEPTH
            ));
            return self.advance(index);
        }
        let (args, strings, dest) = self.call_args(index, slot);
        let parallel = caller.is_parallel;
        let Some(child_id) =
            self.spawn(target, Some(caller.id), dest, SelfBankPolicy::PersistentAll)
        else {
            return self.advance(index);
        };
        if target == wolf_ids::SPEAKER_NAMEPLATE && strings.iter().any(|text| text.contains('\\')) {
            let expanded: Vec<_> = strings
                .iter()
                .map(|text| {
                    if text.contains('\\') {
                        self.expand_at(index, text)
                    } else {
                        text.clone()
                    }
                })
                .collect();
            self.host.common_event_call(target, &args, &expanded);
        } else {
            self.host.common_event_call(target, &args, &strings);
        }
        let child = self.instances.last_mut().unwrap();
        child.is_parallel = parallel;
        child.bind_call_args(&args, &strings);
        self.suspend(index, WaitState::Child(child_id));
        Signal::Call
    }
}
