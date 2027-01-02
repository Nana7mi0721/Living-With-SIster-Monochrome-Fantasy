#[derive(Debug, thiserror::Error)]
pub enum Error {
    #[error(transparent)]
    Format(#[from] lwsmf_format::Error),
    #[error(transparent)]
    Storage(#[from] lwsmf_vfs::Error),
    #[error(transparent)]
    Vm(#[from] lwsmf_vm::VmError),
    #[error("invalid {0}")]
    Invalid(&'static str),
    #[error("route failed at frame {frame} (day {day} {hour:02}:{minute:02}): {reason}")]
    Route {
        frame: u64,
        day: i32,
        hour: i32,
        minute: i32,
        reason: &'static str,
    },
}

pub type Result<T> = std::result::Result<T, Error>;
