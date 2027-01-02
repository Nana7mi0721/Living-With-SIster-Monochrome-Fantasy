use thiserror::Error;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Error)]
pub enum AudioError {
    #[error("missing audio source")]
    MissingSource,
    #[error("invalid or unsupported audio format")]
    InvalidFormat,
    #[error("corrupt or truncated audio data")]
    Decode,
    #[error("sample rate is outside the supported range")]
    SampleRate,
    #[error("stream packet exceeds the decode budget")]
    PacketTooLarge,
    #[error("loop point requires a seekable source and a valid frame")]
    LoopPoint,
    #[error("decoder thread unavailable")]
    Worker,
    #[error("sound effect exceeds the PCM budget")]
    SeTooLarge,
    #[error("active voices occupy the PCM budget")]
    SeBudgetBusy,
    #[error("a background channel is required")]
    InvalidChannel,
    #[error("no default output device")]
    NoDevice,
    #[error("unsupported output configuration")]
    OutputConfig,
    #[error("audio output stream unavailable")]
    OutputStream,
}

pub type Result<Value> = std::result::Result<Value, AudioError>;
