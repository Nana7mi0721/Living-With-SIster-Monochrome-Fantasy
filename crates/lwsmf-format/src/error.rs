//! Diagnostics never include untrusted paths, payloads or decoder messages.

#[derive(Debug, thiserror::Error)]
pub enum Error {
    #[error("invalid {0}")]
    Invalid(&'static str),
    #[error("{0} exceeds limit")]
    Limit(&'static str),
    #[error("CRC32 mismatch")]
    Crc,
    #[error("entry not found")]
    NotFound,
    #[error("image dimensions {width}x{height} exceed limit")]
    Dimensions { width: u32, height: u32 },
    #[error("{failed} image decode failure(s); first at index {index}: {reason}")]
    Decode {
        failed: usize,
        index: usize,
        reason: Box<Error>,
    },
    #[error("I/O error: {0:?}")]
    Io(std::io::ErrorKind),
}

impl From<std::io::Error> for Error {
    fn from(error: std::io::Error) -> Self {
        Self::Io(error.kind())
    }
}

pub type Result<T> = std::result::Result<T, Error>;
