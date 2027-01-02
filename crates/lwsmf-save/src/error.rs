//! Errors are deliberately coarse at the public boundary so callers cannot
//! accidentally echo untrusted paths or payload contents in diagnostics.

use std::io;

#[derive(Debug, thiserror::Error)]
pub enum Error {
    #[error("invalid save: {0}")]
    Invalid(&'static str),
    #[error("save field is out of bounds: {0}")]
    Bounds(&'static str),
    #[error("save payload exceeds {0} bytes")]
    Limit(usize),
    #[error("unsupported save format: {0}")]
    Unsupported(String),
    #[error("checksum mismatch")]
    Checksum,
    #[error("invalid text encoding")]
    Encoding,
    #[error("I/O error: {0}")]
    Io(#[from] io::Error),
    #[error("JSON error: {0}")]
    Json(#[from] serde_json::Error),
    #[error("format error: {0}")]
    Format(#[from] lwsmf_format::Error),
    #[error("transaction failed: {0}")]
    Transaction(String),
}

pub type Result<T> = std::result::Result<T, Error>;
