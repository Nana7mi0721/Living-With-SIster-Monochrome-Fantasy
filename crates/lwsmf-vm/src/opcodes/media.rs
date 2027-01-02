//! Picture argument flags survive numeric dereferencing; transitions are
//! shared across coroutines and only the final phase suspends execution.

use crate::{
    program::Operands, CompiledProgram, EventVm, Magic, PictureAction, PictureCmd, Signal, Slot,
    SoundAction, SoundChannel, SoundCmd, WaitState,
};

impl EventVm {
    pub(super) fn media(&mut self, index: usize, program: &CompiledProgram, slot: &Slot) -> Signal {
        let head = slot.arg(0);
        match slot.opcode {
            101 => {
                let expanded = self.expand_at(index, slot.text(0));
                let mut message = expanded.as_str();
                let mut face = None;
                if let Some(rest) = expanded.strip_prefix('@') {
                    let digits = rest.bytes().take_while(u8::is_ascii_digit).count();
                    if digits != 0 {
                        face = rest[..digits].parse().ok();
                        message = &rest[digits..];
                    }
                }
                let paired = program
                    .slots
                    .get(self.instances[index].pc + 1)
                    .is_some_and(|next| next.opcode == 102);
                self.host.show_message(message, face, paired);
                if !paired {
                    return self.suspend(index, WaitState::Message);
                }
            }
            105 => self.host.close_message(),
            140 => self.sound(index, slot),
            150 => self.picture(index, slot),
            151 => self.host.change_color(head, self.num(index, slot.arg(1))),
            160..=162 => {
                let state = &mut self.transition;
                state.phase = slot.opcode - 160;
                if slot.opcode == 160 {
                    state.kind = head;
                    state.flags = slot.arg(1);
                } else {
                    state.prepared = slot.opcode == 161;
                }
                self.host.transition(state.kind, state.flags);
                if slot.opcode == 162 {
                    let frames = (state.flags & 255).max(1) as u32;
                    return self.suspend(index, WaitState::Frames(frames));
                }
            }
            290 => {
                let args: Vec<_> = slot
                    .params
                    .iter()
                    .map(|&raw| self.num(index, raw))
                    .collect();
                self.host.effect(
                    args.first().copied().unwrap_or(0) >> 4,
                    args.get(1).copied().unwrap_or(0),
                    &args,
                );
            }
            1000 => {
                let kind = head >> 16;
                let milliseconds = slot.arg(1);
                let path = self.expand_at(index, slot.text(0));
                self.host.pro_feature(kind, milliseconds, &path);
                if kind == 5 {
                    return self
                        .suspend(index, WaitState::Frames((milliseconds / 16).max(1) as u32));
                }
            }
            _ => unreachable!(),
        }
        self.advance(index)
    }
    fn sound(&mut self, index: usize, slot: &Slot) {
        let bits = slot.arg(0);
        let kind = (bits >> 4) & 7;
        let inst = &self.instances[index];
        if kind > 2 && self.unknown_sounds.insert((inst.event_id, inst.pc, kind)) {
            self.host.log(&format!(
                "[EventVm] unknown sound type {kind} at event {} pc {}; mapped to BGM",
                inst.event_id, inst.pc
            ));
        }
        let channel = match kind {
            1 => SoundChannel::Bgs,
            2 => SoundChannel::Se,
            _ => SoundChannel::Bgm,
        };
        let cmd = if bits >= 0 && bits & 0x0200_0000 != 0 {
            let expanded = self.expand_at(index, slot.text(0));
            let (file, volume, tempo) = split_sound_cell(&expanded);
            let arg = |pos, default| {
                if slot.params.len() >= 6 {
                    self.num(index, slot.arg(pos))
                } else {
                    default
                }
            };
            let value = |pos, cell: Option<i32>| {
                let raw = arg(pos, 100);
                if raw > 0 {
                    raw
                } else {
                    cell.unwrap_or(raw)
                }
            };
            SoundCmd {
                channel,
                action: SoundAction::Play,
                file: file.to_owned(),
                volume: value(4, volume),
                frames: arg(1, 0).max(0),
                loop_point: arg(6, 0).max(0),
                tempo: value(5, tempo),
            }
        } else {
            SoundCmd {
                channel,
                action: SoundAction::Stop,
                file: String::new(),
                volume: 0,
                frames: if slot.params.len() <= 5 {
                    slot.arg(1)
                } else {
                    0
                },
                loop_point: 0,
                tempo: 100,
            }
        };
        self.host.sound(cmd);
    }
    fn picture(&mut self, index: usize, slot: &Slot) {
        let head = slot.arg(0);
        let kind = ((head >> 4) & 7) as u8;
        let action = match head & 15 {
            0 => PictureAction::Draw,
            1 => PictureAction::Move,
            2 => PictureAction::Erase,
            3 => PictureAction::DelayReset,
            _ => PictureAction::Set,
        };
        let number = self.num(index, slot.arg(1));
        let expanded = self.expand_at(index, slot.text(0));
        let mut file = String::new();
        let mut text = String::new();
        match kind {
            0 | 3 => file = expanded,
            2 => text = expanded,
            1 | 4 if Magic::decode(slot.arg(11)).accepts_string() => {
                file = self.expand_at(index, &self.string(index, slot.arg(11)));
            }
            _ => (),
        }
        let args: Vec<_> = slot
            .params
            .iter()
            .skip(2)
            .map(|&raw| {
                let body = raw & 0x0fff_ffff;
                if body != raw && (Magic::SELF_BASE..Magic::STR_BASE).contains(&body) {
                    raw
                } else {
                    self.num(index, raw)
                }
            })
            .collect();
        let animate = args.get(11..).unwrap_or_default().to_vec();
        self.host.picture(PictureCmd {
            number,
            kind,
            action,
            file,
            text,
            args,
            anchor: ((head >> 12) & 7) as u8,
            animate,
            scale_mode: ((head >> 20) & 15) as u8,
            blend_mode: ((head >> 8) & 15) as u8,
            keep_shift: head & 0x0040_0000 != 0,
            relative: head & 0x0001_0000 != 0,
            has_span: head & 0x0100_0000 != 0,
        });
    }
}

fn split_sound_cell(raw: &str) -> (&str, Option<i32>, Option<i32>) {
    let Some((file, rest)) = raw.split_once('\n') else {
        return (raw.trim_end_matches('\r'), None, None);
    };
    let mut fields = rest.split('\n').map(|field| field.trim().parse().ok());
    (
        file.trim_end(),
        fields.next().flatten(),
        fields.next().flatten(),
    )
}
