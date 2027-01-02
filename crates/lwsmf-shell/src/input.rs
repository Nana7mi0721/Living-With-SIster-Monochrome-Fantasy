use crate::scene_bridge::Viewport;
use std::{
    collections::BTreeMap,
    time::{Duration, Instant},
};

pub const LONG_PRESS: Duration = Duration::from_millis(380);
pub const ORPHAN: Duration = Duration::from_secs(15);
pub const HYSTERESIS: Duration = Duration::from_millis(150);

#[derive(Debug, Clone, Copy, PartialEq)]
pub enum InputAction {
    Click([f32; 2]),
    Drawer,
    CloseOverlay,
    CancelDialogue,
    Up,
    Down,
    Left,
    Right,
    Accept,
    Back,
}
struct Contact {
    start: [f32; 2],
    since: Instant,
    last: Instant,
    moved: bool,
    multi: bool,
    swiped: bool,
}
pub struct InputState {
    touches: BTreeMap<u64, Contact>,
    pub cursor: [f32; 2],
    pub fast_forward: bool,
    last_motion: Option<Instant>,
    last_axis: Option<Instant>,
    pub gamepad_active: bool,
}
impl Default for InputState {
    fn default() -> Self {
        Self {
            touches: BTreeMap::new(),
            cursor: [512., 288.],
            fast_forward: false,
            last_motion: None,
            last_axis: None,
            gamepad_active: false,
        }
    }
}
impl InputState {
    pub fn back(has_overlay: bool, dialogue: bool) -> InputAction {
        if has_overlay {
            InputAction::CloseOverlay
        } else if dialogue {
            InputAction::CancelDialogue
        } else {
            InputAction::Drawer
        }
    }
    pub fn touch_start(&mut self, id: u64, point: [f32; 2], now: Instant) {
        self.tick(now);
        if self.touches.len() >= 16 {
            return;
        }
        let multi = !self.touches.is_empty();
        for contact in self.touches.values_mut() {
            contact.multi = true;
        }
        self.touches.insert(
            id,
            Contact {
                start: point,
                since: now,
                last: now,
                moved: false,
                multi,
                swiped: false,
            },
        );
        self.fast_forward = false;
    }
    pub fn touch_move(
        &mut self,
        id: u64,
        point: [f32; 2],
        width: f32,
        now: Instant,
    ) -> Option<InputAction> {
        self.tick(now);
        let touch = self.touches.get_mut(&id)?;
        touch.last = now;
        let [left, top] = touch.start;
        let dx = point[0] - left;
        let dy = (point[1] - top).abs();
        touch.moved |= dx.hypot(dy) > 12.;
        if touch.moved {
            self.fast_forward = false;
        }
        if !touch.multi
            && !touch.swiped
            && dy < dx.abs()
            && ((left <= 32. && dx >= 64.) || (left >= width - 32. && dx <= -64.))
        {
            touch.swiped = true;
            return Some(InputAction::Drawer);
        }
        None
    }
    pub fn touch_end(
        &mut self,
        id: u64,
        point: [f32; 2],
        view: Viewport,
        now: Instant,
    ) -> Option<InputAction> {
        let gesture = self.touch_move(id, point, view.size[0] as f32, now);
        let touch = self.touches.remove(&id)?;
        self.tick(now);
        if gesture.is_some()
            || touch.multi
            || touch.moved
            || now.saturating_duration_since(touch.since) >= LONG_PRESS
        {
            return gesture;
        }
        self.cursor = view.virtual_point(point)?;
        Some(InputAction::Click(self.cursor))
    }
    pub fn cancel_touch(&mut self, id: u64, now: Instant) {
        self.touches.remove(&id);
        self.tick(now)
    }
    pub fn tick(&mut self, now: Instant) {
        self.touches
            .retain(|_, touch| now.saturating_duration_since(touch.last) < ORPHAN);
        self.fast_forward = self.touches.values().any(|touch| {
            !touch.multi && !touch.moved && now.saturating_duration_since(touch.since) >= LONG_PRESS
        });
        self.gamepad_active = self
            .last_axis
            .is_some_and(|last| now.saturating_duration_since(last) < HYSTERESIS);
    }
    pub fn contacts(&self) -> usize {
        self.touches.len()
    }
    pub fn analog(&mut self, axis: [f32; 2], deadzone: f32, now: Instant) {
        self.tick(now);
        let elapsed = self
            .last_motion
            .replace(now)
            .map_or(0., |last| now.saturating_duration_since(last).as_secs_f32());
        let length = axis[0].hypot(axis[1]);
        if !length.is_finite() || length <= deadzone || length == 0. {
            return;
        }
        self.last_axis = Some(now);
        self.gamepad_active = true;
        let speed = 600. * elapsed * (length.min(1.) - deadzone) / (1. - deadzone) / length;
        self.cursor[0] = (self.cursor[0] + axis[0] * speed).clamp(0., 1023.);
        self.cursor[1] = (self.cursor[1] + axis[1] * speed).clamp(0., 575.);
    }
}

#[derive(Default)]
pub struct GamepadBridge {
    #[cfg(not(any(target_os = "android", target_os = "ios")))]
    pads: Option<gilrs::Gilrs>,
}
impl GamepadBridge {
    #[cfg(not(any(target_os = "android", target_os = "ios")))]
    pub fn open() -> Self {
        Self {
            pads: gilrs::Gilrs::new().ok(),
        }
    }
    #[cfg(any(target_os = "android", target_os = "ios"))]
    pub fn open() -> Self {
        Self::default()
    }
    #[cfg(not(any(target_os = "android", target_os = "ios")))]
    pub fn poll(
        &mut self,
        state: &mut InputState,
        deadzone: f32,
        now: Instant,
    ) -> Vec<InputAction> {
        use gilrs::{Axis, Button, EventType};
        let mut actions = Vec::new();
        let Some(pads) = &mut self.pads else {
            return actions;
        };
        while let Some(event) = pads.next_event() {
            if let EventType::ButtonPressed(button, _) = event.event {
                actions.push(match button {
                    Button::South => InputAction::Accept,
                    Button::East => InputAction::Back,
                    Button::Start => InputAction::Drawer,
                    Button::DPadUp => InputAction::Up,
                    Button::DPadDown => InputAction::Down,
                    Button::DPadLeft => InputAction::Left,
                    Button::DPadRight => InputAction::Right,
                    _ => continue,
                });
            }
        }
        let axis = pads
            .gamepads()
            .map(|(_, pad)| [pad.value(Axis::LeftStickX), -pad.value(Axis::LeftStickY)])
            .find(|axis| axis[0].hypot(axis[1]) > deadzone)
            .unwrap_or_default();
        state.analog(axis, deadzone, now);
        actions
    }
    #[cfg(any(target_os = "android", target_os = "ios"))]
    pub fn poll(
        &mut self,
        _state: &mut InputState,
        _deadzone: f32,
        _now: Instant,
    ) -> Vec<InputAction> {
        Vec::new()
    }
}
