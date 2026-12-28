class_name LanTransferPanelHelper
extends RefCounted
## LAN QR upload server polling, peer discovery UI, and Android SAF / iOS file picker bridge glue.

const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _QrCodeGenerator := preload("res://presentation_gd/QrCodeGenerator.gd")
const _IosFilePickerBridge := preload("res://presentation/IosFilePickerBridge.cs")
const _LanSaveUploadServer := preload("res://presentation/LanSaveUploadServer.cs")
const _LanPeerDiscovery := preload("res://presentation/LanPeerDiscovery.cs")
const _LanPeerClient := preload("res://presentation/LanPeerClient.cs")

var _host_ref: WeakRef


func _init(host: Control) -> void:
	_host_ref = weakref(host)


func _host() -> Control:
	if _host_ref == null:
		return null
	return _host_ref.get_ref() as Control


func on_lan_peer_code_changed(new_text: String) -> void:
	var h := _host()
	if h == null or h._lan_peer_code_input == null:
		return
	var filtered := ""
	for i in range(new_text.length()):
		var ch := new_text.unicode_at(i)
		if ch >= 48 and ch <= 57:
			filtered += char(ch)
			if filtered.length() >= 6:
				break
	if filtered != new_text:
		var old_caret: int = h._lan_peer_code_input.caret_column
		h._lan_peer_code_input.text = filtered
		h._lan_peer_code_input.caret_column = mini(old_caret, filtered.length())


func on_lan_peer_code_submitted(submitted_text: String) -> void:
	var h := _host()
	if h == null:
		return
	h._hide_virtual_keyboard()
	var code := submitted_text.strip_edges()
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if h._transfer_status != null:
			h._transfer_status.text = "请输入对方屏幕上显示的 6 位数字配对码。"
		return
	if h._lan_last_peers.is_empty():
		if h._transfer_status != null:
			h._transfer_status.text = "尚未发现附近在线设备，请确认对方已打开局域网页面或点击「刷新扫描」。"
		return
	var target: Dictionary = h._lan_last_peers[0] if h._lan_last_peers[0] is Dictionary else {}
	if target.is_empty():
		return
	var peer_ip := str(target.get("ip", ""))
	var peer_port := int(target.get("http_port", 0))
	var peer_name := str(target.get("device_name", "LWSMF 设备"))
	if h._lan_is_mod_mode():
		on_lan_view_peer_mods_pressed(peer_ip, peer_port, peer_name)
	else:
		on_lan_pull_peer_pressed(peer_ip, peer_port, peer_name)


func apply_lan_mode_copy() -> void:
	var h := _host()
	if h == null:
		return
	var is_mod: bool = h._lan_is_mod_mode()
	if h._transfer_title != null and h._transfer_view == "lan_qr":
		h._transfer_title.text = "局域网导入 Mod" if is_mod else "局域网扫码传档"
	if h._lan_guide_label != null:
		h._lan_guide_label.text = "扫码上传 Mod 压缩包（.zip，上限 512 MiB），上传后自动安装到 Mod 目录；或在下方直连同局域网设备拉取 Mod" \
			if is_mod else \
			"扫码上传（系统相机 / Safari / Chrome）或下方直连同局域网设备；开启代理/VPN 请绕过局域网段"
	if h._lan_peers_title_label != null:
		h._lan_peers_title_label.text = "附近在线设备（免扫码拉取 Mod）" if is_mod else "附近在线设备（免扫码互传）"
	if h._lan_back_btn != null:
		h._lan_back_btn.text = "返回 Mod 管理" if h._lan_return_to_mods else "关闭并返回"


func open_lan_qr_transfer(mode: String = "save") -> void:
	var h := _host()
	if h == null:
		return
	h._build_save_transfer()
	if reject_if_ios_picker_busy():
		return
	h.close_other_modals("transfer")
	h._clear_pending_import()
	h._lan_mode = "mod" if mode.strip_edges().to_lower() == "mod" else "save"
	h._lan_return_to_mods = (h._lan_mode == "mod")
	h._lan_selected_peer.clear()
	h._lan_selected_peer_mods.clear()
	h._lan_selected_peer_code = ""
	h._lan_last_peers.clear()
	h._set_transfer_view("lan_qr")
	apply_lan_mode_copy()
	if h._transfer_root != null:
		h._transfer_root.visible = true
	h._transfer_open = true
	start_lan_qr_session()


func close_lan_qr_view() -> void:
	var h := _host()
	if h == null:
		return
	h._hide_virtual_keyboard()
	var return_to_mods: bool = h._lan_return_to_mods
	h._lan_return_to_mods = false
	h._lan_mode = "save"
	h._lan_selected_peer.clear()
	h._lan_selected_peer_mods.clear()
	h._lan_selected_peer_code = ""
	stop_lan_upload_server()
	if return_to_mods and h.has_method("open_mod_manager"):
		h._transfer_open = false
		h._set_transfer_view("main")
		if h._transfer_root != null:
			h._transfer_root.visible = false
		Callable(h, "open_mod_manager").call(
			h._mods_dir,
			h._mods_bridge,
			h._mods_safe_boot_triggered,
			h._mods_safe_boot_manual,
			h._transfer_save_dir,
			h._transfer_session,
			h._mods_in_gameplay
		)
		return
	h._set_transfer_view("main")
	if h._transfer_status != null:
		h._transfer_status.text = "已关闭局域网扫码传档。"


func ensure_lan_server() -> Object:
	var h := _host()
	if h == null:
		return null
	if h._lan_server == null and _LanSaveUploadServer != null:
		h._lan_server = _LanSaveUploadServer.new()
	if h._lan_server != null and not h._lan_staging_root_override.is_empty() and h._lan_server.has_method("SetStagingRoot"):
		h._lan_server.call("SetStagingRoot", h._lan_staging_root_override)
	return h._lan_server


func get_ios_lan_bridge() -> Object:
	var h := _host()
	if h == null:
		return null
	if h._ios_lan_bridge_override != null:
		return h._ios_lan_bridge_override
	if h._ios_picker != null:
		return h._ios_picker
	if not h._is_ios_platform() or _IosFilePickerBridge == null:
		return null
	if h._ios_lan_bridge == null:
		h._ios_lan_bridge = _IosFilePickerBridge.new()
	return h._ios_lan_bridge


func start_android_lan_monitor() -> void:
	var h := _host()
	if h == null or h._lan_android_monitoring or not h._is_android_platform():
		return
	var android_importer := get_android_importer()
	if android_plugin_can_call(android_importer, "start_lan_ip_monitor"):
		android_importer.call("start_lan_ip_monitor")
		h._lan_android_monitoring = true


func stop_android_lan_monitor() -> void:
	var h := _host()
	if h == null or not h._lan_android_monitoring:
		return
	h._lan_android_monitoring = false
	var android_importer := get_android_importer()
	if android_plugin_can_call(android_importer, "stop_lan_ip_monitor"):
		android_importer.call("stop_lan_ip_monitor")


static func extract_url_host(url: String) -> String:
	var s := url.strip_edges()
	var scheme_idx := s.find("://")
	if scheme_idx >= 0:
		s = s.substr(scheme_idx + 3)
	var slash_idx := s.find("/")
	if slash_idx >= 0:
		s = s.substr(0, slash_idx)
	var colon_idx := s.rfind(":")
	if colon_idx > 0 and not s.begins_with("["):
		s = s.substr(0, colon_idx)
	return s.strip_edges()


func start_lan_qr_session() -> void:
	var h := _host()
	if h == null:
		return
	h._lan_ip_labels.clear()
	var srv := ensure_lan_server()
	if srv == null or not srv.has_method("StartServer"):
		h._lan_server_active = false
		sync_lan_qr_no_ip("无法初始化局域网上传服务。")
		return
	if srv.has_method("SetExternalLanCandidatesJson"):
		srv.call("SetExternalLanCandidatesJson", "")
	if srv.has_method("SetSaveDirectory"):
		srv.call("SetSaveDirectory", h._transfer_save_dir)
	var mods_dir: String = h._resolve_lan_mods_dir()
	if srv.has_method("SetModsDirectory"):
		srv.call("SetModsDirectory", mods_dir)
	if srv.has_method("SetTransferMode"):
		srv.call("SetTransferMode", h._lan_mode)
	elif srv.has_method("SetAllowLargeModUploads"):
		srv.call("SetAllowLargeModUploads", h._lan_is_mod_mode())
	var external_ips_json := ""
	if h._is_android_platform():
		start_android_lan_monitor()
		var android_importer := get_android_importer()
		if android_plugin_can_call(android_importer, "get_lan_ipv4_list"):
			var cand_json := str(android_importer.call("get_lan_ipv4_list")).strip_edges()
			if not cand_json.is_empty() and srv.has_method("SetExternalLanCandidatesJson"):
				external_ips_json = cand_json
				srv.call("SetExternalLanCandidatesJson", cand_json)
	elif h._is_ios_platform():
		var ios_bridge := get_ios_lan_bridge()
		if ios_bridge != null:
			if ios_bridge.has_method("TriggerLocalNetworkPrivacyAlert"):
				ios_bridge.call("TriggerLocalNetworkPrivacyAlert")
			if ios_bridge.has_method("GetClassifiedLanIpsJson"):
				var ios_ips_json := str(ios_bridge.call("GetClassifiedLanIpsJson")).strip_edges()
				var parsed_ips: Variant = JSON.parse_string(ios_ips_json) if not ios_ips_json.is_empty() else null
				if parsed_ips is Dictionary:
					var d_ips: Dictionary = parsed_ips
					var wifi_ip := str(d_ips.get("wifi", "")).strip_edges()
					var hotspot_ip := str(d_ips.get("hotspot", "")).strip_edges()
					if not wifi_ip.is_empty():
						h._lan_ip_labels[wifi_ip] = "（Wi-Fi）"
					if not hotspot_ip.is_empty():
						h._lan_ip_labels[hotspot_ip] = "（个人热点）"
					if (not wifi_ip.is_empty() or not hotspot_ip.is_empty()) and srv.has_method("SetExternalLanCandidatesJson"):
						external_ips_json = ios_ips_json
						srv.call("SetExternalLanCandidatesJson", ios_ips_json)

	var res_var: Variant = srv.call("StartServer")
	var res: Dictionary = res_var if res_var is Dictionary else {}
	var ok := bool(res.get("ok", false))
	var has_lan := bool(res.get("has_lan_ip", false))
	var err := str(res.get("error", ""))
	var err_code := str(res.get("error_code", "")).strip_edges()
	var lan_source := str(res.get("lan_source", "")).strip_edges()
	var bound_port := int(res.get("port", 0))
	h._lan_current_token = str(res.get("token", "")).strip_edges()
	var urls := PackedStringArray()
	var raw_urls: Variant = res.get("all_urls", [])
	if raw_urls is Array:
		for item in raw_urls:
			var s := str(item).strip_edges()
			if not s.is_empty() and not urls.has(s):
				urls.append(s)
	var primary := str(res.get("url", "")).strip_edges()
	if not primary.is_empty() and not urls.has(primary):
		urls.insert(0, primary)

	h._lan_urls = urls
	h._lan_url_index = 0
	if not ok:
		h._lan_server_active = false
		if srv.has_method("SetAllowLargeModUploads"):
			srv.call("SetAllowLargeModUploads", false)
		stop_lan_discovery_and_client()
		stop_android_lan_monitor()
		if err_code == "EACCES":
			sync_lan_qr_no_ip("网络权限被拒（EACCES）：当前应用缺少局域网监听权限（INTERNET），请确认使用完整权限版本或检查系统网络权限设置。")
		else:
			sync_lan_qr_no_ip("无法启动局域网传档服务：%s" % (err if not err.is_empty() else "端口绑定失败"))
		return
	if not primary.is_empty():
		var primary_host := extract_url_host(primary)
		if not primary_host.is_empty() and not h._lan_ip_labels.has(primary_host):
			if lan_source == "wifi":
				h._lan_ip_labels[primary_host] = "（Wi-Fi）"
			elif lan_source == "hotspot":
				h._lan_ip_labels[primary_host] = "（个人热点）"
	h._lan_server_active = true
	if h._lan_token_label != null:
		h._lan_token_label.text = ("本机 6 位配对码：%s（其他设备免扫码直连时输入）" % h._lan_current_token) if not h._lan_current_token.is_empty() else ""
	start_lan_discovery(srv, bound_port, external_ips_json)
	if not has_lan or h._lan_urls.is_empty():
		sync_lan_qr_no_ip("未检测到可用的局域网 IP（请确认设备已连接同一 Wi-Fi 后点击「重新开启」）。")
		return
	if h._lan_retry_btn != null:
		h._lan_retry_btn.visible = false
	apply_selected_lan_url()
	if h._transfer_status != null:
		h._transfer_status.text = "服务已启动：扫码上传 Mod 压缩包（.zip，上限 512 MiB），或在下方输入对方配对码点击「查看对方 Mod」一键拉取。" \
			if h._lan_is_mod_mode() else \
			"服务已启动：可扫码上传，或在下方选择同局域网在线设备输入配对码一键拉取存档。"


func sync_lan_qr_no_ip(message: String) -> void:
	var h := _host()
	if h == null:
		return
	if h._lan_qr_texture_rect != null:
		h._lan_qr_texture_rect.texture = null
	if h._lan_url_label != null:
		h._lan_url_label.text = message
	if h._lan_token_label != null:
		h._lan_token_label.text = ""
	if h._lan_nic_label != null:
		h._lan_nic_label.text = "支持 Mod 压缩包 .zip（上限 512 MiB，上传后自动安装到 Mod 目录）" \
			if h._lan_is_mod_mode() else \
			"支持 .sav / .rpgsave / .json / .zip（单次最多 20 个文件）"
	if h._lan_copy_btn != null:
		h._lan_copy_btn.disabled = true
	if h._lan_switch_nic_btn != null:
		h._lan_switch_nic_btn.visible = false
	if h._lan_retry_btn != null:
		h._lan_retry_btn.visible = true
	if h._transfer_status != null:
		h._transfer_status.text = message


func start_lan_discovery(srv: Object, http_port: int, external_ips_json: String) -> void:
	var h := _host()
	if h == null:
		return
	stop_lan_discovery_and_client()
	if http_port <= 0 or _LanPeerDiscovery == null:
		refresh_lan_peers_ui([])
		return
	if h._lan_peer_discovery == null:
		h._lan_peer_discovery = _LanPeerDiscovery.new()
	var plat := "ios" if h._is_ios_platform() else ("android" if h._is_android_platform() else OS.get_name().to_lower())
	var app_ver := str(ProjectSettings.get_setting("application/config/version", "0.1.2"))
	var save_files := _SaveTransferArchive.save_transfer_files(h._transfer_save_dir)
	var shareable_mods := int(srv.call("GetShareableModCount")) if (srv != null and srv.has_method("GetShareableModCount")) else 0
	if h._lan_peer_discovery.has_method("SetModCount"):
		h._lan_peer_discovery.call("SetModCount", shareable_mods)
	var started := bool(h._lan_peer_discovery.call("Start", http_port, save_files.size(), "", plat, app_ver, external_ips_json, 48721))
	h._lan_discovery_active = started
	if started and srv != null and srv.has_method("SetDeviceIdentity"):
		var dev_name := str(h._lan_peer_discovery.call("GetSelfDeviceName"))
		srv.call("SetDeviceIdentity", dev_name, plat, app_ver)
	h._lan_peers_last_poll_ms = 0
	h._lan_last_peers_sig = ""
	refresh_lan_peers_ui([])


func stop_lan_discovery_and_client() -> void:
	var h := _host()
	if h == null:
		return
	if h._lan_peer_discovery != null and h._lan_peer_discovery.has_method("Stop"):
		h._lan_peer_discovery.call("Stop")
	h._lan_discovery_active = false
	if h._lan_peer_client != null and h._lan_peer_client.has_method("CancelPull"):
		h._lan_peer_client.call("CancelPull")
	h._lan_pull_in_flight = false
	h._lan_last_peers_sig = ""


func on_lan_rescan_pressed() -> void:
	var h := _host()
	if h == null:
		return
	if h._lan_peer_discovery != null and h._lan_discovery_active and h._lan_peer_discovery.has_method("TriggerScanNow"):
		h._lan_peer_discovery.call("TriggerScanNow")
		h._lan_peers_last_poll_ms = 0
		if h._transfer_status != null:
			h._transfer_status.text = "正在重新扫描同局域网在线设备…"


static func format_lan_mod_size(size_bytes: int) -> String:
	if size_bytes >= 1048576:
		return "%.2f MiB" % (float(size_bytes) / 1048576.0)
	if size_bytes >= 1024:
		return "%.1f KiB" % (float(size_bytes) / 1024.0)
	return "%d B" % maxi(0, size_bytes)


func clear_selected_peer_mods_view() -> void:
	var h := _host()
	if h == null:
		return
	h._lan_selected_peer.clear()
	h._lan_selected_peer_mods.clear()
	h._lan_selected_peer_code = ""
	h._lan_last_peers_sig = ""
	refresh_lan_peers_ui(h._lan_last_peers)


func render_selected_peer_mods_ui() -> void:
	var h := _host()
	if h == null or h._lan_peers_box == null:
		return
	for child in h._lan_peers_box.get_children():
		child.queue_free()

	var boxes: Dictionary = h._modal_button_boxes()
	var peer_name := str(h._lan_selected_peer.get("device_name", "LWSMF 设备"))
	var peer_ip := str(h._lan_selected_peer.get("ip", ""))
	var peer_port := int(h._lan_selected_peer.get("http_port", 0))

	var hdr := HBoxContainer.new()
	hdr.add_theme_constant_override("separation", 8)
	h._lan_peers_box.add_child(hdr)

	var title_lbl := Label.new()
	title_lbl.text = "「%s」可拉取的 Mod（%d 个）" % [peer_name, h._lan_selected_peer_mods.size()]
	title_lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	title_lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	title_lbl.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title_lbl.add_theme_font_size_override("font_size", 13)
	title_lbl.add_theme_color_override("font_color", Color(0.84, 0.94, 1.0, 1.0))
	hdr.add_child(title_lbl)

	var back_peers_btn := Button.new()
	back_peers_btn.text = "返回设备列表"
	back_peers_btn.disabled = h._lan_pull_in_flight
	h._style_modal_button(back_peers_btn, boxes, Vector2(114, 28), 12)
	back_peers_btn.pressed.connect(clear_selected_peer_mods_view)
	hdr.add_child(back_peers_btn)

	if h._lan_selected_peer_mods.is_empty():
		var empty_lbl := Label.new()
		empty_lbl.text = "对方 Mod 目录内暂无可分享的 .zip Mod 压缩包。"
		empty_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		empty_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		empty_lbl.add_theme_font_size_override("font_size", 13)
		empty_lbl.add_theme_color_override("font_color", Color(0.72, 0.78, 0.86, 1.0))
		h._lan_peers_box.add_child(empty_lbl)
		return

	for item in h._lan_selected_peer_mods:
		if not (item is Dictionary):
			continue
		var mod_item: Dictionary = item
		var mod_name := str(mod_item.get("name", ""))
		var mod_size := int(mod_item.get("size_bytes", 0))
		var has_scripts := bool(mod_item.get("has_scripts", false))
		var tag := " [含脚本]" if has_scripts else ""

		var row := HBoxContainer.new()
		row.add_theme_constant_override("separation", 8)
		h._lan_peers_box.add_child(row)

		var lbl := Label.new()
		lbl.text = "%s (%s)%s" % [mod_name, format_lan_mod_size(mod_size), tag]
		lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
		lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		lbl.add_theme_font_size_override("font_size", 13)
		lbl.add_theme_color_override("font_color", Color(0.92, 0.95, 1.0, 1.0))
		row.add_child(lbl)

		var install_btn := Button.new()
		install_btn.text = "拉取中…" if h._lan_pull_in_flight else "拉取并安装"
		install_btn.disabled = h._lan_pull_in_flight
		h._style_modal_button(install_btn, boxes, Vector2(108, 30), 13)
		install_btn.pressed.connect(func() -> void: on_lan_download_peer_mod_pressed(peer_ip, peer_port, peer_name, mod_name))
		row.add_child(install_btn)


func refresh_lan_peers_ui(peers: Array) -> void:
	var h := _host()
	if h == null:
		return
	h._lan_last_peers = peers.duplicate()
	if h._lan_peers_box == null:
		return
	if h._lan_is_mod_mode() and not h._lan_selected_peer.is_empty():
		var mod_items_sig: Array = []
		for mod_item in h._lan_selected_peer_mods:
			if mod_item is Dictionary:
				mod_items_sig.append([
					str(mod_item.get("name", "")),
					int(mod_item.get("size_bytes", 0)),
					bool(mod_item.get("has_scripts", false)),
				])
		var mod_sig := JSON.stringify([
			"mods",
			h._lan_pull_in_flight,
			str(h._lan_selected_peer.get("ip", "")),
			int(h._lan_selected_peer.get("http_port", 0)),
			str(h._lan_selected_peer.get("device_name", "")),
			mod_items_sig,
		])
		if mod_sig == h._lan_last_peers_sig:
			return
		h._lan_last_peers_sig = mod_sig
		render_selected_peer_mods_ui()
		return
	var peer_sig_rows: Array = []
	for p in peers:
		if p is Dictionary:
			peer_sig_rows.append([
				str(p.get("device_id", "")),
				str(p.get("device_name", "")),
				str(p.get("ip", "")),
				int(p.get("http_port", 0)),
				int(p.get("save_count", 0)),
				int(p.get("mod_count", 0)),
			])
	var next_sig := JSON.stringify([h._lan_mode, h._lan_pull_in_flight, h._lan_discovery_active, peer_sig_rows])
	if next_sig == h._lan_last_peers_sig:
		return
	h._lan_last_peers_sig = next_sig

	for child in h._lan_peers_box.get_children():
		child.queue_free()

	if peers.is_empty():
		var empty_lbl := Label.new()
		empty_lbl.text = "正在扫描同局域网内已打开此页面的设备…（也可直接扫码上传）" if h._lan_discovery_active else "局域网设备发现未运行。"
		empty_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		empty_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		empty_lbl.add_theme_font_size_override("font_size", 13)
		empty_lbl.add_theme_color_override("font_color", Color(0.68, 0.74, 0.82, 1.0))
		h._lan_peers_box.add_child(empty_lbl)
		return

	var boxes: Dictionary = h._modal_button_boxes()
	var is_mod: bool = h._lan_is_mod_mode()
	for item in peers:
		if not (item is Dictionary):
			continue
		var peer: Dictionary = item
		var peer_name := str(peer.get("device_name", "LWSMF 设备"))
		var peer_ip := str(peer.get("ip", ""))
		var peer_port := int(peer.get("http_port", 0))
		var peer_saves := int(peer.get("save_count", 0))
		var peer_mods := int(peer.get("mod_count", 0))

		var row := HBoxContainer.new()
		row.add_theme_constant_override("separation", 8)
		h._lan_peers_box.add_child(row)

		var lbl := Label.new()
		lbl.text = "%s (%s) · %d 个 Mod 包" % [peer_name, peer_ip, peer_mods] \
			if is_mod else \
			"%s (%s) · %d 个存档文件" % [peer_name, peer_ip, peer_saves]
		lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
		lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		lbl.add_theme_font_size_override("font_size", 13)
		lbl.add_theme_color_override("font_color", Color(0.92, 0.95, 1.0, 1.0))
		row.add_child(lbl)

		var pull_btn := Button.new()
		if is_mod:
			pull_btn.text = "查询中…" if h._lan_pull_in_flight else "查看对方 Mod"
			pull_btn.disabled = h._lan_pull_in_flight
			h._style_modal_button(pull_btn, boxes, Vector2(124, 30), 13)
			pull_btn.pressed.connect(func() -> void: on_lan_view_peer_mods_pressed(peer_ip, peer_port, peer_name))
		else:
			pull_btn.text = "拉取中…" if h._lan_pull_in_flight else "拉取对方存档"
			pull_btn.disabled = h._lan_pull_in_flight
			h._style_modal_button(pull_btn, boxes, Vector2(120, 30), 13)
			pull_btn.pressed.connect(func() -> void: on_lan_pull_peer_pressed(peer_ip, peer_port, peer_name))
		row.add_child(pull_btn)


func on_lan_view_peer_mods_pressed(peer_ip: String, peer_port: int, peer_name: String) -> void:
	var h := _host()
	if h == null or h._lan_pull_in_flight:
		return
	var code: String = h._lan_peer_code_input.text.strip_edges() if h._lan_peer_code_input != null else ""
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if h._transfer_status != null:
			h._transfer_status.text = "请先在右侧输入框填入「%s」屏幕上的 6 位数字配对码。" % peer_name
		return
	if h._lan_peer_client == null and _LanPeerClient != null:
		h._lan_peer_client = _LanPeerClient.new()
	if h._lan_peer_client == null or not h._lan_peer_client.has_method("StartFetchPeerModList"):
		if h._transfer_status != null:
			h._transfer_status.text = "无法初始化局域网客户端。"
		return
	h._lan_selected_peer = {"ip": peer_ip, "http_port": peer_port, "device_name": peer_name}
	h._lan_selected_peer_code = code
	if bool(h._lan_peer_client.call("StartFetchPeerModList", peer_ip, peer_port, code)):
		h._lan_pull_in_flight = true
		h._lan_last_peers_sig = ""
		if h._transfer_status != null:
			h._transfer_status.text = "正在获取「%s」的 Mod 列表…" % peer_name
		refresh_lan_peers_ui(h._lan_last_peers)
	else:
		h._lan_selected_peer.clear()
		var err_res: Variant = h._lan_peer_client.call("PollPullResult")
		if err_res is Dictionary and not str(err_res.get("error", "")).is_empty() and h._transfer_status != null:
			h._transfer_status.text = str(err_res.get("error", ""))


func on_lan_download_peer_mod_pressed(peer_ip: String, peer_port: int, peer_name: String, mod_name: String) -> void:
	var h := _host()
	if h == null or h._lan_pull_in_flight:
		return
	var code: String = h._lan_selected_peer_code
	if code.length() != 6:
		code = h._lan_peer_code_input.text.strip_edges() if h._lan_peer_code_input != null else ""
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if h._transfer_status != null:
			h._transfer_status.text = "请输入对方屏幕上的 6 位数字配对码。"
		return
	if h._lan_peer_client == null and _LanPeerClient != null:
		h._lan_peer_client = _LanPeerClient.new()
	if h._lan_peer_client == null or not h._lan_peer_client.has_method("StartDownloadPeerMod"):
		if h._transfer_status != null:
			h._transfer_status.text = "无法初始化局域网客户端。"
		return
	var dest_dir: String = h._lan_staging_root_override.path_join("mod_pull") if not h._lan_staging_root_override.is_empty() else ""
	if bool(h._lan_peer_client.call("StartDownloadPeerMod", peer_ip, peer_port, code, mod_name, dest_dir)):
		h._lan_pull_in_flight = true
		h._lan_last_peers_sig = ""
		if h._transfer_status != null:
			h._transfer_status.text = "正在从「%s」拉取 Mod「%s」…" % [peer_name, mod_name]
		render_selected_peer_mods_ui()
	else:
		var err_res: Variant = h._lan_peer_client.call("PollPullResult")
		if err_res is Dictionary and not str(err_res.get("error", "")).is_empty() and h._transfer_status != null:
			h._transfer_status.text = str(err_res.get("error", ""))


func on_lan_pull_peer_pressed(peer_ip: String, peer_port: int, peer_name: String) -> void:
	var h := _host()
	if h == null or h._lan_pull_in_flight:
		return
	var code: String = h._lan_peer_code_input.text.strip_edges() if h._lan_peer_code_input != null else ""
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if h._transfer_status != null:
			h._transfer_status.text = "请先在右侧输入框填入「%s」屏幕上的 6 位数字配对码。" % peer_name
		return
	if h._lan_peer_client == null and _LanPeerClient != null:
		h._lan_peer_client = _LanPeerClient.new()
	if h._lan_peer_client == null or not h._lan_peer_client.has_method("StartPullFromPeer"):
		if h._transfer_status != null:
			h._transfer_status.text = "无法初始化局域网客户端。"
		return
	if bool(h._lan_peer_client.call("StartPullFromPeer", peer_ip, peer_port, code, h._lan_staging_root_override)):
		h._lan_pull_in_flight = true
		h._lan_last_peers_sig = ""
		if h._transfer_status != null:
			h._transfer_status.text = "正在连接「%s」并拉取存档…" % peer_name
		if h._lan_peer_discovery != null and h._lan_discovery_active:
			var cur_peers: Variant = h._lan_peer_discovery.call("GetPeers")
			if cur_peers is Array:
				refresh_lan_peers_ui(cur_peers)
	else:
		var err_res: Variant = h._lan_peer_client.call("PollPullResult")
		if err_res is Dictionary and not str(err_res.get("error", "")).is_empty() and h._transfer_status != null:
			h._transfer_status.text = str(err_res.get("error", ""))


func apply_selected_lan_url() -> void:
	var h := _host()
	if h == null:
		return
	if h._lan_urls.is_empty():
		sync_lan_qr_no_ip("未检测到可用的局域网 IP。")
		return
	h._lan_url_index = clampi(h._lan_url_index, 0, h._lan_urls.size() - 1)
	var cur_url: String = h._lan_urls[h._lan_url_index]
	var cur_host := extract_url_host(cur_url)
	var source_tag := str(h._lan_ip_labels.get(cur_host, ""))
	if h._lan_qr_texture_rect != null:
		h._lan_qr_texture_rect.texture = _QrCodeGenerator.create_texture(cur_url, 1, 4)
	if h._lan_url_label != null:
		h._lan_url_label.text = cur_url + (("  " + source_tag) if not source_tag.is_empty() else "")
	if h._lan_nic_label != null:
		var fmt_hint := "支持 Mod 压缩包 .zip（上限 512 MiB，5 分钟无操作自动关闭）" \
			if h._lan_is_mod_mode() else \
			"支持 .sav / .rpgsave / .json / .zip（5 分钟无操作自动关闭）"
		if h._lan_urls.size() > 1:
			h._lan_nic_label.text = "检测到 %d 个局域网地址（当前 %d/%d%s），若扫码无法访问请点击「切换网卡」" % [h._lan_urls.size(), h._lan_url_index + 1, h._lan_urls.size(), source_tag]
		elif not source_tag.is_empty():
			h._lan_nic_label.text = "当前通道：%s · %s" % [source_tag.trim_prefix("（").trim_suffix("）"), fmt_hint]
		else:
			h._lan_nic_label.text = fmt_hint
	if h._lan_copy_btn != null:
		h._lan_copy_btn.disabled = false
	if h._lan_switch_nic_btn != null:
		h._lan_switch_nic_btn.visible = h._lan_urls.size() > 1


func cycle_lan_url() -> void:
	var h := _host()
	if h == null or h._lan_urls.size() <= 1:
		return
	h._lan_url_index = (h._lan_url_index + 1) % h._lan_urls.size()
	apply_selected_lan_url()


func copy_lan_url() -> void:
	var h := _host()
	if h == null or h._lan_urls.is_empty():
		return
	var cur_url: String = h._lan_urls[clampi(h._lan_url_index, 0, h._lan_urls.size() - 1)]
	if DisplayServer.get_name() != "headless":
		DisplayServer.clipboard_set(cur_url)
	if h._transfer_status != null:
		h._transfer_status.text = "已复制上传地址：%s" % cur_url
	h.show_toast("已复制局域网地址")


func stop_lan_upload_server(reason_status: String = "") -> void:
	var h := _host()
	if h == null:
		return
	stop_lan_discovery_and_client()
	stop_android_lan_monitor()
	if h._lan_server != null and h._lan_server_active and h._lan_server.has_method("StopServer"):
		h._lan_server.call("StopServer")
	if h._lan_server != null and h._lan_server.has_method("SetAllowLargeModUploads"):
		h._lan_server.call("SetAllowLargeModUploads", false)
	h._lan_server_active = false
	h._lan_current_token = ""
	h._lan_urls = PackedStringArray()
	h._lan_url_index = 0
	h._lan_ip_labels.clear()
	if h._lan_qr_texture_rect != null:
		h._lan_qr_texture_rect.texture = null
	if h._lan_token_label != null:
		h._lan_token_label.text = ""
	if h._lan_copy_btn != null:
		h._lan_copy_btn.disabled = true
	if h._lan_switch_nic_btn != null:
		h._lan_switch_nic_btn.visible = false
	if h._lan_retry_btn != null:
		h._lan_retry_btn.visible = (h._transfer_view == "lan_qr")
	refresh_lan_peers_ui([])
	if not reason_status.is_empty():
		if h._lan_url_label != null and h._transfer_view == "lan_qr":
			h._lan_url_label.text = "服务已停止"
		if h._transfer_status != null:
			h._transfer_status.text = reason_status


func poll_lan_upload_server() -> void:
	var h := _host()
	if h == null or not h.is_inside_tree():
		return
	if h._lan_peer_client != null and h._lan_peer_client.has_method("PollPullResult"):
		var pull_var: Variant = h._lan_peer_client.call("PollPullResult")
		if pull_var is Dictionary and not (pull_var as Dictionary).is_empty():
			var pull_res: Dictionary = pull_var
			h._lan_pull_in_flight = false
			var pull_kind := str(pull_res.get("kind", "save"))
			if pull_kind == "mod_list":
				if bool(pull_res.get("ok", false)):
					var parsed_mods: Variant = JSON.parse_string(str(pull_res.get("mods_json", "")))
					if parsed_mods is Dictionary:
						var mods_arr: Variant = (parsed_mods as Dictionary).get("mods", [])
						h._lan_selected_peer_mods = (mods_arr as Array).duplicate() if mods_arr is Array else []
						var resolved_name := str((parsed_mods as Dictionary).get("device_name", "")).strip_edges()
						if not resolved_name.is_empty():
							h._lan_selected_peer["device_name"] = resolved_name
						h._lan_last_peers_sig = ""
						render_selected_peer_mods_ui()
						if h._transfer_status != null:
							h._transfer_status.text = "已获取对方 Mod 列表（%d 个），点击「拉取并安装」即可导入。" % h._lan_selected_peer_mods.size()
					else:
						h._lan_selected_peer.clear()
						h._lan_last_peers_sig = ""
						if h._transfer_status != null:
							h._transfer_status.text = "对方返回的 Mod 列表解析失败。"
						refresh_lan_peers_ui(h._lan_last_peers)
				else:
					h._lan_selected_peer.clear()
					h._lan_last_peers_sig = ""
					if h._transfer_status != null:
						h._transfer_status.text = str(pull_res.get("error", "获取对方 Mod 列表失败"))
					refresh_lan_peers_ui(h._lan_last_peers)
				return
			elif pull_kind == "mod_download":
				if bool(pull_res.get("ok", false)):
					var dl_path := str(pull_res.get("downloaded_path", ""))
					var dl_name := str(pull_res.get("mod_name", ""))
					var was_open: bool = h._transfer_open
					stop_lan_upload_server()
					h._lan_return_to_mods = false
					h._lan_mode = "save"
					h._lan_selected_peer.clear()
					h._lan_selected_peer_mods.clear()
					if not was_open:
						if FileAccess.file_exists(dl_path):
							DirAccess.remove_absolute(dl_path)
						h.show_toast("已取消拉取 Mod（窗口已关闭）")
						return
					h._transfer_open = false
					h._set_transfer_view("main")
					if h._transfer_root != null:
						h._transfer_root.visible = false
					if h.has_method("open_mod_manager"):
						Callable(h, "open_mod_manager").call(
							h._mods_dir, h._mods_bridge, h._mods_safe_boot_triggered, h._mods_safe_boot_manual,
							h._transfer_save_dir, h._transfer_session, h._mods_in_gameplay
						)
					if h.has_method("_import_downloaded_mod_zip"):
						Callable(h, "_import_downloaded_mod_zip").call(dl_path, dl_name)
					elif FileAccess.file_exists(dl_path):
						DirAccess.remove_absolute(dl_path)
				else:
					if h._transfer_status != null:
						h._transfer_status.text = str(pull_res.get("error", "拉取对方 Mod 失败"))
					h._lan_last_peers_sig = ""
					render_selected_peer_mods_ui()
				return
			if bool(pull_res.get("ok", false)):
				var pull_batch_json := str(pull_res.get("batch_json", ""))
				var was_transfer_open: bool = h._transfer_open
				stop_lan_upload_server()
				if not was_transfer_open:
					h.show_toast("已取消导入拉取的存档（窗口已关闭）")
					return
				var parsed_pull: Variant = JSON.parse_string(pull_batch_json)
				if parsed_pull is Dictionary:
					Callable(h, "present_import_batch").call(parsed_pull)
				else:
					h._set_transfer_view("main")
					if h._transfer_status != null:
						h._transfer_status.text = "拉取对方存档成功，但批次解析失败。"
				return
			else:
				if h._transfer_status != null:
					h._transfer_status.text = str(pull_res.get("error", "拉取对方存档失败"))
				h._lan_last_peers_sig = ""
	if h._lan_discovery_active and h._lan_peer_discovery != null and h._transfer_view == "lan_qr":
		var now_ms := Time.get_ticks_msec()
		if h._lan_peers_last_poll_ms == 0 or now_ms - h._lan_peers_last_poll_ms >= 800:
			h._lan_peers_last_poll_ms = now_ms
			var peers_var: Variant = h._lan_peer_discovery.call("GetPeers")
			if peers_var is Array:
				refresh_lan_peers_ui(peers_var)
	if not h._lan_server_active or h._lan_server == null:
		return
	var batch_json := str(h._lan_server.call("PollLatestBatchJson")) if h._lan_server.has_method("PollLatestBatchJson") else ""
	if not batch_json.is_empty():
		var was_mod_mode: bool = h._lan_is_mod_mode()
		var was_open: bool = h._transfer_open
		stop_lan_upload_server()
		if not was_open:
			h.show_toast("收到局域网上传，但窗口已关闭，请重新打开后再传。")
			return
		var parsed: Variant = JSON.parse_string(batch_json)
		if parsed is Dictionary:
			if was_mod_mode and h.has_method("present_mod_import_batch"):
				h._lan_return_to_mods = false
				h._lan_mode = "save"
				h._transfer_open = false
				h._set_transfer_view("main")
				if h._transfer_root != null:
					h._transfer_root.visible = false
				if h.has_method("open_mod_manager"):
					Callable(h, "open_mod_manager").call(
						h._mods_dir, h._mods_bridge, h._mods_safe_boot_triggered, h._mods_safe_boot_manual,
						h._transfer_save_dir, h._transfer_session, h._mods_in_gameplay
					)
				Callable(h, "present_mod_import_batch").call(parsed)
			else:
				Callable(h, "present_import_batch").call(parsed)
		else:
			h._set_transfer_view("main")
			if h._transfer_status != null:
				h._transfer_status.text = "收到局域网上传数据，但批次格式无效。"
		return
	if h._lan_server.has_method("PollServerStatus"):
		var st_var: Variant = h._lan_server.call("PollServerStatus")
		if st_var is Dictionary:
			var st: Dictionary = st_var
			if bool(st.get("timed_out", false)):
				stop_lan_upload_server("局域网扫码传档已超时关闭（5 分钟无操作），请点击「重新开启」继续。")
			elif not bool(st.get("running", false)):
				var err := str(st.get("last_error", ""))
				stop_lan_upload_server("局域网扫码传档服务已停止" + (("：" + err) if not err.is_empty() else "。"))


static func is_ios_import_temp_path(file_path: String) -> bool:
	if file_path.is_empty():
		return false
	var norm := file_path.replace("\\", "/")
	if norm.get_base_dir().get_file().begins_with("Lwsmf-import-"):
		return true
	var temp_dir := OS.get_temp_dir().replace("\\", "/").rstrip("/")
	return not temp_dir.is_empty() and norm.begins_with(temp_dir + "/")


static func cleanup_temp_import_file(file_path: String) -> void:
	if file_path.is_empty():
		return
	var parent_dir := file_path.get_base_dir()
	if parent_dir.replace("\\", "/").get_file().begins_with("Lwsmf-import-"):
		_SaveTransferArchive.remove_dir_recursive(parent_dir)
	elif FileAccess.file_exists(file_path):
		DirAccess.remove_absolute(file_path)


func cleanup_ios_export_temp() -> void:
	var h := _host()
	if h == null or h._ios_export_temp_dir.is_empty():
		return
	_SaveTransferArchive.unregister_active_transfer_path(h._ios_export_temp_dir)
	_SaveTransferArchive.remove_dir_recursive(h._ios_export_temp_dir)
	h._ios_export_temp_dir = ""


func is_ios_picker_active() -> bool:
	var h := _host()
	return h != null and not h._ios_picker_mode.is_empty()


func reject_if_ios_picker_busy(target_panel: String = "") -> bool:
	var h := _host()
	if h == null:
		return false
	if h._ios_picker_mode == "abandoned":
		poll_ios_file_picker()
	if h._ios_picker_mode.is_empty():
		return false
	var msg := "请先完成或取消当前系统文件选择。"
	var use_mods: bool = target_panel == "mods" or (target_panel.is_empty() and h._mods_open and not h._transfer_open)
	if use_mods and h._mods_status_label != null:
		h._mods_status_label.text = msg
	elif h._transfer_status != null:
		h._transfer_status.text = msg
	return true


func get_android_importer() -> Object:
	var h := _host()
	if h != null and h._android_importer_override != null:
		return h._android_importer_override
	if Engine.has_singleton("LwsmfAndroidImporter"):
		return Engine.get_singleton("LwsmfAndroidImporter")
	return null


# Godot 4 JNISingleton reports false for Java @UsedByGodot methods and plugin signals in has_method/has_signal.
static func is_jni_singleton(obj: Object) -> bool:
	return obj != null and (obj.get_class() == "JNISingleton" or obj.is_class("JNISingleton"))


static func android_plugin_can_call(obj: Object, method_name: String) -> bool:
	return obj != null and (is_jni_singleton(obj) or obj.has_method(method_name))


static func android_plugin_can_connect(obj: Object, signal_name: String) -> bool:
	return obj != null and (is_jni_singleton(obj) or obj.has_signal(signal_name))


static func read_ios_picker_error(picker: Object, fallback: String = "") -> String:
	if picker != null:
		var raw_err: Variant = picker.get("LastError")
		if raw_err != null:
			var msg := str(raw_err).strip_edges()
			if not msg.is_empty():
				return msg
	return fallback if not fallback.is_empty() else "原生桥接不可用"


func ensure_ios_picker() -> Object:
	var h := _host()
	if h == null:
		return null
	if h._ios_picker != null:
		return h._ios_picker
	if not h._is_ios_platform() or _IosFilePickerBridge == null:
		h._ios_picker_last_error = ""
		return null
	var bridge: Object = _IosFilePickerBridge.new()
	if bridge == null:
		h._ios_picker_last_error = "无法初始化系统文件选择器桥接"
		return null
	if not bridge.has_method("IsAvailable") or not bool(bridge.call("IsAvailable")):
		h._ios_picker_last_error = read_ios_picker_error(bridge, "系统文件选择器符号不可用")
		return null
	h._ios_picker_last_error = ""
	h._ios_picker = bridge
	return h._ios_picker


func poll_ios_file_picker() -> void:
	var h := _host()
	if h == null or h._ios_picker_mode.is_empty():
		return
	if h._ios_picker == null or not h._ios_picker.has_method("PollResult"):
		return
	var res_var: Variant = h._ios_picker.call("PollResult")
	if not (res_var is Dictionary):
		return
	var res: Dictionary = res_var
	if res.is_empty():
		return
	var mode: String = h._ios_picker_mode
	h._ios_picker_mode = ""
	var status := int(res.get("status", 2))
	var path := str(res.get("path", ""))
	var raw_err := str(res.get("error", "")).strip_edges()
	if raw_err.is_empty() and status != 0 and status != 1:
		raw_err = read_ios_picker_error(h._ios_picker, "")
		if raw_err == "原生桥接不可用":
			raw_err = ""
	var safe_err := _CrashFlightRecorder.redact_text(raw_err) if not raw_err.is_empty() else ""
	if mode == "import":
		if status == 0 and not path.is_empty():
			if h._transfer_open:
				Callable(h, "_on_transfer_file_selected").call(path)
			elif is_ios_import_temp_path(path):
				cleanup_temp_import_file(path)
		elif status == 1:
			if h._transfer_status != null:
				h._transfer_status.text = "已取消选择导入文件。"
		else:
			if h._transfer_status != null:
				h._transfer_status.text = ("无法从“文件”应用读取所选存档（%s）。" % safe_err) \
					if not safe_err.is_empty() else "无法从“文件”应用读取所选存档。"
	elif mode == "import_mod":
		if status == 0 and not path.is_empty():
			if h._mods_open:
				Callable(h, "_on_mod_zip_file_selected").call(path)
			elif is_ios_import_temp_path(path):
				cleanup_temp_import_file(path)
		elif status == 1:
			if h._mods_status_label != null:
				h._mods_status_label.text = "已取消选择 Mod 文件。"
		else:
			if h._mods_status_label != null:
				h._mods_status_label.text = ("无法从“文件”应用读取所选 Mod（%s）。" % safe_err) \
					if not safe_err.is_empty() else "无法从“文件”应用读取所选 Mod。"
	elif mode == "export":
		cleanup_ios_export_temp()
		h._set_transfer_view("main")
		if status == 0:
			if h._transfer_status != null:
				h._transfer_status.text = "已通过系统“文件”应用导出存档。"
			h.show_toast("存档导出成功")
		elif status == 1:
			if h._transfer_status != null:
				h._transfer_status.text = "已取消导出存档。"
		else:
			if h._transfer_status != null:
				h._transfer_status.text = "系统“文件”应用导出失败。"
	elif mode == "export_diagnostics":
		if status == 0:
			h.show_toast("诊断日志已通过系统“文件”导出")
		elif status != 1:
			h.show_toast("诊断日志已复制到剪贴板")
	else:
		cleanup_ios_export_temp()
		if is_ios_import_temp_path(path):
			cleanup_temp_import_file(path)


## iOS has no save-file dialog, so materialize the export locally and hand it to the system picker.
func export_via_ios_picker(mode: String, default_name: String) -> bool:
	var h := _host()
	if h == null or reject_if_ios_picker_busy():
		return false
	var ios_picker := ensure_ios_picker()
	if ios_picker == null:
		if h._transfer_status != null:
			h._transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % read_ios_picker_error(null, h._ios_picker_last_error)
		return false
	cleanup_ios_export_temp()
	var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/ios_export_%d" % Time.get_ticks_usec())
	DirAccess.make_dir_recursive_absolute(temp_dir)
	var temp_path := temp_dir.path_join(default_name)
	var export_ok := bool(Callable(h, "_execute_single_export").call(h._export_slot, h._export_format_id, temp_path, false)) \
		if mode == "export_wizard_single" \
		else bool(Callable(h, "_execute_all_export").call(h._export_format_id, temp_path, false))
	if not export_ok or not FileAccess.file_exists(temp_path):
		_SaveTransferArchive.remove_dir_recursive(temp_dir)
		if h._transfer_status != null:
			h._transfer_status.text = "导出失败：未能生成待导出文件。"
		return false
	if bool(ios_picker.call("ExportFile", temp_path, default_name)):
		h._ios_picker_mode = "export"
		h._ios_export_temp_dir = temp_dir
		_SaveTransferArchive.register_active_transfer_path(temp_dir)
		if h._transfer_status != null:
			h._transfer_status.text = "请在“文件”应用中选择导出保存位置..."
		return true
	_SaveTransferArchive.remove_dir_recursive(temp_dir)
	if h._transfer_status != null:
		h._transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % read_ios_picker_error(ios_picker, "调用系统导出选择器失败")
	return false


func open_file_dialog(mode: String, filters: PackedStringArray, default_name: String = "") -> void:
	var h := _host()
	if h == null:
		return
	h._file_dialog_mode = mode
	var is_save := mode.begins_with("export_")
	if h._is_ios_platform():
		if is_save:
			export_via_ios_picker(mode, default_name)
			return
		if reject_if_ios_picker_busy():
			return
		var ios_picker := ensure_ios_picker()
		if ios_picker != null and bool(ios_picker.call("PickImportFile")):
			h._ios_picker_mode = "import"
			if h._transfer_status != null:
				h._transfer_status.text = "请在“文件”应用中选择要导入的存档..."
			return
		var imp_err := read_ios_picker_error(ios_picker, h._ios_picker_last_error)
		if h._transfer_status != null:
			h._transfer_status.text = "无法打开系统“文件”应用进行导入（%s）" % imp_err
		return
	if not is_save and h._is_android_platform():
		var android_importer := get_android_importer()
		if android_importer != null:
			if android_plugin_can_call(android_importer, "launch_smart_file_picker") and bool(android_importer.call("launch_smart_file_picker")):
				h._pending_picker_owner = "transfer"
				if h._transfer_status != null:
					h._transfer_status.text = "请在文件管理器中选择要导入的存档..."
				return
			if h._transfer_status != null:
				h._transfer_status.text = "当前设备未检测到可用的文件选择器，请使用上方「局域网扫码传档」，或在微信/QQ 中选择存档“用其他应用打开”直接导入。"
			return
	if DisplayServer.get_name() == "headless":
		return
	if DisplayServer.has_feature(DisplayServer.FEATURE_NATIVE_DIALOG_FILE):
		var native_mode := DisplayServer.FILE_DIALOG_MODE_SAVE_FILE if is_save else DisplayServer.FILE_DIALOG_MODE_OPEN_FILE
		var title := "导出存档" if is_save else ("选择 Mod 压缩包 (.zip)" if mode == "import_mod_zip" else "选择存档文件")
		var start_dir := OS.get_system_dir(OS.SYSTEM_DIR_DOWNLOADS) if not OS.has_feature("mobile") else ""
		var err := DisplayServer.file_dialog_show(
			title, start_dir, default_name if is_save else "", false, native_mode, filters,
			Callable(h, "_on_native_file_dialog_result")
		)
		if err == OK:
			return
	var is_android := OS.has_feature("android")
	if h._file_dialog == null:
		h._file_dialog = FileDialog.new()
		h._file_dialog.access = FileDialog.ACCESS_USERDATA if is_android else FileDialog.ACCESS_FILESYSTEM
		h._file_dialog.use_native_dialog = true
		h._file_dialog.theme = h.theme
		if is_android:
			h._file_dialog.current_dir = "user://"
		else:
			var user_dir := OS.get_user_data_dir()
			if not user_dir.is_empty() and DirAccess.dir_exists_absolute(user_dir):
				h._file_dialog.current_dir = user_dir
		h._file_dialog.file_selected.connect(Callable(h, "_on_file_dialog_file_selected"))
		h.add_child(h._file_dialog)
	if is_android and h._transfer_status != null:
		h._transfer_status.text = "Android 回退目录为应用私有目录，或请优先通过「局域网扫码传档」或系统分享导入。"
	h._file_dialog.filters = filters
	if is_save:
		h._file_dialog.file_mode = FileDialog.FILE_MODE_SAVE_FILE
		h._file_dialog.current_file = default_name
	else:
		h._file_dialog.file_mode = FileDialog.FILE_MODE_OPEN_FILE
		h._file_dialog.current_file = ""
	h._file_dialog.popup_centered_ratio(0.75)


func has_android_export_plugin() -> bool:
	var android_importer := get_android_importer()
	return android_plugin_can_call(android_importer, "export_via_sharesheet") \
		and android_plugin_can_call(android_importer, "export_to_local_storage")


func refresh_android_export_options() -> void:
	var h := _host()
	if h == null:
		return
	var has_plugin := has_android_export_plugin()
	if h._transfer_android_export_label != null:
		h._transfer_android_export_label.text = "已选择格式：%s\n文件：%s" % [
			h._format_display_name(h._export_format_id),
			h._pending_android_export_name,
		]
	if h._transfer_android_share_btn != null:
		h._transfer_android_share_btn.visible = has_plugin
	if h._transfer_android_fallback_hint != null:
		h._transfer_android_fallback_hint.visible = not has_plugin
	if h._transfer_status != null:
		h._transfer_status.text = "请选择「系统分享」或「保存到手机目录」完成导出。" \
			if has_plugin \
			else "当前未启用完整导出插件，「系统分享」已隐藏，请点击「保存到手机目录」。"


func cleanup_android_export_temp() -> void:
	var h := _host()
	if h == null or h._android_export_temp_dir.is_empty():
		return
	_SaveTransferArchive.unregister_active_transfer_path(h._android_export_temp_dir)
	_SaveTransferArchive.remove_dir_recursive(h._android_export_temp_dir)
	h._android_export_temp_dir = ""


func retire_active_android_export(token: int) -> void:
	var h := _host()
	if h == null:
		return
	if not h._android_export_temp_dir.is_empty():
		var dir_path: String = h._android_export_temp_dir
		h._android_retired_export_dirs.append(dir_path)
		h._android_retired_export_tokens.append({"token": token, "dir": dir_path})
		h._android_export_temp_dir = ""
	set_android_export_state(false, "save", 0)


func cleanup_retired_android_export_dirs() -> void:
	var h := _host()
	if h == null:
		return
	h._android_retired_export_tokens.clear()
	while not h._android_retired_export_dirs.is_empty():
		var dir_path: String = h._android_retired_export_dirs.pop_front()
		if not dir_path.is_empty():
			_SaveTransferArchive.unregister_active_transfer_path(dir_path)
			_SaveTransferArchive.remove_dir_recursive(dir_path)


func pop_retired_android_export_dir(expected_token: int = -1) -> String:
	var h := _host()
	if h == null:
		return ""
	if expected_token >= 0:
		for i in range(h._android_retired_export_tokens.size()):
			var entry: Dictionary = h._android_retired_export_tokens[i]
			if int(entry.get("token", -1)) == expected_token:
				var match_dir := str(entry.get("dir", ""))
				h._android_retired_export_tokens.remove_at(i)
				var dir_idx: int = h._android_retired_export_dirs.find(match_dir)
				if dir_idx >= 0:
					h._android_retired_export_dirs.remove_at(dir_idx)
				return match_dir
		return ""
	if not h._android_retired_export_tokens.is_empty():
		var oldest: Dictionary = h._android_retired_export_tokens.pop_front()
		var old_dir := str(oldest.get("dir", ""))
		var old_idx: int = h._android_retired_export_dirs.find(old_dir)
		if old_idx >= 0:
			h._android_retired_export_dirs.remove_at(old_idx)
		return old_dir
	if not h._android_retired_export_dirs.is_empty():
		return h._android_retired_export_dirs.pop_front()
	return ""


func reject_if_android_export_busy() -> bool:
	var h := _host()
	if h == null:
		return false
	if not bool(android_export_state_snapshot().get("in_flight", false)):
		return false
	if h._transfer_status != null:
		h._transfer_status.text = "正在导出存档，请等待当前导出完成..."
	return true


func android_plugin_supports_tokenized_export(importer: Object, method_name: String) -> bool:
	return android_plugin_can_call(importer, method_name) \
		and android_plugin_can_connect(importer, "save_exported_with_token") \
		and android_plugin_can_connect(importer, "save_export_failed_with_token")


func connect_android_export_signals(importer: Object) -> void:
	var h := _host()
	if h == null or importer == null or not is_instance_valid(importer):
		return
	if android_plugin_can_connect(importer, "save_exported_with_token"):
		var cb_tok_ok := Callable(h, "_on_android_save_exported_with_token")
		if not importer.is_connected("save_exported_with_token", cb_tok_ok):
			importer.connect("save_exported_with_token", cb_tok_ok)
	if android_plugin_can_connect(importer, "save_export_failed_with_token"):
		var cb_tok_fail := Callable(h, "_on_android_save_export_failed_with_token")
		if not importer.is_connected("save_export_failed_with_token", cb_tok_fail):
			importer.connect("save_export_failed_with_token", cb_tok_fail)
	if android_plugin_can_connect(importer, "save_exported"):
		var cb_ok := Callable(h, "_on_android_save_exported")
		if not importer.is_connected("save_exported", cb_ok):
			importer.connect("save_exported", cb_ok)
	if android_plugin_can_connect(importer, "save_export_failed"):
		var cb_fail := Callable(h, "_on_android_save_export_failed")
		if not importer.is_connected("save_export_failed", cb_fail):
			importer.connect("save_export_failed", cb_fail)
	if android_plugin_can_connect(importer, "import_failed"):
		var cb_imp_fail := Callable(h, "_on_android_import_failed")
		if not importer.is_connected("import_failed", cb_imp_fail):
			importer.connect("import_failed", cb_imp_fail)


func on_android_import_failed(reason: String) -> void:
	var h := _host()
	if h == null:
		return
	var safe_reason := _CrashFlightRecorder.redact_text(reason.strip_edges())
	if safe_reason.is_empty():
		safe_reason = "所选文件未通过安全校验"
	var owner: String = h._pending_picker_owner
	h._pending_picker_owner = ""
	if owner == "mods" or h._mods_open:
		h._mods_picker_active = false
		if h._mods_status_label != null:
			h._mods_status_label.text = "导入 Mod 失败：%s" % safe_reason
		h.show_toast("导入 Mod 失败")
	elif h._transfer_status != null:
		h._transfer_status.text = "导入文件失败：%s" % safe_reason
		h.show_toast("导入失败")


func disconnect_android_export_signals() -> void:
	var h := _host()
	if h == null:
		return
	var importers: Array = []
	if h._android_importer_override != null and is_instance_valid(h._android_importer_override):
		importers.append(h._android_importer_override)
	if Engine.has_singleton("LwsmfAndroidImporter"):
		var singleton := Engine.get_singleton("LwsmfAndroidImporter")
		if singleton != null and is_instance_valid(singleton):
			importers.append(singleton)
	for importer in importers:
		if android_plugin_can_connect(importer, "save_exported_with_token"):
			var cb_tok_ok := Callable(h, "_on_android_save_exported_with_token")
			if importer.is_connected("save_exported_with_token", cb_tok_ok):
				importer.disconnect("save_exported_with_token", cb_tok_ok)
		if android_plugin_can_connect(importer, "save_export_failed_with_token"):
			var cb_tok_fail := Callable(h, "_on_android_save_export_failed_with_token")
			if importer.is_connected("save_export_failed_with_token", cb_tok_fail):
				importer.disconnect("save_export_failed_with_token", cb_tok_fail)
		if android_plugin_can_connect(importer, "save_exported"):
			var cb_ok := Callable(h, "_on_android_save_exported")
			if importer.is_connected("save_exported", cb_ok):
				importer.disconnect("save_exported", cb_ok)
		if android_plugin_can_connect(importer, "save_export_failed"):
			var cb_fail := Callable(h, "_on_android_save_export_failed")
			if importer.is_connected("save_export_failed", cb_fail):
				importer.disconnect("save_export_failed", cb_fail)
		if android_plugin_can_connect(importer, "import_failed"):
			var cb_imp_fail := Callable(h, "_on_android_import_failed")
			if importer.is_connected("import_failed", cb_imp_fail):
				importer.disconnect("import_failed", cb_imp_fail)


func next_android_export_token() -> int:
	var h := _host()
	if h == null:
		return 0
	h._android_export_state_mutex.lock()
	h._android_export_seq += 1
	var token: int = h._android_export_seq
	h._android_export_state_mutex.unlock()
	return token


func set_android_export_state(in_flight: bool, kind: String = "", token: int = -1) -> void:
	var h := _host()
	if h == null:
		return
	h._android_export_state_mutex.lock()
	h._android_export_in_flight = in_flight
	if token >= 0:
		h._android_export_token = token
	elif not in_flight:
		h._android_export_token = 0
	if not kind.is_empty():
		h._android_export_kind = kind
	elif not in_flight:
		h._android_export_kind = "save"
	h._android_export_state_mutex.unlock()


func android_export_state_snapshot() -> Dictionary:
	var h := _host()
	if h == null:
		return {"in_flight": false, "kind": "save", "token": 0}
	h._android_export_state_mutex.lock()
	var snapshot := {
		"in_flight": h._android_export_in_flight,
		"kind": h._android_export_kind,
		"token": h._android_export_token,
	}
	h._android_export_state_mutex.unlock()
	return snapshot


func prepare_android_export_temp_file(format_id: String, default_name: String, export_token: int = -1) -> String:
	var h := _host()
	if h == null:
		return ""
	cleanup_android_export_temp()
	var seq := export_token if export_token > 0 else next_android_export_token()
	var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/android_export_%d_%d" % [Time.get_ticks_usec(), seq])
	DirAccess.make_dir_recursive_absolute(temp_dir)
	var temp_path := temp_dir.path_join(default_name)
	var export_ok := bool(Callable(h, "_execute_single_export").call(h._export_slot, format_id, temp_path, false)) \
		if h._export_scope == "single" \
		else bool(Callable(h, "_execute_all_export").call(format_id, temp_path, false))
	if not export_ok or not FileAccess.file_exists(temp_path):
		_SaveTransferArchive.remove_dir_recursive(temp_dir)
		if export_ok and h._transfer_status != null:
			h._transfer_status.text = "导出失败：未能生成待导出文件。"
		return ""
	h._android_export_temp_dir = temp_dir
	_SaveTransferArchive.register_active_transfer_path(temp_dir)
	return temp_path


func execute_android_sharesheet_export() -> void:
	var h := _host()
	if h == null or reject_if_android_export_busy():
		return
	var android_importer := get_android_importer()
	var use_tokenized := android_plugin_supports_tokenized_export(android_importer, "export_via_sharesheet_with_token")
	if not use_tokenized and not android_plugin_can_call(android_importer, "export_via_sharesheet"):
		if h._transfer_status != null:
			h._transfer_status.text = "当前未启用完整导出插件，请改用「保存到手机目录」或「局域网扫码传档」。"
		return
	connect_android_export_signals(android_importer)
	var default_name: String = h._pending_android_export_name
	var token := next_android_export_token()
	var temp_path := prepare_android_export_temp_file(h._export_format_id, default_name, token)
	if temp_path.is_empty():
		return
	set_android_export_state(true, "save", token)
	var dispatched := bool(android_importer.call("export_via_sharesheet_with_token", temp_path, default_name, "分享存档：%s" % default_name, token)) \
		if use_tokenized \
		else bool(android_importer.call("export_via_sharesheet", temp_path, default_name, "分享存档：%s" % default_name))
	if dispatched:
		if h._transfer_status != null:
			h._transfer_status.text = "正在调起系统分享面板..."
	else:
		set_android_export_state(false, "save", 0)
		cleanup_android_export_temp()
		if h._transfer_status != null:
			h._transfer_status.text = "无法打开系统分享面板，请尝试「保存到手机目录」或「局域网扫码传档」。"


func has_native_file_dialog() -> bool:
	var h := _host()
	if h == null:
		return false
	if h._native_file_dialog_override >= 0:
		return h._native_file_dialog_override == 1
	if h._android_feature_override >= 0 and not OS.has_feature("android"):
		return false
	return DisplayServer.get_name() != "headless" and DisplayServer.has_feature(DisplayServer.FEATURE_NATIVE_DIALOG_FILE)


func execute_android_local_export() -> void:
	var h := _host()
	if h == null or reject_if_android_export_busy():
		return
	var default_name: String = h._pending_android_export_name
	var android_importer := get_android_importer()
	var use_tokenized := android_plugin_supports_tokenized_export(android_importer, "export_to_local_storage_with_token")
	if use_tokenized or android_plugin_can_call(android_importer, "export_to_local_storage"):
		connect_android_export_signals(android_importer)
		var token := next_android_export_token()
		var temp_path := prepare_android_export_temp_file(h._export_format_id, default_name, token)
		if temp_path.is_empty():
			return
		set_android_export_state(true, "save", token)
		var dispatched := bool(android_importer.call("export_to_local_storage_with_token", temp_path, default_name, token)) \
			if use_tokenized \
			else bool(android_importer.call("export_to_local_storage", temp_path, default_name))
		if dispatched:
			if h._transfer_status != null:
				h._transfer_status.text = "请在系统文件管理器中选择保存目录..."
		else:
			set_android_export_state(false, "save", 0)
			cleanup_android_export_temp()
			if h._transfer_status != null:
				h._transfer_status.text = "无法调起系统目录保存，请尝试「局域网扫码传档」。"
		return
	if has_native_file_dialog():
		h._file_dialog_mode = "export_wizard_single" if h._export_scope == "single" else "export_wizard_all"
		var err := DisplayServer.file_dialog_show(
			"保存到手机目录", "", default_name, false, DisplayServer.FILE_DIALOG_MODE_SAVE_FILE, h._pending_android_export_filters,
			Callable(h, "_on_native_file_dialog_result")
		)
		if err == OK:
			if h._transfer_status != null:
				h._transfer_status.text = "请在系统文件选择器中选择保存位置..."
			return
	var exports_dir := ProjectSettings.globalize_path("user://exports")
	DirAccess.make_dir_recursive_absolute(exports_dir)
	var dest := exports_dir.path_join(default_name)
	if h._export_scope == "single":
		Callable(h, "_execute_single_export").call(h._export_slot, h._export_format_id, dest)
	else:
		Callable(h, "_execute_all_export").call(h._export_format_id, dest)


func share_exported_file(source_path: String, display_name: String, chooser_title: String = "导出诊断日志", export_kind: String = "diagnostics") -> bool:
	var h := _host()
	if h == null:
		return false
	h._share_export_mutex.lock()
	var ok := share_exported_file_locked(source_path, display_name, chooser_title, export_kind)
	h._share_export_mutex.unlock()
	return ok


func share_exported_file_locked(source_path: String, display_name: String, chooser_title: String, export_kind: String) -> bool:
	var h := _host()
	if h == null or source_path.is_empty() or not FileAccess.file_exists(source_path):
		return false
	if DisplayServer.get_name() == "headless" and h._android_importer_override == null and h._ios_picker == null:
		return false
	if h._is_android_platform():
		if reject_if_android_export_busy():
			return false
		var android_importer := get_android_importer()
		var use_tokenized := android_plugin_supports_tokenized_export(android_importer, "export_via_sharesheet_with_token")
		if not use_tokenized and not android_plugin_can_call(android_importer, "export_via_sharesheet"):
			return false
		connect_android_export_signals(android_importer)
		var token := next_android_export_token()
		set_android_export_state(true, export_kind, token)
		var dispatched := bool(android_importer.call("export_via_sharesheet_with_token", source_path, display_name, chooser_title, token)) \
			if use_tokenized \
			else bool(android_importer.call("export_via_sharesheet", source_path, display_name, chooser_title))
		if dispatched:
			return true
		set_android_export_state(false, "save", 0)
		return false
	if h._is_ios_platform():
		if reject_if_ios_picker_busy():
			return false
		var picker := ensure_ios_picker()
		if picker == null or not picker.has_method("ExportFile"):
			return false
		if bool(picker.call("ExportFile", source_path, display_name)):
			h._ios_picker_mode = "export_" + export_kind
			return true
	return false


func handle_android_export_callback(succeeded: bool, message: String, callback_token: int) -> void:
	var h := _host()
	if h == null:
		return
	var snapshot := android_export_state_snapshot()
	var active_in_flight := bool(snapshot.get("in_flight", false))
	var active_token := int(snapshot.get("token", 0))
	if callback_token > 0 and callback_token != active_token:
		var stale_dir := pop_retired_android_export_dir(callback_token)
		if not stale_dir.is_empty():
			_SaveTransferArchive.unregister_active_transfer_path(stale_dir)
			_SaveTransferArchive.remove_dir_recursive(stale_dir)
		return
	if callback_token < 0 and (not h._android_retired_export_tokens.is_empty() or not h._android_retired_export_dirs.is_empty()):
		if active_in_flight and not h._android_export_temp_dir.is_empty():
			var retired_dir := pop_retired_android_export_dir(-1)
			if not retired_dir.is_empty():
				_SaveTransferArchive.unregister_active_transfer_path(retired_dir)
				_SaveTransferArchive.remove_dir_recursive(retired_dir)
			return
	var kind := str(snapshot.get("kind", "save"))
	set_android_export_state(false, "save", 0)
	cleanup_android_export_temp()
	cleanup_retired_android_export_dirs()
	if kind == "diagnostics":
		h.show_toast("诊断日志已调起系统分享" if succeeded else "诊断日志已复制到剪贴板")
		return
	if not h._transfer_open:
		return
	if succeeded:
		h._set_transfer_view("main")
		if h._transfer_status != null:
			var clean_detail := message.strip_edges()
			h._transfer_status.text = "导出成功：%s" % clean_detail if not clean_detail.is_empty() else "存档导出成功。"
		h.show_toast("存档导出成功")
	elif h._transfer_status != null:
		var clean_reason := message.strip_edges()
		h._transfer_status.text = "导出未完成：%s" % clean_reason if not clean_reason.is_empty() else "导出失败，请重试或使用「局域网扫码传档」。"
