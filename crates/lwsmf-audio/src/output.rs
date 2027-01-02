//! The device callback never waits for the control thread or a decoder. A busy
//! mixer produces silence; format conversion uses fixed stack storage only.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{Device, FromSample, SampleFormat, SizedSample, Stream, StreamConfig};

use crate::{AudioEngine, AudioError, AudioMixer, Result};

pub struct DeviceOutput {
    _stream: Stream,
    failed: Arc<AtomicBool>,
}

impl DeviceOutput {
    /// Keep the output handle alive for the lifetime of device playback.
    pub fn open_default() -> Result<(AudioEngine, Self)> {
        let device = cpal::default_host()
            .default_output_device()
            .ok_or(AudioError::NoDevice)?;
        let supported = device
            .default_output_config()
            .map_err(|_| AudioError::OutputConfig)?;
        let config = supported.config();
        if config.channels == 0 {
            return Err(AudioError::OutputConfig);
        }
        let engine = AudioEngine::new(config.sample_rate.0)?;
        let failed = Arc::new(AtomicBool::new(false));
        let mixer = engine.shared.clone();
        let stream = match supported.sample_format() {
            SampleFormat::F32 => build::<f32>(&device, &config, mixer, failed.clone()),
            SampleFormat::I16 => build::<i16>(&device, &config, mixer, failed.clone()),
            SampleFormat::U16 => build::<u16>(&device, &config, mixer, failed.clone()),
            _ => return Err(AudioError::OutputConfig),
        }?;
        stream.play().map_err(|_| AudioError::OutputStream)?;
        Ok((
            engine,
            Self {
                _stream: stream,
                failed,
            },
        ))
    }

    pub fn failed(&self) -> bool {
        self.failed.load(Ordering::Relaxed)
    }
}

fn build<Sample: SizedSample + FromSample<f32>>(
    device: &Device,
    config: &StreamConfig,
    mixer: Arc<Mutex<AudioMixer>>,
    failed: Arc<AtomicBool>,
) -> Result<Stream> {
    let channels = usize::from(config.channels);
    device
        .build_output_stream(
            config,
            move |output: &mut [Sample], _| fill(&mixer, channels, output),
            move |_| failed.store(true, Ordering::Relaxed),
            None,
        )
        .map_err(|_| AudioError::OutputStream)
}

fn fill<Sample: SizedSample + FromSample<f32>>(
    shared: &Mutex<AudioMixer>,
    channels: usize,
    output: &mut [Sample],
) {
    output.fill(Sample::EQUILIBRIUM);
    let Ok(mut mixer) = shared.try_lock() else {
        return;
    };
    let mut stereo = [0.0; 512];
    for chunk in output.chunks_mut(channels * 256) {
        let samples = &mut stereo[..chunk.len() / channels * 2];
        mixer.render(samples, false);
        for (frame, pair) in chunk
            .chunks_exact_mut(channels)
            .zip(samples.chunks_exact(2))
        {
            if channels == 1 {
                frame[0] = Sample::from_sample((pair[0] + pair[1]) * 0.5);
            } else {
                frame[0] = Sample::from_sample(pair[0]);
                frame[1] = Sample::from_sample(pair[1]);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::fill;
    use crate::{AudioEngine, DecodedSe};

    #[test]
    fn callback_converts_formats_and_returns_silence_on_contention() {
        let engine = AudioEngine::new(48_000).unwrap();
        let sound = DecodedSe::new(48_000, vec![[0.75, -0.25]; 259]).unwrap();
        let mut control = engine.mixer();
        control.play_se(sound.into(), 100, 100);
        let mut unsigned = [0_u16; 2];
        fill(&engine.shared, 2, &mut unsigned);
        assert_eq!(unsigned, [32768; 2]);
        drop(control);
        fill(&engine.shared, 2, &mut unsigned);
        assert_eq!(unsigned, [57344, 24576]);
        let mut signed = [0_i16; 4];
        fill(&engine.shared, 4, &mut signed);
        assert_eq!(signed, [24576, -8192, 0, 0]);
        let mut mono = [0_f32; 257];
        fill(&engine.shared, 1, &mut mono);
        assert_eq!(mono, [0.25; 257]);
        assert_eq!(engine.mixer().active_voices(), 0);
    }
}
