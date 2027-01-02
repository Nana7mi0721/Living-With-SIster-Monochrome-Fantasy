package com.lwsmf.remake

import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.ParcelFileDescriptor
import android.view.Surface
import android.view.SurfaceHolder
import android.view.View
import android.widget.Toast
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts.CreateDocument
import androidx.activity.result.contract.ActivityResultContracts.OpenDocument
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.google.androidgamesdk.GameActivity
import java.util.concurrent.Executors

class LwsmfGameActivity : GameActivity() {
    private external fun nativeSetInsets(left: Int, top: Int, right: Int, bottom: Int)
    private external fun nativeSetLanIpv4Hint(address: String)
    private external fun nativeOnAudioFocus(gain: Float, rampMs: Int)
    private external fun nativeOnBackPressed(): Boolean
    private external fun nativeSetMediaPakFd(fd: Int, offset: Long, length: Long): Boolean
    private external fun nativeAssetsReady(directory: String)
    private external fun nativeImportSave(path: String): Boolean
    private external fun nativeExportSave(path: String): Boolean

    private val audio by lazy { requireNotNull(getSystemService(AudioManager::class.java)) }
    private val lan by lazy { LanIpHelper(applicationContext, ::nativeSetLanIpv4Hint) }
    private var resumed = false
    private val focus = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
        .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_GAME).build())
        .setWillPauseWhenDucked(true)
        .setOnAudioFocusChangeListener { change ->
            if (resumed) {
                val gain = when (change) {
                    AudioManager.AUDIOFOCUS_GAIN -> 1f
                    AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK -> 0.2f
                    else -> 0f
                }
                nativeOnAudioFocus(gain, 30)
            }
        }.build()

    private val open = registerForActivityResult(OpenDocument()) { uri -> transfer(uri, false) }
    private val create = registerForActivityResult(CreateDocument("application/zip")) { uri -> transfer(uri, true) }

    fun pickImport() = runOnUiThread { open.launch(arrayOf("*/*")) }
    fun pickExport() = runOnUiThread { create.launch("LWSMF.zip") }

    private fun transfer(uri: Uri?, exporting: Boolean) {
        if (uri == null) return
        worker.execute {
            val success = runCatching {
                if (exporting) HostFiles.exportSave(this, uri, ::nativeExportSave)
                else HostFiles.importSave(this, uri, ::nativeImportSave)
            }.isSuccess
            if (!success) runOnUiThread {
                if (!isDestroyed) Toast.makeText(this, "Save transfer failed", Toast.LENGTH_LONG).show()
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        WindowCompat.getInsetsController(window, window.decorView).apply {
            systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            hide(WindowInsetsCompat.Type.systemBars())
        }
        onBackPressedDispatcher.addCallback(this) { if (!nativeOnBackPressed()) finish() }
        worker.execute {
            val staged = runCatching { HostFiles.stageAssets(applicationContext) }.getOrNull()
            runOnUiThread {
                if (isDestroyed || isFinishing) return@runOnUiThread
                val attached = staged != null && runCatching {
                    assets.openFd("game/media.pak").use { pak ->
                        val offset = pak.startOffset
                        val length = pak.length
                        if (offset < 0 || length <= 0) return@use false
                        val detachedFd = pak.parcelFileDescriptor.detachFd()
                        var accepted = false
                        try {
                            accepted = nativeSetMediaPakFd(detachedFd, offset, length)
                            accepted
                        } finally {
                            if (!accepted) ParcelFileDescriptor.adoptFd(detachedFd).close()
                        }
                    }
                }.getOrDefault(false)
                if (attached && staged != null) nativeAssetsReady(staged.absolutePath)
                else {
                    Toast.makeText(this, "Game data unavailable", Toast.LENGTH_LONG).show()
                    finish()
                }
            }
        }
    }

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
        super.surfaceChanged(holder, format, width, height)
        val surface = holder.surface
        if (!surface.isValid) return
        if (Build.VERSION.SDK_INT >= 31) {
            surface.setFrameRate(60f, Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE, Surface.CHANGE_FRAME_RATE_ALWAYS)
        } else if (Build.VERSION.SDK_INT >= 30) {
            surface.setFrameRate(60f, Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE)
        }
    }

    override fun onApplyWindowInsets(view: View, insets: WindowInsetsCompat): WindowInsetsCompat {
        val safe = insets.getInsets(WindowInsetsCompat.Type.displayCutout() or WindowInsetsCompat.Type.systemBars())
        nativeSetInsets(safe.left, safe.top, safe.right, safe.bottom)
        return super.onApplyWindowInsets(view, insets)
    }

    override fun onResume() {
        super.onResume()
        resumed = true
        lan.start()
        val granted = audio.requestAudioFocus(focus) == AudioManager.AUDIOFOCUS_REQUEST_GRANTED
        nativeOnAudioFocus(if (granted) 1f else 0f, 30)
    }

    override fun onPause() {
        resumed = false
        lan.stop()
        nativeOnAudioFocus(0f, 30)
        audio.abandonAudioFocusRequest(focus)
        super.onPause()
    }

    companion object {
        private val worker = Executors.newSingleThreadExecutor()
    }
}
