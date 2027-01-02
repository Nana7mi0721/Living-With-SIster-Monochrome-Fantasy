//! Limits count UTF-16 code units. Live and persisted banks each pay their
//! logical size even while they share the same copy-on-write allocation.

use crate::{wolf_ids, Magic, MagicKind};
use std::{
    cell::Cell,
    rc::Rc,
    sync::{Arc, LazyLock},
};

pub const MAX_STRING_CHARS: usize = 1024 * 1024;

pub(crate) fn units(text: &str) -> usize {
    text.encode_utf16().count()
}

pub(crate) fn prefix(text: &str, mut room: usize) -> &str {
    if text.len() <= room {
        return text;
    }
    for (offset, ch) in text.char_indices() {
        if ch.len_utf16() > room {
            return &text[..offset];
        }
        room -= ch.len_utf16();
    }
    text
}

#[derive(Debug, Default)]
struct Usage {
    used: Cell<usize>,
}

impl Usage {
    fn remaining(&self) -> usize {
        Variables::MAX_TOTAL_STRING_CHARS - self.used.get()
    }
    fn replace(&self, old: usize, new: usize) {
        self.used.set(self.used.get() - old + new);
    }
}

#[derive(Debug, Default)]
pub struct Variables {
    nums: Vec<i32>,
    strings: Vec<String>,
    sys_nums: Vec<i32>,
    sys_strings: Vec<String>,
    chars: usize,
    usage: Rc<Usage>,
    version: u64,
}

fn slot_mut<T: Default>(slots: &mut Vec<T>, index: i32) -> Option<&mut T> {
    let index = index as usize;
    if index >= Variables::MAX_SLOTS {
        return None;
    }
    if index >= slots.len() {
        slots.resize_with(index + 1, T::default);
    }
    Some(&mut slots[index])
}

impl Variables {
    pub const MAX_SLOTS: usize = 65_536;
    pub const MAX_TOTAL_STRING_CHARS: usize = 64 * 1024 * 1024;

    pub fn state_version(&self) -> u64 {
        self.version
    }
    pub(crate) fn invalidate(&mut self) {
        self.version = self.version.wrapping_add(1);
    }
    pub fn total_string_chars(&self) -> usize {
        self.chars
    }
    pub fn remaining_string_chars(&self) -> usize {
        self.usage.remaining()
    }
    pub fn get(&self, index: i32) -> i32 {
        self.nums.get(index as usize).copied().unwrap_or_default()
    }
    pub fn get_sys(&self, index: i32) -> i32 {
        self.sys_nums
            .get(index as usize)
            .copied()
            .unwrap_or_default()
    }
    pub fn get_str(&self, index: i32) -> &str {
        self.strings.get(index as usize).map_or("", String::as_str)
    }
    pub fn get_sys_str(&self, index: i32) -> &str {
        self.sys_strings
            .get(index as usize)
            .map_or("", String::as_str)
    }

    pub fn set(&mut self, index: i32, value: i32) {
        if let Some(slot) = slot_mut(&mut self.nums, index) {
            let changed = *slot != value;
            *slot = value;
            if changed && index < wolf_ids::VAR_POLL_MAX {
                self.invalidate();
            }
        }
    }
    pub fn set_sys(&mut self, index: i32, value: i32) {
        if let Some(slot) = slot_mut(&mut self.sys_nums, index) {
            if *slot != value {
                *slot = value;
                self.invalidate();
            }
        }
    }
    pub fn set_str(&mut self, index: i32, value: &str) {
        self.write(index, value, false)
    }
    pub fn set_sys_str(&mut self, index: i32, value: &str) {
        self.write(index, value, true)
    }
    fn write(&mut self, index: i32, value: &str, system: bool) {
        let slots = if system {
            &mut self.sys_strings
        } else {
            &mut self.strings
        };
        if let Some(slot) = slot_mut(slots, index) {
            let old = units(slot);
            let next = prefix(value, self.usage.remaining() + old);
            let len = units(next);
            self.usage.replace(old, len);
            self.chars = self.chars - old + len;
            *slot = next.to_owned();
        }
    }

    pub fn nums(&self) -> &[i32] {
        &self.nums
    }
    pub fn strings(&self) -> &[String] {
        &self.strings
    }
    pub fn sys_nums(&self) -> &[i32] {
        &self.sys_nums
    }
    pub fn sys_strings(&self) -> &[String] {
        &self.sys_strings
    }
    pub fn snapshot_nums(&self) -> Vec<i32> {
        self.nums.clone()
    }
    pub fn snapshot_strings(&self) -> Vec<String> {
        self.strings.clone()
    }
    pub fn snapshot_sys_nums(&self) -> Vec<i32> {
        self.sys_nums.clone()
    }
    pub fn snapshot_sys_strings(&self) -> Vec<String> {
        self.sys_strings.clone()
    }

    pub fn clear(&mut self) {
        self.restore(&[], &[], &[], &[])
    }
    pub fn restore(
        &mut self,
        nums: &[i32],
        strings: &[String],
        sys_nums: &[i32],
        sys_strings: &[String],
    ) {
        self.invalidate();
        self.nums = nums[..nums.len().min(Self::MAX_SLOTS)].to_vec();
        self.sys_nums = sys_nums[..sys_nums.len().min(Self::MAX_SLOTS)].to_vec();
        self.usage.replace(self.chars, 0);
        self.chars = 0;
        self.strings.clear();
        self.sys_strings.clear();
        for (system, source) in [(false, strings), (true, sys_strings)] {
            if self.usage.remaining() == 0 {
                break;
            }
            for (index, text) in source.iter().take(Self::MAX_SLOTS).enumerate() {
                self.write(index as i32, text, system);
            }
        }
    }

    pub fn eval_num(&self, raw: i32, bank: &SelfVars) -> i32 {
        let addr = Magic::decode(raw);
        match addr.kind {
            MagicKind::SelfVar => bank.get(addr.index),
            MagicKind::Var => self.get(addr.index),
            MagicKind::SysVar => self.get_sys(addr.index),
            MagicKind::StrVar => 0,
            _ => raw,
        }
    }

    pub fn store_num(&mut self, raw: i32, bank: &mut SelfVars, value: i32) {
        let addr = Magic::decode(raw);
        match addr.kind {
            MagicKind::SelfVar => {
                if (addr.index as usize) < SelfVars::TOTAL_SLOTS && bank.get(addr.index) != value {
                    self.invalidate();
                }
                bank.set(addr.index, value);
            }
            MagicKind::Var => self.set(addr.index, value),
            MagicKind::SysVar => self.set_sys(addr.index, value),
            _ => (),
        }
    }

    pub fn eval_str(&self, raw: i32, bank: &SelfVars) -> String {
        let addr = Magic::decode(raw);
        match addr.kind {
            MagicKind::SelfVar => bank.get_str(addr.index).to_owned(),
            MagicKind::Var => self.get(addr.index).to_string(),
            MagicKind::SysVar => self.get_sys_str(addr.string_index()).to_owned(),
            MagicKind::StrVar => self.get_str(addr.index).to_owned(),
            MagicKind::Literal => raw.to_string(),
            MagicKind::Opaque => String::new(),
        }
    }
    pub fn store_str(&mut self, raw: i32, bank: &mut SelfVars, value: &str) {
        let value = prefix(value, MAX_STRING_CHARS);
        let addr = Magic::decode(raw);
        match addr.kind {
            MagicKind::SelfVar => bank.set_str(addr.index, value),
            MagicKind::SysVar => self.set_sys_str(addr.string_index(), value),
            MagicKind::StrVar => self.set_str(addr.index, value),
            _ => (),
        }
    }
}

static EMPTY_NUMS: LazyLock<Arc<[i32]>> = LazyLock::new(|| vec![0; SelfVars::TOTAL_SLOTS].into());
static EMPTY_STRINGS: LazyLock<Arc<[Arc<str>]>> =
    LazyLock::new(|| vec![Arc::from(""); SelfVars::TOTAL_SLOTS].into());

#[derive(Debug)]
pub struct SelfVars {
    nums: Arc<[i32]>,
    strings: Arc<[Arc<str>]>,
    chars: usize,
    usage: Option<Rc<Usage>>,
}

impl Default for SelfVars {
    fn default() -> Self {
        Self {
            nums: EMPTY_NUMS.clone(),
            strings: EMPTY_STRINGS.clone(),
            chars: 0,
            usage: None,
        }
    }
}
impl Clone for SelfVars {
    fn clone(&self) -> Self {
        Self {
            nums: self.nums.clone(),
            strings: self.strings.clone(),
            chars: self.chars,
            usage: None,
        }
    }
}
impl Drop for SelfVars {
    fn drop(&mut self) {
        self.detach();
    }
}

impl SelfVars {
    pub const TOTAL_SLOTS: usize = (Magic::SELF_GROUPS * Magic::SELF_SLOTS_PER_GROUP) as usize;
    pub fn total_string_chars(&self) -> usize {
        self.chars
    }
    fn remaining(&self) -> usize {
        self.usage.as_deref().map_or(
            Variables::MAX_TOTAL_STRING_CHARS - self.chars,
            Usage::remaining,
        )
    }
    fn account(&mut self, chars: usize) {
        if let Some(usage) = &self.usage {
            usage.replace(self.chars, chars);
        }
        self.chars = chars;
    }
    pub(crate) fn attach(&mut self, vars: &Variables) {
        self.detach();
        self.usage = Some(vars.usage.clone());
        let size = std::mem::take(&mut self.chars);
        if size <= self.remaining() {
            self.account(size);
        } else {
            self.restore_strings(&self.strings.clone());
        }
    }
    pub(crate) fn detach(&mut self) {
        if let Some(usage) = self.usage.take() {
            usage.replace(self.chars, 0);
        }
    }
    pub fn get(&self, index: i32) -> i32 {
        self.nums.get(index as usize).copied().unwrap_or_default()
    }
    pub fn get_str(&self, index: i32) -> &str {
        self.strings.get(index as usize).map_or("", AsRef::as_ref)
    }
    pub fn set(&mut self, index: i32, value: i32) {
        if (index as usize) < Self::TOTAL_SLOTS && self.get(index) != value {
            Arc::make_mut(&mut self.nums)[index as usize] = value;
        }
    }
    pub fn set_str(&mut self, index: i32, value: &str) {
        if index as usize >= Self::TOTAL_SLOTS {
            return;
        }
        let old = self.get_str(index);
        let len = units(old);
        let next = prefix(value, self.remaining() + len);
        if old == next {
            return;
        }
        self.account(self.chars - len + units(next));
        Arc::make_mut(&mut self.strings)[index as usize] = next.into();
    }
    pub fn nums(&self) -> &[i32] {
        &self.nums
    }
    pub fn strings(&self) -> &[Arc<str>] {
        &self.strings
    }
    pub fn snapshot_nums(&self) -> Vec<i32> {
        self.nums.to_vec()
    }
    pub fn snapshot_strings(&self) -> Vec<String> {
        self.strings.iter().map(ToString::to_string).collect()
    }
    pub fn copy_from(&mut self, other: &Self) {
        self.nums = other.nums.clone();
        if other.chars <= self.remaining() + self.chars {
            self.strings = other.strings.clone();
            self.account(other.chars);
        } else {
            self.restore_strings(&other.strings);
        }
    }
    pub fn restore(&mut self, nums: &[i32], strings: &[String]) {
        self.nums = EMPTY_NUMS.clone();
        for (index, &value) in nums.iter().take(Self::TOTAL_SLOTS).enumerate() {
            self.set(index as i32, value);
        }
        self.restore_strings(strings);
    }
    fn restore_strings(&mut self, strings: &[impl AsRef<str>]) {
        self.strings = EMPTY_STRINGS.clone();
        self.account(0);
        for (index, value) in strings.iter().take(Self::TOTAL_SLOTS).enumerate() {
            if self.remaining() == 0 {
                break;
            }
            self.set_str(index as i32, value.as_ref());
        }
    }
}
