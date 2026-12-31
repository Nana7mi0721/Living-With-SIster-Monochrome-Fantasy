class_name CrashFlightRecorder
extends RefCounted
## Lightweight 32-entry ring-buffered flight recorder for crash/OOM diagnostics.
## Flushes atomically to user://flight_recorder.log (<= 8 KiB) strictly at low-frequency
## lifecycle milestones, snapshots prior unclean exits to user://last_crash_flight.log,
## and redacts host/user paths before persistence and diagnostic export.

const _AtomicFiles := preload("res://presentation_gd/AtomicFiles.gd")

const DEFAULT_FLIGHT_LOG_PATH := "user://flight_recorder.log"
const DEFAULT_LAST_CRASH_PATH := "user://last_crash_flight.log"
const MAX_ENTRIES := 32
const MAX_FILE_BYTES := 8192
const MAX_DETAIL_CHARS := 160
const CLEAN_EXIT_TAG := "CLEAN_EXIT"

var flight_log_path: String = DEFAULT_FLIGHT_LOG_PATH
var last_crash_path: String = DEFAULT_LAST_CRASH_PATH
var had_unclean_last_exit: bool = false

var _entries: Array[String] = []
var _last_unclean_log: String = ""
var _start_msec: int = 0
var _flush_count: int = 0
var _clean_exit_recorded: bool = false
var _last_entry_key: String = ""
var _last_entry_base: String = ""
var _last_repeat_count: int = 0
var _io_mutex := Mutex.new()
var _async_task_id: int = -1
var _worker_active: bool = false
var _pending_async_path: String = ""
var _pending_async_payload: String = ""
var _has_pending_async: bool = false


func _notification(what: int) -> void:
	if what == NOTIFICATION_PREDELETE:
		if _async_task_id >= 0:
			var tid := _async_task_id
			_async_task_id = -1
			WorkerThreadPool.wait_for_task_completion(tid)


func _init(
		p_flight_log_path: String = DEFAULT_FLIGHT_LOG_PATH,
		p_last_crash_path: String = DEFAULT_LAST_CRASH_PATH
	) -> void:
	if not p_flight_log_path.is_empty():
		flight_log_path = p_flight_log_path
	if not p_last_crash_path.is_empty():
		last_crash_path = p_last_crash_path
	_start_msec = Time.get_ticks_msec()


const _RESERVED_USER_TOKENS := {
	"user": true,
	"root": true,
	"admin": true,
	"administrator": true,
	"test": true,
	"runner": true,
	"system": true,
	"guest": true,
	"default": true,
	"player": true,
	"owner": true,
	"nobody": true,
	"build": true,
	"local": true,
	"dev": true,
	"home": true,
	"data": true,
	"save": true,
	"file": true,
	"dir": true,
	"path": true,
	"true": true,
	"false": true,
	"null": true,
	"none": true,
	"error": true,
	"fault": true,
	"info": true,
	"warn": true,
	"debug": true,
	"log": true,
	"host": true,
	"port": true,
	"http": true,
	"https": true,
	"token": true,
	"pin": true,
	"user_dir": true,
	"unc_path": true,
	"host_path": true,
	"private_ip": true,
	"redacted": true,
}


static func _escape_regex_literal(raw: String) -> String:
	var out := ""
	var meta := "\\.+*?^$()[]{}|/"
	for i in range(raw.length()):
		var ch := raw.substr(i, 1)
		if meta.contains(ch):
			out += "\\"
		out += ch
	return out


## Compiled redaction rules; the pattern set is static, so the regexes compile only once.
static var _redact_rules: Array = []
## Per-user literal regexes keyed by the user name they were compiled for.
static var _user_redact_regexes: Dictionary = {}


static func _redact_rules_cached() -> Array:
	if not _redact_rules.is_empty():
		return _redact_rules
	var patterns: Array[Array] = [
		# Windows user directories with or without spaces (slash-delimited first, then delimiter/EOL, then unslashed fallback).
		["(?i)(?:\\\\{2,4}[?.]\\\\{1,2})?\\b[A-Za-z]:[\\\\/]+Users[\\\\/]+[^\\\\/\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^\\\\/\\s\"'<>|,;=()\\[\\]{}:]+){0,3}[\\\\/]+", "<USER_DIR>/"],
		["(?i)(?:\\\\{2,4}[?.]\\\\{1,2})?\\b[A-Za-z]:[\\\\/]+Users[\\\\/]+[^\\\\/\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^\\\\/\\s\"'<>|,;=()\\[\\]{}:]+){0,3}(?=$|[\\r\\n\"'<>|,;\\)\\]])", "<USER_DIR>"],
		["(?i)(?:\\\\{2,4}[?.]\\\\{1,2})?\\b[A-Za-z]:[\\\\/]+Users[\\\\/]+[^\\\\/\\s\"'<>|,;=()\\[\\]{}:]+", "<USER_DIR>"],
		# WSL /mnt/<drive>/Users/<user> paths (with or without spaces).
		["(?i)/mnt/[a-z]/Users/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}/+", "<USER_DIR>/"],
		["(?i)/mnt/[a-z]/Users/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}(?=$|[\\r\\n\"'<>|,;\\)\\]])", "<USER_DIR>"],
		["(?i)/mnt/[a-z]/Users/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+", "<USER_DIR>"],
		# Drive-letter style /<drive>/Users/<user> paths.
		["(?i)/[A-Za-z]/Users/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}/+", "<USER_DIR>/"],
		["(?i)/[A-Za-z]/Users/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}(?=$|[\\r\\n\"'<>|,;\\)\\]])", "<USER_DIR>"],
		["(?i)/[A-Za-z]/Users/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+", "<USER_DIR>"],
		# Windows extended UNC device paths (\\?\UNC\server\share\...).
		["(?i)\\\\{2,4}[?.]\\\\{1,2}UNC\\\\{1,2}[^\\\\/\\s\"'<>|]+\\\\{1,2}[^\\\\/\\s\"'<>|]+(?:\\\\{1,2}|/)?", "<UNC_PATH>/"],
		# Windows non-Users drive paths (D:\Secret\..., JSON-escaped D:\\Secret\\..., \\?\D:\...).
		["(?i)(?:\\\\{2,4}[?.]\\\\{1,2})?\\b[A-Za-z]:[\\\\/]+(?:[^\\\\/\"'<>|\\r\\n,:;=()\\[\\]{}\\t]+(?<!\\s)[\\\\/]+)+", "<HOST_PATH>/"],
		["(?i)(?:\\\\{2,4}[?.]\\\\{1,2})?\\b[A-Za-z]:[\\\\/]+[^\\\\/\"'<>|\\r\\n,:;=()\\[\\]{}\\t]+(?:[\\\\/]+[^\\\\/\"'<>|\\r\\n,:;=()\\[\\]{}\\t]+)*(?<!\\s)(?=$|[\\r\\n\"'<>|,;\\)\\]])", "<HOST_PATH>"],
		["(?i)(?:\\\\{2,4}[?.]\\\\{1,2})?\\b[A-Za-z]:[\\\\/]+[^\\\\/\\s\"'<>|,;=()\\[\\]{}:]+(?:[\\\\/]+[^\\\\/\\s\"'<>|,;=()\\[\\]{}:]+)*", "<HOST_PATH>"],
		# Windows UNC network share paths (\\server\share\...).
		["\\\\{2,4}[^\\\\/\\s\"'<>|]+\\\\{1,2}[^\\\\/\\s\"'<>|]+(?:\\\\{1,2}|/)?", "<UNC_PATH>/"],
		# POSIX/forward-slash UNC network share paths (//server/share/..., excluding scheme:// and ///).
		["(?<=^|[\\s\"'(\\[=,;])//[^/\\s\"'<>|:\\\\]+/[^/\\s\"'<>|:\\\\]+/?", "<UNC_PATH>/"],
		# macOS / Linux home paths (including /root/) with or without spaces.
		["(?i)/(?:Users|home)/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}/+", "<USER_DIR>/"],
		["(?i)/(?:Users|home)/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}(?=$|[\\r\\n\"'<>|,;\\)\\]])", "<USER_DIR>"],
		["(?i)/(?:Users|home)/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+", "<USER_DIR>"],
		["/root/", "<USER_DIR>/"],
		["/root(?=$|[\\s\"'<>|,;\\)\\]])", "<USER_DIR>"],
		# macOS external mounted volumes (/Volumes/...).
		["(?i)/Volumes/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}/+", "<HOST_PATH>/"],
		["(?i)/Volumes/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+(?: +[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+){0,3}(?=$|[\\r\\n\"'<>|,;\\)\\]])", "<HOST_PATH>"],
		["(?i)/Volumes/[^/\\\\\\s\"'<>|,;=()\\[\\]{}:]+", "<HOST_PATH>"],
		# iOS & Android app sandbox and external storage paths.
		["(?i)/(?:private/)?var/(?:mobile/)?Containers/(?:Data/Application|Shared/AppGroup|Bundle/Application)/[0-9A-Fa-f-]+/?", "<USER_DIR>/"],
		["/data/user(?:_de)?/\\d+/[^/\\s\"'<>|,;\\)\\]]+/?", "<USER_DIR>/"],
		["/data/data/[^/\\s\"'<>|,;\\)\\]]+/?", "<USER_DIR>/"],
		["/storage/emulated/\\d+/?", "<USER_DIR>/"],
		["/storage/[0-9A-Za-z]{4,12}(?:-[0-9A-Za-z]{4,12})+/?", "<USER_DIR>/"],
		["(?i)(?:/mnt)?/sdcard/", "<USER_DIR>/"],
		["(?i)(?:/mnt)?/sdcard(?=$|[\\s\"'<>|,;\\)\\]])", "<USER_DIR>"],
		# RFC1918 private IPv4 (10/8, 172.16/12, 192.168/16), CGNAT (100.64/10), and APIPA (169.254/16).
		["(?<![0-9.])(?:10(?:\\.(?:25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)){3}|172\\.(?:1[6-9]|2\\d|3[01])(?:\\.(?:25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)){2}|192\\.168(?:\\.(?:25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)){2}|100\\.(?:6[4-9]|[7-9]\\d|1[01]\\d|12[0-7])(?:\\.(?:25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)){2}|169\\.254(?:\\.(?:25[0-5]|2[0-4]\\d|1\\d\\d|[1-9]?\\d)){2})(?![0-9.])", "<PRIVATE_IP>"],
		# IPv6 link-local (fe80::/10) and ULA (fc00::/7).
		["(?i)(?<![0-9a-f:])(?:fe[89ab][0-9a-f]|f[cd][0-9a-f]{2}):[0-9a-f:]+(?![0-9a-f:])", "<PRIVATE_IP>"],
		# Credentials, passwords, secrets, cookies, LAN pairing PINs/tokens, Authorization, and USERNAME/USER leaks.
		["(?i)\\b(?:password|passwd|secret|cookie)\\s*[:=]\\s*[^\\s&\"'<>|;,\\)\\}\\]]+", "secret=<REDACTED>"],
		["(?i)(\"(?:password|passwd|secret|cookie|set-cookie)\"\\s*:\\s*\")[^\"\\r\\n]*(\")", "$1<REDACTED>$2"],
		["(?i)\\bset-cookie\\s*:\\s*[^\\r\\n\"'<>|\\)\\]]+", "Set-Cookie: <REDACTED>"],
		["(?i)\\btoken=[^&\\s\"'<>|;,\\)\\]]+", "token=<REDACTED>"],
		["(?i)\\bpin=[^&\\s\"'<>|;,\\)\\]]+", "pin=<REDACTED>"],
		["(?i)\\bauthorization\\s*:\\s*(?:bearer\\s+|basic\\s+|token\\s+)?[^\\r\\n\"'<>|;,\\)\\]]+", "Authorization: <REDACTED>"],
		["(?i)(\"?(?:pairing_?pin|pair_?pin|pin_?code|pin)\"?\\s*[:=：]\\s*\")[^\"\\r\\n]*(\")", "$1<REDACTED>$2"],
		["(?i)(\"?(?:pairing_?pin|pair_?pin|pin_?code|pin)\"?\\s*[:=：]\\s*)(?![\"'<])[^\\s\"'<>|;,\\)\\}\\]，。；（）]+", "$1<REDACTED>"],
		["(\"?(?:配对码|连接码|PIN码|校验码)\"?\\s*[:=：]?\\s*\")[^\"\\r\\n]*(\")", "$1<REDACTED>$2"],
		["((?:配对码|连接码|PIN码|校验码)\\s*[:=：]?\\s*)(?![\"'<])[^\\s\"'<>|;,\\)\\}\\]，。；（）]+", "$1<REDACTED>"],
		["(?i)(\"?(?:auth_?token|access_?token|lan_?token|token)\"?\\s*[:=：]\\s*\")[^\"\\r\\n]*(\")", "$1<REDACTED>$2"],
		["(?i)(\"?(?:auth_?token|access_?token|lan_?token|token)\"?\\s*[:=：]\\s*)(?![\"'<]|//)[^\\s\"'<>|;,\\)\\}\\]]+", "$1<REDACTED>"],
		["(?i)(\"?(?:username|user)\"?\\s*[:=]\\s*\")[^\"\\r\\n]*(\")", "$1<REDACTED>$2"],
		["(?i)\\b((?:username|user)\\s*[:=]\\s*)(?!(?://)|[\"'])[^\\s\"'<>|;,\\)\\}\\]]+", "$1<REDACTED>"],
	]
	var rules: Array = []
	for item in patterns:
		var rx := RegEx.new()
		if rx.compile(str(item[0])) == OK:
			rules.append([rx, str(item[1])])
	_redact_rules = rules
	return _redact_rules


static func _user_redact_regex(user_val: String) -> RegEx:
	if _user_redact_regexes.has(user_val):
		return _user_redact_regexes[user_val] as RegEx
	var rx := RegEx.new()
	var pat := "(?i)(?<![A-Za-z0-9_<])" + _escape_regex_literal(user_val) + "(?![A-Za-z0-9_>])"
	if rx.compile(pat) != OK:
		_user_redact_regexes[user_val] = null
		return null
	_user_redact_regexes[user_val] = rx
	return rx


static func redact_text(raw: String) -> String:
	if raw.is_empty():
		return raw
	var text := raw
	for env_name in ["USERPROFILE", "HOME"]:
		var env_val := OS.get_environment(env_name).strip_edges()
		if env_val.is_empty():
			continue
		var norm_env := env_val.replace("\\", "/").rstrip("/")
		if norm_env.length() < 4:
			continue
		var win_env := norm_env.replace("/", "\\")
		for candidate in [norm_env, win_env]:
			if candidate.is_empty():
				continue
			text = text.replacen(candidate + "/", "<USER_DIR>/")
			text = text.replacen(candidate + "\\", "<USER_DIR>/")
			text = text.replacen(candidate, "<USER_DIR>")
	for rule in _redact_rules_cached():
		var rx: RegEx = rule[0]
		text = rx.sub(text, str(rule[1]), true)
	for user_env in ["USERNAME", "USER"]:
		var user_val := OS.get_environment(user_env).strip_edges()
		if user_val.length() < 3 or _RESERVED_USER_TOKENS.has(user_val.to_lower()):
			continue
		var user_rx := _user_redact_regex(user_val)
		if user_rx != null:
			text = user_rx.sub(text, "<REDACTED>", true)
	return text


static func _last_non_empty_line(raw: String) -> String:
	var lines := raw.split("\n", false)
	for i in range(lines.size() - 1, -1, -1):
		var trimmed := lines[i].strip_edges()
		if not trimmed.is_empty():
			return trimmed
	return ""


## Read at most the trailing max_bytes of a log file so an oversized or corrupted log cannot be fully loaded.
## When seeking into the middle of a file, advance past leading UTF-8 continuation bytes.
static func _read_log_tail(path: String, max_bytes: int) -> String:
	if max_bytes <= 0:
		return ""
	var f := FileAccess.open(path, FileAccess.READ)
	if f == null:
		return ""
	var length := f.get_length()
	if length <= 0:
		f.close()
		return ""
	var start := maxi(0, length - max_bytes)
	f.seek(start)
	var wanted := length - start
	var data := f.get_buffer(wanted)
	var read_err := f.get_error()
	f.close()
	if read_err != OK or data.size() != wanted:
		return ""
	var offset := 0
	if start > 0:
		while offset < data.size() and (data[offset] & 0xC0) == 0x80:
			offset += 1
		if offset >= data.size():
			return ""
	return data.slice(offset).get_string_from_utf8()


## Extract the leading event tag of a flight-log line such as "<utc> +1.0s [CLEAN_EXIT] detail".
static func _line_event_tag(line: String) -> String:
	var trimmed := line.strip_edges()
	var open := trimmed.find("[")
	if open < 0:
		return ""
	var close := trimmed.find("]", open + 1)
	if close < 0:
		return ""
	return trimmed.substr(open + 1, close - open - 1)


static func _cap_lines_to_bytes(lines: Array[String], max_bytes: int) -> String:
	if lines.is_empty() or max_bytes <= 0:
		return ""
	var start := 0
	var text := "\n".join(lines) + "\n"
	while text.to_utf8_buffer().size() > max_bytes and start < lines.size() - 1:
		start += 1
		text = "\n".join(lines.slice(start)) + "\n"
	if text.to_utf8_buffer().size() > max_bytes:
		# Trim on valid UTF-8 character boundaries rather than raw byte offsets.
		var single := lines[lines.size() - 1]
		var lo := 0
		var hi := single.length()
		while lo < hi:
			var mid := (lo + hi) / 2
			var candidate := single.substr(mid) + "\n"
			if candidate.to_utf8_buffer().size() <= max_bytes:
				hi = mid
			else:
				lo = mid + 1
		text = single.substr(lo) + "\n"
		if text.to_utf8_buffer().size() > max_bytes:
			text = ""
	return text


static func _sanitize_inline(raw: String, max_chars: int = MAX_DETAIL_CHARS) -> String:
	var clean := redact_text(raw).replace("\r", " ").replace("\n", " ").strip_edges()
	if clean.length() > max_chars:
		clean = clean.left(maxi(0, max_chars - 3)) + "..."
	return clean


static func _format_memory_summary(assets: Object) -> String:
	if assets == null or not assets.has_method("memory_stats"):
		return ""
	var stats_var: Variant = assets.call("memory_stats")
	if not (stats_var is Dictionary):
		return ""
	var stats: Dictionary = stats_var
	var used_mb := float(int(stats.get("used_bytes", 0))) / (1024.0 * 1024.0)
	var budget_mb := float(int(stats.get("budget_bytes", 0))) / (1024.0 * 1024.0)
	var cached := int(stats.get("cached_entries", 0))
	var evictions := int(stats.get("evictions", 0))
	return " | mem=%.1f/%.1fMiB cached=%d evict=%d" % [used_mb, budget_mb, cached, evictions]


## Inspect the prior session log at cold startup; snapshot unclean exits to last_crash_path.
func begin_session(persist_snapshot: bool = true) -> bool:
	wait_for_async_flush()
	_start_msec = Time.get_ticks_msec()
	_entries.clear()
	_clean_exit_recorded = false
	had_unclean_last_exit = false
	_last_unclean_log = ""
	_last_entry_key = ""
	_last_entry_base = ""
	_last_repeat_count = 0

	if FileAccess.file_exists(flight_log_path):
		var prev_raw := _read_log_tail(flight_log_path, MAX_FILE_BYTES)
		var last_line := _last_non_empty_line(prev_raw)
		if not last_line.is_empty() and _line_event_tag(last_line) != CLEAN_EXIT_TAG:
			had_unclean_last_exit = true
			var prev_lines: Array[String] = []
			for ln in prev_raw.split("\n", false):
				var t := _sanitize_inline(ln, 240)
				if not t.is_empty():
					prev_lines.append(t)
			while prev_lines.size() > MAX_ENTRIES:
				prev_lines.pop_front()
			_last_unclean_log = _cap_lines_to_bytes(prev_lines, MAX_FILE_BYTES).strip_edges()
			if persist_snapshot and not _last_unclean_log.is_empty():
				_AtomicFiles.write_text_atomic(last_crash_path, _last_unclean_log + "\n")

	if _last_unclean_log.is_empty() and FileAccess.file_exists(last_crash_path):
		var saved_raw := _read_log_tail(last_crash_path, MAX_FILE_BYTES)
		var saved_lines: Array[String] = []
		for ln in saved_raw.split("\n", false):
			var t := _sanitize_inline(ln, 240)
			if not t.is_empty():
				saved_lines.append(t)
		while saved_lines.size() > MAX_ENTRIES:
			saved_lines.pop_front()
		_last_unclean_log = _cap_lines_to_bytes(saved_lines, MAX_FILE_BYTES).strip_edges()

	return had_unclean_last_exit


func record(tag: String, detail: String = "", assets: Object = null, flush: bool = true) -> String:
	var clean_tag := tag.strip_edges().to_upper().replace(" ", "_")
	if clean_tag.is_empty():
		clean_tag = "EVENT"
	var clean_detail := _sanitize_inline(detail)
	var entry_key := "%s\u001f%s" % [clean_tag, clean_detail]
	if clean_tag != CLEAN_EXIT_TAG and not _entries.is_empty() and entry_key == _last_entry_key:
		_last_repeat_count += 1
		var folded := redact_text("%s (同上再重复 %d 次)" % [_last_entry_base, _last_repeat_count])
		_entries[_entries.size() - 1] = folded
		if flush:
			flush_to_disk()
		return folded
	var uptime_sec := maxf(0.0, float(Time.get_ticks_msec() - _start_msec) / 1000.0)
	var utc_str := Time.get_datetime_string_from_system(true) + "Z"
	var mem_suffix := _format_memory_summary(assets)
	var line := "%s +%.1fs [%s]" % [utc_str, uptime_sec, clean_tag]
	if not clean_detail.is_empty():
		line += " " + clean_detail
	if not mem_suffix.is_empty():
		line += mem_suffix
	line = redact_text(line)
	_entries.append(line)
	while _entries.size() > MAX_ENTRIES:
		_entries.pop_front()
	if clean_tag == CLEAN_EXIT_TAG:
		_clean_exit_recorded = true
		_last_entry_key = ""
		_last_entry_base = ""
		_last_repeat_count = 0
	else:
		_last_entry_key = entry_key
		_last_entry_base = line
		_last_repeat_count = 0
	if flush:
		flush_to_disk()
	return line


func record_clean_exit(assets: Object = null) -> void:
	if _clean_exit_recorded:
		return
	record(CLEAN_EXIT_TAG, "graceful", assets, true)


func _resolve_log_path() -> String:
	var clean := flight_log_path.strip_edges()
	if clean.is_empty():
		return ""
	return ProjectSettings.globalize_path(clean) if clean.contains("://") else clean


func wait_for_async_flush() -> void:
	_io_mutex.lock()
	var tid := _async_task_id
	_async_task_id = -1
	_io_mutex.unlock()
	if tid >= 0:
		WorkerThreadPool.wait_for_task_completion(tid)


func _drain_async_flushes() -> void:
	while true:
		_io_mutex.lock()
		if not _has_pending_async:
			_worker_active = false
			_io_mutex.unlock()
			return
		var target := _pending_async_path
		var payload := _pending_async_payload
		_has_pending_async = false
		_pending_async_payload = ""
		_io_mutex.unlock()
		if _AtomicFiles.write_text_atomic(target, payload):
			_io_mutex.lock()
			_flush_count += 1
			_io_mutex.unlock()


func flush_to_disk_async() -> bool:
	var payload := _cap_lines_to_bytes(_entries, MAX_FILE_BYTES)
	var target_path := _resolve_log_path()
	if payload.is_empty() or target_path.is_empty():
		return false
	_io_mutex.lock()
	_pending_async_path = target_path
	_pending_async_payload = payload
	_has_pending_async = true
	if _worker_active:
		_io_mutex.unlock()
		return true
	_worker_active = true
	var old_id := _async_task_id
	_async_task_id = -1
	_io_mutex.unlock()
	if old_id >= 0:
		WorkerThreadPool.wait_for_task_completion(old_id)
	var tid := WorkerThreadPool.add_task(_drain_async_flushes)
	if tid < 0:
		_io_mutex.lock()
		_worker_active = false
		_io_mutex.unlock()
		return false
	_io_mutex.lock()
	_async_task_id = tid
	_io_mutex.unlock()
	return true


func flush_to_disk() -> bool:
	_io_mutex.lock()
	_has_pending_async = false
	_pending_async_payload = ""
	var tid := _async_task_id
	_async_task_id = -1
	_io_mutex.unlock()
	if tid >= 0:
		WorkerThreadPool.wait_for_task_completion(tid)
	var payload := _cap_lines_to_bytes(_entries, MAX_FILE_BYTES)
	var target_path := _resolve_log_path()
	if payload.is_empty() or target_path.is_empty():
		return false
	if _AtomicFiles.write_text_atomic(target_path, payload):
		_io_mutex.lock()
		_flush_count += 1
		_io_mutex.unlock()
		return true
	return false


func entries() -> Array[String]:
	return _entries.duplicate()


func entry_count() -> int:
	return _entries.size()


func last_unclean_exit_log() -> String:
	return _last_unclean_log


func flush_count() -> int:
	_io_mutex.lock()
	var count := _flush_count
	_io_mutex.unlock()
	return count


func format_diagnostics_lines() -> PackedStringArray:
	var lines := PackedStringArray()
	lines.append("[FlightRecorder]")
	lines.append("had_unclean_last_exit=%s entries=%d" % [str(had_unclean_last_exit), _entries.size()])
	if _entries.is_empty():
		lines.append("  (none)")
	else:
		for entry in _entries:
			lines.append("  %s" % redact_text(entry))
	if not _last_unclean_log.is_empty():
		lines.append("[LastUncleanExit]")
		for prev_line in _last_unclean_log.split("\n", false):
			var trimmed := prev_line.strip_edges()
			if not trimmed.is_empty():
				lines.append("  %s" % redact_text(trimmed))
	return lines
