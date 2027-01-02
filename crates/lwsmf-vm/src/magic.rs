//! The upper nibble is transparent only for self and numeric addresses.
//! Opaque words retain all bits, including negative literals and packed data.

use crate::Variables;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MagicKind {
    Literal,
    SelfVar,
    Var,
    StrVar,
    SysVar,
    Opaque,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Magic {
    pub raw: i32,
    pub kind: MagicKind,
    pub index: i32,
}

impl Magic {
    pub const SELF_BASE: i32 = 1_000_000;
    pub const VAR_BASE: i32 = 2_000_000;
    pub const STR_BASE: i32 = 3_000_000;
    pub const SYS_BASE: i32 = 9_000_000;
    pub const SELF_GROUP_STRIDE: i32 = 100_000;
    pub const SELF_SLOTS_PER_GROUP: i32 = 100;
    pub const SELF_GROUPS: i32 = 10;
    pub const SELF_ARG_BASE: i32 = 600;
    pub const SYS_STR_OFFSET: i32 = 100_000;

    pub fn decode(raw: i32) -> Self {
        use MagicKind::*;
        let body = raw & 0x0fff_ffff;
        let (kind, index) = match body {
            1_000_000..=1_999_999 => (SelfVar, Self::self_slot(body)),
            2_000_000..=2_999_999 => (Var, body - Self::VAR_BASE),
            _ if raw != body => (Opaque, 0),
            0..=999_999 => (Literal, body),
            3_000_000..=3_999_999 => (StrVar, body - Self::STR_BASE),
            9_000_000..=9_999_999 => (SysVar, body - Self::SYS_BASE),
            _ => (Opaque, 0),
        };
        Self { raw, kind, index }
    }

    pub fn self_slot(value: i32) -> i32 {
        let offset = value.wrapping_sub(Self::SELF_BASE).max(0);
        let group = offset / Self::SELF_GROUP_STRIDE;
        let slot = offset % Self::SELF_GROUP_STRIDE;
        if group == 0 {
            slot % Self::SELF_SLOTS_PER_GROUP
        } else {
            group.min(Self::SELF_GROUPS - 1) * Self::SELF_SLOTS_PER_GROUP + slot
        }
    }

    pub fn flags(self) -> u8 {
        (self.raw as u32 >> 28) as u8
    }
    pub fn is_storage(self) -> bool {
        !matches!(self.kind, MagicKind::Literal | MagicKind::Opaque)
    }
    pub fn is_string(self) -> bool {
        self.kind == MagicKind::StrVar
    }
    pub fn is_sys_str(self) -> bool {
        self.kind == MagicKind::SysVar
            && (Self::SYS_STR_OFFSET..Self::SYS_STR_OFFSET + Variables::MAX_SLOTS as i32)
                .contains(&self.index)
    }
    pub fn is_string_slot(self) -> bool {
        self.is_string()
            || (self.kind == MagicKind::SelfVar && matches!(self.index % 100, 5..=9))
            || self.is_sys_str()
    }
    pub(crate) fn string_index(self) -> i32 {
        if self.is_sys_str() {
            self.index - Self::SYS_STR_OFFSET
        } else {
            self.index
        }
    }
    pub(crate) fn accepts_string(self) -> bool {
        matches!(
            self.kind,
            MagicKind::SelfVar | MagicKind::StrVar | MagicKind::SysVar
        )
    }
}
