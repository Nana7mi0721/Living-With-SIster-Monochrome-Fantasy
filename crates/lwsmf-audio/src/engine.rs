//! The control thread owns the cache. Decoding and stream startup must not hold
//! the mixer lock; only installing a prepared voice shares state with the device.

use std::io::Cursor;
use std::sync::{Arc, Mutex, MutexGuard};

use crate::{
    AudioError, AudioMixer, MediaSource, Result, SeCache, SoundAction, SoundChannel, SoundCmd,
    StreamTrack,
};

pub struct AudioEngine {
    pub(crate) shared: Arc<Mutex<AudioMixer>>,
    cache: SeCache,
}

impl AudioEngine {
    pub fn new(sample_rate: u32) -> Result<Self> {
        Ok(Self {
            shared: Arc::new(Mutex::new(AudioMixer::new(sample_rate)?)),
            cache: SeCache::default(),
        })
    }

    pub fn mixer(&self) -> MutexGuard<'_, AudioMixer> {
        self.shared
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    pub fn cache(&self) -> &SeCache {
        &self.cache
    }

    /// Stops and cache hits need no media. A failed load leaves playback intact.
    pub fn apply(&mut self, command: &SoundCmd, bytes: Option<Arc<[u8]>>) -> Result<()> {
        self.apply_source(
            command,
            bytes.map(|data| Box::new(Cursor::new(data)) as Box<dyn MediaSource>),
        )
    }

    pub fn apply_source(
        &mut self,
        command: &SoundCmd,
        source: Option<Box<dyn MediaSource>>,
    ) -> Result<()> {
        if command.action == SoundAction::Stop {
            self.mixer().stop(command.channel, command.fade_frames);
        } else if command.channel == SoundChannel::Se {
            let sound = match self.cache.get(&command.file) {
                Some(sound) => sound,
                None => {
                    self.mixer().reap_effects();
                    self.cache
                        .load(&command.file, source.ok_or(AudioError::MissingSource)?)?
                }
            };
            self.mixer().play_se(sound, command.volume, command.tempo);
        } else {
            let track =
                StreamTrack::open(source.ok_or(AudioError::MissingSource)?, command.loop_point)?;
            self.mixer().play_stream(
                command.channel,
                track,
                command.volume,
                command.tempo,
                command.fade_frames,
            )?;
        }
        Ok(())
    }

    pub fn render_interleaved_stereo(&mut self, output: &mut [f32]) {
        self.mixer().render_interleaved_stereo(output);
    }
}
