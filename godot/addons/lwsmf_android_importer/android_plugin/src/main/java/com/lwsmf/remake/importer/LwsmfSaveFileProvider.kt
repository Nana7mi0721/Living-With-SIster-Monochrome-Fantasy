package com.lwsmf.remake.importer

import androidx.core.content.FileProvider

/** Dedicated FileProvider subclass to isolate export URIs from Godot's built-in FileProvider. */
class LwsmfSaveFileProvider : FileProvider()
