//! AudioFocus ramps last round(rate * 30 / 1000) output frames. Evaluating
//! from the initial value avoids accumulated error and pins the last sample.
//! Finished voices retain their allocations until a control-thread operation.

use std::sync::Arc;

use crate::command::game_samples;
use crate::decoder::check_rate;
use crate::stream_track::interpolate;
use crate::{AudioError, DecodedSe, Frame, Result, SoundChannel, StreamTrack};

pub const MAX_VOICES: usize = 32;

fn gain(value: f32) -> f32 {
    if value.is_finite() {
        value.clamp(0.0, 1.0)
    } else {
        0.0
    }
}

fn milliseconds(rate: u32, duration: u32) -> u64 {
    (u64::from(rate) * u64::from(duration) + 500) / 1000
}

struct Ramp {
    start: f32,
    value: f32,
    target: f32,
    elapsed: u64,
    length: u64,
}

impl Ramp {
    fn new(value: f32) -> Self {
        Self {
            start: value,
            value,
            target: value,
            elapsed: 0,
            length: 0,
        }
    }

    fn to(&mut self, target: f32, length: u64) {
        if length == 0 {
            *self = Self::new(target);
        } else if self.target != target {
            self.start = self.value;
            self.target = target;
            self.length = length;
            self.elapsed = 0;
        }
    }

    fn next(&mut self) -> f32 {
        if self.elapsed < self.length {
            self.elapsed += 1;
            self.value = if self.elapsed == self.length {
                self.target
            } else {
                self.start + (self.target - self.start) * (self.elapsed as f32 / self.length as f32)
            };
        }
        self.value
    }

    fn silent(&self) -> bool {
        self.value == 0.0 && self.target == 0.0
    }
}

enum Source {
    Stream(StreamTrack),
    Effect {
        sound: Arc<DecodedSe>,
        position: usize,
    },
}

struct Voice {
    source: Source,
    source_rate: u32,
    units_per_frame: u64,
    phase: u64,
    step: u64,
    fade: Ramp,
    active: bool,
    stopping: bool,
    last: Frame,
}

impl Voice {
    fn new(source: Source, rate: u32, volume: u8, tempo: u16, fade_frames: u32) -> Self {
        let source_rate = match &source {
            Source::Stream(track) => track.sample_rate(),
            Source::Effect { sound, .. } => sound.sample_rate(),
        };
        let mut fade = Ramp::new(0.0);
        fade.to(
            f32::from(volume.min(100)) / 100.0,
            game_samples(fade_frames, rate),
        );
        let mut voice = Self {
            source,
            source_rate,
            units_per_frame: u64::from(rate) * 100,
            phase: 0,
            step: 0,
            fade,
            active: true,
            stopping: false,
            last: [0.0; 2],
        };
        voice.set_tempo(tempo);
        voice
    }

    fn set_tempo(&mut self, tempo: u16) {
        self.step = u64::from(self.source_rate) * u64::from(tempo.clamp(25, 400));
    }

    fn stop(&mut self, samples: u64) {
        self.stopping = true;
        self.fade.to(0.0, samples);
        self.finish_if_silent();
    }

    fn finish_if_silent(&mut self) {
        if self.stopping && self.fade.silent() {
            self.active = false;
            if let Source::Stream(track) = &self.source {
                track.cancel();
            }
        }
    }

    fn render(&mut self, offline: bool) -> Frame {
        if !self.active {
            return [0.0; 2];
        }
        let fraction = self.phase as f32 / self.units_per_frame as f32;
        let next_phase = self.phase + self.step;
        let advance = (next_phase / self.units_per_frame) as usize;
        let sample = match &mut self.source {
            Source::Stream(track) => {
                let sample = track.sample(fraction, advance, offline);
                self.active = !track.exhausted();
                let Some(sample) = sample else {
                    return [0.0; 2];
                };
                sample
            }
            Source::Effect { sound, position } => {
                let frames = sound.frames();
                let index = *position;
                let next = (index + 1).min(frames.len() - 1);
                let sample = interpolate(frames[index], frames[next], fraction);
                *position += advance;
                self.active = *position < frames.len();
                sample
            }
        };
        self.phase = next_phase % self.units_per_frame;
        let level = self.fade.next();
        self.finish_if_silent();
        self.last = sample.map(|value| value * level);
        self.last
    }
}

pub struct AudioMixer {
    rate: u32,
    backgrounds: [Option<Voice>; 2],
    effects: Vec<Voice>,
    tail: Frame,
    tail_gain: Ramp,
    master: f32,
    levels: [f32; 3],
    focus: Ramp,
    ducked: bool,
    duck_gain: f32,
    lifecycle: Ramp,
    last_mix: Frame,
}

impl AudioMixer {
    pub fn new(rate: u32) -> Result<Self> {
        check_rate(rate)?;
        Ok(Self {
            rate,
            backgrounds: [None, None],
            effects: Vec::with_capacity(MAX_VOICES),
            tail: [0.0; 2],
            tail_gain: Ramp::new(0.0),
            master: 1.0,
            levels: [1.0; 3],
            focus: Ramp::new(1.0),
            ducked: false,
            duck_gain: 0.25,
            lifecycle: Ramp::new(1.0),
            last_mix: [0.0; 2],
        })
    }

    pub fn sample_rate(&self) -> u32 {
        self.rate
    }

    pub fn play_stream(
        &mut self,
        channel: SoundChannel,
        track: StreamTrack,
        volume: u8,
        tempo: u16,
        fade_frames: u32,
    ) -> Result<()> {
        let slot = self
            .backgrounds
            .get_mut(channel as usize)
            .ok_or(AudioError::InvalidChannel)?;
        *slot = Some(Voice::new(
            Source::Stream(track),
            self.rate,
            volume,
            tempo,
            fade_frames,
        ));
        Ok(())
    }

    pub fn stream_error(&self, channel: SoundChannel) -> Option<AudioError> {
        let voice = self.backgrounds.get(channel as usize)?.as_ref()?;
        match &voice.source {
            Source::Stream(track) => track.error(),
            Source::Effect { .. } => None,
        }
    }

    pub fn play_se(&mut self, sound: Arc<DecodedSe>, volume: u8, tempo: u16) {
        self.reap_effects();
        if self.effects.len() == MAX_VOICES {
            let oldest = self.effects.remove(0);
            for (tail, last) in self.tail.iter_mut().zip(oldest.last) {
                *tail = *tail * self.tail_gain.value + last;
            }
            self.tail_gain = Ramp::new(1.0);
            self.tail_gain.to(0.0, milliseconds(self.rate, 3));
        }
        let source = Source::Effect { sound, position: 0 };
        self.effects
            .push(Voice::new(source, self.rate, volume, tempo, 0));
    }

    pub(crate) fn reap_effects(&mut self) {
        self.effects.retain(|voice| voice.active);
    }

    pub fn active_voices(&self) -> usize {
        self.effects.iter().filter(|voice| voice.active).count()
    }

    pub fn is_playing(&self, channel: SoundChannel) -> bool {
        if channel == SoundChannel::Se {
            self.active_voices() != 0
        } else {
            self.backgrounds[channel as usize]
                .as_ref()
                .is_some_and(|voice| voice.active)
        }
    }

    fn for_channel(&mut self, channel: SoundChannel, mut apply: impl FnMut(&mut Voice)) {
        if channel == SoundChannel::Se {
            self.effects.iter_mut().for_each(apply);
        } else if let Some(voice) = self.backgrounds[channel as usize].as_mut() {
            apply(voice);
        }
    }

    pub fn set_tempo(&mut self, channel: SoundChannel, tempo: u16) {
        self.for_channel(channel, |voice| voice.set_tempo(tempo));
    }

    pub fn stop(&mut self, channel: SoundChannel, fade_frames: u32) {
        let samples = game_samples(fade_frames, self.rate);
        self.for_channel(channel, |voice| voice.stop(samples));
        if channel == SoundChannel::Se && samples == 0 {
            self.tail_gain = Ramp::new(0.0);
            self.reap_effects();
        }
    }

    pub fn set_master_volume(&mut self, value: f32) {
        self.master = gain(value);
    }

    pub fn set_channel_volume(&mut self, channel: SoundChannel, value: f32) {
        self.levels[channel as usize] = gain(value);
    }

    /// Freeze all source positions immediately and fade the last mix over 5 ms.
    pub fn pause(&mut self) {
        self.lifecycle.to(0.0, milliseconds(self.rate, 5));
    }

    pub fn resume(&mut self) {
        self.lifecycle.to(1.0, milliseconds(self.rate, 5));
    }

    pub fn set_ducked(&mut self, ducked: bool) {
        self.ducked = ducked;
        let target = if ducked { self.duck_gain } else { 1.0 };
        self.focus.to(target, milliseconds(self.rate, 30));
    }

    pub fn set_ducking_gain(&mut self, value: f32) {
        self.duck_gain = gain(value);
        self.set_ducked(self.ducked);
    }

    /// Wait for decoder data so the output is independent of worker scheduling.
    pub fn render_interleaved_stereo(&mut self, output: &mut [f32]) {
        self.render(output, true);
    }

    pub(crate) fn render(&mut self, output: &mut [f32], offline: bool) {
        let mut frames = output.chunks_exact_mut(2);
        for frame in &mut frames {
            let focus = self.focus.next();
            let level = self.master * focus * self.lifecycle.next();
            if self.lifecycle.target != 0.0 {
                self.last_mix = self.mix_frame(offline);
            }
            frame[0] = (self.last_mix[0] * level).clamp(-1.0, 1.0);
            frame[1] = (self.last_mix[1] * level).clamp(-1.0, 1.0);
        }
        frames.into_remainder().fill(0.0);
    }

    fn mix_frame(&mut self, offline: bool) -> Frame {
        let tail_gain = self.tail_gain.next();
        let mut effects = self.tail.map(|value| value * tail_gain);
        for voice in &mut self.effects {
            let sample = voice.render(offline);
            effects[0] += sample[0];
            effects[1] += sample[1];
        }
        let mut mix = effects.map(|value| value * self.levels[SoundChannel::Se as usize]);
        for (index, slot) in self.backgrounds.iter_mut().enumerate() {
            if let Some(voice) = slot {
                let sample = voice.render(offline);
                mix[0] += sample[0] * self.levels[index];
                mix[1] += sample[1] * self.levels[index];
            }
        }
        mix
    }
}
