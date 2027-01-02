//! Only failed attempts incur the global throttle. Table pressure must never evict a live lock.

use crate::{LanError, Result};
use std::collections::{HashMap, VecDeque};
use std::net::Ipv4Addr;
use std::time::Instant;

pub const MAX_TRACKED_CLIENTS: usize = 1024;
pub const TOKEN_TTL_MS: u64 = 600_000;

#[derive(Clone, Copy)]
pub struct Policy {
    pub per_client_threshold: u32,
    pub global_threshold: u32,
    pub lockout_ms: u64,
    pub global_window_ms: u64,
}

impl Default for Policy {
    fn default() -> Self {
        Self {
            per_client_threshold: 10,
            global_threshold: 30,
            lockout_ms: 60_000,
            global_window_ms: 0,
        }
    }
}

#[derive(Default)]
struct Client {
    failures: u32,
    tier: u32,
    until: u64,
    seen: (u64, u64),
}

impl Client {
    fn remaining(&mut self, now: u64) -> u64 {
        if self.until != 0 && self.until <= now {
            self.until = 0;
            self.failures = 0;
        }
        self.until.saturating_sub(now)
    }
}

#[derive(Debug, PartialEq, Eq)]
pub struct Failure {
    pub retry_after_ms: u64,
    pub consecutive: u32,
    pub global: u64,
}

pub struct AuthFailureTracker {
    policy: Policy,
    clock: Box<dyn Fn() -> u64 + Send>,
    clients: HashMap<Ipv4Addr, Client>,
    sequence: u64,
    buckets: VecDeque<(u64, u64)>,
    global: u64,
}

impl Default for AuthFailureTracker {
    fn default() -> Self {
        let origin = Instant::now();
        Self::new(Policy::default(), move || {
            origin.elapsed().as_millis() as u64
        })
    }
}

impl AuthFailureTracker {
    pub fn new(mut policy: Policy, clock: impl Fn() -> u64 + Send + 'static) -> Self {
        policy.per_client_threshold = policy.per_client_threshold.max(1);
        policy.global_threshold = policy.global_threshold.max(1);
        policy.lockout_ms = policy.lockout_ms.max(1);
        if policy.global_window_ms == 0 {
            policy.global_window_ms = policy.lockout_ms;
        }
        Self {
            policy,
            clock: Box::new(clock),
            clients: HashMap::new(),
            sequence: 0,
            buckets: VecDeque::new(),
            global: 0,
        }
    }

    fn prune(&mut self) -> u64 {
        let now = (self.clock)();
        while let Some(&(time, count)) = self.buckets.front() {
            if now.saturating_sub(time) < self.policy.global_window_ms {
                break;
            }
            self.buckets.pop_front();
            self.global -= count;
        }
        now
    }

    pub fn tracked_clients(&self) -> usize {
        self.clients.len()
    }

    pub fn remaining_lockout_ms(&mut self, ip: Ipv4Addr) -> u64 {
        let now = self.prune();
        self.clients
            .get_mut(&ip)
            .map_or(0, |state| state.remaining(now))
    }

    fn evict(&mut self, now: u64) {
        self.clients
            .retain(|_, state| state.until > now || (state.until == 0 && state.failures > 0));
        if self.clients.len() == MAX_TRACKED_CLIENTS {
            let victim = self
                .clients
                .iter()
                .filter(|(_, state)| state.until == 0)
                .min_by_key(|(_, state)| state.seen)
                .map(|(&ip, _)| ip);
            if let Some(ip) = victim {
                self.clients.remove(&ip);
            }
        }
    }

    pub fn register_failure(&mut self, ip: Ipv4Addr) -> Failure {
        let now = self.prune();
        self.sequence = self.sequence.wrapping_add(1);
        if let Some(state) = self.clients.get_mut(&ip) {
            let remaining = state.remaining(now);
            if remaining > 0 {
                state.seen = (now, self.sequence);
                return Failure {
                    retry_after_ms: remaining,
                    consecutive: state.failures,
                    global: self.global,
                };
            }
        } else if self.clients.len() == MAX_TRACKED_CLIENTS {
            self.evict(now);
        }
        if let Some((_, count)) = self.buckets.back_mut().filter(|(time, _)| *time == now) {
            *count += 1;
        } else {
            self.buckets.push_back((now, 1));
        }
        self.global += 1;
        let base = self.policy.lockout_ms;
        if self.clients.len() == MAX_TRACKED_CLIENTS && !self.clients.contains_key(&ip) {
            return Failure {
                retry_after_ms: base.min(5000),
                consecutive: 1,
                global: self.global,
            };
        }
        let state = self.clients.entry(ip).or_default();
        state.seen = (now, self.sequence);
        state.failures += 1;
        let retry_after_ms = if state.failures >= self.policy.per_client_threshold {
            let duration = base.saturating_mul(1 << state.tier);
            state.tier = (state.tier + 1).min(3);
            state.until = now.saturating_add(duration);
            duration
        } else if self.global >= self.policy.global_threshold as u64 {
            base.min(2000)
        } else {
            0
        };
        Failure {
            retry_after_ms,
            consecutive: state.failures,
            global: self.global,
        }
    }

    pub fn reset(&mut self, ip: Ipv4Addr) {
        self.clients.remove(&ip);
    }

    pub fn clear(&mut self) {
        self.clients.clear();
        self.buckets.clear();
        self.global = 0;
    }
}

pub(crate) fn random_hex<const N: usize>() -> Result<String> {
    let mut bytes = [0; N];
    getrandom::fill(&mut bytes).map_err(|_| LanError::Random)?;
    Ok(hex(&bytes))
}

pub(crate) fn hex(bytes: &[u8]) -> String {
    const DIGITS: &[u8] = b"0123456789abcdef";
    bytes
        .iter()
        .flat_map(|byte| {
            [
                DIGITS[(byte >> 4) as usize] as char,
                DIGITS[(byte & 15) as usize] as char,
            ]
        })
        .collect()
}

pub(crate) fn new_pin() -> Result<String> {
    loop {
        let sample = getrandom::u32().map_err(|_| LanError::Random)?;
        if sample < u32::MAX - u32::MAX % 1_000_000 {
            return Ok(format!("{:06}", sample % 1_000_000));
        }
    }
}
