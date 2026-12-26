package com.lwsmf.remake.importer

import android.app.Activity
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.util.Log
import android.view.Gravity
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ProgressBar
import android.widget.Toast
import java.lang.ref.WeakReference
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.atomic.AtomicBoolean

class ShareTrampolineActivity : Activity() {
    companion object {
        private const val TAG = "LwsmfShareTrampoline"
        internal const val KEY_STARTED = "lwsmf_import_started"
    }

    private val worker = Executors.newSingleThreadExecutor()
    private val started = AtomicBoolean(false)
    @Volatile
    private var isActivityVisible: Boolean = false

    override fun onStart() {
        super.onStart()
        isActivityVisible = true
    }

    override fun onStop() {
        isActivityVisible = false
        super.onStop()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putBoolean(KEY_STARTED, started.get())
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        if (savedInstanceState?.getBoolean(KEY_STARTED, false) == true) {
            started.set(true)
        }

        val currentIntent = intent
        if (currentIntent == null ||
            (currentIntent.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY) != 0
        ) {
            finish()
            return
        }

        val action = currentIntent.action
        if (action != Intent.ACTION_VIEW &&
            action != Intent.ACTION_SEND &&
            action != Intent.ACTION_SEND_MULTIPLE
        ) {
            finish()
            return
        }

        val container = FrameLayout(this).apply {
            layoutParams = ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT,
            )
        }
        val spinner = ProgressBar(this).apply {
            isIndeterminate = true
            layoutParams = FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT,
                ViewGroup.LayoutParams.WRAP_CONTENT,
                Gravity.CENTER,
            )
        }
        container.addView(spinner)
        setContentView(container)

        if (started.compareAndSet(false, true)) {
            val appCtx = applicationContext
            val activityRef = WeakReference(this)
            try {
                worker.execute {
                    val outcome = runCatching {
                        UriStagingImporter.importFromIntentDetailed(appCtx, currentIntent, "android_share_trampoline")
                    }.getOrElse { ex ->
                        val detail = ex.message?.takeIf { it.isNotBlank() } ?: ex.javaClass.simpleName
                        UriStagingImporter.ImportOutcome(null, "导入文件时发生异常：$detail")
                    }
                    val failureMessage = if (outcome.batch == null) {
                        AndroidDiagnosticRedactor.redactPaths(
                            outcome.errorMessage.ifBlank { "所选文件未通过安全校验" },
                        )
                    } else {
                        null
                    }
                    if (failureMessage != null) {
                        runCatching { Log.w(TAG, "Share staging failed: $failureMessage") }
                    }
                    val host = activityRef.get() ?: return@execute
                    host.runOnUiThread {
                        if (!host.isFinishing && !host.isDestroyed) {
                            // Avoid Android 15/16 BAL violations or stealing focus if user backgrounded mid-copy.
                            if (host.isActivityVisible) {
                                if (failureMessage != null) {
                                    runCatching {
                                        Toast.makeText(host, failureMessage, Toast.LENGTH_LONG).show()
                                    }
                                }
                                host.launchMainGameActivity()
                            }
                            host.finish()
                        }
                    }
                }
            } catch (e: RejectedExecutionException) {
                runCatching { Log.w(TAG, "Share staging worker rejected task", e) }
                finish()
            }
        } else {
            finish()
        }
    }

    override fun onDestroy() {
        worker.shutdown()
        super.onDestroy()
    }

    private fun launchMainGameActivity() {
        // Explicit ACTION_MAIN + CATEGORY_LAUNCHER scoped to packageName satisfies Android 15+ Safer Intents.
        val launchIntent = Intent(Intent.ACTION_MAIN).apply {
            addCategory(Intent.CATEGORY_LAUNCHER)
            setPackage(packageName)
            addFlags(
                Intent.FLAG_ACTIVITY_NEW_TASK or
                    Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED or
                    Intent.FLAG_ACTIVITY_CLEAR_TOP or
                    Intent.FLAG_ACTIVITY_SINGLE_TOP
            )
        }
        val resolved = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            packageManager.resolveActivity(launchIntent, PackageManager.ResolveInfoFlags.of(0L))
        } else {
            @Suppress("DEPRECATION")
            packageManager.resolveActivity(launchIntent, 0)
        }
        val activityInfo = resolved?.activityInfo
        if (activityInfo != null && activityInfo.packageName == packageName) {
            launchIntent.component = ComponentName(activityInfo.packageName, activityInfo.name)
            runCatching { startActivity(launchIntent) }
            return
        }
        val fallback = packageManager.getLaunchIntentForPackage(packageName)
        if (fallback != null) {
            fallback.addFlags(
                Intent.FLAG_ACTIVITY_NEW_TASK or
                    Intent.FLAG_ACTIVITY_CLEAR_TOP or
                    Intent.FLAG_ACTIVITY_SINGLE_TOP
            )
            runCatching { startActivity(fallback) }
        }
    }
}
