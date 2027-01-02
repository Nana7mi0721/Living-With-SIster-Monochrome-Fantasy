use super::OverlayKind;
#[derive(Default)]
pub struct QuickDockOverlay;
impl QuickDockOverlay {
    pub const ITEMS: [OverlayKind; 6] = [
        OverlayKind::SaveSlots,
        OverlayKind::Settings,
        OverlayKind::Mods,
        OverlayKind::Transfer,
        OverlayKind::Hotkeys,
        OverlayKind::SafeBoot,
    ];
    pub(super) fn rows(&self) -> Vec<String> {
        Self::ITEMS.iter().map(|kind| kind.title().into()).collect()
    }
}
#[derive(Default)]
pub struct SafeBootOverlay;
impl SafeBootOverlay {
    pub(super) fn rows(&self, disabled: bool) -> Vec<String> {
        vec![
            if disabled {
                "Enable mods next launch"
            } else {
                "Disable mods next launch"
            }
            .into(),
            "Export diagnostics".into(),
            "Manage mods".into(),
        ]
    }
}
#[derive(Default)]
pub struct HotkeyHintOverlay;
impl HotkeyHintOverlay {
    pub(super) fn rows(&self) -> Vec<String> {
        [
            "Esc / B    Back or quick menu",
            "F1    Shortcuts",
            "F2    Settings",
            "F5    Save slots",
            "Arrows / D-pad    Navigate",
            "Enter / A    Select",
            "Hold touch    Fast-forward",
            "Swipe inward    Quick menu",
        ]
        .map(String::from)
        .into()
    }
}
