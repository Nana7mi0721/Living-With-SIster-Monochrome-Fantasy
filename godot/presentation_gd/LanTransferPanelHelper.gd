class_name LanTransferPanelHelper
extends RefCounted
## LAN QR upload server polling, peer discovery, and peer transfer UI.

const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const _NativeFilePickerHelper := preload("res://presentation_gd/NativeFilePickerHelper.gd")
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
	if h._lan_last_peers.size() > 1:
		if h._transfer_status != null:
			h._transfer_status.text = "发现多台在线设备，请直接点击下方目标设备按钮发起连接。"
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
	if h._reject_if_ios_picker_busy():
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
	var android_importer: Object = h._get_android_importer()
	if _NativeFilePickerHelper.android_plugin_can_call(android_importer, "start_lan_ip_monitor"):
		android_importer.call("start_lan_ip_monitor")
		h._lan_android_monitoring = true


func stop_android_lan_monitor() -> void:
	var h := _host()
	if h == null or not h._lan_android_monitoring:
		return
	h._lan_android_monitoring = false
	var android_importer: Object = h._get_android_importer()
	if _NativeFilePickerHelper.android_plugin_can_call(android_importer, "stop_lan_ip_monitor"):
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
		var android_importer: Object = h._get_android_importer()
		if _NativeFilePickerHelper.android_plugin_can_call(android_importer, "get_lan_ipv4_list"):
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
