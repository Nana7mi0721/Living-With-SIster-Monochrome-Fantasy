//! Play time uses monotonic millisecond samples, never frame counts. Script
//! calendar time is separate and performs at most one carry per invocation.

use crate::Variables;

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct Snapshot {
    pub hour: i32,
    pub minute: i32,
    pub weekday: i32,
    pub weekend_flag: i32,
    pub day: i32,
}

#[derive(Debug, Default, Clone, Copy)]
pub struct GameClock {
    last_ms: Option<u64>,
    elapsed_ms: u64,
    paused: bool,
}

impl GameClock {
    pub const VAR_HOUR: i32 = 4;
    pub const VAR_MINUTE: i32 = 5;
    pub const VAR_WEEKDAY: i32 = 6;
    pub const VAR_WEEKEND_FLAG: i32 = 8;
    pub const VAR_DAY: i32 = crate::wolf_ids::VAR_DAY;

    pub fn elapsed_ms(&self) -> u64 {
        self.elapsed_ms
    }
    pub fn update(&mut self, now_ms: u64) -> u64 {
        let last = self.last_ms.unwrap_or(now_ms);
        self.last_ms = Some(last.max(now_ms));
        if !self.paused {
            self.elapsed_ms = self.elapsed_ms.saturating_add(now_ms.saturating_sub(last));
        }
        self.elapsed_ms
    }
    pub fn set_paused(&mut self, paused: bool, now_ms: u64) {
        self.update(now_ms);
        self.paused = paused;
    }
    pub fn read(vars: &Variables) -> Snapshot {
        Snapshot {
            hour: vars.get(Self::VAR_HOUR),
            minute: vars.get(Self::VAR_MINUTE),
            weekday: vars.get(Self::VAR_WEEKDAY),
            weekend_flag: vars.get(Self::VAR_WEEKEND_FLAG),
            day: vars.get(Self::VAR_DAY),
        }
    }
    pub fn apply_minutes(vars: &mut Variables, delta: i32) {
        let minute = vars.get(Self::VAR_MINUTE).wrapping_add(delta);
        vars.set(Self::VAR_MINUTE, minute);
        if minute >= 60 {
            let hour = vars.get(Self::VAR_HOUR).wrapping_add(1);
            vars.set(Self::VAR_HOUR, hour);
            vars.set(Self::VAR_MINUTE, minute - 60);
            if hour >= 24 {
                vars.set(Self::VAR_HOUR, hour - 24);
                let weekday = vars.get(Self::VAR_WEEKDAY).wrapping_add(1);
                vars.set(Self::VAR_WEEKDAY, if weekday >= 7 { 0 } else { weekday });
            }
        }
        if matches!(vars.get(Self::VAR_WEEKDAY), 4 | 5) {
            vars.set(Self::VAR_WEEKEND_FLAG, 25);
        }
    }
    pub fn format_time(vars: &Variables) -> String {
        let time = Self::read(vars);
        format!("{}:{:02}", time.hour, time.minute.max(0))
    }
    pub fn weekday_name(weekday: i32) -> &'static str {
        ["周一", "周二", "周三", "周四", "周五", "周六", "周日"]
            .get(weekday as usize)
            .copied()
            .unwrap_or("?")
    }
}
