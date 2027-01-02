//! Negative row and column selectors are commands, not addresses. Counts and
//! typed cells shadow immutable file data without expanding sparse tables.

use crate::Result;
use lwsmf_format::database::{Container, GameDatabase as Tables, Table};
use lwsmf_vm::{DbContainer, DbDirection, DbOp, DbValue, EventVm, Magic};
use std::{collections::HashMap, path::Path, rc::Rc, sync::Arc};

pub const ROW_COUNT_QUERY: i32 = -1;
pub const ROW_COUNT_SET: i32 = -2;
pub const FIRST_EMPTY_COLUMN: i32 = -1;
pub const ROW_CLEAR_COLUMN: i32 = -2;
pub const EXTENSION_ROW_BASE: i32 = 100;
pub const MAX_ROW_COUNT: i32 = 100_000;
pub const MAX_COLUMN_INDEX: i32 = 4096;
pub const MAX_OVERLAY_ENTRIES: usize = 200_000;
pub const MAX_OVERLAY_TEXT_CHARS: usize = EventVm::MAX_STRING_CHARS;
pub const MAX_OVERLAY_TOTAL_TEXT_BYTES: usize = 64 * 1024 * 1024;
pub const MAX_FIRST_EMPTY_STEPS: usize = 100_000;
const WINDOW_SKIN: &str = "SystemFile/WindowBase.png";

type Key = (u8, i32, i32, i32);
pub type StepBudgetCharge = Rc<dyn Fn(usize) -> bool>;

#[derive(Default, Clone, PartialEq, Eq)]
pub struct Overlays {
    counts: HashMap<(u8, i32), i32>,
    cells: HashMap<Key, DbValue>,
    text_bytes: usize,
}

impl Overlays {
    pub fn counts(&self) -> impl Iterator<Item = ((u8, i32), i32)> + '_ {
        self.counts.iter().map(|(&key, &value)| (key, value))
    }

    pub fn cells(&self) -> impl Iterator<Item = (Key, &DbValue)> {
        self.cells.iter().map(|(&key, value)| (key, value))
    }
}

#[derive(Default, Clone)]
pub struct GameDatabase {
    base: Arc<Tables>,
    overlays: Overlays,
    pub step_budget_charge: Option<StepBudgetCharge>,
}

fn text_bytes(value: &DbValue) -> usize {
    match value {
        DbValue::Str(text) => text.encode_utf16().count() * 2,
        _ => 0,
    }
}

impl GameDatabase {
    pub fn new(base: Tables) -> Self {
        Self {
            base: Arc::new(base),
            ..Self::default()
        }
    }

    pub fn load(path: &Path, project_dir: Option<&Path>) -> Result<Self> {
        Ok(Self::new(Tables::load(path, project_dir)?))
    }

    pub fn snapshot_overlays(&self) -> Overlays {
        self.overlays.clone()
    }
    pub fn restore_overlays(&mut self, overlays: Overlays) {
        self.overlays = overlays;
    }
    pub fn clear_overlays(&mut self) {
        self.overlays = Overlays::default();
    }

    fn container(&self, kind: DbContainer) -> Option<&Container> {
        match kind {
            DbContainer::CData => self.base.cdata.as_ref(),
            DbContainer::Data => self.base.database.as_ref(),
            DbContainer::Sys => self.base.system.as_ref(),
        }
    }

    fn table(&self, kind: DbContainer, ty: i32) -> Option<&Table> {
        self.container(kind)?.types.get(ty as usize)
    }

    pub fn row_count(&self, kind: DbContainer, ty: i32) -> i32 {
        self.overlays
            .counts
            .get(&(kind as u8, ty))
            .copied()
            .unwrap_or_else(|| {
                self.table(kind, ty)
                    .map_or(0, |table| table.rows.len() as i32)
            })
    }

    pub fn execute(&mut self, op: &DbOp) -> Option<DbValue> {
        let kind = op.container;
        let (mut ty, mut column) = (op.db_type, op.item_id);
        if kind != DbContainer::Sys && (op.type_label.is_some() || op.field_label.is_some()) {
            if let Some(container) = self.container(kind) {
                let indices = container.resolve_labels(
                    ty as usize,
                    column as usize,
                    op.type_label.as_deref().unwrap_or(""),
                    op.field_label.as_deref().unwrap_or(""),
                );
                (ty, column) = (indices.0 as i32, indices.1 as i32);
            }
        }
        let row = op.data_id;
        if op.direction == DbDirection::Read {
            let wants_text = op
                .destination
                .is_some_and(|raw| Magic::decode(raw).is_string_slot());
            return self.read_cell(kind, ty, row, column, wants_text);
        }
        if row == ROW_COUNT_SET {
            if let Some(DbValue::Num(count)) = op.source {
                self.set_row_count(kind, ty, count);
            }
        } else if column == ROW_CLEAR_COLUMN {
            self.clear_row(kind, ty, row);
        } else if let Some(value) = &op.source {
            let value = match value {
                DbValue::Num(operand) if op.op != 0 => {
                    let current = self.number(kind, ty, row, column).unwrap_or(0);
                    DbValue::Num(match op.op {
                        1..=5 => EventVm::binary_op(op.op - 1, current, *operand),
                        6 => current.max(*operand),
                        7 => current.min(*operand),
                        _ => *operand,
                    })
                }
                other => other.clone(),
            };
            self.set(kind, ty, row, column, value);
        }
        None
    }

    pub fn read(&self, kind: DbContainer, ty: i32, row: i32, column: i32) -> Option<DbValue> {
        self.read_cell(kind, ty, row, column, false)
    }

    pub fn number(&self, kind: DbContainer, ty: i32, row: i32, column: i32) -> Option<i32> {
        match self.read(kind, ty, row, column)? {
            DbValue::Num(value) => Some(value),
            _ => None,
        }
    }

    pub fn read_text(&self, kind: DbContainer, ty: i32, row: i32, column: i32) -> &str {
        if let Some(DbValue::Str(text)) = self.overlays.cells.get(&(kind as u8, ty, row, column)) {
            return text;
        }
        if (kind, ty, row, column) == (DbContainer::Data, 18, 0, 24) {
            return WINDOW_SKIN;
        }
        self.table(kind, ty)
            .and_then(|table| table.text(row as usize, column as usize))
            .unwrap_or_default()
    }

    pub fn db_text(&self, kind: i32, ty: i32, row: i32, column: i32) -> String {
        let kind = match kind {
            2 => DbContainer::Data,
            1 => DbContainer::Sys,
            _ => DbContainer::CData,
        };
        match self.read(kind, ty, row, column) {
            Some(DbValue::Num(value)) => value.to_string(),
            Some(DbValue::Str(value)) => value,
            None => String::new(),
        }
    }

    fn read_cell(
        &self,
        kind: DbContainer,
        ty: i32,
        row: i32,
        column: i32,
        text: bool,
    ) -> Option<DbValue> {
        let count = self.row_count(kind, ty);
        if row == ROW_COUNT_QUERY {
            return Some(DbValue::Num(count));
        }
        if column == FIRST_EMPTY_COLUMN {
            return Some(DbValue::Num(self.first_empty(kind, ty)));
        }
        let empty = || {
            if text {
                DbValue::Str(String::new())
            } else {
                DbValue::Num(0)
            }
        };
        if column < 0 {
            return Some(empty());
        }
        if let Some(value) = self.overlays.cells.get(&(kind as u8, ty, row, column)) {
            return Some(value.clone());
        }
        match (kind, ty, row, column) {
            (DbContainer::CData, 18, 97, 0) => return Some(DbValue::Num(32)),
            (DbContainer::CData, 18, 98, 0) => return Some(DbValue::Num(24)),
            (DbContainer::Data, 18, 0, 24) => return Some(DbValue::Str(WINDOW_SKIN.into())),
            _ => (),
        }
        let table = self.table(kind, ty);
        if let Some(table) = table.filter(|_| (0..count).contains(&row)) {
            if let Some(value) = table.number(row as usize, column as usize) {
                return Some(DbValue::Num(value));
            }
            if let Some(value) = table.text(row as usize, column as usize) {
                return Some(DbValue::Str(value.into()));
            }
        }
        (row >= EXTENSION_ROW_BASE
            || (row >= 0 && self.overlays.counts.contains_key(&(kind as u8, ty)))
            || table.is_some_and(|table| column as usize >= table.fields.len()))
        .then(empty)
    }

    pub fn set_row_count(&mut self, kind: DbContainer, ty: i32, count: i32) {
        let count = count.clamp(0, MAX_ROW_COUNT);
        let key = (kind as u8, ty);
        if self.overlays.counts.len() >= MAX_OVERLAY_ENTRIES
            && !self.overlays.counts.contains_key(&key)
        {
            return;
        }
        let previous = self.row_count(kind, ty);
        self.overlays.counts.insert(key, count);
        if count >= previous && self.overlays.cells.len() < 128 {
            let strings = self
                .overlays
                .cells
                .values()
                .filter(|cell| matches!(cell, DbValue::Str(_)))
                .count();
            if strings < 64 && self.overlays.cells.len() - strings < 64 {
                return;
            }
        }
        self.overlays
            .cells
            .retain(|&(container, table, row, _), value| {
                let keep = (container, table) != key || row < count;
                if !keep {
                    self.overlays.text_bytes -= text_bytes(value);
                }
                keep
            });
    }

    pub fn set(
        &mut self,
        kind: DbContainer,
        ty: i32,
        row: i32,
        column: i32,
        mut value: DbValue,
    ) -> bool {
        if row < 0 || !(0..=MAX_COLUMN_INDEX).contains(&column) {
            return false;
        }
        let key = (kind as u8, ty, row, column);
        let old = self.overlays.cells.get(&key);
        if old.is_none() && self.overlays.cells.len() >= MAX_OVERLAY_ENTRIES {
            return false;
        }
        if let Some(table) = self.table(kind, ty) {
            if let Some(field) = table.fields.get(column as usize) {
                match (&value, field.is_string()) {
                    (DbValue::Str(text), false) => {
                        let Ok(number) = text.trim().parse() else {
                            return false;
                        };
                        value = DbValue::Num(number);
                    }
                    (DbValue::Num(_), true) => {
                        let text = match old {
                            Some(DbValue::Str(text)) => text.as_str(),
                            _ => table.text(row as usize, column as usize).unwrap_or(""),
                        };
                        if !text.is_empty() {
                            return false;
                        }
                    }
                    _ => (),
                }
            }
        }
        let used = self.overlays.text_bytes - old.map_or(0, text_bytes);
        if let DbValue::Str(text) = &mut value {
            let mut remaining =
                MAX_OVERLAY_TEXT_CHARS.min((MAX_OVERLAY_TOTAL_TEXT_BYTES - used) / 2);
            if remaining == 0 {
                return false;
            }
            if text.len() > remaining {
                if let Some((index, _)) = text.char_indices().find(|(_, ch)| {
                    if ch.len_utf16() > remaining {
                        return true;
                    }
                    remaining -= ch.len_utf16();
                    false
                }) {
                    text.truncate(index);
                }
            }
        }
        self.overlays.text_bytes = used + text_bytes(&value);
        self.overlays.cells.insert(key, value);
        true
    }

    pub fn clear_row(&mut self, kind: DbContainer, ty: i32, row: i32) {
        if row < 0 {
            return;
        }
        let Some(table) = self.table(kind, ty) else {
            return;
        };
        let fields = table.fields.len();
        let defaults: Vec<_> = (0..fields)
            .filter_map(|column| {
                if table.number(row as usize, column).unwrap_or(0) != 0 {
                    Some((column, DbValue::Num(0)))
                } else if !table.text(row as usize, column).unwrap_or("").is_empty() {
                    Some((column, DbValue::Str(String::new())))
                } else {
                    None
                }
            })
            .collect();
        for column in 0..fields as i32 {
            if let Some(old) = self.overlays.cells.remove(&(kind as u8, ty, row, column)) {
                self.overlays.text_bytes -= text_bytes(&old);
            }
        }
        for (column, value) in defaults {
            self.set(kind, ty, row, column as i32, value);
        }
    }

    pub fn first_empty(&self, kind: DbContainer, ty: i32) -> i32 {
        let Some(table) = self
            .table(kind, ty)
            .filter(|table| !table.fields.is_empty())
        else {
            return 0;
        };
        let limit = self.row_count(kind, ty).min(MAX_ROW_COUNT);
        let charge = |cost| {
            self.step_budget_charge
                .as_ref()
                .is_none_or(|hook| hook(cost))
        };
        let (mut total, mut pending) = (0, 0);
        for row in 0..limit {
            let mut empty = true;
            for (column, field) in table.fields.iter().enumerate() {
                total += 1;
                pending += 1;
                if total > MAX_FIRST_EMPTY_STEPS {
                    charge(pending);
                    return limit;
                }
                let overlay = self
                    .overlays
                    .cells
                    .get(&(kind as u8, ty, row, column as i32));
                empty = match (field.is_string(), overlay) {
                    (true, Some(DbValue::Str(text))) => text.is_empty(),
                    (false, Some(DbValue::Num(num))) => *num == 0,
                    (true, _) => table.text(row as usize, column).unwrap_or("").is_empty(),
                    (false, _) => table.number(row as usize, column).unwrap_or(0) == 0,
                };
                if !empty {
                    break;
                }
            }
            if empty {
                charge(pending);
                return row;
            }
            if row % 256 == 255 {
                if !charge(pending) {
                    return limit;
                }
                pending = 0;
            }
        }
        if pending > 0 {
            charge(pending);
        }
        limit
    }

    pub fn seed_battle(&mut self, party: i32, enemies: i32) -> usize {
        let mut written = 0;
        for (ty, row, column, value) in [
            (18, 4, 0, party),
            (18, 69, 0, enemies),
            (7, 0, 0, 1),
            (8, 0, 0, 1),
            (8, 1, 0, 1),
            (8, 2, 0, 1),
        ] {
            written += self.set(DbContainer::CData, ty, row, column, DbValue::Num(value)) as usize;
        }
        let columns = (47..55).chain([20, 21, 22, 23, 24, 25, 26, 27, 28, 9, 10, 4]);
        for (column, value) in columns.zip([
            3, 4, 6, 7, 0, 0, 0, 0, 100, 100, 50, 50, 20, 15, 10, 30, 30, 20, 10, 10,
        ]) {
            written += self.set(DbContainer::CData, 0, 12, column, DbValue::Num(value)) as usize;
        }
        for (row, label) in [
            "蓄力",
            "防御",
            "强斩",
            "反击",
            "普通攻击",
            "普通攻击",
            "普通攻击",
            "普通攻击",
        ]
        .into_iter()
        .enumerate()
        {
            written += self.set(
                DbContainer::CData,
                19,
                row as i32,
                0,
                DbValue::Str(label.into()),
            ) as usize;
        }
        written
    }
}
