use lwsmf_audio::{
    AudioEngine, AudioError, AudioMixer, SeCache, SoundAction, SoundChannel::Se, SoundCmd,
    MAX_SE_BYTES, MAX_SE_ENTRIES, MAX_VOICES,
};

use super::{effect, near, render, wav, RATE};

#[test]
fn hits_and_replacements_promote_the_entry_before_eviction() {
    let mut cache = SeCache::default();
    assert!(cache.is_empty());
    assert_eq!(MAX_SE_ENTRIES, 64);
    for index in 0..64 {
        cache.insert(index.to_string(), effect(2, 0.25)).unwrap();
    }
    assert!(cache.get("0").is_some());
    cache.insert("1".into(), effect(3, 0.125)).unwrap();
    cache.insert("new".into(), effect(2, 0.5)).unwrap();
    assert_eq!(cache.len(), 64);
    assert_eq!(cache.resident_bytes(), (64 * 2 + 1) * 8);
    assert!(cache.get("2").is_none());
    assert!(cache.get("0").is_some());
    assert_eq!(cache.get("1").unwrap().frames(), &[[0.125; 2]; 3]);
}

#[test]
fn exact_byte_limit_evicts_multiple_lru_entries_before_admission() {
    assert_eq!(MAX_SE_BYTES, 24 * 1024 * 1024);
    let block_frames = MAX_SE_BYTES / 8 / 4;
    let mut cache = SeCache::default();
    for key in ["first", "second", "third", "fourth"] {
        cache.insert(key.into(), effect(block_frames, 0.5)).unwrap();
    }
    assert_eq!(cache.resident_bytes(), MAX_SE_BYTES);
    assert!(cache.get("first").is_some());
    cache
        .insert("large".into(), effect(block_frames * 2, 0.25))
        .unwrap();
    assert_eq!(cache.resident_bytes(), MAX_SE_BYTES);
    assert_eq!(cache.len(), 3);
    assert!(cache.get("second").is_none());
    assert!(cache.get("third").is_none());
    assert!(cache.get("first").is_some());
}

#[test]
fn active_pcm_remains_charged_after_eviction() {
    let mut cache = SeCache::default();
    cache
        .insert("old".into(), effect(MAX_SE_BYTES / 8, 0.25))
        .unwrap();
    let held = cache.get("old").unwrap();
    assert_eq!(
        cache.insert("extra".into(), effect(1, 0.25)),
        Err(AudioError::SeBudgetBusy)
    );
    assert_eq!(cache.resident_bytes(), MAX_SE_BYTES);
    drop(held);
    cache.insert("extra".into(), effect(1, 0.25)).unwrap();
    assert_eq!(cache.resident_bytes(), 8);
}

#[test]
fn oversized_wav_is_rejected_before_cache_admission() {
    let mut engine = AudioEngine::new(RATE).unwrap();
    let command = SoundCmd::play(Se, "long".into());
    let oversized = wav(RATE, 1, MAX_SE_BYTES / 8 + 1, |_| 0);
    assert_eq!(
        engine.apply(&command, Some(oversized)),
        Err(AudioError::SeTooLarge)
    );
    assert_eq!(engine.cache().resident_bytes(), 0);
    assert!(engine.cache().is_empty());
    assert_eq!(engine.mixer().active_voices(), 0);
}

#[test]
fn cached_mono_effects_mix_independent_volumes_and_stop_together() {
    let mut engine = AudioEngine::new(RATE).unwrap();
    let mut command = SoundCmd::play(Se, "bell".into());
    command.volume = 50;
    engine
        .apply(&command, Some(wav(RATE, 1, 100, |_| 16384)))
        .unwrap();
    command.volume = 25;
    engine.apply(&command, None).unwrap();
    assert_eq!(engine.cache().resident_bytes(), 800);
    assert_eq!(engine.mixer().active_voices(), 2);
    engine.mixer().set_channel_volume(Se, 0.5);
    let mut samples = [0.0; 4];
    engine.render_interleaved_stereo(&mut samples);
    assert_eq!(samples, [0.1875; 4]);
    command.action = SoundAction::Stop;
    engine.apply(&command, None).unwrap();
    assert_eq!(engine.mixer().active_voices(), 0);
}

#[test]
fn polyphony_steals_the_oldest_and_decays_its_last_sample() {
    let mut mixer = AudioMixer::new(RATE).unwrap();
    mixer.play_se(effect(500, 0.5), 100, 100);
    let silent = effect(500, 0.0);
    for _ in 1..MAX_VOICES {
        mixer.play_se(silent.clone(), 100, 100);
    }
    near(render(&mut mixer, 1)[0], 0.5);
    mixer.play_se(effect(500, 0.125), 100, 100);
    assert_eq!(mixer.active_voices(), 32);
    let tail = render(&mut mixer, 144);
    assert!(tail.windows(2).all(|pair| pair[0] > pair[1]));
    near(tail[143], 0.125);
    render(&mut mixer, 356);
    assert_eq!(mixer.active_voices(), 0);
}
