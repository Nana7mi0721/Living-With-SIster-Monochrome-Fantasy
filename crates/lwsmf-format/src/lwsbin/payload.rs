//! LEB128 words are canonical unsigned bit patterns, even for signed fields. Budgets are shared by all pages in a record.

use super::{CommonEventHeader, MapHeader, ProgramBinaryCodec};
use crate::{common::Reader, Error, Result};
use std::collections::HashMap;
use std::sync::Arc;

const MAX_ARGS: usize = 4096;
const MAX_SLOTS: usize = 128 * 1024;
const MAX_PAGES: usize = 16 * 1024;
const EVENT_PAGES: usize = 1024;
const NESTING: usize = 256;

#[derive(Debug, Clone, Copy)]
pub struct RunCondition {
    pub trigger: i32,
    pub variable: i32,
    pub operator: i32,
    pub value: i32,
}

#[derive(Debug, Clone)]
pub struct Arguments {
    pub numeric_count: usize,
    pub string_count: usize,
    pub names: Vec<Arc<str>>,
    pub defaults: Vec<i32>,
    pub special_spec: Vec<i32>,
    pub string_pages: Vec<Vec<Arc<str>>>,
    pub value_pages: Vec<Vec<i32>>,
}

#[derive(Debug, Clone)]
pub struct CommonEvent {
    pub args: Option<Arguments>,
    pub program: Program,
}

#[derive(Debug, Clone)]
pub struct Program {
    pub id: i32,
    pub title: Arc<str>,
    pub condition: RunCondition,
    pub return_value_id: u32,
    pub self_base: i32,
    pub slots: Vec<Slot>,
}

#[derive(Debug, Clone)]
pub struct Slot {
    pub opcode: i32,
    pub branch_depth: usize,
    pub params: Vec<i32>,
    pub strings: Vec<Arc<str>>,
    pub move_route: Option<Box<MoveRoute>>,
}

#[derive(Debug, Clone)]
pub struct MoveRoute {
    pub animation_frequency: i32,
    pub behavior_options: i32,
    pub move_frequency: i32,
    pub mode: i32,
    pub move_speed: i32,
    pub options: i32,
    pub commands: Vec<RouteCommand>,
}

#[derive(Debug, Clone)]
pub struct RouteCommand {
    pub kind: i32,
    pub u32_args: Vec<i32>,
    pub u8_args: Vec<i32>,
}

#[derive(Debug, Clone)]
pub struct ParsedMap {
    pub id: i32,
    pub file: Arc<str>,
    pub name: Arc<str>,
    pub width: i32,
    pub height: i32,
    pub tileset_id: i32,
    pub programs: Vec<Program>,
    pub events: Vec<MapEvent>,
}

#[derive(Debug, Clone)]
pub struct MapEvent {
    pub id: i32,
    pub name: Arc<str>,
    pub x: i32,
    pub y: i32,
    pub page_count: usize,
    pub graphic: Arc<str>,
    pub pages: Vec<Option<MapPage>>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MapTrigger {
    ActionKey,
    Autorun,
    Parallel,
    PlayerTouch,
    Unknown,
}

#[derive(Debug, Clone)]
pub struct MapPage {
    pub graphic: Arc<str>,
    pub trigger: MapTrigger,
    pub direction: i32,
    pub behavior_options: i32,
    pub collision_width: i32,
    pub collision_height: i32,
    pub real_instructions: usize,
    pub conditions: [PageCondition; 4],
    pub program_index: Option<usize>,
}

#[derive(Debug, Clone, Copy, Default)]
pub struct PageCondition {
    pub enabled: bool,
    pub operator: i32,
    pub variable: i32,
    pub value: i32,
}

pub(super) struct Payload<'a> {
    index: &'a ProgramBinaryCodec,
    data: Reader<'a>,
    slots: usize,
    commands: usize,
    values: usize,
}

impl<'a> Payload<'a> {
    pub(super) fn new(index: &'a ProgramBinaryCodec, bytes: &'a [u8]) -> Self {
        Self {
            index,
            data: Reader(bytes),
            slots: MAX_SLOTS,
            commands: 65536,
            values: 2_000_000,
        }
    }

    fn word(&mut self) -> Result<u32> {
        let mut result = 0;
        for shift in (0..=28).step_by(7) {
            let byte = self.data.byte()?;
            if (shift == 28 && byte > 15) || (shift != 0 && byte == 0) {
                return Err(Error::Invalid("LEB128 word"));
            }
            result |= u32::from(byte & 127) << shift;
            if byte < 128 {
                return Ok(result);
            }
        }
        Err(Error::Invalid("LEB128 word"))
    }

    fn int(&mut self) -> Result<i32> {
        Ok(self.word()? as i32)
    }
    fn text(&mut self) -> Result<Arc<str>> {
        self.index.string_at(self.word()?)
    }

    fn bounded(&mut self, limit: usize) -> Result<usize> {
        let value = self.word()? as usize;
        if value > limit {
            return Err(Error::Limit("program field"));
        }
        Ok(value)
    }

    fn charge(&mut self, count: usize, stride: usize) -> Result<usize> {
        if count > self.values || count > self.data.0.len() / stride {
            return Err(Error::Invalid("program count"));
        }
        self.values -= count;
        Ok(count)
    }

    fn count(&mut self, limit: usize, stride: usize) -> Result<usize> {
        let count = self.bounded(limit)?;
        self.charge(count, stride)
    }

    fn list<Item>(&mut self, read: fn(&mut Self) -> Result<Item>) -> Result<Vec<Item>> {
        (0..self.count(MAX_ARGS, 1)?).map(|_| read(self)).collect()
    }

    fn strings(&mut self) -> Result<Vec<Arc<str>>> {
        self.list(Self::text)
    }
    fn words(&mut self) -> Result<Vec<i32>> {
        self.list(Self::int)
    }

    fn arguments(&mut self) -> Result<Option<Arguments>> {
        if self.bounded(1)? == 0 {
            return Ok(None);
        }
        Ok(Some(Arguments {
            numeric_count: self.bounded(255)?,
            string_count: self.bounded(255)?,
            names: self.strings()?,
            defaults: self.words()?,
            special_spec: self.words()?,
            string_pages: self.list(Self::strings)?,
            value_pages: self.list(Self::words)?,
        }))
    }

    fn route(&mut self) -> Result<MoveRoute> {
        let mut route = MoveRoute {
            animation_frequency: self.int()?,
            behavior_options: self.int()?,
            move_frequency: self.int()?,
            mode: self.int()?,
            move_speed: self.int()?,
            options: self.int()?,
            commands: Vec::new(),
        };
        let count = self.count(self.commands, 3)?;
        self.commands -= count;
        for _ in 0..count {
            route.commands.push(RouteCommand {
                kind: self.int()?,
                u32_args: self.words()?,
                u8_args: self.words()?,
            });
        }
        Ok(route)
    }

    fn program(&mut self, id: i32, title: Arc<str>, condition: RunCondition) -> Result<Program> {
        let return_value_id = self.word()?;
        let self_base = self.int()?;
        let count = self.count(self.slots, 4)?;
        self.slots -= count;
        let mut slots = Vec::with_capacity(count);
        let mut loops = Vec::new();
        for _ in 0..count {
            let opcode = self.int()?;
            let branch_depth = self.bounded(NESTING)?;
            let tag = self.bounded(MAX_ARGS * 2 + 1)?;
            let params = (0..self.charge(tag >> 1, 1)?)
                .map(|_| self.int())
                .collect::<Result<_>>()?;
            let strings = self.strings()?;
            let move_route = if tag & 1 != 0 {
                Some(Box::new(self.route()?))
            } else {
                None
            };
            slots.push(Slot {
                opcode,
                branch_depth,
                params,
                strings,
                move_route,
            });
            match opcode {
                111 | 112 | 102 | 170 | 179 => {
                    if loops.len() == NESTING {
                        return Err(Error::Limit("block nesting"));
                    }
                    loops.push(matches!(opcode, 170 | 179));
                }
                498 | 499 => {
                    if let Some(top) = loops
                        .iter()
                        .rposition(|&is_loop| is_loop == (opcode == 498))
                    {
                        loops.truncate(top);
                    }
                }
                _ => {}
            }
        }
        Ok(Program {
            id,
            title,
            condition,
            return_value_id,
            self_base,
            slots,
        })
    }

    pub(super) fn common(mut self, header: &CommonEventHeader) -> Result<CommonEvent> {
        let args = self.arguments()?;
        let program = self.program(header.id, header.title.clone(), header.condition)?;
        self.data.finish()?;
        Ok(CommonEvent { args, program })
    }

    fn page(&mut self, index: usize) -> Result<MapPage> {
        let graphic = self.text()?;
        let trigger = match self.int()? {
            0 => MapTrigger::ActionKey,
            1 => MapTrigger::Autorun,
            2 => MapTrigger::Parallel,
            3 => MapTrigger::PlayerTouch,
            _ => MapTrigger::Unknown,
        };
        let direction = self.int()?;
        let behavior_options = self.int()?;
        let collision_width = self.int()?;
        let collision_height = self.int()?;
        let real_instructions = self.bounded(MAX_SLOTS)?;
        let mut conditions: [PageCondition; 4] = Default::default();
        let count = self.count(conditions.len(), 4)?;
        for item in &mut conditions[..count] {
            *item = PageCondition {
                enabled: self.bounded(1)? != 0,
                operator: self.int()?,
                variable: self.int()?,
                value: self.int()?,
            };
        }
        Ok(MapPage {
            graphic,
            trigger,
            direction,
            behavior_options,
            collision_width,
            collision_height,
            real_instructions,
            conditions,
            program_index: (real_instructions > 0).then_some(index),
        })
    }

    pub(super) fn map(mut self, header: &MapHeader) -> Result<ParsedMap> {
        let mut map = ParsedMap {
            id: header.id,
            file: header.file.clone(),
            name: self.text()?,
            width: self.int()?,
            height: self.int()?,
            tileset_id: self.int()?,
            programs: Vec::new(),
            events: Vec::new(),
        };
        let count = self.count(MAX_PAGES, 22)?;
        let mut by_id = HashMap::new();
        let mut remaining = MAX_PAGES;
        for index in 0..count {
            let id = self.int()?;
            let title = self.text()?;
            let name = self.text()?;
            let condition = RunCondition {
                trigger: self.int()?,
                variable: self.int()?,
                operator: self.int()?,
                value: self.int()?,
            };
            let page_count = self.bounded(EVENT_PAGES)?;
            let page_index = self.int()?;
            if !(-1..EVENT_PAGES as i32).contains(&page_index) {
                return Err(Error::Invalid("page index"));
            }
            let (x, y) = (self.int()?, self.int()?);
            let page = self.page(index)?;
            map.programs.push(self.program(id, title, condition)?);
            let event_index = *by_id.entry(id).or_insert_with(|| {
                map.events.push(MapEvent {
                    id,
                    name,
                    x,
                    y,
                    page_count,
                    graphic: page.graphic.clone(),
                    pages: Vec::new(),
                });
                map.events.len() - 1
            });
            let event = &mut map.events[event_index];
            let size = event.page_count.max((page_index + 1) as usize);
            if size > event.pages.len() {
                remaining = remaining
                    .checked_sub(size - event.pages.len())
                    .ok_or(Error::Limit("total map pages"))?;
                event.pages.resize_with(size, || None);
            }
            if page_index >= 0 {
                event.pages[page_index as usize] = Some(page);
            }
        }
        self.data.finish()?;
        Ok(map)
    }
}
