use super::OverlayAction;
use crate::config::{GraphicsBackend, ShellConfig};

#[derive(Default)]
pub struct SettingsOverlay;
impl SettingsOverlay {
    pub(super) fn rows(&self, config: &ShellConfig) -> Vec<String> {
        let display = &config.display;
        let [width, height] = display.resolution;
        vec![
            format!("Backend    {:?}   (restart)", config.backend),
            format!("Resolution    {width} x {height}"),
            format!("Fullscreen    {}", display.fullscreen),
            format!("Music    {}%", config.audio.bgm),
            format!("Ambience    {}%", config.audio.bgs),
            format!("Effects    {}%", config.audio.se),
            format!("Font size    {:.0}%", display.font_scale * 100.),
            format!("Hotkeys    {}", config.input.hotkeys),
        ]
    }
    pub fn change(&mut self, row: usize, delta: i32, config: &mut ShellConfig) -> OverlayAction {
        use GraphicsBackend::*;
        let delta = delta.signum();
        let volume = |value: u8| (i32::from(value) + delta * 10).rem_euclid(110).min(100) as u8;
        match row {
            0 => cycle(&mut config.backend, &[Gl, Dx12, Vulkan, Metal, Auto], delta),
            1 => cycle(
                &mut config.display.resolution,
                &[[1024, 576], [1280, 720], [1600, 900], [1920, 1080]],
                delta,
            ),
            2 => config.display.fullscreen ^= true,
            3 => config.audio.bgm = volume(config.audio.bgm),
            4 => config.audio.bgs = volume(config.audio.bgs),
            5 => config.audio.se = volume(config.audio.se),
            6 => cycle(
                &mut config.display.font_scale,
                &[0.85, 1., 1.15, 1.3, 1.5],
                delta,
            ),
            7 => config.input.hotkeys ^= true,
            _ => return OverlayAction::None,
        }
        OverlayAction::SettingsChanged
    }
}
fn cycle<Value: Copy + PartialEq>(target: &mut Value, options: &[Value], delta: i32) {
    let current = options
        .iter()
        .position(|item| item == target)
        .unwrap_or_default();
    *target = options[(current as i32 + delta).rem_euclid(options.len() as i32) as usize];
}
