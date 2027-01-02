pub mod mod_manager;
pub mod quick_dock;
pub mod save_slots;
pub mod settings;
pub mod transfer;
use crate::{config::ShellConfig, input::InputAction, platform_ffi::SafeAreaInsets, Result};
use lwsmf_render::{DrawList, SdfRect, TextDraw};
use lwsmf_save::SaveState;
pub use mod_manager::ModManagerOverlay;
pub use quick_dock::{HotkeyHintOverlay, QuickDockOverlay, SafeBootOverlay};
pub use save_slots::{Confirmation, SaveSlotOverlay};
pub use settings::SettingsOverlay;
pub use transfer::TransferOverlay;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum OverlayKind {
    QuickDock,
    Settings,
    SaveSlots,
    Mods,
    Transfer,
    Hotkeys,
    SafeBoot,
}
impl OverlayKind {
    pub fn title(self) -> &'static str {
        match self {
            Self::QuickDock => "Quick menu",
            Self::Settings => "Settings",
            Self::SaveSlots => "Save & load",
            Self::Mods => "Mod manager",
            Self::Transfer => "LAN transfer",
            Self::Hotkeys => "Controls",
            Self::SafeBoot => "Recovery",
        }
    }
}
pub enum OverlayAction {
    None,
    SettingsChanged,
    Save,
    Load(Box<SaveState>),
    ExportDiagnostics,
}
#[derive(Clone, Copy, Debug)]
pub struct OverlayContext {
    pub size: [u32; 2],
    pub dpi: f32,
    pub insets: SafeAreaInsets,
}
impl Default for OverlayContext {
    fn default() -> Self {
        Self {
            size: [1024, 576],
            dpi: 1.,
            insets: Default::default(),
        }
    }
}
#[derive(Clone, Copy, Debug)]
pub struct HitRect(pub [f32; 4]);
impl HitRect {
    pub fn contains(self, point: [f32; 2]) -> bool {
        let [left, top, width, height] = self.0;
        (left..left + width).contains(&point[0]) && (top..top + height).contains(&point[1])
    }
}

pub struct OverlayStack {
    layers: Vec<(OverlayKind, usize)>,
    pub config: ShellConfig,
    pub saves: SaveSlotOverlay,
    pub mods: ModManagerOverlay,
    pub transfer: TransferOverlay,
    pub settings: SettingsOverlay,
    pub status: String,
    dock: QuickDockOverlay,
    safe: SafeBootOverlay,
    hints: HotkeyHintOverlay,
}
impl OverlayStack {
    pub fn new(config: ShellConfig, saves: SaveSlotOverlay, mods: ModManagerOverlay) -> Self {
        Self {
            layers: Vec::new(),
            config,
            saves,
            mods,
            transfer: Default::default(),
            settings: SettingsOverlay,
            status: String::new(),
            dock: QuickDockOverlay,
            safe: SafeBootOverlay,
            hints: HotkeyHintOverlay,
        }
    }
    pub fn top(&self) -> Option<OverlayKind> {
        self.layers.last().map(|item| item.0)
    }
    pub fn selected(&self) -> usize {
        self.layers.last().map_or(0, |item| item.1)
    }
    pub fn open(&mut self, kind: OverlayKind) -> Result<()> {
        if self.saves.confirmation().is_some() {
            return Ok(());
        }
        if self.top() == Some(OverlayKind::Transfer) {
            self.transfer.stop()?;
        }
        if kind == OverlayKind::SaveSlots {
            self.saves.refresh()?;
        }
        self.status.clear();
        self.layers.retain(|item| item.0 != kind);
        self.layers.push((kind, 0));
        Ok(())
    }
    pub fn close(&mut self) -> Result<()> {
        self.status.clear();
        if self.saves.confirmation().is_some() {
            self.saves.cancel();
            return Ok(());
        }
        if self.top() == Some(OverlayKind::Transfer) {
            self.transfer.stop()?;
        }
        self.layers.pop();
        Ok(())
    }
    fn rows(&self, kind: OverlayKind) -> Vec<String> {
        match kind {
            OverlayKind::QuickDock => self.dock.rows(),
            OverlayKind::Settings => self.settings.rows(&self.config),
            OverlayKind::SaveSlots => self.saves.rows(),
            OverlayKind::Mods => self.mods.rows(),
            OverlayKind::Transfer => self.transfer.rows(),
            OverlayKind::Hotkeys => self.hints.rows(),
            OverlayKind::SafeBoot => self.safe.rows(self.config.safe_boot.disable_mods),
        }
    }
    pub fn input(&mut self, action: InputAction) -> Result<OverlayAction> {
        use InputAction::*;
        let Some(kind) = self.top() else {
            return Ok(OverlayAction::None);
        };
        let count = self.rows(kind).len();
        let index = &mut self.layers.last_mut().unwrap().1;
        *index = (*index).min(count - 1);
        match action {
            Up => *index = (*index + count - 1) % count,
            Down => *index = (*index + 1) % count,
            Back | CloseOverlay | Drawer => self.close()?,
            Left | Right | Accept => {
                return self.activate(
                    kind,
                    if action == Left {
                        -1
                    } else if action == Right {
                        1
                    } else {
                        0
                    },
                )
            }
            _ => (),
        }
        Ok(OverlayAction::None)
    }
    fn activate(&mut self, kind: OverlayKind, delta: i32) -> Result<OverlayAction> {
        let row = self.selected();
        self.status.clear();
        let step = if delta == 0 { 1 } else { delta };
        match kind {
            OverlayKind::Settings => return Ok(self.settings.change(row, step, &mut self.config)),
            OverlayKind::SaveSlots => {
                if self.saves.confirmation().is_some() {
                    if delta == 0 {
                        if row == 1 {
                            self.saves.confirm()?
                        } else {
                            self.saves.cancel()
                        }
                    }
                } else if self.saves.recovery && row == 0 {
                    if delta == 0 {
                        return Ok(OverlayAction::Load(Box::new(self.saves.resume()?)));
                    }
                } else {
                    match row - usize::from(self.saves.recovery) {
                        0 => {
                            self.saves.selected =
                                (self.saves.selected - 1 + step).rem_euclid(99) + 1
                        }
                        _ if delta != 0 => (),
                        1 => {
                            self.layers.last_mut().unwrap().1 = 0;
                            return Ok(OverlayAction::Save);
                        }
                        2 => return Ok(OverlayAction::Load(Box::new(self.saves.load()?))),
                        3 => {
                            self.saves.delete()?;
                            self.layers.last_mut().unwrap().1 = 0;
                        }
                        4 | 5 => {
                            self.saves
                                .dialog(row == 4 + usize::from(self.saves.recovery))?;
                            self.layers.last_mut().unwrap().1 = 0;
                        }
                        _ => (),
                    }
                }
            }
            OverlayKind::Mods if row >= 2 => {
                let index = row - 2;
                if delta == 0 {
                    self.mods.toggle(index)?
                } else {
                    let target = index
                        .saturating_add_signed(step as isize)
                        .min(self.mods.config.mods.len() - 1);
                    self.mods.reorder(index, target)?;
                    self.layers.last_mut().unwrap().1 = target + 2;
                }
            }
            _ if delta != 0 => (),
            OverlayKind::QuickDock => self.open(QuickDockOverlay::ITEMS[row])?,
            OverlayKind::Transfer if row == 0 => self.transfer.toggle(&self.saves.store)?,
            OverlayKind::SafeBoot => match row {
                0 => {
                    self.config.safe_boot.disable_mods ^= true;
                    return Ok(OverlayAction::SettingsChanged);
                }
                1 => return Ok(OverlayAction::ExportDiagnostics),
                _ => self.open(OverlayKind::Mods)?,
            },
            _ => (),
        }
        Ok(OverlayAction::None)
    }
    pub fn pointer(&mut self, ctx: OverlayContext, point: [f32; 2]) -> Result<OverlayAction> {
        if let Some(kind) = self.top() {
            let layout = Layout::new(
                ctx,
                self.rows(kind).len(),
                self.selected(),
                self.config.display.font_scale,
            );
            if layout.back.contains(point) {
                self.close()?;
            } else if let Some((index, rect)) =
                layout.items.iter().find(|(_, rect)| rect.contains(point))
            {
                self.layers.last_mut().unwrap().1 = *index;
                let adjust = kind == OverlayKind::Settings
                    || (kind == OverlayKind::Mods && *index >= 2)
                    || (kind == OverlayKind::SaveSlots
                        && self.saves.confirmation().is_none()
                        && *index == usize::from(self.saves.recovery));
                let relative = (point[0] - rect.0[0]) / rect.0[2];
                return self.input(if adjust && relative < 0.15 {
                    InputAction::Left
                } else if adjust && relative > 0.85 {
                    InputAction::Right
                } else {
                    InputAction::Accept
                });
            }
        }
        Ok(OverlayAction::None)
    }
    pub fn draw(&self, ctx: OverlayContext, list: &mut DrawList) {
        let Some(kind) = self.top() else { return };
        let rows = self.rows(kind);
        let selected = self.selected();
        let layout = Layout::new(ctx, rows.len(), selected, self.config.display.font_scale);
        let unit = layout.unit;
        let [left, top, width, height] = layout.panel;
        let panel = |rect, color| SdfRect {
            rect,
            fill_color: color,
            corner_radius: 10. * unit,
            overlay: true,
            ..Default::default()
        };
        let text = |text: String, position, max_width, font_size, default_color| TextDraw {
            text,
            position,
            max_width,
            font_size,
            default_color,
            overlay: true,
            ..Default::default()
        };
        let mint = [118, 234, 215, 255];
        let white = [238, 245, 255, 255];
        list.push(panel(
            [0., 0., ctx.size[0] as f32, ctx.size[1] as f32],
            [0.01, 0.02, 0.05, 0.65],
        ));
        list.push(panel(layout.panel, [0.063, 0.105, 0.17, 0.99]));
        let title = if self.saves.confirmation().is_some() {
            "Confirm change"
        } else {
            kind.title()
        };
        list.push(text(
            title.into(),
            [left + 22. * unit, top + 15. * unit],
            width - 110. * unit,
            22. * unit,
            white,
        ));
        list.push(text(
            "Back".into(),
            [layout.back.0[0] + 6. * unit, top + 18. * unit],
            64. * unit,
            16. * unit,
            mint,
        ));
        for (index, HitRect(rect)) in layout.items {
            let active = index == selected;
            list.push(panel(
                rect,
                if active {
                    [0.095, 0.32, 0.38, 1.]
                } else {
                    [0.095, 0.155, 0.23, 1.]
                },
            ));
            let label = rows[index].clone();
            let font = (17. * unit * self.config.display.font_scale)
                .min((rect[2] - 28. * unit) / (label.chars().count().max(1) as f32 * 0.61));
            list.push(text(
                label,
                [rect[0] + 14. * unit, rect[1] + (rect[3] - font * 1.2) * 0.5],
                rect[2] - 22. * unit,
                font,
                if active { mint } else { white },
            ));
        }
        let footer = if self.status.is_empty() {
            "Up / Down   Navigate      Left / Right   Adjust"
        } else {
            &self.status
        };
        list.push(text(
            footer.into(),
            [left + 22. * unit, top + height - 28. * unit],
            width - 38. * unit,
            12. * unit,
            [158, 185, 211, 255],
        ));
    }
}
struct Layout {
    panel: [f32; 4],
    back: HitRect,
    items: Vec<(usize, HitRect)>,
    unit: f32,
}
impl Layout {
    fn new(ctx: OverlayContext, count: usize, selected: usize, scale: f32) -> Self {
        let safe = ctx.insets;
        let width = ctx.size[0]
            .saturating_sub(safe.left)
            .saturating_sub(safe.right)
            .max(1) as f32;
        let height = ctx.size[1]
            .saturating_sub(safe.top)
            .saturating_sub(safe.bottom)
            .max(1) as f32;
        let unit = ctx.dpi.clamp(0.5, 5.).min(width / 380.).min(height / 240.);
        let stride = (44. * scale.max(1.)) * unit;
        let shown = count.min(((height - 112. * unit) / stride) as usize).max(1);
        let first = (selected + 1).saturating_sub(shown).min(count - shown);
        let span = (width - 24. * unit).min(500. * unit);
        let rows = 92. * unit + stride * shown as f32;
        let left = safe.left as f32 + (width - span) * 0.5;
        let top = safe.top as f32 + (height - rows) * 0.5;
        let items = (0..shown)
            .map(|index| {
                (
                    first + index,
                    HitRect([
                        left + 14. * unit,
                        top + 56. * unit + stride * index as f32,
                        span - 28. * unit,
                        stride - 4. * unit,
                    ]),
                )
            })
            .collect();
        Self {
            panel: [left, top, span, rows],
            back: HitRect([left + span - 74. * unit, top, 74. * unit, 54. * unit]),
            items,
            unit,
        }
    }
}
