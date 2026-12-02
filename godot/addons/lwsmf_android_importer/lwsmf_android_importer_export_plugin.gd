@tool
extends EditorPlugin

const PLUGIN_NAME := "LwsmfAndroidImporter"
const AAR_DEBUG_PATH := "res://addons/lwsmf_android_importer/bin/debug/lwsmf_android_importer-debug.aar"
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
		var primary := AAR_DEBUG_PATH if debug else AAR_RELEASE_PATH
		if FileAccess.file_exists(primary):
			return PackedStringArray([primary])
		var fallback := AAR_RELEASE_PATH if debug else AAR_DEBUG_PATH
		if FileAccess.file_exists(fallback):
			push_warning("LwsmfAndroidImporter: %s not found, falling back to %s" % [primary, fallback])
			return PackedStringArray([fallback])
		push_warning("LwsmfAndroidImporter: prebuilt AAR not found at %s; run tools/package_android.sh --gradle-build to compile it." % primary)
		return PackedStringArray()

	func _get_android_dependencies(platform: EditorExportPlatform, _debug: bool) -> PackedStringArray:
		if not (platform is EditorExportPlatformAndroid):
			return PackedStringArray()
		return PackedStringArray([CORE_KTX_DEPENDENCY])
