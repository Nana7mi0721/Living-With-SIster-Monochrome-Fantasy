use lwsmf_vm::{PictureAction, PictureCmd};
use std::collections::BTreeMap;

#[derive(Clone, Default, PartialEq, Eq)]
pub struct PictureState(BTreeMap<i32, PictureCmd>);

fn unit(value: i32) -> i32 {
    if value > 100_000 {
        value & 65535
    } else {
        value
    }
}
fn arg(cmd: &PictureCmd, index: usize, default: i32) -> i32 {
    cmd.args.get(index).copied().unwrap_or(default)
}

impl PictureState {
    pub fn iter(&self) -> impl Iterator<Item = &PictureCmd> {
        self.0.values()
    }

    pub fn apply(&mut self, mut cmd: PictureCmd) {
        match cmd.action {
            PictureAction::Erase => {
                self.0.remove(&cmd.number);
                return;
            }
            PictureAction::DelayReset => return,
            PictureAction::Move => {
                let Some(prev) = self.0.get(&cmd.number) else {
                    return;
                };
                if cmd.file.is_empty() {
                    cmd.file.clone_from(&prev.file);
                }
                if cmd.text.is_empty() {
                    cmd.text.clone_from(&prev.text);
                }
                if cmd.args.is_empty() {
                    cmd.args.clone_from(&prev.args);
                }
            }
            _ => (),
        }
        self.0.insert(cmd.number, cmd);
    }
    pub fn erase_span(&mut self, first: i32, last: i32) {
        self.0.retain(|number, _| !(first..=last).contains(number));
    }
    pub fn get(&self, number: i32) -> Option<&PictureCmd> {
        self.0.get(&number)
    }
    pub fn values(&self) -> impl ExactSizeIterator<Item = &PictureCmd> {
        self.0.values()
    }
    pub fn query(&self, number: i32, field: i32, pointer: (i32, i32)) -> Option<i32> {
        let entry = self.get(number);
        if field == 9 {
            return Some(entry.is_some() as i32);
        }
        if field == 8 && entry.is_none() {
            return Some(-1);
        }
        let cmd = entry?;
        let x = unit(arg(cmd, 5, 0));
        let y = unit(arg(cmd, 6, 0));
        let scale = unit(arg(cmd, 7, 100));
        match field {
            0 => Some(x),
            1 => Some(y),
            2 | 3 => Some(scale),
            4 => Some(arg(cmd, 9, 0)),
            5 => Some(0),
            10 => Some(if matches!(cmd.kind, 2 | 4) { 1 } else { -1 }),
            8 => {
                if !(0..crate::patches::SAVE_LABEL_PICTURE_FIRST).contains(&number) {
                    return Some(
                        ((0..1024).contains(&pointer.0) && (0..576).contains(&pointer.1)) as i32,
                    );
                }
                let (width, height) = (arg(cmd, 1, 0), arg(cmd, 2, 0));
                let (width, height) =
                    if matches!(cmd.kind, 2 | 4) || (cmd.kind == 3 && width > 2 && height > 2) {
                        (width.max(0), height.max(0))
                    } else {
                        (420, 140)
                    };
                let factor = if scale == 0 {
                    1.0
                } else {
                    scale.unsigned_abs() as f32 / 100.0
                };
                let (width, height) = (width as f32 * factor, height as f32 * factor);
                let left = x as f32
                    - match cmd.anchor {
                        1 | 5 | 6 => width * 0.5,
                        3 | 4 => width,
                        _ => 0.0,
                    };
                let top = y as f32
                    - match cmd.anchor {
                        1 => height * 0.5,
                        2 | 4 | 6 => height,
                        _ => 0.0,
                    };
                Some(
                    ((left..left + width).contains(&(pointer.0 as f32))
                        && (top..top + height).contains(&(pointer.1 as f32)))
                        as i32,
                )
            }
            _ => None,
        }
    }
}
