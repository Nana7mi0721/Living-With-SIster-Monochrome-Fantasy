# Keep Godot plugin entrypoints and trampoline activity unstripped by R8/ProGuard.
-keep class com.lwsmf.remake.importer.LwsmfAndroidImporter { *; }
-keep class com.lwsmf.remake.importer.ShareTrampolineActivity { *; }
-keepclassmembers class com.lwsmf.remake.importer.** {
    @org.godotengine.godot.plugin.UsedByGodot *;
}
