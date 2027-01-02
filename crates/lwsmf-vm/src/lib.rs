#![forbid(unsafe_code)]

//! A frame owns a bounded instruction budget. Programs are immutable; every
//! coroutine has its own PC, suspension state and copy-on-write self bank.

pub mod clock;
pub mod host;
pub mod instance;
pub mod key_codes;
pub mod magic;
pub mod opcodes;
pub mod program;
pub mod rng;
pub mod text_expander;
pub mod variables;
pub mod vm;
pub mod wolf_ids;

pub use clock::GameClock;
pub use host::*;
pub use instance::*;
pub use key_codes::KeyCodes;
pub use magic::{Magic, MagicKind};
pub use program::{CompiledProgram, MoveRoute, Program, RouteCommand, RunCondition, Slot};
pub use rng::WolfRng;
pub use text_expander::TextExpander;
pub use variables::{SelfVars, Variables, MAX_STRING_CHARS};
pub use vm::{EventVm, Signal, StepHook, VmError};

#[derive(Clone, Copy, Debug, Default)]
pub struct CoreRuntimeConfig {
    pub trace_auto_events: bool,
    pub live_rng: bool,
}

impl CoreRuntimeConfig {
    pub fn from_lookup(get: impl Fn(&str) -> Option<String>) -> Self {
        let trace = get("LWSMF_TRACE_AUTO").or_else(|| get("LWsmf_TRACE_AUTO"));
        let live = get("LWSMF_LIVE_RNG").or_else(|| get("WOLF_LIVE_RNG"));
        Self {
            trace_auto_events: trace.as_deref() == Some("1"),
            live_rng: live.is_some_and(|flag| !matches!(flag.trim(), "" | "0")),
        }
    }

    pub fn from_environment() -> Self {
        static CONFIG: std::sync::OnceLock<CoreRuntimeConfig> = std::sync::OnceLock::new();
        *CONFIG.get_or_init(|| Self::from_lookup(|name| std::env::var(name).ok()))
    }
}

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}
