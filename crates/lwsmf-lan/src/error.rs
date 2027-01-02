use std::io;

pub type Result<T> = std::result::Result<T, LanError>;

/// Never retain peer-controlled text, paths, or the source error's display string.
#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
pub enum LanError {
    #[error("invalid message")]
    Invalid,
    #[error("header too large")]
    HeaderTooLarge,
    #[error("length required")]
    LengthRequired,
    #[error("transfer exceeds limit")]
    TooLarge,
    #[error("forbidden")]
    Forbidden,
    #[error("pairing rejected")]
    Pairing,
    #[error("too many requests")]
    Locked(u64),
    #[error("not found")]
    NotFound,
    #[error("method not allowed")]
    Method,
    #[error("service busy")]
    Busy,
    #[error("insufficient storage")]
    NoSpace,
    #[error("transfer timed out")]
    Timeout,
    #[error("randomness unavailable")]
    Random,
    #[error("worker failure")]
    Worker,
    #[error("I/O failure: {0:?}")]
    Io(io::ErrorKind),
    #[error("peer returned HTTP {status}")]
    Remote {
        status: u16,
        retry_after: Option<u64>,
    },
}

impl LanError {
    pub fn status(self) -> u16 {
        match self {
            Self::Invalid => 400,
            Self::Forbidden | Self::Pairing => 403,
            Self::NotFound => 404,
            Self::Method => 405,
            Self::Timeout => 408,
            Self::LengthRequired => 411,
            Self::TooLarge => 413,
            Self::Locked(_) => 429,
            Self::HeaderTooLarge => 431,
            Self::Busy => 503,
            Self::NoSpace => 507,
            Self::Remote { status, .. } => status,
            Self::Random | Self::Worker | Self::Io(_) => 500,
        }
    }
}

impl From<io::Error> for LanError {
    fn from(error: io::Error) -> Self {
        use io::ErrorKind::*;
        match error.kind() {
            TimedOut | WouldBlock => Self::Timeout,
            InvalidData | UnexpectedEof => Self::Invalid,
            FileTooLarge => Self::TooLarge,
            StorageFull => Self::NoSpace,
            kind => Self::Io(kind),
        }
    }
}
