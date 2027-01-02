use std::sync::Arc;

use lwsmf_audio::{
    AudioMixer, DecodedSe, LoopPoint,
    SoundChannel::{Bgm, Se},
    StreamTrack,
};

use super::{effect, near, render, wav, RATE};

#[test]
fn tempo_controls_phase_and_duration_for_streams_and_effects() {
    let bytes = wav(RATE, 1, 1024, |index| (index * 16) as i16);
    let sound = Arc::new(DecodedSe::from_bytes(bytes.clone()).unwrap());
    for (tempo, duration) in [(0, 4096), (50, 2048), (100, 1024), (200, 512), (900, 256)] {
        for channel in [Bgm, Se] {
            let mut mixer = AudioMixer::new(RATE).unwrap();
            if channel == Se {
                mixer.play_se(sound.clone(), 100, tempo);
            } else {
                let track = StreamTrack::from_bytes(bytes.clone(), LoopPoint::Once).unwrap();
                mixer.play_stream(Bgm, track, 100, tempo, 0).unwrap();
            }
            let output = render(&mut mixer, duration + 10);
            for (index, value) in output.iter().enumerate().take(duration) {
                let position = (index as f32 * 1024.0 / duration as f32).min(1023.0);
                near(*value, position / 2048.0);
            }
            assert_eq!(&output[duration..], &[0.0; 10]);
            assert!(!mixer.is_playing(channel));
        }
    }
}

#[test]
fn maximum_tempo_at_192_khz_advances_four_source_frames_per_sample() {
    let rate = 192_000;
    let bytes = wav(rate, 1, 19_200, |index| index as i16);
    let sound = Arc::new(DecodedSe::from_bytes(bytes.clone()).unwrap());
    let track = StreamTrack::from_bytes(bytes, LoopPoint::Once).unwrap();
    let mut mixer = AudioMixer::new(rate).unwrap();
    mixer.play_se(sound, 50, 400);
    mixer.play_stream(Bgm, track, 50, 400, 0).unwrap();
    let output = render(&mut mixer, 4801);
    for (index, sample) in output[..4800].iter().enumerate() {
        near(*sample, (index * 4) as f32 / 32768.0);
    }
    assert_eq!(output[4800], 0.0);
    assert!(!mixer.is_playing(Bgm));
    assert!(!mixer.is_playing(Se));
}

#[test]
fn rate_conversion_ends_on_the_same_exact_frame_for_both_sources() {
    for (input, output) in [(44_100, 48_000), (48_000, 44_100)] {
        let bytes = wav(input, 1, input as usize, |_| 8192);
        let sound = Arc::new(DecodedSe::from_bytes(bytes.clone()).unwrap());
        let track = StreamTrack::from_bytes(bytes, LoopPoint::Once).unwrap();
        let mut mixer = AudioMixer::new(output).unwrap();
        mixer.play_se(sound, 100, 100);
        mixer.play_stream(Bgm, track, 100, 100, 0).unwrap();
        let data = render(&mut mixer, output as usize + 1);
        assert!(data[..output as usize].iter().all(|sample| *sample == 0.5));
        assert_eq!(data[output as usize], 0.0);
    }
}

#[test]
fn changing_tempo_mid_voice_preserves_fractional_phase() {
    let mut mixer = AudioMixer::new(RATE).unwrap();
    let sound =
        Arc::new(DecodedSe::from_bytes(wav(RATE, 1, 10, |index| index as i16 * 1024)).unwrap());
    mixer.play_se(sound, 100, 50);
    assert_eq!(render(&mut mixer, 3), [0.0, 0.015625, 0.03125]);
    mixer.set_tempo(Se, 200);
    assert_eq!(render(&mut mixer, 2), [1.5 / 32.0, 3.5 / 32.0]);
}

#[test]
fn focus_down_and_restore_are_linear_for_exactly_thirty_milliseconds() {
    for (rate, count) in [(44_100, 1323), (48_000, 1440)] {
        let mut mixer = AudioMixer::new(rate).unwrap();
        mixer.play_se(effect(5000, 1.0), 100, 100);
        mixer.set_ducked(true);
        let mut down = render(&mut mixer, 131);
        mixer.set_ducked(true);
        down.extend(render(&mut mixer, count - 131 + 2));
        mixer.set_ducked(false);
        let up = render(&mut mixer, count + 2);
        for index in 0..count {
            let fraction = (index + 1) as f32 / count as f32;
            near(down[index], 1.0 - 0.75 * fraction);
            near(up[index], 0.25 + 0.75 * fraction);
        }
        assert!(down[..count].windows(2).all(|pair| pair[0] > pair[1]));
        assert!(up[..count].windows(2).all(|pair| pair[0] < pair[1]));
        assert_eq!(&down[count - 1..], &[0.25; 3]);
        assert_eq!(&up[count - 1..], &[1.0; 3]);
        println!("{rate} Hz: {count} frames each direction");
    }
}

#[test]
fn focus_reversal_starts_from_instantaneous_gain() {
    let mut mixer = AudioMixer::new(RATE).unwrap();
    mixer.play_se(effect(5000, 1.0), 100, 100);
    mixer.set_ducking_gain(0.5);
    mixer.set_ducked(true);
    near(render(&mut mixer, 720)[719], 0.75);
    mixer.set_ducked(false);
    let up = render(&mut mixer, 1440);
    near(up[0], 0.75 + 0.25 / 1440.0);
    near(up[1439], 1.0);
}

#[test]
fn paused_stream_and_effect_hold_position_after_five_millisecond_ramp() {
    let bytes = wav(RATE, 1, 4096, |index| (8192 + index) as i16);
    let mut mixer = AudioMixer::new(RATE).unwrap();
    let track = StreamTrack::from_bytes(bytes, LoopPoint::Once).unwrap();
    mixer.play_stream(Bgm, track, 100, 100, 0).unwrap();
    mixer.play_se(effect(500, 0.125), 100, 100);
    let before = render(&mut mixer, 240);
    mixer.pause();
    let down = render(&mut mixer, 240);
    near(down[0], before[239] * 239.0 / 240.0);
    assert!(down.windows(2).all(|pair| pair[0] > pair[1]));
    near(down[239], 0.0);
    assert_eq!(render(&mut mixer, 48_000), vec![0.0; 48_000]);
    assert!(mixer.is_playing(Bgm) && mixer.is_playing(Se));
    mixer.resume();
    let up = render(&mut mixer, 300);
    for (index, sample) in up.into_iter().enumerate() {
        let level = ((index + 1) as f32 / 240.0).min(1.0);
        let effect = if index < 260 { 0.125 } else { 0.0 };
        near(
            sample,
            level * ((8192 + 240 + index) as f32 / 32768.0 + effect),
        );
    }
}

#[test]
fn invalid_rates_and_non_finite_levels_cannot_poison_the_output() {
    assert!(AudioMixer::new(0).is_err());
    assert!(DecodedSe::new(RATE, vec![[f32::NAN, 1.0]]).is_err());
    let mut mixer = AudioMixer::new(RATE).unwrap();
    mixer.play_se(effect(10, 1.0), 255, 100);
    mixer.set_master_volume(f32::NAN);
    assert_eq!(render(&mut mixer, 1), [0.0]);
    mixer.set_master_volume(2.0);
    mixer.set_channel_volume(Se, -1.0);
    assert_eq!(render(&mut mixer, 1), [0.0]);
    mixer.set_channel_volume(Se, 1.0);
    let mut odd = [f32::NAN; 3];
    mixer.render_interleaved_stereo(&mut odd);
    assert_eq!(odd, [1.0, 1.0, 0.0]);
}
