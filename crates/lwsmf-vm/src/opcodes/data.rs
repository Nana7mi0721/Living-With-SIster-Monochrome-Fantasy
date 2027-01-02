//! Numeric expressions wrap as signed 32-bit words. Array writes evaluate
//! operands once but draw randomness per destination, including ignored slots.

use crate::{
    program::Operands,
    variables::{prefix, units},
    DbContainer, DbDirection, DbOp, DbValue, EventVm, KeyCodes, Magic, SaveOp, SaveTarget,
    SaveView, Signal, Slot, WaitState, MAX_STRING_CHARS,
};
use std::f64::consts::PI;

impl EventVm {
    pub fn binary_op(kind: u8, left: i32, right: i32) -> i32 {
        match kind {
            0 => left.wrapping_add(right),
            1 => left.wrapping_sub(right),
            2 => left.wrapping_mul(right),
            3 if right != 0 => left.wrapping_div(right),
            4 if right != 0 => left.wrapping_rem(right),
            5 => left & right,
            6 => left.wrapping_shr(right as u32),
            7 => left | right,
            8 => left ^ right,
            9 => left.wrapping_shl(right as u32),
            _ => left,
        }
    }
    pub fn compound(kind: i32, current: i32, value: i32) -> i32 {
        match kind & 0x0f00 {
            0x100..=0x500 => Self::binary_op(((kind >> 8) & 15) as u8 - 1, current, value),
            0x600 | 0x700 => current,
            0x800 => current.saturating_abs(),
            0x900 => ((value as f64).atan2(current as f64) * (180.0 / PI) * 10.0) as i32,
            0xa00 => ((value as f64 / 10.0 * (PI / 180.0)).sin() * 1000.0) as i32,
            0xb00 => ((value as f64 / 10.0 * (PI / 180.0)).cos() * 1000.0) as i32,
            0xc00 => ((value.max(0) as f64).sqrt() * 1000.0) as i32,
            _ => value,
        }
    }
    fn set_variable(&mut self, index: usize, args: &[i32]) {
        let &[target, left, right, bits, ..] = args else {
            return;
        };
        let target = if bits & 0x10 != 0 {
            self.num(index, target)
        } else {
            target
        };
        let left = if bits & 4 != 0 {
            left
        } else if bits & 0x20 != 0 {
            self.num(index, self.num(index, left))
        } else {
            self.num(index, left)
        };
        let right = if bits & 8 != 0 {
            right
        } else {
            self.num(index, right)
        };
        let kind = ((bits >> 12) & 15) as u8;
        let fixed = Self::binary_op(kind, left, right);
        let last = if bits & 0x10000 != 0 {
            args.get(4)
                .map_or(0, |&raw| self.num(index, raw).clamp(0, 1024))
        } else {
            0
        };
        for offset in 0..=last {
            let result = if kind == 6 {
                self.rng.range(left, right)
            } else {
                fixed
            };
            let addr = target.wrapping_add(offset);
            let value = Self::compound(bits, self.num(index, addr), result);
            self.store_num_at(index, addr, value);
        }
    }
    pub fn auto_keys(&self) -> u32 {
        self.auto_keys
    }
    pub fn auto_keys_ttl(&self) -> i32 {
        self.auto_keys_ttl
    }
    pub fn auto_keys_delivered_count(&self) -> usize {
        self.delivered.len()
    }
    pub fn basic_move_deny(&self) -> u32 {
        self.basic_move_deny
    }
    pub fn basic_all_deny(&self) -> u32 {
        self.basic_all_deny
    }
    pub fn movement_deny(&self) -> u32 {
        self.basic_move_deny | self.basic_all_deny
    }
    pub fn device_deny(&self) -> bool {
        self.device_deny
    }
    pub fn apply_input_permission(&mut self, raw: u32) {
        let target = raw & 0xff;
        let state = (raw >> 8) & 3;
        if raw & 0x1000_0000 != 0 {
            if target != 0 {
                self.device_deny = state != 0;
            }
            return;
        }
        if state == 3 {
            return;
        }
        let bits = KeyCodes::from_wolf_bits(target);
        self.basic_move_deny &= !bits;
        self.basic_all_deny &= !bits;
        if state == 1 {
            self.basic_move_deny |= bits;
        }
        if state == 2 {
            self.basic_all_deny |= bits;
        }
    }
    pub fn reset_input_permissions(&mut self) {
        self.restore_input_state(0, 0, false, 0, 0);
    }
    pub fn restore_input_state(
        &mut self,
        move_deny: u32,
        all_deny: u32,
        device_deny: bool,
        auto: u32,
        ttl: i32,
    ) {
        self.basic_move_deny = move_deny & 0xff;
        self.basic_all_deny = all_deny & 0xff;
        self.device_deny = device_deny;
        self.auto_keys = auto;
        self.auto_keys_ttl = ttl.clamp(0, 16);
        self.delivered.clear();
    }
    pub fn filter_key_code(&self, mask: u32, code: i32) -> i32 {
        if KeyCodes::device_of(mask) != 0 {
            return if self.device_deny { 0 } else { code };
        }
        let bits = KeyCodes::bits_for_code(code);
        if bits != 0
            && (bits & self.basic_all_deny != 0
                || (self.device_deny && bits & KeyCodes::from_wolf_bits(self.auto_keys) == 0))
        {
            0
        } else {
            code
        }
    }
    pub(crate) fn poll_key(
        &mut self,
        index: usize,
        target: i32,
        mask: u32,
        require_release: bool,
        initial: bool,
    ) {
        let id = self.instances[index].id;
        let auto = if self.delivered.contains(&id) {
            0
        } else {
            self.auto_keys
        };
        let consumed = KeyCodes::accepts_wolf_bits(mask, auto);
        let answer = self.host.key_code_auto(mask, auto);
        let key = self.filter_key_code(mask, answer);
        let blocking = self.block_on_key_wait && mask & 0x80 != 0;
        if initial && blocking && !(consumed && key != 0) {
            self.instances[index].wait = WaitState::KeyInput {
                target,
                mask,
                require_release: key != 0,
            };
        } else if !initial && require_release && !(consumed && key != 0) {
            if key == 0 {
                self.instances[index].wait = WaitState::KeyInput {
                    target,
                    mask,
                    require_release: false,
                };
            }
        } else if initial || key != 0 {
            if consumed {
                self.delivered.insert(id);
            }
            self.store_num_at(index, target, key);
            self.instances[index].wait = WaitState::None;
        }
    }
    pub(super) fn data(&mut self, index: usize, slot: &Slot) -> Signal {
        match slot.opcode {
            121 => self.set_variable(index, &slot.params),
            122 => self.set_string(index, slot),
            123 => {
                self.poll_key(index, slot.arg(0), slot.arg(1) as u32, false, true);
                if !self.instances[index].is_runnable() {
                    self.advance(index);
                    return Signal::Blocked;
                }
            }
            124 => self.query_state(index, slot),
            125 => {
                self.auto_keys = slot.arg(0) as u32 & 0xff;
                self.auto_keys_ttl = if self.auto_keys == 0 { 0 } else { 2 };
                self.delivered.clear();
            }
            126 => self.apply_input_permission(slot.arg(0) as u32),
            220..=222 => return self.save(index, slot),
            250 => self.database(index, slot),
            _ => unreachable!(),
        }
        self.advance(index)
    }
    fn query_state(&mut self, index: usize, slot: &Slot) {
        let target = slot.arg(0);
        let sub = slot.arg(1);
        let (subject, field) = if slot.params.len() >= 4 {
            (self.num(index, slot.arg(2)), slot.arg(3))
        } else {
            (0, slot.arg(2))
        };
        let inst = &self.instances[index];
        let value = match sub {
            0x3000 => match field {
                17 => Some(if inst.is_common_event() {
                    inst.event_id
                } else {
                    -1
                }),
                18 => self
                    .host
                    .engine_state(18)
                    .or_else(|| self.foreground_event_id())
                    .or_else(|| {
                        Some(if inst.is_common_event() {
                            inst.event_id.wrapping_add(500_000)
                        } else {
                            inst.event_id
                        })
                    }),
                _ => self.host.engine_state(field),
            },
            0x1000 | 0x1200 => self.host.character_state(subject, field),
            0x4000 | 0x4400 => self.host.picture_state(subject, field),
            _ => None,
        };
        if let Some(value) = value {
            let value = if sub & 0xf000 == 0x4000 {
                Self::compound(sub, self.num(index, target), value)
            } else {
                value
            };
            self.store_num_at(index, target, value);
        }
    }
    fn save(&mut self, index: usize, slot: &Slot) -> Signal {
        let opcode = slot.opcode as u8;
        let raw = slot.arg(1);
        let file = if Magic::decode(raw).is_string_slot() {
            SaveTarget::Path(self.string(index, raw))
        } else {
            SaveTarget::Slot(self.num(index, raw))
        };
        let mode = if opcode == 220 {
            self.num(index, slot.arg(0))
        } else {
            0
        };
        let destination = if opcode == 221 { slot.arg(0) } else { 0 };
        let flag = self.num(index, slot.arg(3));
        let address = if opcode == 220 {
            0
        } else if flag == 1 {
            self.num(index, slot.arg(2))
        } else {
            slot.arg(2)
        };
        let writing = opcode == 222 && !slot.params.is_empty();
        let is_string = writing
            && (Magic::decode(slot.arg(0)).is_string_slot()
                || Magic::decode(address).is_string_slot());
        let value = if writing && !is_string {
            self.num(index, slot.arg(0))
        } else {
            0
        };
        let mut op = SaveOp {
            opcode,
            mode,
            file,
            destination,
            address,
            value,
            string_value: is_string.then(|| self.string(index, slot.arg(0))),
            is_string,
            flag,
            owner: self.instances[index].event_id,
            owner_is_common: self.instances[index].is_common_event(),
            loaded_string: None,
        };
        let advance_first = opcode == 220 && mode == 0;
        if advance_first {
            self.advance(index);
        }
        let view = SaveView {
            vars: &self.vars,
            frame: self.frame,
            rng: &self.rng,
            instances: &self.instances,
            common_self: &self.common_self,
            basic_move_deny: self.basic_move_deny,
            basic_all_deny: self.basic_all_deny,
            device_deny: self.device_deny,
            auto_keys: self.auto_keys,
            auto_keys_ttl: self.auto_keys_ttl,
        };
        let loaded = self.host.save_load_with_state(&mut op, view);
        if let Some(text) = op.loaded_string {
            self.store_str_at(index, destination, &text);
        } else if let Some(number) = loaded {
            self.store_num_at(index, destination, number);
        }
        if !advance_first {
            self.advance(index);
        }
        Signal::None
    }
    fn set_string(&mut self, index: usize, slot: &Slot) {
        let mut target = slot.arg(0);
        let mode = slot.arg(1);
        let kind = mode & 15;
        let operation = mode & 0xff00;
        let indirect = |raw| {
            let address = self.num(index, raw);
            Magic::decode(address).accepts_string().then_some(address)
        };
        if mode & 0x10 != 0 {
            target = indirect(target).unwrap_or(target);
        }
        let source = slot.params.get(2).and_then(|&raw| match kind {
            1 => Some(raw),
            2 => indirect(raw),
            _ => None,
        });
        let value = match operation {
            0x500 if kind == 0 => {
                let path = self.expand_at(index, slot.text(0));
                if let Some(query) = path.strip_prefix("<<GET_FILE_EXIST>>") {
                    if self.host.file_exists(query) {
                        "1".into()
                    } else {
                        "0".into()
                    }
                } else {
                    self.host.read_text_file(&path).unwrap_or_default()
                }
            }
            0x800 | 0x900 | 0xa00 | 0xb00 => {
                let marker = self.expand_at(index, slot.text(0));
                let replacement = if operation == 0x900 {
                    self.expand_at(index, slot.text(1))
                } else {
                    String::new()
                };
                let current = self.string(index, target);
                if operation <= 0x900 {
                    replace_bounded(&current, &marker, &replacement)
                } else if let Some((before, after)) =
                    current.split_once(&marker).filter(|_| !marker.is_empty())
                {
                    if operation == 0xa00 {
                        before.to_owned()
                    } else {
                        after.to_owned()
                    }
                } else {
                    "<<NotFound>>".into()
                }
            }
            _ => {
                let text = if let Some(raw) = source {
                    self.string(index, raw)
                } else {
                    self.expand_at(index, slot.text(0))
                };
                match operation {
                    0x100 => {
                        let current = self.string(index, target);
                        let start = prefix(&current, MAX_STRING_CHARS);
                        [start, prefix(&text, MAX_STRING_CHARS - units(start))].concat()
                    }
                    0x200..=0x500 => {
                        let (piece, rest) = match operation {
                            0x400 => text.split_at(first_unit_len(&text)),
                            0x500 => {
                                let (rest, last) = text.split_at(last_unit_start(&text));
                                (last, rest)
                            }
                            _ => {
                                let (line, rest) = text.split_once('\n').unwrap_or((&text, ""));
                                (line.strip_suffix('\r').unwrap_or(line), rest)
                            }
                        };
                        self.store_str_at(index, target, piece);
                        if let Some(raw) = source.filter(|_| operation != 0x300) {
                            self.store_str_at(index, raw, rest);
                        }
                        return;
                    }
                    _ => text,
                }
            }
        };
        self.store_str_at(index, target, &value);
    }

    fn database(&mut self, index: usize, slot: &Slot) {
        let flags = slot.arg(3);
        let container = match (flags >> 8) & 3 {
            1 => DbContainer::Sys,
            2 => DbContainer::Data,
            _ => DbContainer::CData,
        };
        let direction = if flags & 0x1000 != 0 {
            DbDirection::Read
        } else {
            DbDirection::Write
        };
        let mut destination = None;
        let mut source = None;
        if direction == DbDirection::Read {
            destination = slot.params.get(4).copied();
        } else if let Some(&raw) = slot.params.get(4) {
            source = Some(if Magic::decode(raw).is_string_slot() {
                DbValue::Str(self.string(index, raw))
            } else {
                DbValue::Num(self.num(index, raw))
            });
        } else if !slot.strings.is_empty() {
            source = Some(DbValue::Str(slot.text(0).to_owned()));
        }
        let label = |offset| (!slot.text(offset).is_empty()).then(|| slot.text(offset).to_owned());
        let op = DbOp {
            container,
            direction,
            op: ((flags >> 4) & 7) as u8,
            db_type: self.num(index, slot.arg(0)),
            data_id: self.num(index, slot.arg(1)),
            item_id: self.num(index, slot.arg(2)),
            flags,
            destination,
            source,
            type_label: label(1),
            field_label: label(3),
        };
        if let (Some(dest), Some(value)) = (destination, self.host.database(op)) {
            match value {
                DbValue::Str(text) => self.store_str_at(index, dest, &text),
                DbValue::Num(number) => self.store_num_at(index, dest, number),
            }
        }
    }
}

fn replace_bounded(text: &str, from: &str, to: &str) -> String {
    if from.is_empty() {
        return prefix(text, MAX_STRING_CHARS).to_owned();
    }
    let mut output = String::with_capacity(text.len().min(MAX_STRING_CHARS));
    let mut room = MAX_STRING_CHARS;
    let mut pos = 0;
    for (offset, _) in text.match_indices(from) {
        for part in [&text[pos..offset], to] {
            let piece = prefix(part, room);
            output.push_str(piece);
            room -= units(piece);
            if piece.len() != part.len() || room == 0 {
                return output;
            }
        }
        pos = offset + from.len();
    }
    output.push_str(prefix(&text[pos..], room));
    output
}

fn unit_head(text: &str) -> (usize, bool) {
    if !text.starts_with('\\') {
        return (text.chars().next().map_or(0, char::len_utf8), false);
    }
    let end = 1 + text[1..]
        .bytes()
        .take_while(u8::is_ascii_alphabetic)
        .count();
    (end, end > 1 && text[end..].starts_with('['))
}
fn first_unit_len(text: &str) -> usize {
    let (head, opens) = unit_head(text);
    if opens {
        if let Some(close) = text[head + 1..].find(']') {
            return head + 2 + close;
        }
    }
    head
}
fn last_unit_start(text: &str) -> usize {
    let mut open = None;
    let mut last = 0;
    let mut pos = 0;
    while pos < text.len() {
        last = pos;
        if text.as_bytes()[pos] == b']' {
            last = open.take().unwrap_or(pos);
        }
        let (head, opens) = unit_head(&text[pos..]);
        if opens && open.is_none() {
            open = Some(last);
        }
        pos += head;
    }
    last
}
