extends RefCounted
## Strong references keep the scripts available across scene reloads. Each feature
## resolves its script on first use, before dispatching any work to background threads.

static var setup_wizard: GDScript:
	get:
		if setup_wizard == null:
			setup_wizard = load("res://presentation_gd/SetupWizard.gd")
		return setup_wizard

static var mobile_data_bootstrap: GDScript:
	get:
		if mobile_data_bootstrap == null:
			mobile_data_bootstrap = load("res://presentation_gd/MobileDataBootstrap.gd")
		return mobile_data_bootstrap

static var play_overlays: GDScript:
	get:
		if play_overlays == null:
			play_overlays = load("res://presentation_gd/PlayOverlays.gd")
		return play_overlays

static var crash_flight_recorder: GDScript:
	get:
		if crash_flight_recorder == null:
			crash_flight_recorder = load("res://presentation_gd/CrashFlightRecorder.gd")
		return crash_flight_recorder

static var gamepad_cursor_overlay: GDScript:
	get:
		if gamepad_cursor_overlay == null:
			gamepad_cursor_overlay = load("res://presentation_gd/GamepadCursorOverlay.gd")
		return gamepad_cursor_overlay

static var game_safe_boot_and_mod_helper: GDScript:
	get:
		if game_safe_boot_and_mod_helper == null:
			game_safe_boot_and_mod_helper = load("res://presentation_gd/GameSafeBootAndModHelper.gd")
		return game_safe_boot_and_mod_helper

static var game_save_ui_hit_helper: GDScript:
	get:
		if game_save_ui_hit_helper == null:
			game_save_ui_hit_helper = load("res://presentation_gd/GameSaveUiHitHelper.gd")
		return game_save_ui_hit_helper

static var game_diagnostics_helper: GDScript:
	get:
		if game_diagnostics_helper == null:
			game_diagnostics_helper = load("res://presentation_gd/GameDiagnosticsHelper.gd")
		return game_diagnostics_helper

static var game_import_and_save_flow_helper: GDScript:
	get:
		if game_import_and_save_flow_helper == null:
			game_import_and_save_flow_helper = load("res://presentation_gd/GameImportAndSaveFlowHelper.gd")
		return game_import_and_save_flow_helper

static var window_icons: Script:
	get:
		if window_icons == null:
			window_icons = load("res://presentation/WindowIcons.cs")
		return window_icons

static var windows_frame_pacing: Script:
	get:
		if windows_frame_pacing == null:
			windows_frame_pacing = load("res://presentation/WindowsFramePacing.cs")
		return windows_frame_pacing

static var import_staging_queue: Script:
	get:
		if import_staging_queue == null:
			import_staging_queue = load("res://presentation/ImportStagingQueue.cs")
		return import_staging_queue

static var ios_file_picker_bridge: Script:
	get:
		if ios_file_picker_bridge == null:
			ios_file_picker_bridge = load("res://presentation/IosFilePickerBridge.cs")
		return ios_file_picker_bridge

static var mod_vfs_bridge: Script:
	get:
		if mod_vfs_bridge == null:
			mod_vfs_bridge = load("res://presentation/ModVfsBridge.cs")
		return mod_vfs_bridge

static var save_transfer_archive: GDScript:
	get:
		if save_transfer_archive == null:
			save_transfer_archive = load("res://presentation_gd/SaveTransferArchive.gd")
		return save_transfer_archive

static var lan_transfer_panel_helper: GDScript:
	get:
		if lan_transfer_panel_helper == null:
			lan_transfer_panel_helper = load("res://presentation_gd/LanTransferPanelHelper.gd")
		return lan_transfer_panel_helper

static var native_file_picker_helper: GDScript:
	get:
		if native_file_picker_helper == null:
			native_file_picker_helper = load("res://presentation_gd/NativeFilePickerHelper.gd")
		return native_file_picker_helper

static var lan_save_upload_server: Script:
	get:
		if lan_save_upload_server == null:
			lan_save_upload_server = load("res://presentation/LanSaveUploadServer.cs")
		return lan_save_upload_server

static var lan_peer_discovery: Script:
	get:
		if lan_peer_discovery == null:
			lan_peer_discovery = load("res://presentation/LanPeerDiscovery.cs")
		return lan_peer_discovery

static var lan_peer_client: Script:
	get:
		if lan_peer_client == null:
			lan_peer_client = load("res://presentation/LanPeerClient.cs")
		return lan_peer_client

static var qr_code_generator: GDScript:
	get:
		if qr_code_generator == null:
			qr_code_generator = load("res://presentation_gd/QrCodeGenerator.gd")
		return qr_code_generator
