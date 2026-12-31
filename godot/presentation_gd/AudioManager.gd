class_name AudioManager
extends Node
## BGM / BGS / SE mixer. BGM and BGS own one player each; SE rotates through a small
## voice pool so short effects can overlap. Each logical channel keeps one authoritative
## state for snapshot/restore by GameSession.
##
## Opcode 140 encodes the sound type in intArgs[0] bits 4..7: 0 = BGM, 1 = BGS, 2 = SE.
## intArgs[5] is tempo (100 = normal) and intArgs[6] the loop point in 60 Hz frames.

const CHANNEL_BGM := 0
const CHANNEL_BGS := 1
const CHANNEL_SE := 2
const _LONG_CHANNELS: Array[int] = [CHANNEL_BGM, CHANNEL_BGS]
const CHANNEL_COUNT := 3
const SE_VOICE_COUNT := 6
const SE_UNLOOP_CACHE_MAX := 16
const SILENT_DB := -80.0
const USER_LEVEL_MIN := 0
const USER_LEVEL_MAX := 10
const RECONCILE_MAX_RETRIES := 5
const RECONCILE_BACKOFF_BASE_SEC := 0.25
const RECONCILE_BACKOFF_MAX_SEC := 2.0

var _assets: AssetDB
var _players: Array[AudioStreamPlayer] = []
var _se_players: Array[AudioStreamPlayer] = []
var _tracks: Array[Dictionary] = []
var _tweens: Array[Tween] = []
var _se_tweens: Array[Tween] = []
var _se_start_tokens: Array[int] = []
var _se_pending: Array[bool] = []
var _se_volumes: Array[int] = []
var _fade_end_msec: Array[int] = [0, 0]
var _active_se_voice := 0
var _next_se_voice := 0
var _master_volumes: Array[int] = [100, 100, 100]
var _user_track_levels: Array[int] = [USER_LEVEL_MAX, USER_LEVEL_MAX, USER_LEVEL_MAX]
var _user_muted := false
var _app_paused := false
var _prev_master_muted := false
var _paused_positions: Array[float] = [0.0, 0.0]
var _paused_playing: Array[bool] = [false, false]
var _stream_loop_defaults: Dictionary = {}
var _deferred_plays: Dictionary = {}  # channel -> {file, volume, loop_point, tempo, frames}
var _last_known_positions: Array[float] = [0.0, 0.0]
var _last_output_device := ""
var _output_device_override := ""
var _se_unloop_cache: Dictionary = {}  # file -> {src: AudioStream, stream: AudioStream}
var _se_unloop_lru: Array[String] = []
var _long_ended: Array[bool] = [false, false]
var _reconcile_failures: Array[int] = [0, 0]
var _reconcile_cooldown_until_ms: Array[int] = [0, 0]


func _init(assets: AssetDB) -> void:
	_assets = assets
	_last_output_device = _current_output_device()
	for channel in 2:
		var player := AudioStreamPlayer.new()
		player.name = ["Bgm", "Bgs"][channel]
		add_child(player)
		player.finished.connect(_on_long_player_finished.bind(channel))
		_players.append(player)
	for voice in SE_VOICE_COUNT:
		var player := AudioStreamPlayer.new()
		player.name = "Se%d" % (voice + 1)
		add_child(player)
		player.finished.connect(_on_se_finished.bind(voice))
		_se_players.append(player)
		_se_tweens.append(null)
		_se_start_tokens.append(0)
		_se_pending.append(false)
		_se_volumes.append(100)
	for channel in CHANNEL_COUNT:
		_tracks.append({})
		_tweens.append(null)


## Start one track. `frames` is the fade-in length (BGM/BGS) or the start delay (SE).
func play(channel: int, file: String, volume: int, loop_point: int = 0, tempo: int = 100, frames: int = 0, looping: bool = true) -> bool:
	if channel < 0 or channel >= CHANNEL_COUNT:
		return false
	if _app_paused:
		if file.is_empty():
			_deferred_plays.erase(channel)
			stop(channel, 0)
			return false
		if channel == CHANNEL_BGM or channel == CHANNEL_BGS:
			_deferred_plays[channel] = {
				"file": file,
				"volume": volume,
				"loop": looping,
				"loop_point": loop_point,
				"tempo": tempo,
				"frames": frames,
			}
			_paused_playing[channel] = false
		return false
	if file.is_empty():
		stop(channel, frames)
		return false
	if channel == CHANNEL_SE:
		return _play_se(file, volume, tempo, frames)
	return _play_long(channel, file, volume, loop_point, tempo, frames, looping)


func _play_long(channel: int, file: String, volume: int, loop_point: int, tempo: int, frames: int, looping: bool = true) -> bool:
	var norm_tempo := _normalized_tempo(tempo)
	var track: Dictionary = _tracks[channel]
	var player := _players[channel]
	var same_track := not track.is_empty() \
		and str(track.get("file", "")) == file \
		and int(track.get("loop_point", 0)) == loop_point \
		and bool(track.get("loop", true)) == looping \
		and player.stream != null
	if same_track:
		player.stream_paused = false
		player.pitch_scale = _tempo_scale(norm_tempo)
		_apply_long_volume(channel, volume, frames)
		if not player.playing and not _long_ended[channel]:
			player.play()
		track["volume"] = volume
		track["tempo"] = norm_tempo
		return true

	var stream := _acquire_long_stream(channel, file, loop_point, looping)
	if stream == null:
		push_warning("AudioManager: missing audio %s" % file)
		stop(channel, 0)
		return false
	player.stream = stream
	player.pitch_scale = _tempo_scale(norm_tempo)

	var fade := maxf(float(frames) / 60.0, 0.0)
	var use_fade := fade > 0.0 and is_inside_tree()
	_kill_tween(channel)
	_last_known_positions[channel] = 0.0
	_long_ended[channel] = false
	_reconcile_failures[channel] = 0
	_reconcile_cooldown_until_ms[channel] = 0
	player.stream_paused = false
	player.stop()
	var target_db := _channel_volume_db(channel, volume)
	if use_fade:
		player.volume_db = SILENT_DB
	else:
		player.volume_db = target_db
	player.play()
	if use_fade:
		var end_msec := Time.get_ticks_msec() + int(round(fade * 1000.0))
		_fade_end_msec[channel] = end_msec
		var tween := create_tween()
		tween.tween_property(player, "volume_db", target_db, fade)
		_tweens[channel] = tween

	_tracks[channel] = {
		"file": file,
		"volume": volume,
		"loop": looping,
		"loop_point": loop_point,
		"tempo": norm_tempo,
	}
	return true


func _on_long_player_finished(channel: int) -> void:
	if channel < 0 or channel >= 2:
		return
	var track: Dictionary = _tracks[channel]
	if track.is_empty():
		return
	if bool(track.get("loop", true)):
		return
	# Natural end of a non-looping BGM/BGS: clear the live track so reconnect/snapshot never restart it.
	var player := _players[channel]
	if player.stream != null:
		_last_known_positions[channel] = maxf(0.0, player.stream.get_length())
	_long_ended[channel] = true
	_tracks[channel] = {}
	_paused_playing[channel] = false
	_deferred_plays.erase(channel)


func _play_se(file: String, volume: int, tempo: int, frames: int) -> bool:
	var norm_tempo := _normalized_tempo(tempo)
	var cached := _assets.audio(file)
	if cached == null:
		push_warning("AudioManager: missing audio %s" % file)
		return false
	# AssetDB initializes cached streams with loop=false; reuse shared read-only stream zero-copy
	# unless the cached resource somehow carries looping metadata.
	var stream := cached
	var needs_unloop := ("loop" in cached and bool(cached.get("loop"))) \
		or (cached is AudioStreamWAV and (cached as AudioStreamWAV).loop_mode != AudioStreamWAV.LOOP_DISABLED)
	if needs_unloop:
		var cached_entry: Variant = _se_unloop_cache.get(file, null)
		if cached_entry is Dictionary and (cached_entry as Dictionary).get("src", null) == cached:
			_se_unloop_lru.erase(file)
			_se_unloop_lru.append(file)
			stream = (cached_entry as Dictionary).get("stream", cached)
		else:
			var dup := cached.duplicate() as AudioStream
			stream = dup if dup != null else cached
			_apply_loop(stream, false, 0)
			if dup != null:
				_se_unloop_cache[file] = {"src": cached, "stream": dup}
				_se_unloop_lru.erase(file)
				_se_unloop_lru.append(file)
				while _se_unloop_lru.size() > SE_UNLOOP_CACHE_MAX:
					var oldest: String = _se_unloop_lru.pop_front()
					_se_unloop_cache.erase(oldest)
	var voice := _take_se_voice()
	var player := _se_players[voice]
	_invalidate_se_voice(voice)
	player.stream = stream
	player.pitch_scale = _tempo_scale(norm_tempo)
	_se_volumes[voice] = volume
	player.volume_db = _channel_volume_db(CHANNEL_SE, volume)
	_active_se_voice = voice
	var token := _se_start_tokens[voice]
	var delay := maxf(float(frames) / 60.0, 0.0)
	if delay > 0.0 and is_inside_tree():
		_se_pending[voice] = true
		var timer := get_tree().create_timer(delay)
		timer.timeout.connect(_start_se_voice.bind(voice, token))
	else:
		player.play()
	_tracks[CHANNEL_SE] = {
		"file": file,
		"volume": volume,
		"loop": false,
		"loop_point": 0,
		"tempo": norm_tempo,
	}
	return true


## Stop one track; `frames` is the fade-out length.
func stop(channel: int, frames: int = 0) -> void:
	if channel < 0 or channel >= CHANNEL_COUNT:
		return
	_deferred_plays.erase(channel)
	_tracks[channel] = {}
	if channel == CHANNEL_SE:
		_stop_all_se(frames)
		return
	_long_ended[channel] = false
	_reconcile_failures[channel] = 0
	_reconcile_cooldown_until_ms[channel] = 0
	_last_known_positions[channel] = 0.0
	var player := _players[channel]
	if not player.playing and not player.stream_paused:
		return
	var fade := maxf(float(frames) / 60.0, 0.0)
	_kill_tween(channel)
	if fade <= 0.0 or not is_inside_tree() or player.stream_paused:
		player.stream_paused = false
		player.stop()
		return
	var tween := create_tween()
	tween.tween_property(player, "volume_db", SILENT_DB, fade)
	tween.tween_callback(player.stop)
	_tweens[channel] = tween


func reset() -> void:
	_paused_playing = [false, false]
	_paused_positions = [0.0, 0.0]
	_deferred_plays.clear()
	_last_known_positions = [0.0, 0.0]
	_long_ended = [false, false]
	_reconcile_failures = [0, 0]
	_reconcile_cooldown_until_ms = [0, 0]
	_se_unloop_cache.clear()
	_se_unloop_lru.clear()
	for voice in _se_players.size():
		_invalidate_se_voice(voice)
		_se_players[voice].stream = null
	for channel in _players.size():
		_kill_tween(channel)
		_players[channel].stream_paused = false
		_players[channel].stop()
		_restore_stream_loop_default(_players[channel].stream)
		_players[channel].stream = null
	_stream_loop_defaults.clear()
	for channel in CHANNEL_COUNT:
		_tracks[channel] = {}


func has_active_fades_or_pending_se() -> bool:
	for tween in _tweens:
		if tween != null and tween.is_valid() and tween.is_running():
			return true
	for tween in _se_tweens:
		if tween != null and tween.is_valid() and tween.is_running():
			return true
	for pending in _se_pending:
		if pending:
			return true
	return false


## Drop cached unlooped SE streams and idle player references while preserving paused background tracks.
func trim_for_memory_pressure() -> void:
	_se_unloop_cache.clear()
	_se_unloop_lru.clear()
	for channel in _players.size():
		var player := _players[channel]
		if player.playing or player.stream_paused:
			continue
		if channel < _paused_playing.size() and _paused_playing[channel]:
			continue
		player.stream = null
	for voice in _se_players.size():
		var se_player := _se_players[voice]
		if se_player.playing or se_player.stream_paused or _se_pending[voice]:
			continue
		se_player.stream = null


func is_background_paused() -> bool:
	return _app_paused


func pause_for_background(release_streams: bool = OS.has_feature("ios")) -> void:
	if _app_paused:
		return
	_app_paused = true
	if AudioServer.get_bus_count() > 0:
		_prev_master_muted = AudioServer.is_bus_mute(0)
		AudioServer.set_bus_mute(0, true)
	for channel in [CHANNEL_BGM, CHANNEL_BGS]:
		_kill_tween(channel)
		var player := _players[channel]
		var track: Dictionary = _tracks[channel]
		if track.is_empty() or player.stream == null:
			_paused_playing[channel] = false
			player.stream_paused = false
			player.stop()
			if release_streams:
				player.stream = null
			continue
		player.volume_db = _channel_volume_db(channel, int(track.get("volume", 100)))
		# Keep the active track resumable even if an OS audio interruption stopped playback before pause.
		var pos_now := maxf(0.0, player.get_playback_position())
		if pos_now <= 0.0 and not player.playing and _last_known_positions[channel] > 0.0:
			pos_now = _last_known_positions[channel]
		_paused_positions[channel] = pos_now
		_last_known_positions[channel] = pos_now
		_paused_playing[channel] = true
		if release_streams:
			player.stream_paused = false
			player.stop()
			player.stream = null
		else:
			player.stream_paused = true
	_stop_all_se(0)
	if release_streams:
		_se_unloop_cache.clear()
		_se_unloop_lru.clear()
		for se_player in _se_players:
			se_player.stream = null


func resume_from_background() -> void:
	if not _app_paused:
		return
	_app_paused = false
	_last_output_device = _current_output_device()
	if AudioServer.get_bus_count() > 0:
		AudioServer.set_bus_mute(0, _prev_master_muted)
	for channel in [CHANNEL_BGM, CHANNEL_BGS]:
		if _deferred_plays.has(channel):
			var req: Dictionary = _deferred_plays[channel]
			_deferred_plays.erase(channel)
			_paused_playing[channel] = false
			if _play_long(
				channel,
				str(req.get("file", "")),
				int(req.get("volume", 100)),
				int(req.get("loop_point", 0)),
				int(req.get("tempo", 100)),
				int(req.get("frames", 0)),
				bool(req.get("loop", true))
			):
				var position_ms := int(req.get("position_ms", 0))
				if position_ms > 0:
					var player := player_for(channel)
					if player != null:
						var seek_sec := maxf(0.0, float(position_ms) / 1000.0)
						if player.stream != null:
							var stream_len := _safe_stream_length(player.stream)
							if stream_len > 0.0:
								seek_sec = clampf(seek_sec, 0.0, maxf(0.0, stream_len - 0.001))
						player.seek(seek_sec)
						_last_known_positions[channel] = seek_sec
			continue
		var track: Dictionary = _tracks[channel]
		if _paused_playing[channel] and not track.is_empty():
			var player := _players[channel]
			if player.stream == null:
				var reloaded := _acquire_long_stream(
					channel,
					str(track.get("file", "")),
					int(track.get("loop_point", 0)),
					bool(track.get("loop", true))
				)
				if reloaded != null:
					player.stream = reloaded
			if player.stream != null:
				player.volume_db = _channel_volume_db(channel, int(track.get("volume", 100)))
				player.pitch_scale = _tempo_scale(_normalized_tempo(int(track.get("tempo", 100))))
				var resume_pos := _wrapped_resume_position(player.stream, _paused_positions[channel], bool(track.get("loop", true)))
				_last_known_positions[channel] = resume_pos
				if player.stream_paused:
					player.stream_paused = false
				if not player.playing:
					player.play(resume_pos)
		_paused_playing[channel] = false


func _current_output_device() -> String:
	if not _output_device_override.is_empty():
		return _output_device_override
	return AudioServer.output_device


static func _wrapped_resume_position(stream: AudioStream, raw_pos: float, looping: bool) -> float:
	var resume_pos := maxf(0.0, raw_pos)
	if stream == null:
		return resume_pos
	var stream_len := stream.get_length()
	if stream_len > 0.0 and resume_pos >= stream_len:
		return fmod(resume_pos, stream_len) if looping else maxf(0.0, stream_len - 0.01)
	return resume_pos


func _is_channel_effectively_muted(channel: int, track_volume: int) -> bool:
	if _user_muted:
		return true
	if AudioServer.get_bus_count() > 0 and AudioServer.is_bus_mute(0):
		return true
	var clamped_vol := 100 if track_volume < 0 else clampi(track_volume, 0, 100)
	var master := int(_master_volumes[channel]) if channel >= 0 and channel < _master_volumes.size() else 100
	var user_lvl := int(_user_track_levels[channel]) if channel >= 0 and channel < _user_track_levels.size() else USER_LEVEL_MAX
	return clamped_vol <= 0 or master <= 1 or user_lvl <= 0


## Self-heal BGM/BGS after OS audio route switches (Bluetooth/headphone plug-unplug) or focus return.
## Restarts any active unmuted long track whose player unexpectedly stopped (not stream_paused),
## restoring its recorded position, pitch, and merged volume while preserving active fade tweens.
func reconcile_audio_output() -> bool:
	if _app_paused:
		return false
	var current_dev := _current_output_device()
	var device_changed := not _last_output_device.is_empty() and current_dev != _last_output_device
	_last_output_device = current_dev
	if device_changed:
		for ch in _LONG_CHANNELS:
			_reconcile_failures[ch] = 0
			_reconcile_cooldown_until_ms[ch] = 0
	var recovered := false
	for channel in _LONG_CHANNELS:
		var track: Dictionary = _tracks[channel]
		if track.is_empty():
			continue
		var player := _players[channel]
		if player.playing:
			_last_known_positions[channel] = maxf(0.0, player.get_playback_position())
			_reconcile_failures[channel] = 0
			_reconcile_cooldown_until_ms[channel] = 0
			continue
		if _long_ended[channel]:
			continue
		if player.stream_paused:
			continue
		var track_vol := int(track.get("volume", 100))
		if _is_channel_effectively_muted(channel, track_vol):
			continue
		var now_ms := Time.get_ticks_msec()
		var cooldown_until := int(_reconcile_cooldown_until_ms[channel])
		if cooldown_until < 0 or now_ms < cooldown_until:
			continue
		if player.stream == null:
			var reloaded := _acquire_long_stream(
				channel,
				str(track.get("file", "")),
				int(track.get("loop_point", 0)),
				bool(track.get("loop", true))
			)
			if reloaded != null:
				player.stream = reloaded
		if player.stream == null:
			_schedule_reconcile_retry(channel, now_ms)
			continue
		var resume_pos := _wrapped_resume_position(player.stream, _last_known_positions[channel], bool(track.get("loop", true)))
		player.pitch_scale = _tempo_scale(_normalized_tempo(int(track.get("tempo", 100))))
		_reapply_long_channel_volume(channel, player, track_vol)
		player.play(resume_pos)
		if player.playing:
			_reconcile_failures[channel] = 0
			_reconcile_cooldown_until_ms[channel] = 0
			recovered = true
		else:
			_schedule_reconcile_retry(channel, now_ms)
	return recovered or device_changed


func _schedule_reconcile_retry(channel: int, now_ms: int) -> void:
	var attempts := int(_reconcile_failures[channel]) + 1
	_reconcile_failures[channel] = attempts
	if attempts >= RECONCILE_MAX_RETRIES:
		_reconcile_cooldown_until_ms[channel] = -1
		return
	var delay := minf(RECONCILE_BACKOFF_MAX_SEC, RECONCILE_BACKOFF_BASE_SEC * pow(2.0, float(attempts - 1)))
	_reconcile_cooldown_until_ms[channel] = now_ms + int(round(delay * 1000.0))


func _acquire_long_stream(channel: int, file: String, loop_point: int, looping: bool) -> AudioStream:
	if _assets == null or file.is_empty():
		return null
	var cached := _assets.audio(file)
	if cached == null:
		return null
	# AssetDB caches one AudioStream per file. BGM/BGS reuse it when idle and restore
	# original loop properties on release; duplicate only when another active player holds it.
	var other := 1 - channel
	var shared_with_other := _players[other].stream == cached \
		and (not _tracks[other].is_empty() or _players[other].playing)
	var shared_with_se := false
	if not shared_with_other:
		for voice in _se_players.size():
			var se_p := _se_players[voice]
			if se_p.stream == cached and (se_p.playing or _se_pending[voice]):
				shared_with_se = true
				break
	var stream: AudioStream = cached
	if shared_with_other or shared_with_se:
		var dup := cached.duplicate() as AudioStream
		if dup != null:
			stream = dup
	else:
		_snapshot_stream_loop_default(cached)
	_apply_loop(stream, looping, loop_point)
	return stream


func _snapshot_stream_loop_default(stream: AudioStream) -> void:
	if stream == null:
		return
	var sid := stream.get_instance_id()
	if _stream_loop_defaults.has(sid):
		return
	var snap: Dictionary = {}
	if "loop" in stream:
		snap["loop"] = stream.get("loop")
	if "loop_offset" in stream:
		snap["loop_offset"] = stream.get("loop_offset")
	if stream is AudioStreamWAV:
		var wav := stream as AudioStreamWAV
		snap["loop_mode"] = wav.loop_mode
		snap["loop_begin"] = wav.loop_begin
		snap["loop_end"] = wav.loop_end
	_stream_loop_defaults[sid] = snap


func _restore_stream_loop_default(stream: AudioStream) -> void:
	if stream == null:
		return
	var sid := stream.get_instance_id()
	if not _stream_loop_defaults.has(sid):
		return
	var snap: Dictionary = _stream_loop_defaults[sid]
	_stream_loop_defaults.erase(sid)
	if snap.has("loop") and "loop" in stream:
		stream.set("loop", snap["loop"])
	if snap.has("loop_offset") and "loop_offset" in stream:
		stream.set("loop_offset", snap["loop_offset"])
	if stream is AudioStreamWAV and snap.has("loop_mode"):
		var wav := stream as AudioStreamWAV
		wav.loop_mode = int(snap["loop_mode"])
		wav.loop_begin = int(snap.get("loop_begin", 0))
		wav.loop_end = int(snap.get("loop_end", 0))


## One entry per live long-form track (BGM/BGS), in SaveState order. Transient SE are omitted
## so a save taken mid-effect does not replay a clipped sound on load. Positions are
## milliseconds so the save file stays independent of the audio server's mix rate.
func snapshot() -> Array[Dictionary]:
	var result: Array[Dictionary] = []
	for channel in [CHANNEL_BGM, CHANNEL_BGS]:
		if _deferred_plays.has(channel):
			var deferred: Dictionary = _deferred_plays[channel]
			result.append({
				"channel": channel,
				"file": str(deferred.get("file", "")),
				"volume": int(deferred.get("volume", 100)),
				"loop": bool(deferred.get("loop", true)),
				"loop_point": int(deferred.get("loop_point", 0)),
				"tempo": _normalized_tempo(int(deferred.get("tempo", 100))),
				"position_ms": maxi(0, int(deferred.get("position_ms", 0))),
			})
			continue
		var track: Dictionary = _tracks[channel]
		if track.is_empty():
			continue
		var player := player_for(channel)
		var position_ms := 0
		if _app_paused:
			if _paused_playing[channel]:
				position_ms = int(_paused_positions[channel] * 1000.0)
		elif player != null:
			var pos_now := maxf(0.0, player.get_playback_position())
			if not player.playing and not player.stream_paused and _last_known_positions[channel] > pos_now:
				pos_now = _last_known_positions[channel]
			position_ms = int(pos_now * 1000.0)
		result.append({
			"channel": channel,
			"file": track["file"],
			"volume": track["volume"],
			"loop": track["loop"],
			"loop_point": track["loop_point"],
			"tempo": _normalized_tempo(int(track.get("tempo", 100))),
			"position_ms": position_ms,
		})
	return result


func restore(entries: Array) -> bool:
	_paused_playing = [false, false]
	_paused_positions = [0.0, 0.0]
	_deferred_plays.clear()
	for voice in _se_players.size():
		_invalidate_se_voice(voice)
		_se_players[voice].stream = null
	_tracks[CHANNEL_SE] = {}

	var target_channels := {}
	for raw in entries:
		if raw is Dictionary:
			var ch := int((raw as Dictionary).get("channel", -1))
			var f := str((raw as Dictionary).get("file", ""))
			if (ch == CHANNEL_BGM or ch == CHANNEL_BGS) and not f.is_empty():
				target_channels[ch] = true

	# Stop channels absent from the restored snapshot while keeping matching BGM/BGS streams alive.
	for ch in [CHANNEL_BGM, CHANNEL_BGS]:
		if not target_channels.has(ch):
			_kill_tween(ch)
			_last_known_positions[ch] = 0.0
			_long_ended[ch] = false
			_reconcile_failures[ch] = 0
			_reconcile_cooldown_until_ms[ch] = 0
			_players[ch].stream_paused = false
			_players[ch].stop()
			_players[ch].stream = null
			_tracks[ch] = {}

	var restored := true
	for raw in entries:
		if not (raw is Dictionary):
			restored = false
			continue
		var entry: Dictionary = raw
		var channel := int(entry.get("channel", -1))
		var file := str(entry.get("file", ""))
		var volume := int(entry.get("volume", 100))
		var loop_point := int(entry.get("loop_point", 0))
		var tempo := int(entry.get("tempo", 100))
		var looping := bool(entry.get("loop", true))
		var position_ms := maxi(0, int(entry.get("position_ms", 0)))
		if _app_paused:
			if (channel != CHANNEL_BGM and channel != CHANNEL_BGS) or file.is_empty():
				restored = false
				continue
			_deferred_plays[channel] = {
				"file": file,
				"volume": volume,
				"loop": looping,
				"loop_point": loop_point,
				"tempo": tempo,
				"frames": 0,
				"position_ms": position_ms,
			}
			_paused_playing[channel] = false
			continue
		var reused_same_track := false
		if channel == CHANNEL_BGM or channel == CHANNEL_BGS:
			var cur_track: Dictionary = _tracks[channel]
			var cur_player := _players[channel]
			reused_same_track = not cur_track.is_empty() \
				and str(cur_track.get("file", "")) == file \
				and int(cur_track.get("loop_point", 0)) == loop_point \
				and bool(cur_track.get("loop", true)) == looping \
				and cur_player.stream != null
		if not play(channel, file, volume, loop_point, tempo, 0, looping):
			restored = false
			continue
		if position_ms > 0:
			var player := player_for(channel)
			if player != null:
				var seek_sec := maxf(0.0, float(position_ms) / 1000.0)
				if player.stream != null:
					var stream_len := _safe_stream_length(player.stream)
					if stream_len > 0.0:
						seek_sec = clampf(seek_sec, 0.0, maxf(0.0, stream_len - 0.001))
				if not reused_same_track or absf(player.get_playback_position() - seek_sec) > 0.25:
					player.seek(seek_sec)
				if channel >= 0 and channel < _last_known_positions.size():
					_last_known_positions[channel] = seek_sec
	return restored


func current_file(channel: int) -> String:
	if channel < 0 or channel >= CHANNEL_COUNT:
		return ""
	return str(_tracks[channel].get("file", ""))


func current_track(channel: int) -> Dictionary:
	if channel < 0 or channel >= CHANNEL_COUNT:
		return {}
	return _tracks[channel].duplicate()


func track_count() -> int:
	var count := 0
	for track in _tracks:
		if not track.is_empty():
			count += 1
	return count


func player_for(channel: int) -> AudioStreamPlayer:
	if channel < 0 or channel >= CHANNEL_COUNT:
		return null
	if channel == CHANNEL_SE:
		return _se_players[_active_se_voice] if not _se_players.is_empty() else null
	return _players[channel]


func se_voice_count() -> int:
	return _se_players.size()


## Retail volumes are 0..100 (200 for a few loud SE); the mixer clamps at full scale.
static func volume_db(volume: int) -> float:
	var clamped := 100 if volume < 0 else clampi(volume, 0, 100)
	if clamped == 0:
		return -60.0
	return maxf(-60.0, linear_to_db(float(clamped) / 100.0))


func set_master_volumes(bgm: int, bgs: int, se: int) -> void:
	if (_master_volumes[CHANNEL_BGM] == bgm
			and _master_volumes[CHANNEL_BGS] == bgs
			and _master_volumes[CHANNEL_SE] == se):
		return
	_master_volumes[CHANNEL_BGM] = bgm
	_master_volumes[CHANNEL_BGS] = bgs
	_master_volumes[CHANNEL_SE] = se
	_reapply_live_volumes()


func master_volumes() -> Array[int]:
	return _master_volumes.duplicate()


## Independent presentation-layer 11-level (0..10) user mix + one-click mute.
## Composes multiplicatively with retail Sys[100..102] master levels without mutating VM state.
func set_user_mix(bgm_level: int, bgs_level: int, se_level: int, muted: bool) -> void:
	var bgm := clampi(bgm_level, USER_LEVEL_MIN, USER_LEVEL_MAX)
	var bgs := clampi(bgs_level, USER_LEVEL_MIN, USER_LEVEL_MAX)
	var se := clampi(se_level, USER_LEVEL_MIN, USER_LEVEL_MAX)
	if (_user_track_levels[CHANNEL_BGM] == bgm
			and _user_track_levels[CHANNEL_BGS] == bgs
			and _user_track_levels[CHANNEL_SE] == se
			and _user_muted == muted):
		return
	var was_muted := _user_muted
	var raised_from_zero := (
		(_user_track_levels[CHANNEL_BGM] <= 0 and bgm > 0)
		or (_user_track_levels[CHANNEL_BGS] <= 0 and bgs > 0)
	)
	_user_track_levels[CHANNEL_BGM] = bgm
	_user_track_levels[CHANNEL_BGS] = bgs
	_user_track_levels[CHANNEL_SE] = se
	_user_muted = muted
	_reapply_live_volumes()
	if (was_muted or raised_from_zero) and not _user_muted and not _app_paused:
		reconcile_audio_output()


func user_mix() -> Dictionary:
	return {
		"bgm": _user_track_levels[CHANNEL_BGM],
		"bgs": _user_track_levels[CHANNEL_BGS],
		"se": _user_track_levels[CHANNEL_SE],
		"muted": _user_muted,
	}


func is_user_muted() -> bool:
	return _user_muted


func _reapply_long_channel_volume(channel: int, player: AudioStreamPlayer, track_vol: int) -> void:
	var target_db := _channel_volume_db(channel, track_vol)
	if _user_muted or target_db <= -60.0:
		_kill_tween(channel)
		player.volume_db = target_db
		return
	var tween: Tween = _tweens[channel]
	if tween != null and tween.is_valid():
		var end_msec := _fade_end_msec[channel]
		var remaining := maxf(float(end_msec - Time.get_ticks_msec()) / 1000.0, 0.0)
		_kill_tween(channel)
		if remaining > 0.01 and is_inside_tree():
			_fade_end_msec[channel] = end_msec
			var next_tween := create_tween()
			next_tween.tween_property(player, "volume_db", target_db, remaining)
			_tweens[channel] = next_tween
		else:
			player.volume_db = target_db
	else:
		player.volume_db = target_db


func _reapply_live_volumes() -> void:
	for channel in _LONG_CHANNELS:
		var player := _players[channel]
		var track: Dictionary = _tracks[channel]
		if track.is_empty():
			# Immediately silence any fading-out player when muted or track level drops to zero.
			if (player.playing or player.stream_paused) and (_user_muted or _user_track_levels[channel] <= 0):
				_kill_tween(channel)
				player.volume_db = -60.0
				player.stream_paused = false
				player.stop()
			continue
		if not player.playing and not player.stream_paused:
			continue
		_reapply_long_channel_volume(channel, player, int(track.get("volume", 100)))
	for voice in _se_players.size():
		var player := _se_players[voice]
		var se_muted := _user_muted or _user_track_levels[CHANNEL_SE] <= 0
		if se_muted:
			var se_tween: Tween = _se_tweens[voice]
			if se_tween != null and se_tween.is_valid():
				se_tween.kill()
			_se_tweens[voice] = null
			if player.playing or _se_pending[voice]:
				player.volume_db = -60.0
			continue
		var active_se_tween: Tween = _se_tweens[voice]
		if active_se_tween != null and active_se_tween.is_valid():
			continue
		if player.playing or _se_pending[voice]:
			player.volume_db = _channel_volume_db(CHANNEL_SE, _se_volumes[voice])


func _channel_volume_db(channel: int, volume: int) -> float:
	var clamped := 100 if volume < 0 else clampi(volume, 0, 100)
	var master := int(_master_volumes[channel]) if channel >= 0 and channel < _master_volumes.size() else 100
	var user_level := int(_user_track_levels[channel]) if channel >= 0 and channel < _user_track_levels.size() else USER_LEVEL_MAX
	# CE223 encodes mute level 0 as Sys[100..102] == 1 alongside 20..120 steps.
	if clamped == 0 or master <= 1 or _user_muted or user_level <= 0:
		return -60.0
	var linear := (float(clamped) / 100.0) \
		* clampf(float(master) / 100.0, 0.0, 1.2) \
		* (float(user_level) / float(USER_LEVEL_MAX))
	if linear <= 0.0:
		return -60.0
	return maxf(-60.0, linear_to_db(linear))


static func _normalized_tempo(tempo: int) -> int:
	return 100 if tempo <= 0 else clampi(tempo, 25, 400)


static func _tempo_scale(tempo: int) -> float:
	if tempo <= 0:
		return 1.0
	return clampf(float(tempo) / 100.0, 0.25, 4.0)


static func _safe_stream_length(stream: AudioStream) -> float:
	if stream == null:
		return 0.0
	if stream is AudioStreamOggVorbis and (stream as AudioStreamOggVorbis).packet_sequence == null:
		return 0.0
	if stream is AudioStreamMP3 and (stream as AudioStreamMP3).data.is_empty():
		return 0.0
	if stream is AudioStreamWAV and (stream as AudioStreamWAV).data.is_empty():
		return 0.0
	return stream.get_length()


func _apply_loop(stream: AudioStream, looping: bool, loop_point: int) -> void:
	if "loop" in stream:
		stream.set("loop", looping)
	if "loop_offset" in stream:
		var loop_offset := maxf(0.0, float(maxi(loop_point, 0)) / 60.0)
		var stream_len := _safe_stream_length(stream)
		if stream_len > 0.0:
			loop_offset = clampf(loop_offset, 0.0, maxf(0.0, stream_len - 0.001))
		stream.set("loop_offset", loop_offset)
	if "loop_mode" in stream and stream is AudioStreamWAV:
		var wav := stream as AudioStreamWAV
		wav.loop_mode = AudioStreamWAV.LOOP_FORWARD if looping else AudioStreamWAV.LOOP_DISABLED
		wav.loop_begin = 0
		wav.loop_end = 0
		if looping:
			var total_samples := roundi(wav.get_length() * float(wav.mix_rate))
			if total_samples > 0:
				# loop_point is in 60 Hz frames; AudioStreamWAV loop bounds count samples.
				var begin := roundi(float(maxi(loop_point, 0)) * float(wav.mix_rate) / 60.0)
				wav.loop_begin = clampi(begin, 0, total_samples - 1)
				wav.loop_end = total_samples


func _apply_long_volume(channel: int, volume: int, frames: int) -> void:
	var player := _players[channel]
	var target_db := _channel_volume_db(channel, volume)
	_kill_tween(channel)
	var fade := maxf(float(frames) / 60.0, 0.0)
	if fade > 0.0 and player.playing and is_inside_tree() \
			and not is_equal_approx(player.volume_db, target_db):
		_fade_end_msec[channel] = Time.get_ticks_msec() + int(round(fade * 1000.0))
		var tween := create_tween()
		tween.tween_property(player, "volume_db", target_db, fade)
		_tweens[channel] = tween
	else:
		player.volume_db = target_db


func _take_se_voice() -> int:
	for offset in SE_VOICE_COUNT:
		var voice := (_next_se_voice + offset) % SE_VOICE_COUNT
		if not _se_players[voice].playing and not _se_pending[voice]:
			_next_se_voice = (voice + 1) % SE_VOICE_COUNT
			return voice
	var stolen := _next_se_voice
	_next_se_voice = (stolen + 1) % SE_VOICE_COUNT
	return stolen


func _invalidate_se_voice(voice: int) -> void:
	_se_start_tokens[voice] += 1
	_se_pending[voice] = false
	_kill_se_tween(voice)
	_se_players[voice].stop()


func _start_se_voice(voice: int, token: int) -> void:
	if token != _se_start_tokens[voice]:
		return
	_se_pending[voice] = false
	var player := _se_players[voice]
	if player.stream != null:
		player.play()


func _stop_all_se(frames: int) -> void:
	var fade := maxf(float(frames) / 60.0, 0.0)
	for voice in _se_players.size():
		_se_start_tokens[voice] += 1
		_se_pending[voice] = false
		_kill_se_tween(voice)
		var player := _se_players[voice]
		if fade <= 0.0 or not player.playing or not is_inside_tree():
			player.stop()
			continue
		var tween := create_tween()
		tween.tween_property(player, "volume_db", SILENT_DB, fade)
		tween.tween_callback(player.stop)
		_se_tweens[voice] = tween


func _on_se_finished(_voice: int) -> void:
	if _tracks[CHANNEL_SE].is_empty():
		return
	for player in _se_players:
		if player.playing:
			return
	for pending in _se_pending:
		if pending:
			return
	_tracks[CHANNEL_SE] = {}


func _kill_se_tween(voice: int) -> void:
	var tween: Tween = _se_tweens[voice]
	if tween != null and tween.is_valid():
		tween.kill()
	_se_tweens[voice] = null


func _kill_tween(channel: int) -> void:
	var tween: Tween = _tweens[channel]
	if tween != null and tween.is_valid():
		tween.kill()
	_tweens[channel] = null
	if channel >= 0 and channel < _fade_end_msec.size():
		_fade_end_msec[channel] = 0
