#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum SoundChannel {
    Bgm = 0,
    Bgs = 1,
    Se = 2,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SoundAction {
    Play,
    Stop,
}

/// Sample offsets count source frames, not individual interleaved channel samples.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LoopPoint {
    Once,
    Sample(u64),
    GameFrame(u32),
}

impl LoopPoint {
    pub(crate) fn offset(self, rate: u32) -> Option<u64> {
        match self {
            Self::Once => None,
            Self::Sample(offset) => Some(offset),
            Self::GameFrame(frames) => Some(game_samples(frames, rate)),
        }
    }
}

pub(crate) fn game_samples(frames: u32, rate: u32) -> u64 {
    u64::from(frames) * u64::from(rate) / 60
}

#[derive(Debug, Clone)]
pub struct SoundCmd {
    pub channel: SoundChannel,
    pub action: SoundAction,
    pub file: String,
    pub volume: u8,
    pub fade_frames: u32,
    pub loop_point: LoopPoint,
    pub tempo: u16,
}

impl SoundCmd {
    pub fn play(channel: SoundChannel, file: String) -> Self {
        Self {
            channel,
            action: SoundAction::Play,
            file,
            volume: 100,
            fade_frames: 0,
            loop_point: LoopPoint::GameFrame(0),
            tempo: 100,
        }
    }
}
