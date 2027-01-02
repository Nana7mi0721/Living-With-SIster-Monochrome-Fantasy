use std::io::{self, Cursor, Read, Seek, SeekFrom};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use lwsmf_audio::{
    AudioEngine, AudioError, AudioMixer, DecodedSe, LoopPoint, MediaSource, SoundAction,
    SoundChannel::{Bgm, Bgs, Se},
    SoundCmd, StreamTrack,
};

use super::{near, render, wav, RATE};

struct Metered {
    source: Cursor<Arc<[u8]>>,
    bytes: Arc<AtomicUsize>,
    length_known: bool,
}

impl Read for Metered {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        let amount = self.source.read(buffer)?;
        self.bytes.fetch_add(amount, Ordering::Relaxed);
        Ok(amount)
    }
}

impl Seek for Metered {
    fn seek(&mut self, position: SeekFrom) -> io::Result<u64> {
        self.source.seek(position)
    }
}

impl MediaSource for Metered {
    fn is_seekable(&self) -> bool {
        true
    }

    fn byte_len(&self) -> Option<u64> {
        self.length_known
            .then_some(self.source.get_ref().len() as u64)
    }
}

#[test]
fn long_tracks_bound_storage_and_read_ahead_across_ring_wraps() {
    let length = RATE as usize * 20;
    let waveform = |index: usize| (index % 8191) as i16;
    let bytes = wav(RATE, 2, length, waveform);
    let count = Arc::new(AtomicUsize::new(0));
    let source = Metered {
        source: Cursor::new(bytes.clone()),
        bytes: count.clone(),
        length_known: true,
    };
    let track = StreamTrack::open(Box::new(source), LoopPoint::Once).unwrap();
    let resident = track.resident_stream_buffer_bytes();
    println!("stream buffer upper bound: {resident} bytes");
    assert!((16_384 * 8..2 * 1024 * 1024).contains(&resident));
    let mut mixer = AudioMixer::new(RATE).unwrap();
    mixer.play_stream(Bgm, track, 100, 100, 0).unwrap();
    let mut buffer = vec![0.0; 2 * 80_000];
    mixer.render_interleaved_stereo(&mut buffer);
    assert!(count.load(Ordering::Relaxed) < bytes.len() / 2);
    for (index, frame) in buffer.chunks_exact(2).enumerate() {
        let value = f32::from(waveform(index)) / 32768.0;
        near(frame[0], value);
        near(frame[1], -value);
    }
}

#[test]
fn loops_at_exact_sample_including_packet_boundaries_and_one_frame_tail() {
    let length = 22_123;
    for start in [0, 17, 14_357, length - 1] {
        let bytes = wav(RATE, 1, length, |index| index as i16);
        let track = StreamTrack::from_bytes(bytes, LoopPoint::Sample(start as u64)).unwrap();
        let mut mixer = AudioMixer::new(RATE).unwrap();
        mixer.play_stream(Bgs, track, 100, 100, 0).unwrap();
        let output = render(&mut mixer, length + (length - start) * 2 + 5);
        for (index, sample) in output.into_iter().enumerate() {
            let source = if index < length {
                index
            } else {
                start + (index - length) % (length - start)
            };
            near(sample, source as f32 / 32768.0);
        }
        assert_eq!(mixer.stream_error(Bgs), None);
    }
}

#[test]
fn wolf_game_frame_loop_uses_source_rate_and_interpolates_across_eof() {
    let bytes = wav(24_000, 1, 404, |index| index as i16 * 64);
    let mut engine = AudioEngine::new(RATE).unwrap();
    let mut command = SoundCmd::play(Bgm, "theme".into());
    command.loop_point = LoopPoint::GameFrame(1);
    engine.apply(&command, Some(bytes)).unwrap();
    let output = render(&mut engine.mixer(), 816);
    for (index, expected) in [403.0, 401.5, 400.0, 400.5, 401.0].into_iter().enumerate() {
        near(output[806 + index], expected / 512.0);
    }
    command.action = SoundAction::Stop;
    engine.apply(&command, None).unwrap();
    assert_eq!(render(&mut engine.mixer(), 3), [0.0; 3]);
}

#[test]
fn faded_stop_releases_looping_mono_and_stereo_workers_at_silence() {
    for (channel, channels) in [(Bgm, 1), (Bgs, 2)] {
        let bytes = wav(RATE, channels, RATE as usize, |_| 16384);
        let source = Arc::downgrade(&bytes);
        let mut engine = AudioEngine::new(RATE).unwrap();
        let mut command = SoundCmd::play(channel, "loop".into());
        engine.apply(&command, Some(bytes)).unwrap();
        let right = if channels == 1 { 0.5 } else { -0.5 };
        let mut frame = [0.0; 2];
        engine.render_interleaved_stereo(&mut frame);
        assert_eq!(frame, [0.5, right]);

        command.action = SoundAction::Stop;
        command.fade_frames = 2;
        engine.apply(&command, None).unwrap();
        let mut fade = vec![0.0; 1599 * 2];
        engine.render_interleaved_stereo(&mut fade);
        for (index, pair) in fade.chunks_exact(2).enumerate() {
            let remaining = 1.0 - (index + 1) as f32 / 1600.0;
            near(pair[0], 0.5 * remaining);
            near(pair[1], right * remaining);
        }
        assert!(engine.mixer().is_playing(channel));
        assert!(source.upgrade().is_some());
        engine.render_interleaved_stereo(&mut frame);
        assert_eq!(frame, [0.0; 2]);
        assert!(!engine.mixer().is_playing(channel));

        let deadline = Instant::now() + Duration::from_secs(2);
        while source.strong_count() != 0 && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(1));
        }
        assert!(
            source.upgrade().is_none(),
            "decoder retained the WAV source"
        );
        assert_eq!(engine.mixer().stream_error(channel), None);
        assert_eq!(render(&mut engine.mixer(), 128), [0.0; 128]);
    }
}

#[test]
fn simultaneous_backgrounds_have_independent_fades_and_one_shot_eof() {
    let mut mixer = AudioMixer::new(RATE).unwrap();
    for (channel, frames, volume, fade) in [(Bgm, 3200, 50, 1), (Bgs, 1601, 100, 0)] {
        let track =
            StreamTrack::from_bytes(wav(RATE, 1, frames, |_| 16384), LoopPoint::Once).unwrap();
        mixer
            .play_stream(channel, track, volume, 100, fade)
            .unwrap();
    }
    mixer.set_channel_volume(Bgs, 0.25);
    mixer.set_channel_volume(Bgm, 0.5);
    mixer.set_master_volume(0.5);
    let rising = render(&mut mixer, 800);
    mixer.stop(Bgm, 1);
    let falling = render(&mut mixer, 800);
    for index in 0..800 {
        let fraction = (index + 1) as f32 / 800.0;
        near(rising[index], 0.0625 * (1.0 + fraction));
        near(falling[index], 0.0625 * (2.0 - fraction));
    }
    assert!(!mixer.is_playing(Bgm));
    assert!(mixer.is_playing(Bgs));
    assert_eq!(render(&mut mixer, 3), [0.0625, 0.0, 0.0]);
    assert!(!mixer.is_playing(Bgs));
}

#[test]
fn malformed_empty_and_truncated_inputs_fail_without_voices() {
    let valid = wav(RATE, 2, 12_000, |_| 42);
    for bytes in [
        Arc::from([]),
        Arc::from([0xff; 2048]),
        wav(RATE, 1, 0, |_| 0),
        Arc::from(&valid[..valid.len() - 1]),
        Arc::from(&valid[..32]),
    ] {
        assert!(DecodedSe::from_bytes(bytes.clone()).is_err());
        assert!(StreamTrack::from_bytes(bytes, LoopPoint::Once).is_err());
    }
    assert!(matches!(
        StreamTrack::from_bytes(valid, LoopPoint::Sample(12_000)),
        Err(AudioError::LoopPoint)
    ));
    let mut engine = AudioEngine::new(RATE).unwrap();
    for channel in [Se, Bgm, Bgs] {
        let command = SoundCmd::play(channel, "absent".into());
        assert_eq!(engine.apply(&command, None), Err(AudioError::MissingSource));
        assert!(!engine.mixer().is_playing(channel));
    }
}

#[test]
fn unseekable_streams_play_once_but_cannot_request_loops() {
    use symphonia::core::io::ReadOnlySource;

    let source = || {
        Box::new(ReadOnlySource::new(Cursor::new(wav(RATE, 1, 8000, |_| {
            4096
        }))))
    };
    assert!(matches!(
        StreamTrack::open(source(), LoopPoint::Sample(0)),
        Err(AudioError::LoopPoint)
    ));
    let track = StreamTrack::open(source(), LoopPoint::Once).unwrap();
    let mut mixer = AudioMixer::new(RATE).unwrap();
    mixer.play_stream(Bgs, track, 100, 100, 0).unwrap();
    assert_eq!(render(&mut mixer, 8000), vec![0.125; 8000]);
    assert_eq!(render(&mut mixer, 1), [0.0]);
    assert_eq!(mixer.stream_error(Bgs), None);
}

#[test]
fn truncated_unknown_length_pcm_reports_late_error_instead_of_looping() {
    let bytes = wav(RATE, 1, 80_000, |_| 4096);
    let source = || Metered {
        source: Cursor::new(Arc::from(&bytes[..90_000])),
        bytes: Arc::new(AtomicUsize::new(0)),
        length_known: false,
    };
    assert!(matches!(
        DecodedSe::decode(Box::new(source())),
        Err(AudioError::Decode)
    ));
    let mut mixer = AudioMixer::new(RATE).unwrap();
    let track = StreamTrack::open(Box::new(source()), LoopPoint::Sample(0)).unwrap();
    mixer.play_stream(Bgm, track, 100, 100, 0).unwrap();
    let output = render(&mut mixer, 80_000);
    assert_eq!(output[0], 0.125);
    assert_eq!(output[79_999], 0.0);
    assert_eq!(mixer.stream_error(Bgm), Some(AudioError::Decode));
    assert!(!mixer.is_playing(Bgm));
}

#[test]
fn layer_three_silent_frames_decode_and_stream() {
    let mut packet = [0; 417];
    packet[..4].copy_from_slice(&[0xff, 0xfb, 0x90, 0x00]);
    let bytes: Arc<[u8]> = packet.repeat(16).into();
    let sound = DecodedSe::from_bytes(bytes.clone()).unwrap();
    assert_eq!(sound.sample_rate(), 44_100);
    assert_eq!(sound.frames().len(), 16 * 1152);
    let mut mixer = AudioMixer::new(44_100).unwrap();
    let track = StreamTrack::from_bytes(bytes, LoopPoint::Sample(500)).unwrap();
    mixer.play_stream(Bgm, track, 100, 100, 0).unwrap();
    assert_eq!(render(&mut mixer, 40_000), vec![0.0; 40_000]);
    assert_eq!(mixer.stream_error(Bgm), None);
    assert!(mixer.is_playing(Bgm));
}

fn ogg_page(sequence: u32, flags: u8, position: u64, packets: &[&[u8]]) -> Vec<u8> {
    let mut page = b"OggS\0".to_vec();
    page.push(flags);
    page.extend(position.to_le_bytes());
    page.extend(1_u32.to_le_bytes());
    page.extend(sequence.to_le_bytes());
    page.extend([0; 4]);
    page.push(packets.len() as u8);
    page.extend(packets.iter().map(|packet| packet.len() as u8));
    for packet in packets {
        page.extend_from_slice(packet);
    }
    let mut crc = 0_u32;
    for byte in &page {
        crc ^= u32::from(*byte) << 24;
        for _ in 0..8 {
            crc = if crc >> 31 == 1 {
                (crc << 1) ^ 0x04c1_1db7
            } else {
                crc << 1
            };
        }
    }
    page[22..26].copy_from_slice(&crc.to_le_bytes());
    page
}

#[test]
fn ogg_vorbis_silent_packets_loop_across_pages() {
    let mut identification = b"\x01vorbis\0\0\0\0\x01".to_vec();
    identification.extend(RATE.to_le_bytes());
    identification.extend([0; 12]);
    identification.extend([0x88, 1]);
    let comment = b"\x03vorbis\0\0\0\0\0\0\0\0\x01";
    let mut setup = b"\x05vorbis".to_vec();
    setup.extend([
        0, 66, 67, 86, 1, 0, 1, 0, 0, 0, 0, 0, 0, 128, 0, 0, 192, 1, 0, 0, 0, 0, 0, 128, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8,
    ]);
    let mut ogg = ogg_page(0, 2, 0, &[&identification]);
    ogg.extend(ogg_page(1, 0, 0, &[comment, &setup]));
    let packets = [&[0_u8][..]; 64];
    ogg.extend(ogg_page(2, 0, 63 * 128, &packets));
    ogg.extend(ogg_page(3, 4, 127 * 128, &packets));
    let bytes: Arc<[u8]> = ogg.into();
    let sound = DecodedSe::from_bytes(bytes.clone()).unwrap();
    assert_eq!(sound.frames().len(), 127 * 128);
    let mut mixer = AudioMixer::new(RATE).unwrap();
    let track = StreamTrack::from_bytes(bytes, LoopPoint::Sample(123)).unwrap();
    mixer.play_stream(Bgs, track, 100, 100, 0).unwrap();
    assert_eq!(render(&mut mixer, 32_000), vec![0.0; 32_000]);
    assert_eq!(mixer.stream_error(Bgs), None);
    assert!(mixer.is_playing(Bgs));
}
