//! The stream budget includes read-ahead, a compressed packet, native PCM (up to
//! f64 stereo), and a reusable interleaved conversion buffer, not the owned input.

use std::io::ErrorKind;

use symphonia::core::{
    audio::{SampleBuffer, SignalSpec},
    codecs::Decoder as Codec,
    errors::Error,
    formats::{FormatOptions, FormatReader, SeekMode, SeekTo},
    io::{MediaSourceStream, MediaSourceStreamOptions},
    probe::Hint,
};

use crate::{AudioError, Frame, MediaSource, Result};

const READ_AHEAD: usize = 64 * 1024;
const MAX_PACKET: usize = 64 * 1024;
const MAX_FRAMES: usize = 8192;
pub(crate) const SCRATCH_BYTES: usize =
    READ_AHEAD + MAX_PACKET + MAX_FRAMES * (size_of::<[f64; 2]>() + size_of::<Frame>());

pub(crate) fn check_rate(rate: u32) -> Result<()> {
    if !(1000..=384_000).contains(&rate) {
        return Err(AudioError::SampleRate);
    }
    Ok(())
}

pub(crate) struct Decoder {
    reader: Box<dyn FormatReader>,
    codec: Box<dyn Codec>,
    track: u32,
    spec: SignalSpec,
    buffer: SampleBuffer<f32>,
    skip: u64,
    offset: usize,
    pcm_remaining: Option<u64>,
    pub length: Option<u64>,
}

impl Decoder {
    pub fn open(mut source: Box<dyn MediaSource>) -> Result<Self> {
        if source.is_seekable() {
            let mut header = [0; 12];
            source
                .read_exact(&mut header)
                .map_err(|_| AudioError::Decode)?;
            source.rewind().map_err(|_| AudioError::Decode)?;
            if &header[..4] == b"RIFF" && &header[8..] == b"WAVE" {
                let size = u32::from_le_bytes([header[4], header[5], header[6], header[7]]);
                if source
                    .byte_len()
                    .is_some_and(|length| u64::from(size) + 8 > length)
                {
                    return Err(AudioError::Decode);
                }
            }
        }
        let stream = MediaSourceStream::new(
            source,
            MediaSourceStreamOptions {
                buffer_len: READ_AHEAD,
            },
        );
        let options = FormatOptions {
            enable_gapless: true,
            ..Default::default()
        };
        let reader = symphonia::default::get_probe()
            .format(&Hint::new(), stream, &options, &Default::default())
            .map_err(|_| AudioError::InvalidFormat)?
            .format;
        let audio = reader.default_track().ok_or(AudioError::InvalidFormat)?;
        let params = &audio.codec_params;
        let rate = params.sample_rate.ok_or(AudioError::InvalidFormat)?;
        check_rate(rate)?;
        let channels = params.channels.ok_or(AudioError::InvalidFormat)?;
        if !(1..=2).contains(&channels.count()) {
            return Err(AudioError::InvalidFormat);
        }
        if params
            .max_frames_per_packet
            .is_some_and(|size| size > MAX_FRAMES as u64)
        {
            return Err(AudioError::PacketTooLarge);
        }
        let codec = symphonia::default::get_codecs()
            .make(params, &Default::default())
            .map_err(|_| AudioError::InvalidFormat)?;
        let spec = SignalSpec::new(rate, channels);
        Ok(Self {
            codec,
            track: audio.id,
            length: params.n_frames,
            pcm_remaining: params.bits_per_sample.and(params.n_frames),
            spec,
            buffer: SampleBuffer::new(MAX_FRAMES as u64, spec),
            skip: 0,
            offset: 0,
            reader,
        })
    }

    pub fn rate(&self) -> u32 {
        self.spec.rate
    }

    pub fn seek(&mut self, frame: u64) -> Result<()> {
        let preroll = if self.pcm_remaining.is_some() {
            0
        } else {
            MAX_FRAMES as u64
        };
        let target = SeekTo::TimeStamp {
            ts: frame.saturating_sub(preroll),
            track_id: self.track,
        };
        let landed = self
            .reader
            .seek(SeekMode::Accurate, target)
            .map_err(|_| AudioError::LoopPoint)?;
        self.codec.reset();
        self.skip = frame
            .checked_sub(landed.actual_ts)
            .ok_or(AudioError::LoopPoint)?;
        if self.pcm_remaining.is_some() {
            self.pcm_remaining = self.length.map(|end| end.saturating_sub(frame));
        }
        Ok(())
    }

    pub fn next(&mut self) -> Result<bool> {
        loop {
            let packet = match self.reader.next_packet() {
                Ok(packet) if packet.track_id() == self.track => packet,
                Ok(_) => continue,
                Err(Error::IoError(error)) if error.kind() == ErrorKind::UnexpectedEof => {
                    return if self.pcm_remaining.unwrap_or(0) == 0 {
                        Ok(false)
                    } else {
                        Err(AudioError::Decode)
                    };
                }
                Err(_) => return Err(AudioError::Decode),
            };
            if packet.data.len() > MAX_PACKET || packet.dur() > MAX_FRAMES as u64 {
                return Err(AudioError::PacketTooLarge);
            }
            let decoded = self.codec.decode(&packet).map_err(|_| AudioError::Decode)?;
            if decoded.capacity() > MAX_FRAMES || decoded.spec() != &self.spec {
                return Err(AudioError::InvalidFormat);
            }
            let count = decoded.frames() as u64;
            if self.skip >= count {
                self.skip -= count;
                continue;
            }
            self.offset = self.skip as usize * self.spec.channels.count();
            if let Some(remaining) = &mut self.pcm_remaining {
                *remaining = remaining
                    .checked_sub(count - self.skip)
                    .ok_or(AudioError::Decode)?;
            }
            self.skip = 0;
            self.buffer.copy_interleaved_ref(decoded);
            if self
                .buffer
                .samples()
                .iter()
                .any(|sample| !sample.is_finite())
            {
                return Err(AudioError::Decode);
            }
            return Ok(true);
        }
    }

    pub fn frames(&self) -> impl ExactSizeIterator<Item = Frame> + '_ {
        let channels = self.spec.channels.count();
        self.buffer.samples()[self.offset..]
            .chunks_exact(channels)
            .map(move |samples| {
                [samples[0], samples[channels - 1]].map(|sample| sample.clamp(-1.0, 1.0))
            })
    }
}
