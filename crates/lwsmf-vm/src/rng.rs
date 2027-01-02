//! Only inclusive range requests increment the draw counter. The raw LCG
//! and the rejection-sampled event stream have independent cursors.

use std::{
    sync::atomic::{AtomicU64, Ordering},
    time::{SystemTime, UNIX_EPOCH},
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WolfRng {
    state: u32,
    event_state: u32,
    event_seed: u32,
    draws: u64,
}

impl Default for WolfRng {
    fn default() -> Self {
        Self::new(Self::DEFAULT_SEED, Self::EVENT_SEED_DEFAULT)
    }
}

impl WolfRng {
    pub const DEFAULT_SEED: u32 = 22227;
    pub const EVENT_SEED_DEFAULT: u32 = 1;
    pub const EVENT_RESEED: u32 = 1;
    pub fn new(state: u32, event_seed: u32) -> Self {
        let event_seed = event_seed.max(Self::EVENT_RESEED);
        Self {
            state,
            event_state: event_seed,
            event_seed,
            draws: 0,
        }
    }
    pub fn from_event_seed(seed: u32) -> Self {
        Self::new(Self::DEFAULT_SEED, seed)
    }
    pub fn from_environment() -> Self {
        if crate::CoreRuntimeConfig::from_environment().live_rng {
            Self::from_event_seed(
                SystemTime::now()
                    .duration_since(UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_millis() as u32,
            )
        } else {
            Self::default()
        }
    }
    pub fn state(&self) -> u32 {
        self.state
    }
    pub fn event_state(&self) -> u32 {
        self.event_state
    }
    pub fn event_seed(&self) -> u32 {
        self.event_seed
    }
    pub fn draws(&self) -> u64 {
        self.draws
    }
    pub fn set_event_seed(&mut self, seed: u32) {
        self.event_seed = seed.max(Self::EVENT_RESEED);
        self.event_state = self.event_seed;
    }
    pub fn set_raw_state(&mut self, state: u32) {
        self.state = state;
    }
    pub fn restore_state(&mut self, state: u32, event_state: u32, event_seed: u32, draws: u64) {
        *self = Self::new(state, event_seed);
        self.event_state = event_state.max(Self::EVENT_RESEED);
        self.draws = draws;
    }
    pub fn reseed_event_from_clock(&mut self) {
        static SEQUENCE: AtomicU64 = AtomicU64::new(1);
        let sequence = SEQUENCE.fetch_add(1, Ordering::Relaxed);
        let time = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default();
        let mixed = time.as_nanos() as u64
            ^ ((time.as_millis() as u64) << 17)
            ^ self.draws.wrapping_mul(0x9e3779b9)
            ^ sequence.wrapping_mul(0x9e3779b97f4a7c15);
        let mut seed = ((mixed ^ (mixed >> 32)) as u32).max(Self::EVENT_RESEED);
        if seed == self.event_state {
            seed ^= 0x9e3779b9;
        }
        self.set_event_seed(seed);
    }
    pub fn next_raw(&mut self) -> u16 {
        self.state = self.state.wrapping_mul(0x343fd).wrapping_add(0x269ec3);
        ((self.state >> 16) & 0x7fff) as u16
    }
    pub fn next_event_draw(&mut self) -> u32 {
        loop {
            let next = (self.event_state as u64 * 16807) % 0x7fff_ffff;
            self.event_state = (next as u32).max(Self::EVENT_RESEED);
            if self.event_state <= 2_000_000_000 {
                return self.event_state;
            }
        }
    }
    pub fn range(&mut self, min: i32, max: i32) -> i32 {
        self.draws = self.draws.wrapping_add(1);
        let low = min.min(max) as i64;
        let span = min.max(max) as i64 - low + 1;
        (low + self.next_event_draw() as i64 % span) as i32
    }
}
