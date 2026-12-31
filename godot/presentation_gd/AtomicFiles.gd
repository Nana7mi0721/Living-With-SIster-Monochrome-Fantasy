extends RefCounted
## Filesystem operations shared by boot, preferences, diagnostics and save transfers.


static func unique_temp_path(target_abs: String, tag: String = "part") -> String:
	return "%s.%s.%d.%d.%d.tmp" % [target_abs, tag, OS.get_process_id(), Time.get_ticks_usec(), randi()]


static func swap_commit_part_file(part_abs: String, target_abs: String) -> bool:
	# Fallback for filesystems where rename_absolute cannot overwrite an existing target directly.
	# Isolate the swap suffix so disaster-recovery .bak files are never touched.
	var swap_abs := unique_temp_path(target_abs, "swap")
	if FileAccess.file_exists(swap_abs):
		if DirAccess.remove_absolute(swap_abs) != OK:
			DirAccess.remove_absolute(part_abs)
			return false
	if DirAccess.rename_absolute(target_abs, swap_abs) != OK:
		DirAccess.remove_absolute(part_abs)
		return false
	if DirAccess.rename_absolute(part_abs, target_abs) != OK:
		var restore_err := DirAccess.rename_absolute(swap_abs, target_abs)
		DirAccess.remove_absolute(part_abs)
		if restore_err != OK:
			push_warning("[SaveTransferArchive] swap rollback failed for %s (backup kept at %s)" % [target_abs.replace("\\", "/").get_file(), swap_abs.replace("\\", "/").get_file()])
		return false
	if FileAccess.file_exists(swap_abs):
		DirAccess.remove_absolute(swap_abs)
	return true


static func commit_part_file(part_abs: String, target_abs: String) -> bool:
	if part_abs.strip_edges().is_empty() or target_abs.strip_edges().is_empty():
		return false
	if DirAccess.rename_absolute(part_abs, target_abs) == OK:
		return true
	if not FileAccess.file_exists(target_abs):
		DirAccess.remove_absolute(part_abs)
		return false
	return swap_commit_part_file(part_abs, target_abs)


static func write_bytes_atomic(target_path: String, bytes: PackedByteArray) -> bool:
	var clean := target_path.strip_edges()
	if clean.is_empty():
		return false
	var target_abs := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	var base_dir := target_abs.get_base_dir()
	if base_dir.is_empty() or not target_abs.is_absolute_path():
		return false
	var dir_err := DirAccess.make_dir_recursive_absolute(base_dir)
	if dir_err != OK:
		return false
	var part_abs := unique_temp_path(target_abs, "part")
	var f := FileAccess.open(part_abs, FileAccess.WRITE)
	if f == null:
		return false
	var ok := f.store_buffer(bytes) and f.get_error() == OK
	if ok:
		f.flush()
		ok = f.get_error() == OK
	f.close()
	if not ok:
		DirAccess.remove_absolute(part_abs)
		return false
	return commit_part_file(part_abs, target_abs)


static func write_text_atomic(target_path: String, content: String) -> bool:
	var clean := target_path.strip_edges()
	if clean.is_empty():
		return false
	var target_abs := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	var base_dir := target_abs.get_base_dir()
	if base_dir.is_empty() or not target_abs.is_absolute_path():
		return false
	var dir_err := DirAccess.make_dir_recursive_absolute(base_dir)
	if dir_err != OK:
		return false
	var part_abs := unique_temp_path(target_abs, "part")
	var f := FileAccess.open(part_abs, FileAccess.WRITE)
	if f == null:
		return false
	var ok := f.store_string(content) and f.get_error() == OK
	if ok:
		f.flush()
		ok = f.get_error() == OK
	f.close()
	if not ok:
		DirAccess.remove_absolute(part_abs)
		return false
	return commit_part_file(part_abs, target_abs)


static func remove_dir_recursive(dir_path: String) -> void:
	var dir := DirAccess.open(dir_path)
	if dir == null:
		return
	dir.include_hidden = true
	dir.list_dir_begin()
	var entry := dir.get_next()
	while entry != "":
		if entry != "." and entry != "..":
			var child := dir_path.path_join(entry)
			if dir.current_is_dir():
				remove_dir_recursive(child)
			else:
				DirAccess.remove_absolute(child)
		entry = dir.get_next()
	dir.list_dir_end()
	DirAccess.remove_absolute(dir_path)
