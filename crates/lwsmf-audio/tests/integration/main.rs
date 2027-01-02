use std::sync::Arc;

use lwsmf_audio::{AudioMixer, DecodedSe};

mod decoder_stream;
mod mixer_pitch_duck;
mod se_lru;

const RATE: u32 = 48_000;

fn wav(rate: u32, channels: u16, frames: usize, sample: impl Fn(usize) -> i16) -> Arc<[u8]> {
    let size = frames as u32 * u32::from(channels) * 2;
    let mut bytes = Vec::with_capacity(44 + size as usize);
    bytes.extend(b"RIFF");
    bytes.extend((size + 36).to_le_bytes());
    bytes.extend(b"WAVEfmt ");
    bytes.extend(16_u32.to_le_bytes());
    bytes.extend(1_u16.to_le_bytes());
    bytes.extend(channels.to_le_bytes());
    bytes.extend(rate.to_le_bytes());
    bytes.extend((rate * u32::from(channels) * 2).to_le_bytes());
    bytes.extend((channels * 2).to_le_bytes());
    bytes.extend(16_u16.to_le_bytes());
    bytes.extend(b"data");
    bytes.extend(size.to_le_bytes());
    for index in 0..frames {
        let value = sample(index);
        bytes.extend(value.to_le_bytes());
        if channels == 2 {
            bytes.extend(value.saturating_neg().to_le_bytes());
        }
    }
    bytes.into()
}

fn effect(frames: usize, value: f32) -> Arc<DecodedSe> {
    Arc::new(DecodedSe::new(RATE, vec![[value; 2]; frames]).unwrap())
}

fn render(mixer: &mut AudioMixer, count: usize) -> Vec<f32> {
    let mut buffer = vec![f32::NAN; count * 2];
    mixer.render_interleaved_stereo(&mut buffer);
    assert!(buffer.iter().all(|sample| sample.is_finite()));
    buffer.chunks_exact(2).map(|frame| frame[0]).collect()
}

fn near(actual: f32, expected: f32) {
    assert!(
        (actual - expected).abs() < 0.000001,
        "actual {actual}, expected {expected}"
    );
}
