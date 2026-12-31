@tool
extends EditorPlugin

const PLUGIN_NAME := "LwsmfAndroidImporter"
const AAR_RELEASE_PATH := "res://addons/lwsmf_android_importer/bin/release/lwsmf_android_importer-release.aar"
const CORE_KTX_DEPENDENCY := "androidx.core:core-ktx:1.15.0"

var _export_plugin: _LwsmfAndroidExportPlugin = null


func _enter_tree() -> void:
	_export_plugin = _LwsmfAndroidExportPlugin.new()
	add_export_plugin(_export_plugin)


func _exit_tree() -> void:
	if _export_plugin != null:
		remove_export_plugin(_export_plugin)
		_export_plugin = null


class _LwsmfAndroidExportPlugin extends EditorExportPlugin:
	func _get_name() -> String:
		return PLUGIN_NAME

	func _supports_platform(platform: EditorExportPlatform) -> bool:
		return platform is EditorExportPlatformAndroid

	func _get_android_libraries(platform: EditorExportPlatform, debug: bool) -> PackedStringArray:
		if not (platform is EditorExportPlatformAndroid):
			return PackedStringArray()
		if debug:
			push_warning("LwsmfAndroidImporter: debug export is unsupported; use a Release export.")
		if FileAccess.file_exists(AAR_RELEASE_PATH):
			return PackedStringArray([AAR_RELEASE_PATH])
		push_warning("LwsmfAndroidImporter: prebuilt AAR not found at %s; run python tools/release/android_packager.py --build-android-plugin to compile it." % AAR_RELEASE_PATH)
		return PackedStringArray()

	func _get_android_dependencies(platform: EditorExportPlatform, _debug: bool) -> PackedStringArray:
		if not (platform is EditorExportPlatformAndroid):
			return PackedStringArray()
		return PackedStringArray([CORE_KTX_DEPENDENCY])
