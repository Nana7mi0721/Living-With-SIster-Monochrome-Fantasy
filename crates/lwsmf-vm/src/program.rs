//! Control targets point after markers. Closing a block also closes any
//! unmatched inner blocks, independent of the serialized branch depth.

pub use lwsmf_format::lwsbin::{MoveRoute, Program, RouteCommand, RunCondition, Slot};
use std::{collections::HashMap, ops::Deref, sync::Arc};

pub const COMMON_SELF_BASE: i32 = 600;
pub const MAP_SELF_BASE: i32 = 100;
pub const NO_RETURN_VALUE: u32 = u32::MAX;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BlockKind {
    Condition,
    Choices,
    Loop,
}

#[derive(Debug)]
pub struct Block {
    pub head: usize,
    pub kind: BlockKind,
    pub cases: Vec<(i32, usize)>,
    pub else_pc: Option<usize>,
    pub cancel_pc: Option<usize>,
    pub end_target: usize,
}
impl Block {
    pub fn case_target(&self, case_id: i32) -> Option<usize> {
        self.cases
            .iter()
            .find(|(key, _)| *key == case_id)
            .map(|&(_, target)| target)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Control {
    None,
    Block(usize),
    Case(usize),
    LoopEnd(usize),
    LabelJump,
}

#[derive(Debug)]
pub struct CompiledProgram {
    source: Arc<Program>,
    pub control_map: Vec<Control>,
    pub blocks: Vec<Block>,
    pub labels: HashMap<Arc<str>, usize>,
}

impl Deref for CompiledProgram {
    type Target = Program;
    fn deref(&self) -> &Program {
        &self.source
    }
}

impl CompiledProgram {
    pub fn source(&self) -> &Arc<Program> {
        &self.source
    }
    pub fn new(source: Arc<Program>) -> Self {
        use BlockKind::*;
        let len = source.slots.len();
        let mut control_map = vec![Control::None; len];
        let mut blocks = Vec::new();
        let mut open: Vec<usize> = Vec::new();
        let mut labels = HashMap::new();
        for (pc, slot) in source.slots.iter().enumerate() {
            match slot.opcode {
                102 | 111 | 112 | 170 | 179 => {
                    let kind = match slot.opcode {
                        102 => Choices,
                        111 | 112 => Condition,
                        _ => Loop,
                    };
                    control_map[pc] = Control::Block(blocks.len());
                    open.push(blocks.len());
                    blocks.push(Block {
                        head: pc,
                        kind,
                        cases: Vec::new(),
                        else_pc: None,
                        cancel_pc: None,
                        end_target: len,
                    });
                }
                401 | 402 | 420 | 421 | 498 | 499 => {
                    let Some(position) = open.iter().rposition(|&index| {
                        let kind = blocks[index].kind;
                        match slot.opcode {
                            402 | 421 => kind == Choices,
                            420 => kind == Condition,
                            498 => kind == Loop,
                            _ => kind != Loop,
                        }
                    }) else {
                        continue;
                    };
                    let index = open[position];
                    control_map[pc] = if slot.opcode == 498 {
                        Control::LoopEnd(index)
                    } else {
                        Control::Case(index)
                    };
                    match slot.opcode {
                        401 | 402 => blocks[index].cases.push((slot.arg(0), pc + 1)),
                        420 => blocks[index].else_pc = Some(pc + 1),
                        421 => blocks[index].cancel_pc = Some(pc + 1),
                        _ => {
                            for inner in open.drain(position..) {
                                blocks[inner].end_target = pc + 1;
                            }
                        }
                    }
                }
                212 => {
                    labels.insert(slot.strings.first().cloned().unwrap_or_default(), pc + 1);
                }
                213 => control_map[pc] = Control::LabelJump,
                _ => (),
            }
        }
        Self {
            source,
            control_map,
            blocks,
            labels,
        }
    }
}

pub(crate) trait Operands {
    fn arg(&self, index: usize) -> i32;
    fn text(&self, index: usize) -> &str;
}
impl Operands for Slot {
    fn arg(&self, index: usize) -> i32 {
        self.params.get(index).copied().unwrap_or_default()
    }
    fn text(&self, index: usize) -> &str {
        self.strings.get(index).map_or("", AsRef::as_ref)
    }
}

pub fn flattened(command: &RouteCommand) -> Vec<i32> {
    command
        .u32_args
        .iter()
        .chain(&command.u8_args)
        .copied()
        .collect()
}
