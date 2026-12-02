package com.lwsmf.remake.importer

import android.app.Activity
import android.content.Intent
import org.godotengine.godot.Godot
import org.godotengine.godot.plugin.GodotPlugin
import org.godotengine.godot.plugin.SignalInfo
import org.godotengine.godot.plugin.UsedByGodot
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

class LwsmfAndroidImporter(godot: Godot) : GodotPlugin(godot) {
    companion object {
        private const val PLUGIN_NAME = "LwsmfAndroidImporter"
        private const val REQUEST_CODE_PICK_FILE = 41072
        private const val ORPHAN_MAX_AGE_HOURS = 24
        private val IMPORT_BATCH_READY_SIGNAL = SignalInfo("import_batch_ready", String::class.java)
    }

    private val ioExecutor = Executors.newSingleThreadExecutor()
    private val orphanSweepScheduled = AtomicBoolean(false)

    override fun getPluginName(): String = PLUGIN_NAME

    override fun getPluginSignals(): Set<SignalInfo> = setOf(IMPORT_BATCH_READY_SIGNAL)

    @UsedByGodot
    fun launch_smart_file_picker(): Boolean {
        val currentActivity = activity ?: return false
        return AntiSafImportDispatcher.dispatchSmartPicker(currentActivity, REQUEST_CODE_PICK_FILE)
    }

    @UsedByGodot
    fun poll_pending_batches(): String {
        val ctx = activity?.applicationContext ?: context ?: return "[]"
        if (orphanSweepScheduled.compareAndSet(false, true)) {
            ioExecutor.execute {
                runCatching {
                    UriStagingImporter.cleanupOrphanStagingDirs(ctx, ORPHAN_MAX_AGE_HOURS)
                }
            }
        }
        return UriStagingImporter.pollPendingBatchesJson(ctx)
    }

    @UsedByGodot
    fun ack_batch(batchId: String): Boolean {
        val ctx = activity?.applicationContext ?: context ?: return false
        return UriStagingImporter.ackBatch(ctx, batchId)
    }

    override fun onMainActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode != REQUEST_CODE_PICK_FILE) {
            super.onMainActivityResult(requestCode, resultCode, data)
            return
        }
        if (resultCode != Activity.RESULT_OK || data == null) {
            return
        }
        val ctx = activity?.applicationContext ?: context ?: return
        ioExecutor.execute {
            val batch = runCatching {
                UriStagingImporter.importFromIntent(ctx, data, "android_oem_picker")
            }.getOrNull()
            if (batch != null) {
                emitSignal(IMPORT_BATCH_READY_SIGNAL, batch.batchId)
            }
        }
    }

    override fun onMainDestroy() {
        ioExecutor.shutdownNow()
        super.onMainDestroy()
    }
}
