extends Node
## Three logical tracks plus overlapping SE voices. Uses the generated CI stub audio so
## the test never needs retail assets.

const EXPECTED := ["Sound/stub.wav", "Sound/stub.wav", "Sound/stub.wav"]

var checks := 0
var failures := 0


func _ready() -> void:
	if get_meta("_unified_runner", false):
		return
	var ok: bool = run_suite()
	get_tree().quit(0 if ok else 1)


func run_suite() -> bool:
	checks = 0
	failures = 0
	var assets := AssetDB.new(AssetDB.fallback_root())
	var mixer := AudioManager.new(assets)
	add_child(mixer)

	# 1. Three independent tracks.
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 12), "bgm play")
	_expect(mixer.current_file(AudioManager.CHANNEL_BGM).ends_with(EXPECTED[0]), "bgm file")
	_expect(mixer.play(AudioManager.CHANNEL_BGS, "Sound/stub.wav", 40, 30, 100, 0), "bgs play")
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 100, 0, 125, 6), "se play")
	var se_first := mixer.player_for(AudioManager.CHANNEL_SE)
	_expect(is_equal_approx(se_first.pitch_scale, 1.25), "se tempo sets pitch_scale")
	_expect(not se_first.playing, "se frames is a start delay, not an immediate fade-in")
	_expect(is_equal_approx(se_first.volume_db, AudioManager.volume_db(100)),
		"se delayed start keeps its target volume")
	_expect(mixer.se_voice_count() >= 4 and mixer.se_voice_count() <= 8, "se voice pool has 4..8 voices")
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 80, 0, 100, 6), "second se play")
	var se_second := mixer.player_for(AudioManager.CHANNEL_SE)
	_expect(se_first != se_second, "consecutive se use different pool voices")
	_expect(not se_second.playing and is_equal_approx(se_second.volume_db, AudioManager.volume_db(80)),
		"second delayed se also waits at target volume")
	_expect(mixer.track_count() == 3, "three tracks live")
	var bgm := mixer.player_for(AudioManager.CHANNEL_BGM)
	var bgs := mixer.player_for(AudioManager.CHANNEL_BGS)
	_expect(bgm != null and bgs != null and bgm != bgs, "per-channel players")
	_expect(bgm.stream != null and bgs.stream != null, "streams resolved")
	_expect(bgm.stream != bgs.stream, "per-channel streams must not share one cached resource")
	var bgm_wav := bgm.stream as AudioStreamWAV
	_expect(bgm_wav != null and bgm_wav.loop_begin == 0, "bgm loop begin stays 0 after bgs")
	var loop_wav := bgs.stream as AudioStreamWAV
	_expect(loop_wav != null, "stub loop stream is a wav")
	if loop_wav != null:
		var stub_total := roundi(loop_wav.get_length() * loop_wav.mix_rate)
		# loop_point is in 60 Hz game frames; AudioStreamWAV.loop_begin is clamped within [0, total_samples - 1].
		_expect(loop_wav.loop_begin == mini(roundi(30.0 * loop_wav.mix_rate / 60.0), maxi(0, stub_total - 1)),
			"wav loop begin converts frames to samples within stream bounds")
		_expect(loop_wav.loop_end == stub_total,
			"wav loop end covers the whole stream")
		var long_wav := AudioStreamWAV.new()
		long_wav.format = AudioStreamWAV.FORMAT_16_BITS
		long_wav.mix_rate = 22050
		var wav_data := PackedByteArray()
		wav_data.resize(22050 * 2)
		long_wav.data = wav_data
		mixer._apply_loop(long_wav, true, 30)
		_expect(long_wav.loop_begin == roundi(30.0 * 22050.0 / 60.0), "in-bounds wav loop begin converts frames to samples")
		_expect(long_wav.loop_end == 22050, "in-bounds wav loop end matches sample count")
		mixer._apply_loop(long_wav, true, 9999999)
		_expect(long_wav.loop_begin == 22049 and long_wav.loop_begin < long_wav.loop_end,
			"oversized wav loop_point clamps loop_begin below loop_end")

	# 2. A BGS play must never steal the BGM track (pre-W4 bug classified it as BGM).
	_expect(mixer.current_file(AudioManager.CHANNEL_BGM).ends_with("Sound/stub.wav"), "bgm intact after bgs")
	_expect(bgs.get("stream") != null, "bgs stream assigned")

	# 3. Re-playing the same BGM reuses its stream instead of restarting from zero.
	var bgm_stream := bgm.stream
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 12), "same bgm play")
	_expect(bgm.stream == bgm_stream, "same bgm keeps its stream and playback position")
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 60, 0, 100, 0), "same bgm volume change")
	_expect(bgm.stream == bgm_stream, "bgm volume change does not restart playback")
	_expect(int(mixer.current_track(AudioManager.CHANNEL_BGM).get("volume", -1)) == 60,
		"bgm volume state updates without a restart")

	# 4. Stop clears only its channel; snapshot lists live BGM/BGS tracks and omits transient SE.
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 100, 0, 100, 6), "se live during snapshot")
	var snap_with_se := mixer.snapshot()
	_expect(snap_with_se.size() == 2, "snapshot must omit transient SE channel")
	for entry in snap_with_se:
		_expect(int(entry.get("channel", -1)) != AudioManager.CHANNEL_SE, "snapshot entry must not be SE")
	mixer.stop(AudioManager.CHANNEL_SE, 0)
	_expect(mixer.current_file(AudioManager.CHANNEL_SE) == "", "se stopped")
	_expect(mixer.track_count() == 2, "two tracks after stop")
	var snap := mixer.snapshot()
	_expect(snap.size() == 2, "snapshot size")
	_expect(int(snap[0].get("channel", -1)) == AudioManager.CHANNEL_BGM, "snapshot bgm first")
	_expect(int(snap[1].get("channel", -1)) == AudioManager.CHANNEL_BGS, "snapshot bgs second")
	_expect(int(snap[1].get("loop_point", -1)) == 30, "loop point kept")
	_expect(bool(snap[1].get("loop", false)), "bgs loops")
	_expect(int(snap[0].get("volume", -1)) == 60, "volume kept")

	# 4b. Oversized WAV loop_point must clamp loop_begin below loop_end.
	_expect(mixer.play(AudioManager.CHANNEL_BGS, "Sound/stub.wav", 50, 9999999, 100, 0), "oversized loop_point play")
	var clamped_wav := mixer.player_for(AudioManager.CHANNEL_BGS).stream as AudioStreamWAV
	_expect(clamped_wav != null and clamped_wav.loop_begin >= 0 and clamped_wav.loop_begin < clamped_wav.loop_end,
		"oversized loop_point clamps loop_begin < loop_end")
	mixer.play(AudioManager.CHANNEL_BGS, "Sound/stub.wav", 40, 30, 100, 0)

	# 5. Reset then restore reproduces the live set and releases player streams.
	mixer.reset()
	_expect(mixer.track_count() == 0, "reset clears")
	_expect(mixer.player_for(AudioManager.CHANNEL_BGM).stream == null and mixer.player_for(AudioManager.CHANNEL_BGS).stream == null,
		"reset clears BGM/BGS player streams")
	for se_p in mixer._se_players:
		_expect(se_p.stream == null, "reset clears SE player stream")
	_expect(mixer.restore(snap), "restore accepted")
	_expect(mixer.track_count() == 2, "restored two")
	_expect(mixer.current_file(AudioManager.CHANNEL_BGS).ends_with("Sound/stub.wav"), "restored bgs file")
	_expect(int(mixer.current_track(AudioManager.CHANNEL_BGS).get("loop_point", -1)) == 30, "restored loop point")

	# 6. Bad input is rejected without side effects.
	_expect(not mixer.play(-1, "Sound/stub.wav", 100), "bad channel rejected")
	_expect(not mixer.play(AudioManager.CHANNEL_BGM, "", 100), "empty file rejected")
	_expect(not mixer.restore([{"channel": -1, "file": "Sound/stub.wav"}]), "bad restore reported")

	# 7. Volume mapping.
	_expect(is_equal_approx(AudioManager.volume_db(-5), 0.0), "negative volume clamps to full")
	_expect(AudioManager.volume_db(0) <= -60.0, "zero is silent")
	_expect(AudioManager.volume_db(50) < 0.0 and AudioManager.volume_db(50) > -10.0, "half is attenuated")

	# 8. SE forces non-looping even if embedded loop points exist or cached stream was looped.
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 100, 0, 100, 0), "se non-loop play")
	var se_wav := mixer.player_for(AudioManager.CHANNEL_SE).stream as AudioStreamWAV
	_expect(se_wav != null and se_wav.loop_mode == AudioStreamWAV.LOOP_DISABLED,
		"SE voice must disable WAV loop_mode so one-shot effects never loop")
	var se_ogg := AudioStreamOggVorbis.new()
	se_ogg.loop = true
	mixer._apply_loop(se_ogg, false, 0)
	_expect(not se_ogg.loop, "_apply_loop(..., false, 0) must clear Ogg Vorbis loop flag")

	# 9. Zero tempo normalizes to 100 in track state/snapshot, and Sys[100..102] master volumes adjust live players.
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 100, 0, 0, 0), "tempo=0 bgm play")
	var snap_zero_tempo := mixer.snapshot()
	_expect(snap_zero_tempo.size() == 1 and int(snap_zero_tempo[0].get("tempo", 0)) == 100,
		"snapshot must normalize tempo <= 0 to 100 so SaveCodec never rejects it")
	mixer.set_master_volumes(1, 40, 120)
	_expect(mixer.player_for(AudioManager.CHANNEL_BGM).volume_db <= -60.0,
		"master volume <= 1 must mute live BGM immediately")
	mixer.set_master_volumes(100, 100, 100)
	_expect(is_equal_approx(mixer.player_for(AudioManager.CHANNEL_BGM).volume_db, 0.0),
		"restoring master volume 100 must restore live BGM volume immediately")

	# 10. Missing SE must not kill active SE voices; per-voice SE volumes and fade-in tweens survive master changes.
	mixer.reset()
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 100, 0, 100, 0), "first SE voice plays")
	var se_v1 := mixer.player_for(AudioManager.CHANNEL_SE)
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 40, 0, 100, 6), "second delayed SE voice queued at lower volume")
	var se_v2 := mixer.player_for(AudioManager.CHANNEL_SE)
	_expect(not mixer.play(AudioManager.CHANNEL_SE, "Sound/definitely_missing_se.wav", 100, 0, 100, 0),
		"missing SE returns false")
	_expect(mixer._se_pending[mixer._se_players.find(se_v2)],
		"missing SE must not cancel active/pending SE voices")
	mixer.set_master_volumes(100, 100, 50)
	_expect(is_equal_approx(se_v2.volume_db, mixer._channel_volume_db(AudioManager.CHANNEL_SE, 40)),
		"pending SE voice updates relative to its own base volume on master change")
	_expect(is_equal_approx(se_v1.volume_db, mixer._channel_volume_db(AudioManager.CHANNEL_SE, 100)) or not se_v1.playing,
		"first SE voice keeps its own base volume independent of second SE")
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 100, 0, 100, 60), "fade-in BGM starts")
	var bgm_tween_player := mixer.player_for(AudioManager.CHANNEL_BGM)
	var db_before_master := bgm_tween_player.volume_db
	mixer.set_master_volumes(50, 100, 100)
	_expect(mixer._tweens[AudioManager.CHANNEL_BGM] != null and mixer._tweens[AudioManager.CHANNEL_BGM].is_valid(),
		"set_master_volumes must smoothly retarget active fade-in tween instead of killing it")
	_expect(is_equal_approx(bgm_tween_player.volume_db, db_before_master),
		"retargeting fade-in must not pop player volume immediately to full target")

	# 11. Zero-copy shared SE streams and background pause/resume audio lifecycle.
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 100, 0, 100, 0), "shared se 1")
	var se_shared_a := mixer.player_for(AudioManager.CHANNEL_SE).stream
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 90, 0, 100, 0), "shared se 2")
	var se_shared_b := mixer.player_for(AudioManager.CHANNEL_SE).stream
	_expect(se_shared_a != null and se_shared_a == se_shared_b,
		"SE voices should share cached non-looping AudioStream without per-play deep duplicate")
	mixer.pause_for_background()
	_expect(mixer.is_background_paused(), "pause_for_background marks background pause active")
	var bgm_paused_player := mixer.player_for(AudioManager.CHANNEL_BGM)
	_expect(bgm_paused_player.stream_paused or not bgm_paused_player.playing,
		"pause_for_background pauses active BGM playback")
	_expect(not mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 100, 0, 100, 0),
		"play rejects SE while background paused")
	_expect(not mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 100, 0, 100, 0),
		"play rejects BGM while background paused")
	if AudioServer.get_bus_count() > 0:
		_expect(AudioServer.is_bus_mute(0), "pause_for_background mutes master bus")
	mixer.resume_from_background()
	_expect(not mixer.is_background_paused(), "resume_from_background clears background pause")
	_expect(not bgm_paused_player.stream_paused, "resume_from_background clears stream_paused")
	if AudioServer.get_bus_count() > 0:
		_expect(not AudioServer.is_bus_mute(0), "resume_from_background unmutes master bus")

	# 12. Background pause stops pending SE/tweens, preserves paused snapshot positions, and recalibrates volume on resume.
	mixer.reset()
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 60), "bgm fade-in before background")
	_expect(mixer.play(AudioManager.CHANNEL_SE, "Sound/stub.wav", 100, 0, 100, 30), "pending delayed SE before background")
	mixer._paused_positions[AudioManager.CHANNEL_BGM] = 0.0
	mixer.pause_for_background()
	_expect(mixer._tweens[AudioManager.CHANNEL_BGM] == null, "pause_for_background kills active BGM tween")
	_expect(not mixer._se_pending.has(true), "pause_for_background cancels pending delayed SE")
	if mixer._paused_playing[AudioManager.CHANNEL_BGM]:
		mixer._paused_positions[AudioManager.CHANNEL_BGM] = 0.42
		var paused_snap := mixer.snapshot()
		_expect(paused_snap.size() == 1 and int(paused_snap[0].get("position_ms", 0)) == 420,
			"snapshot while paused reports _paused_positions instead of 0.0")
	mixer.set_master_volumes(50, 100, 100)
	mixer.resume_from_background()
	_expect(is_equal_approx(mixer.player_for(AudioManager.CHANNEL_BGM).volume_db, mixer._channel_volume_db(AudioManager.CHANNEL_BGM, 80)),
		"resume_from_background recalibrates channel volume_db before play()")
	mixer.set_master_volumes(100, 100, 100)

	# 13. Conditional stream duplicate: BGM skips duplicate when no other active player shares cached stream.
	mixer.reset()
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0), "bgm zero-copy play")
	_expect(mixer.player_for(AudioManager.CHANNEL_BGM).stream == assets.audio("Sound/stub.wav"),
		"idle BGS lets BGM reuse cached stream without duplicating")

	# 14. Background resume still calls play() if OS stopped underlying playback while stream_paused remained true.
	mixer.reset()
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 120, 0), "bgm play before interruption")
	mixer.pause_for_background()
	var interrupted_player := mixer.player_for(AudioManager.CHANNEL_BGM)
	mixer._paused_playing[AudioManager.CHANNEL_BGM] = true
	mixer._paused_positions[AudioManager.CHANNEL_BGM] = 0.25
	interrupted_player.stop()
	interrupted_player.stream_paused = true
	mixer.set_master_volumes(50, 100, 100)
	mixer.resume_from_background()
	_expect(not interrupted_player.stream_paused, "resume_from_background clears stream_paused after interruption")
	_expect(interrupted_player.playing, "resume_from_background restarts playback when player stopped despite stream_paused")
	_expect(is_equal_approx(interrupted_player.volume_db, mixer._channel_volume_db(AudioManager.CHANNEL_BGM, 80)),
		"resume_from_background recalibrates volume_db on interrupted stream")
	_expect(is_equal_approx(interrupted_player.pitch_scale, 1.2),
		"resume_from_background recalibrates pitch_scale on interrupted stream")
	mixer.set_master_volumes(100, 100, 100)

	# 15. _se_unloop_cache enforces LRU cap and trim_for_memory_pressure preserves stream_paused tracks.
	mixer.reset()
	var base_wav := assets.audio("Sound/stub.wav") as AudioStreamWAV
	if base_wav != null:
		for i in range(AudioManager.SE_UNLOOP_CACHE_MAX + 4):
			var loop_se := base_wav.duplicate() as AudioStreamWAV
			loop_se.loop_mode = AudioStreamWAV.LOOP_FORWARD
			var se_key := "Sound/se_unloop_test_%d.wav" % i
			assets._cache[assets._audio_cache_key(se_key)] = loop_se
			_expect(mixer.play(AudioManager.CHANNEL_SE, se_key, 90, 0, 100, 0), "play looping SE %d" % i)
		_expect(mixer._se_unloop_cache.size() <= AudioManager.SE_UNLOOP_CACHE_MAX,
			"_se_unloop_cache size must stay capped at %d (got %d)" % [AudioManager.SE_UNLOOP_CACHE_MAX, mixer._se_unloop_cache.size()])
		_expect(not mixer._se_unloop_cache.has("Sound/se_unloop_test_0.wav"),
			"_se_unloop_cache must evict oldest entries on LRU overflow")

	mixer.reset()
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0), "bgm play before memory trim")
	_expect(mixer.play(AudioManager.CHANNEL_BGS, "Sound/stub.wav", 50, 0, 100, 0), "bgs play before stop")
	mixer.stop(AudioManager.CHANNEL_BGS, 0)
	mixer.pause_for_background()
	var bgm_paused := mixer.player_for(AudioManager.CHANNEL_BGM)
	var bgs_idle := mixer.player_for(AudioManager.CHANNEL_BGS)
	mixer.trim_for_memory_pressure()
	_expect(mixer._se_unloop_cache.is_empty(), "trim_for_memory_pressure must clear _se_unloop_cache")
	_expect(bgs_idle.stream == null, "trim_for_memory_pressure must clear stopped/idle player stream")
	_expect(bgm_paused.stream != null and bgm_paused.stream_paused,
		"trim_for_memory_pressure must preserve stream_paused background BGM for resume")
	mixer.resume_from_background()
	_expect(not bgm_paused.stream_paused, "resume_from_background succeeds after trim_for_memory_pressure")

	# 16. iOS background pause (release_streams=true) releases BGM/BGS streams and resumes by saved position.
	mixer.reset()
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 85, 12, 110, 0), "bgm play before iOS release pause")
	_expect(mixer.play(AudioManager.CHANNEL_BGS, "Sound/stub.wav", 60, 24, 95, 0), "bgs play same file with distinct loop_point")
	var bgm_ios := mixer.player_for(AudioManager.CHANNEL_BGM)
	var bgs_ios := mixer.player_for(AudioManager.CHANNEL_BGS)
	mixer.pause_for_background(true)
	_expect(bgm_ios.stream == null and not bgm_ios.playing and not bgm_ios.stream_paused,
		"iOS pause_for_background(true) releases BGM stream reference")
	_expect(bgs_ios.stream == null and not bgs_ios.playing and not bgs_ios.stream_paused,
		"iOS pause_for_background(true) releases BGS stream reference")
	_expect(mixer._paused_playing[AudioManager.CHANNEL_BGM] and mixer._paused_playing[AudioManager.CHANNEL_BGS],
		"iOS pause_for_background(true) keeps both channels marked resumable")
	mixer._paused_positions[AudioManager.CHANNEL_BGM] = 0.05
	assets.on_low_memory()
	mixer.resume_from_background()
	_expect(bgm_ios.stream != null and bgm_ios.playing and not bgm_ios.stream_paused,
		"resume_from_background reloads and resumes released BGM stream")
	_expect(bgs_ios.stream != null and bgs_ios.playing and not bgs_ios.stream_paused,
		"resume_from_background reloads and resumes released BGS stream")
	_expect(bgm_ios.stream != bgs_ios.stream,
		"resume_from_background duplicates shared BGM/BGS file to keep independent loop points")
	_expect(is_equal_approx(bgm_ios.pitch_scale, 1.1) and is_equal_approx(bgs_ios.pitch_scale, 0.95),
		"resume_from_background restores tempo pitch scales after stream reload")
	_expect(is_equal_approx(bgm_ios.volume_db, AudioManager.volume_db(85)),
		"resume_from_background restores BGM volume_db after stream reload")

	# 17. Dual-layer volume model: retail 7-level master x user 3-track 0..10 (11-level) + one-click mute + fade Tween compatibility.
	mixer.reset()
	var masters := mixer._master_volumes
	var levels := mixer._user_track_levels
	mixer.set_master_volumes(80, 60, 120)
	mixer.set_user_mix(5, 8, 4, false)
	_expect(is_same(masters, mixer._master_volumes) and masters == [80, 60, 120],
		"master volumes update all channels in place")
	_expect(is_same(levels, mixer._user_track_levels) and levels == [5, 8, 4],
		"user levels update all channels in place")
	var mix_state := mixer.user_mix()
	_expect(int(mix_state.get("bgm", -1)) == 5 and int(mix_state.get("bgs", -1)) == 8 \
		and int(mix_state.get("se", -1)) == 4 and not bool(mix_state.get("muted", true)),
		"user_mix reports clamped 3-track levels and mute flag")
	mixer.set_user_mix(-3, 99, 5, false)
	var clamped_mix := mixer.user_mix()
	_expect(int(clamped_mix.get("bgm", -1)) == 0 and int(clamped_mix.get("bgs", -1)) == 10 and int(clamped_mix.get("se", -1)) == 5,
		"set_user_mix clamps levels strictly into 0..10")
	mixer.set_user_mix(5, 8, 4, false)
	var expected_bgm_db := maxf(-60.0, linear_to_db(0.8 * 0.8 * 0.5))
	var expected_bgs_db := maxf(-60.0, linear_to_db(0.5 * 0.6 * 0.8))
	var expected_se_db := maxf(-60.0, linear_to_db(1.0 * 1.2 * 0.4))
	_expect(is_equal_approx(mixer._channel_volume_db(AudioManager.CHANNEL_BGM, 80), expected_bgm_db),
		"BGM channel composes track_vol * retail_master * user_level/10 accurately")
	_expect(is_equal_approx(mixer._channel_volume_db(AudioManager.CHANNEL_BGS, 50), expected_bgs_db),
		"BGS channel composes track_vol * retail_master * user_level/10 accurately")
	_expect(is_equal_approx(mixer._channel_volume_db(AudioManager.CHANNEL_SE, 100), expected_se_db),
		"SE channel composes track_vol * clamp(retail_master,0,1.2) * user_level/10 accurately")
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0), "bgm play with user mix")
	_expect(is_equal_approx(mixer.player_for(AudioManager.CHANNEL_BGM).volume_db, expected_bgm_db),
		"live BGM player applies composed dual-layer volume_db")
	var live_bgm := mixer.player_for(AudioManager.CHANNEL_BGM)
	mixer.set_master_volumes(50, 60, 120)
	_expect(masters[AudioManager.CHANNEL_BGM] == 50 and is_equal_approx(live_bgm.volume_db, linear_to_db(0.8 * 0.5 * 0.5)),
		"a single master change updates live gain")
	mixer.set_user_mix(7, 8, 4, false)
	_expect(levels[AudioManager.CHANNEL_BGM] == 7 and is_equal_approx(live_bgm.volume_db, linear_to_db(0.8 * 0.5 * 0.7)),
		"a single user level change updates live gain")
	mixer.set_master_volumes(80, 60, 120)
	mixer.set_user_mix(5, 8, 4, false)
	mixer.set_user_mix(5, 8, 4, true)
	_expect(mixer._user_muted and levels == [5, 8, 4], "mute alone preserves track levels")
	_expect(is_equal_approx(mixer.player_for(AudioManager.CHANNEL_BGM).volume_db, -60.0),
		"one-click mute drops live BGM immediately to -60.0 dB")
	mixer.set_user_mix(0, 8, 4, false)
	_expect(is_equal_approx(mixer.player_for(AudioManager.CHANNEL_BGM).volume_db, -60.0),
		"user level 0 drops live BGM to -60.0 dB without muting other tracks")
	mixer.set_user_mix(10, 10, 10, false)
	_expect(not mixer._user_muted and is_equal_approx(live_bgm.volume_db, linear_to_db(0.8 * 0.8)),
		"raising BGM from zero restores live gain")
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 100, 0, 100, 60), "fade-in BGM before set_user_mix")
	var fade_player := mixer.player_for(AudioManager.CHANNEL_BGM)
	var fade_db_before := fade_player.volume_db
	var original_fade := mixer._tweens[AudioManager.CHANNEL_BGM]
	mixer.set_master_volumes(80, 60, 120)
	mixer.set_user_mix(10, 11, 99, false)
	_expect(original_fade.is_valid() and mixer._tweens[AudioManager.CHANNEL_BGM] == original_fade,
		"identical masters and equivalent clamped levels leave the active fade untouched")
	mixer.set_user_mix(4, 10, 10, false)
	_expect(mixer._tweens[AudioManager.CHANNEL_BGM] != null and mixer._tweens[AudioManager.CHANNEL_BGM].is_valid(),
		"set_user_mix smoothly retargets active fade-in Tween instead of snapping")
	_expect(is_equal_approx(fade_player.volume_db, fade_db_before),
		"retargeting fade-in via set_user_mix does not pop volume_db immediately")

	# 18. A4 audio route self-heal: reconcile_audio_output restarts unexpectedly stopped active tracks
	#     with recorded position & pitch, while respecting stream_paused and user mute.
	mixer.reset()
	mixer.set_master_volumes(100, 100, 100)
	mixer.set_user_mix(7, 6, 10, false)
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 90, 0, 115, 0), "bgm play before route switch")
	_expect(mixer.play(AudioManager.CHANNEL_BGS, "Sound/stub.wav", 50, 0, 90, 0), "bgs play before route switch")
	var rec_bgm := mixer.player_for(AudioManager.CHANNEL_BGM)
	var rec_bgs := mixer.player_for(AudioManager.CHANNEL_BGS)
	mixer._last_known_positions[AudioManager.CHANNEL_BGM] = 0.04
	mixer._output_device_override = "Bluetooth Headset A"
	rec_bgm.stop() # Simulate OS audio route drop stopping playback while stream_paused remains false.
	rec_bgs.stream_paused = true # Deliberately paused track must NOT be restarted.
	_expect(mixer.reconcile_audio_output(), "reconcile_audio_output reports recovery on route switch/drop")
	_expect(rec_bgm.playing and not rec_bgm.stream_paused, "reconcile_audio_output restarts dropped unmuted BGM")
	_expect(is_equal_approx(rec_bgm.pitch_scale, 1.15), "reconcile_audio_output preserves BGM tempo pitch_scale")
	_expect(is_equal_approx(rec_bgm.volume_db, mixer._channel_volume_db(AudioManager.CHANNEL_BGM, 90)),
		"reconcile_audio_output reapplies dual-layer merged volume_db")
	_expect(rec_bgs.stream_paused, "reconcile_audio_output must not resume deliberately stream_paused BGS")
	# While user muted, stopped track stays un-restarted; unmuting heals it immediately.
	mixer.set_user_mix(7, 6, 10, true)
	rec_bgm.stop()
	mixer.reconcile_audio_output()
	_expect(not rec_bgm.playing, "reconcile_audio_output does not restart BGM while user muted")
	mixer.set_user_mix(7, 6, 10, false)
	_expect(rec_bgm.playing, "unmuting via set_user_mix heals stopped BGM automatically")
	mixer._output_device_override = ""
	mixer.set_user_mix(10, 10, 10, false)

	# 19. B9: non-looping tracks finish naturally, reconcile retry backoff caps, snapshot falls back to last position.
	mixer.reset()
	mixer.set_master_volumes(100, 100, 100)
	mixer.set_user_mix(10, 10, 10, false)
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0, false), "non-loop bgm play")
	_expect(not bool(mixer.current_track(AudioManager.CHANNEL_BGM).get("loop", true)), "non-loop flag stored on track")
	var nonloop_player := mixer.player_for(AudioManager.CHANNEL_BGM)
	nonloop_player.finished.emit()
	_expect(mixer.current_file(AudioManager.CHANNEL_BGM) == "", "natural end clears non-loop track")
	mixer.reconcile_audio_output()
	_expect(mixer.current_file(AudioManager.CHANNEL_BGM) == "", "natural end must not be restarted by reconcile")

	mixer.reset()
	mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0)
	var dropped_player := mixer.player_for(AudioManager.CHANNEL_BGM)
	dropped_player.stop()
	mixer._last_known_positions[AudioManager.CHANNEL_BGM] = 1.25
	var drop_snap := mixer.snapshot()
	_expect(drop_snap.size() == 1 and int(drop_snap[0].get("position_ms", 0)) == 1250,
		"snapshot must fall back to _last_known_positions after foreground route drop")

	mixer.reset()
	mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0)
	var retry_player := mixer.player_for(AudioManager.CHANNEL_BGM)
	retry_player.stop()
	retry_player.stream = null
	mixer._tracks[AudioManager.CHANNEL_BGM]["file"] = "Sound/definitely_missing.wav"
	mixer._reconcile_failures[AudioManager.CHANNEL_BGM] = 0
	mixer._reconcile_cooldown_until_ms[AudioManager.CHANNEL_BGM] = 0
	mixer.reconcile_audio_output()
	_expect(int(mixer._reconcile_failures[AudioManager.CHANNEL_BGM]) == 1, "failed reconcile records attempt 1")
	_expect(int(mixer._reconcile_cooldown_until_ms[AudioManager.CHANNEL_BGM]) > 0, "failed reconcile sets backoff")
	mixer.reconcile_audio_output()
	_expect(int(mixer._reconcile_failures[AudioManager.CHANNEL_BGM]) == 1, "cooldown skips immediate retry")
	for _retry_step in 8:
		mixer._reconcile_cooldown_until_ms[AudioManager.CHANNEL_BGM] = 0
		mixer.reconcile_audio_output()
	_expect(int(mixer._reconcile_cooldown_until_ms[AudioManager.CHANNEL_BGM]) == -1,
		"reconcile retry loop must stop after caps attempts with backoff")

	# 20. restore() reuses matching live BGM/BGS streams without reset() and stops omitted channels.
	mixer.reset()
	_expect(mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0), "restore-reuse bgm start")
	_expect(mixer.play(AudioManager.CHANNEL_BGS, "Sound/stub.wav", 50, 30, 100, 0), "restore-reuse bgs start")
	var live_bgm_stream := mixer.player_for(AudioManager.CHANNEL_BGM).stream
	var reuse_ok := mixer.restore([
		{"channel": AudioManager.CHANNEL_BGM, "file": "Sound/stub.wav", "volume": 65, "loop": true, "loop_point": 0, "tempo": 110, "position_ms": 0},
	])
	_expect(reuse_ok, "restore same-track returns true")
	_expect(mixer.player_for(AudioManager.CHANNEL_BGM).stream == live_bgm_stream,
		"restore() must reuse active BGM AudioStream when track matches instead of resetting")
	_expect(int(mixer.current_track(AudioManager.CHANNEL_BGM).get("volume", -1)) == 65,
		"restore() updates volume smoothly on reused BGM track")
	_expect(is_equal_approx(mixer.player_for(AudioManager.CHANNEL_BGM).pitch_scale, 1.1),
		"restore() updates tempo pitch_scale on reused BGM track")
	_expect(mixer.current_file(AudioManager.CHANNEL_BGS) == "" and mixer.player_for(AudioManager.CHANNEL_BGS).stream == null,
		"restore() stops channels omitted from target snapshot")

	# 21. Loop offset and restore seek_sec clamp safely to stream length.
	mixer.reset()
	var ogg := AudioStreamOggVorbis.new()
	mixer._apply_loop(ogg, true, 999999)
	_expect(ogg.loop_offset >= 0.0, "ogg loop_offset stays non-negative")
	var mp3 := AudioStreamMP3.new()
	mixer._apply_loop(mp3, true, -50)
	_expect(is_equal_approx(mp3.loop_offset, 0.0), "negative loop_point clamps mp3 loop_offset to 0")
	var wav_short := AudioStreamWAV.new()
	wav_short.mix_rate = 8000
	wav_short.format = AudioStreamWAV.FORMAT_8_BITS
	var pcm := PackedByteArray()
	pcm.resize(800) # 0.1s
	wav_short.data = pcm
	assets._cache[assets._audio_cache_key("Sound/short_seek.wav")] = wav_short
	_expect(mixer.restore([
		{"channel": AudioManager.CHANNEL_BGM, "file": "Sound/short_seek.wav", "volume": 80, "loop": true, "loop_point": 0, "tempo": 100, "position_ms": 60000},
	]), "restore clamps oversized seek position cleanly")
	_expect(float(mixer._last_known_positions[AudioManager.CHANNEL_BGM]) < 0.1,
		"restore clamps _last_known_positions within stream length")

	# 22. restore() while paused queues deferred play with position_ms and seeks on resume.
	mixer.reset()
	mixer.pause_for_background(false)
	var paused_restore_ok := mixer.restore([
		{"channel": AudioManager.CHANNEL_BGM, "file": "Sound/short_seek.wav", "volume": 72, "loop": true, "loop_point": 0, "tempo": 100, "position_ms": 60},
	])
	_expect(paused_restore_ok, "restore while paused succeeds for valid deferred BGM")
	var paused_snap := mixer.snapshot()
	_expect(paused_snap.size() == 1 and int(paused_snap[0].get("position_ms", -1)) == 60,
		"snapshot preserves deferred position_ms while paused")
	mixer.resume_from_background()
	_expect(mixer.current_file(AudioManager.CHANNEL_BGM) == "Sound/short_seek.wav",
		"resume_from_background replays deferred restored BGM")
	_expect(is_equal_approx(float(mixer._last_known_positions[AudioManager.CHANNEL_BGM]), 0.06),
		"resume_from_background seeks deferred restored BGM to saved position")

	mixer.reset()
	if failures == 0:
		print("AUDIO_MANAGER_TEST_OK checks=%d" % checks)
		return true
	printerr("AUDIO_MANAGER_TEST_FAILED checks=%d failures=%d" % [checks, failures])
	return false


func _expect(ok: bool, label: String) -> void:
	checks += 1
	if not ok:
		failures += 1
		printerr("AUDIO_MANAGER_ASSERT " + label)
