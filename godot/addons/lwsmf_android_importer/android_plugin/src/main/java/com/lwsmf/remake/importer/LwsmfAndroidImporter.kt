package com.lwsmf.remake.importer

import android.app.Activity
import android.app.ActivityManager
import android.content.ActivityNotFoundException
import android.content.ClipData
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.hardware.display.DisplayManager
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.os.Process
import android.os.StatFs
import android.provider.MediaStore
import android.view.Display
import android.view.Surface
import android.view.SurfaceView
import android.view.View
import android.view.ViewGroup
import androidx.core.content.FileProvider
import kotlin.math.abs
import org.godotengine.godot.Godot
import org.godotengine.godot.plugin.GodotPlugin
import org.godotengine.godot.plugin.SignalInfo
import org.godotengine.godot.plugin.UsedByGodot
import org.json.JSONObject
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.OutputStream
import java.lang.ref.WeakReference
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference

internal object AndroidDiagnosticRedactor {
    private val ANDROID_DATA_USER_PATH_REGEX = Regex("""/data/user/\d+/[^/\s"'<>|:)\]]+""")
    private val ANDROID_DATA_DATA_PATH_REGEX = Regex("""/data/data/[^/\s"'<>|:)\]]+""")
    private val ANDROID_EMULATED_STORAGE_REGEX = Regex("""/storage/emulated/\d+""")

    fun redactPaths(raw: String?): String {
        if (raw.isNullOrEmpty()) {
            return ""
        }
        var redacted = ANDROID_DATA_USER_PATH_REGEX.replace(raw, "<APP_DIR>")
        redacted = ANDROID_DATA_DATA_PATH_REGEX.replace(redacted, "<APP_DIR>")
        redacted = ANDROID_EMULATED_STORAGE_REGEX.replace(redacted, "<STORAGE>")
        return redacted
    }
}

internal class IoExecutorLifecycle(
    private val executorFactory: () -> ExecutorService = { Executors.newSingleThreadExecutor() },
) {
    private val ioExecutorLock = Any()
    private var ioExecutor: ExecutorService? = null

    fun getOrCreateIoExecutor(): ExecutorService {
        synchronized(ioExecutorLock) {
            val existing = ioExecutor
            if (existing == null || existing.isShutdown || existing.isTerminated) {
                val created = executorFactory()
                ioExecutor = created
                return created
            }
            return existing
        }
    }

    fun submit(task: Runnable): Boolean {
        return synchronized(ioExecutorLock) {
            val executor = getOrCreateIoExecutor()
            try {
                executor.execute(task)
                true
            } catch (_: RejectedExecutionException) {
                false
            }
        }
    }

    fun shutdownAndReset() {
        val oldExecutor = synchronized(ioExecutorLock) {
            val current = ioExecutor
            ioExecutor = null
            current
        }
        oldExecutor?.shutdownNow()
    }

    internal fun currentExecutorOrNull(): ExecutorService? {
        synchronized(ioExecutorLock) {
            return ioExecutor
        }
    }
}

internal object AndroidExportHelpers {
    fun exportDestinationError(
        scheme: String?,
        authority: String?,
        packageName: String,
        selfAuthorities: Set<String>,
        hasWriteGrant: () -> Boolean,
    ): String? {
        if (scheme != "content") return "导出目标必须是 content:// 文档"
        val blocked = StagingSecurityPolicy.isUriBlocked(
            scheme, authority, path = null, packageName, selfAuthorities, privateRoots = emptyList(),
        )
        if (blocked == "self_provider_uri") return "不能导出到应用自身的文件提供程序"
        if (blocked != null) return "导出目标的文档提供程序无效"
        if (!hasWriteGrant()) return "未获得目标文档的写入权限，请重新选择保存位置"
        return null
    }

    fun tryResolveCanonicalSourcePath(
        sourceFile: File,
        canonicalizer: (File) -> String = { it.canonicalPath },
        onError: (String) -> Unit,
    ): String? {
        return try {
            canonicalizer(sourceFile)
        } catch (e: Exception) {
            val detail = e.message?.takeIf { it.isNotBlank() } ?: e.javaClass.simpleName
            onError("读取导出源文件路径失败：$detail")
            null
        }
    }

    fun resolveAllowedExportSource(
        sourcePath: String,
        allowedRoots: Collection<File?>,
        canonicalizer: (File) -> File = { it.canonicalFile },
        onError: (String) -> Unit,
    ): File? {
        if (sourcePath.isBlank()) {
            onError("导出源文件不存在或为空")
            return null
        }
        val canonicalSource = try {
            canonicalizer(File(sourcePath))
        } catch (e: Exception) {
            val detail = e.message?.takeIf { it.isNotBlank() } ?: e.javaClass.simpleName
            onError("读取导出源文件路径失败：$detail")
            return null
        }
        if (!canonicalSource.isFile || !canonicalSource.canRead() || canonicalSource.length() <= 0L) {
            onError("导出源文件不存在或为空")
            return null
        }
        val sourceNorm = canonicalSource.path
        val insideAllowedRoot = allowedRoots.any { root ->
            if (root == null) return@any false
            val canonicalRoot = try {
                canonicalizer(root)
            } catch (_: Exception) {
                return@any false
            }
            val rootPath = canonicalRoot.path
            val prefix = if (rootPath.endsWith(File.separator)) rootPath else rootPath + File.separator
            sourceNorm.startsWith(prefix)
        }
        if (!insideAllowedRoot) {
            onError("导出源文件路径越界，仅允许导出应用私有或缓存目录内的文件")
            return null
        }
        return canonicalSource
    }

    fun hasEnoughSpaceForExport(
        availableBytes: Long,
        fileSizeBytes: Long,
    ): Boolean {
        if (availableBytes < 0L || fileSizeBytes <= 0L) {
            return false
        }
        return availableBytes >= fileSizeBytes
    }

    fun validateExportSourceAndSpace(
        sourcePath: String,
        allowedRoots: Collection<File?>,
        availableBytes: Long,
        canonicalizer: (File) -> File = { it.canonicalFile },
        onError: (String) -> Unit,
    ): File? {
        val sourceFile = resolveAllowedExportSource(
            sourcePath = sourcePath,
            allowedRoots = allowedRoots,
            canonicalizer = canonicalizer,
            onError = onError,
        ) ?: return null
        if (!hasEnoughSpaceForExport(availableBytes, sourceFile.length())) {
            onError("可用存储空间不足，无法导出文件")
            return null
        }
        return sourceFile
    }

    fun openOutputStreamWithFallback(
        openWithMode: (String) -> OutputStream?,
    ): OutputStream {
        val stream = try {
            openWithMode("wt")
        } catch (_: java.io.FileNotFoundException) {
            null
        } catch (_: IllegalArgumentException) {
            null
        } catch (_: UnsupportedOperationException) {
            null
        } ?: openWithMode("w")
        return stream ?: throw IllegalStateException("openOutputStream returned null")
    }

    internal data class ExportSignalEvent(
        val signalName: String,
        val message: String,
        val exportToken: Int,
        val tokenized: Boolean,
    )

    fun buildExportSignalEvent(
        succeeded: Boolean,
        message: String,
        exportToken: Int,
    ): ExportSignalEvent {
        val safeMessage = AndroidDiagnosticRedactor.redactPaths(message)
        val tokenized = exportToken > 0
        val signalName = when {
            succeeded && tokenized -> "save_exported_with_token"
            succeeded -> "save_exported"
            tokenized -> "save_export_failed_with_token"
            else -> "save_export_failed"
        }
        return ExportSignalEvent(
            signalName = signalName,
            message = safeMessage,
            exportToken = if (tokenized) exportToken else -1,
            tokenized = tokenized,
        )
    }
}

internal data class PendingLocalExport(
    val sourcePath: String,
    val safeName: String,
    val mimeType: String,
    val exportToken: Int = -1,
)

internal object PendingLocalExportStore {
    private const val STORE_FILE_NAME = "lwsmf_pending_local_export.json"

    fun storeFile(cacheDir: File): File = File(cacheDir, STORE_FILE_NAME)

    fun save(file: File, pending: PendingLocalExport) {
        val obj = JSONObject().apply {
            put("source_path", pending.sourcePath)
            put("safe_name", pending.safeName)
            put("mime_type", pending.mimeType)
            put("export_token", pending.exportToken)
        }
        StagingSecurityPolicy.atomicWriteText(file, obj.toString())
    }

    fun consume(file: File): PendingLocalExport? {
        if (!file.isFile) {
            return null
        }
        return try {
            val raw = file.readText(Charsets.UTF_8)
            val obj = JSONObject(raw)
            val sourcePath = obj.optString("source_path", "").trim()
            val safeName = obj.optString("safe_name", "").trim()
            val mimeType = obj.optString("mime_type", "").trim()
            val exportToken = obj.optInt("export_token", -1)
            if (sourcePath.isEmpty() || safeName.isEmpty() || mimeType.isEmpty()) {
                null
            } else {
                PendingLocalExport(sourcePath, safeName, mimeType, exportToken)
            }
        } catch (_: Exception) {
            null
        } finally {
            clear(file)
        }
    }

    fun clear(file: File) {
        runCatching {
            if (file.exists()) {
                file.delete()
            }
        }
    }
}

internal data class DisplayModeSpec(
    val modeId: Int,
    val physicalWidth: Int,
    val physicalHeight: Int,
    val refreshRate: Float,
)

internal data class TargetFrameRatePlan(
    val preferredDisplayModeId: Int,
    val preferredRefreshRate: Float,
    val surfaceFrameRate: Float,
)

internal data class AndroidMemorySnapshot(
    val availMem: Long,
    val totalMem: Long,
    val threshold: Long,
    val lowMemory: Boolean,
)

internal object AndroidMemoryInfoHelper {
    fun formatJson(snapshot: AndroidMemorySnapshot): String {
        val obj = JSONObject().apply {
            put("availMem", snapshot.availMem.coerceAtLeast(0L))
            put("totalMem", snapshot.totalMem.coerceAtLeast(0L))
            put("threshold", snapshot.threshold.coerceAtLeast(0L))
            put("lowMemory", snapshot.lowMemory)
        }
        return obj.toString()
    }
}

internal object AndroidDisplayRefreshHelper {
    const val REFRESH_TOLERANCE_HZ = 1.5f
    private const val RATE_DEDUP_EPSILON_HZ = 0.15f

    class DisplayRefreshMonitor(private val emit: (Float) -> Unit) {
        private var unregister: (() -> Unit)? = null
        private var lastHz = 0f

        fun start(initialHz: Float, register: () -> Unit, unregister: () -> Unit) {
            if (this.unregister != null) return
            register()
            this.unregister = unregister
            lastHz = initialHz
        }

        fun onDisplayChanged(displayId: Int, activeId: Int, activeHz: Float) {
            if (displayId == activeId) observeActiveRate(activeHz)
        }

        fun observeActiveRate(activeHz: Float) {
            if (unregister == null || !activeHz.isFinite() || activeHz <= 0f) return
            if (abs(activeHz - lastHz) <= RATE_DEDUP_EPSILON_HZ) return
            lastHz = activeHz
            emit(activeHz)
        }

        fun stop() {
            val remove = unregister ?: return
            unregister = null
            remove()
        }
    }

    class RefreshRateDispatchCoordinator<T : Any> {
        private val currentGeneration = AtomicLong()
        @Volatile private var owner: WeakReference<T>? = null

        fun attach(activity: T) {
            owner = WeakReference(activity)
        }

        fun invalidate() {
            owner = null
            currentGeneration.incrementAndGet()
        }

        // Off the UI thread, success means the request was queued. Only the first UI pass can defer it.
        fun dispatch(
            isMainThread: Boolean,
            isUsable: (T) -> Boolean,
            postToUi: (Runnable) -> Boolean,
            postDeferred: (Runnable) -> Boolean = postToUi,
            onCompleted: (T?, Boolean) -> Unit,
            applyAction: (T, onMissingSurface: () -> Unit) -> Boolean,
        ): Boolean {
            val requestOwner = owner ?: return false
            val generation = currentGeneration.incrementAndGet()
            fun currentActivity(): T? {
                if (generation != currentGeneration.get() || owner !== requestOwner) return null
                return requestOwner.get()?.takeIf(isUsable)
            }

            fun applyOnUi(canDefer: Boolean): Boolean {
                val activity = currentActivity()
                if (activity == null) {
                    if (generation == currentGeneration.get()) onCompleted(null, false)
                    return false
                }
                var missingSurface = false
                val applied = applyAction(activity) { missingSurface = true }
                if (currentActivity() !== activity) {
                    if (generation == currentGeneration.get()) onCompleted(null, false)
                    return false
                }
                if (!applied && missingSurface && canDefer && postDeferred { applyOnUi(false) }) return true
                onCompleted(activity, applied)
                return applied
            }

            if (isMainThread) return applyOnUi(false)
            return currentActivity() != null && postToUi { applyOnUi(true) }
        }
    }

    fun filterSameResolutionModes(
        modes: List<DisplayModeSpec>,
        activeWidth: Int,
        activeHeight: Int,
    ): List<DisplayModeSpec> {
        val valid = modes.filter { it.refreshRate.isFinite() && it.refreshRate > 0f }
        if (valid.isEmpty()) {
            return emptyList()
        }
        if (activeWidth > 0 && activeHeight > 0) {
            val sameRes = valid.filter { it.physicalWidth == activeWidth && it.physicalHeight == activeHeight }
            if (sameRes.isNotEmpty()) {
                return sameRes
            }
        }
        return valid
    }

    fun collectSupportedRefreshRates(
        modes: List<DisplayModeSpec>,
        activeWidth: Int,
        activeHeight: Int,
    ): FloatArray {
        val filtered = filterSameResolutionModes(modes, activeWidth, activeHeight)
        if (filtered.isEmpty()) {
            return FloatArray(0)
        }
        val sortedDesc = filtered.map { it.refreshRate }.sortedDescending()
        val deduped = ArrayList<Float>(sortedDesc.size)
        for (rate in sortedDesc) {
            if (deduped.isEmpty() || abs(deduped[deduped.size - 1] - rate) > RATE_DEDUP_EPSILON_HZ) {
                deduped.add(rate)
            }
        }
        return deduped.toFloatArray()
    }

    fun selectDisplayModeForTarget(
        modes: List<DisplayModeSpec>,
        activeWidth: Int,
        activeHeight: Int,
        targetFps: Int,
        toleranceHz: Float = REFRESH_TOLERANCE_HZ,
    ): DisplayModeSpec? {
        if (targetFps < 60) {
            return null
        }
        val filtered = filterSameResolutionModes(modes, activeWidth, activeHeight)
        if (filtered.isEmpty()) {
            return null
        }
        val target = targetFps.toFloat()
        val eligible = filtered.filter { it.refreshRate >= target - toleranceHz }
        if (eligible.isEmpty()) {
            return null
        }
        return eligible.minWithOrNull(
            compareBy<DisplayModeSpec> { abs(it.refreshRate - target) }
                .thenBy { it.modeId },
        )
    }

    fun buildTargetFrameRatePlan(
        modes: List<DisplayModeSpec>,
        activeWidth: Int,
        activeHeight: Int,
        targetFps: Int,
    ): TargetFrameRatePlan {
        if (targetFps <= 0) {
            return TargetFrameRatePlan(
                preferredDisplayModeId = 0,
                preferredRefreshRate = 0f,
                surfaceFrameRate = 0f,
            )
        }
        val matched = selectDisplayModeForTarget(modes, activeWidth, activeHeight, targetFps)
        val target = targetFps.toFloat()
        return TargetFrameRatePlan(
            preferredDisplayModeId = matched?.modeId ?: 0,
            preferredRefreshRate = if (targetFps >= 60) target else 0f,
            surfaceFrameRate = target,
        )
    }

    /**
     * Applies window attributes and (on API 30+) Surface.setFrameRate, returning true only when
     * every required native call succeeded so callers never cache a failed/deferred frame-rate sync.
     */
    fun applyTargetFrameRatePlan(
        requiresSurfaceApi: Boolean,
        plan: TargetFrameRatePlan,
        applyWindowAttributes: () -> Boolean,
        hasValidSurface: () -> Boolean,
        applySurfaceFrameRate: (rate: Float, fixedSource: Boolean, changeAlways: Boolean) -> Boolean,
    ): Boolean {
        val windowApplied = runCatching { applyWindowAttributes() }.getOrDefault(false)
        if (!windowApplied) {
            return false
        }
        if (!requiresSurfaceApi) {
            return true
        }
        val surfaceReady = runCatching { hasValidSurface() }.getOrDefault(false)
        if (!surfaceReady) {
            return false
        }
        val rate = plan.surfaceFrameRate
        val fixedSource = rate > 0f
        // Preserve CHANGE_FRAME_RATE_ALWAYS for explicit >=60 Hz locks so 120 Hz panels do not ignore 60 Hz caps.
        val changeAlways = rate >= 60f
        return runCatching { applySurfaceFrameRate(rate, fixedSource, changeAlways) }.getOrDefault(false)
    }
}

class LwsmfAndroidImporter(godot: Godot) : GodotPlugin(godot) {
    companion object {
        private const val PLUGIN_NAME = "LwsmfAndroidImporter"
        private const val REQUEST_CODE_PICK_FILE = 41072
        private const val REQUEST_CODE_EXPORT_SAF = 41073
        private const val REQUEST_CODE_PICK_MOD = 41074
        private const val ORPHAN_MAX_AGE_HOURS = 24
        private const val SAVE_EXPORTS_DIR_NAME = "save_exports"
        private const val SAVE_EXPORTS_MAX_AGE_MS = 3600L * 1000L
        private const val STREAM_BUFFER_SIZE = 64 * 1024

        private val IMPORT_BATCH_READY_SIGNAL = SignalInfo("import_batch_ready", String::class.java)
        private val IMPORT_FAILED_SIGNAL = SignalInfo("import_failed", String::class.java)
        private val SAVE_EXPORTED_SIGNAL = SignalInfo("save_exported", String::class.java)
        private val SAVE_EXPORT_FAILED_SIGNAL = SignalInfo("save_export_failed", String::class.java)
        private val DISPLAY_REFRESH_CHANGED = SignalInfo("display_refresh_changed", Float::class.javaObjectType)
        private val FRAME_RATE_SYNC_COMPLETED = SignalInfo(
            "frame_rate_sync_completed",
            Int::class.javaObjectType,
            Boolean::class.javaObjectType,
            Float::class.javaObjectType,
        )
        private val SAVE_EXPORTED_WITH_TOKEN_SIGNAL = SignalInfo(
            "save_exported_with_token",
            String::class.java,
            Int::class.javaObjectType,
        )
        private val SAVE_EXPORT_FAILED_WITH_TOKEN_SIGNAL = SignalInfo(
            "save_export_failed_with_token",
            String::class.java,
            Int::class.javaObjectType,
        )
    }

    private val ioExecutorLifecycle = IoExecutorLifecycle()
    private val refreshHandler = Handler(Looper.getMainLooper())
    private val refreshRateDispatch = AndroidDisplayRefreshHelper.RefreshRateDispatchCoordinator<Activity>()
    private val refreshMonitor = AndroidDisplayRefreshHelper.DisplayRefreshMonitor {
        emitSignal(DISPLAY_REFRESH_CHANGED, it)
    }
    private val displayListener = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(displayId: Int) = Unit
        override fun onDisplayRemoved(displayId: Int) = Unit
        override fun onDisplayChanged(displayId: Int) {
            val display = resolveActiveDisplay(activity ?: return) ?: return
            refreshMonitor.onDisplayChanged(displayId, display.displayId, display.refreshRate)
        }
    }
    private val orphanSweepScheduled = AtomicBoolean(false)
    private val pendingLocalExport = AtomicReference<PendingLocalExport?>(null)
    private val lastImportError = AtomicReference("")

    override fun getPluginName(): String = PLUGIN_NAME

    override fun getPluginSignals(): Set<SignalInfo> = setOf(
        IMPORT_BATCH_READY_SIGNAL,
        IMPORT_FAILED_SIGNAL,
        SAVE_EXPORTED_SIGNAL,
        SAVE_EXPORT_FAILED_SIGNAL,
        DISPLAY_REFRESH_CHANGED,
        FRAME_RATE_SYNC_COMPLETED,
        SAVE_EXPORTED_WITH_TOKEN_SIGNAL,
        SAVE_EXPORT_FAILED_WITH_TOKEN_SIGNAL,
    )

    @UsedByGodot
    fun start_lan_ip_monitor() {
        val ctx = activity?.applicationContext ?: context ?: return
        AndroidLanIpResolver.startMonitor(ctx)
    }

    @UsedByGodot
    fun stop_lan_ip_monitor() {
        val ctx = activity?.applicationContext ?: context ?: return
        AndroidLanIpResolver.stopMonitor(ctx)
    }

    @UsedByGodot
    fun get_lan_ipv4_list(): String {
        val ctx = activity?.applicationContext ?: context ?: return "[]"
        return AndroidLanIpResolver.getLanIpv4ListJson(ctx)
    }

    override fun onMainCreate(activity: Activity?): View? {
        val view = super.onMainCreate(activity)
        if (activity == null) return view
        refreshRateDispatch.attach(activity)
        val manager = activity.applicationContext.getSystemService(DisplayManager::class.java)
        if (manager != null) {
            refreshMonitor.start(
                initialHz = resolveActiveDisplay(activity)?.refreshRate ?: 0f,
                register = { manager.registerDisplayListener(displayListener, refreshHandler) },
                unregister = { manager.unregisterDisplayListener(displayListener) },
            )
        }
        return view
    }

    private fun resolveActiveDisplay(activeActivity: Activity): Display? {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val modern = runCatching { activeActivity.display }.getOrNull()
            if (modern != null) {
                return modern
            }
        }
        @Suppress("DEPRECATION")
        return runCatching { activeActivity.windowManager?.defaultDisplay }.getOrNull()
    }

    private fun snapshotDisplayModes(display: Display): Triple<List<DisplayModeSpec>, Int, Int> {
        val activeMode = runCatching { display.mode }.getOrNull()
        val activeWidth = activeMode?.physicalWidth ?: 0
        val activeHeight = activeMode?.physicalHeight ?: 0
        val rawModes = runCatching { display.supportedModes }.getOrNull().orEmpty()
        val specs = ArrayList<DisplayModeSpec>(rawModes.size)
        for (mode in rawModes) {
            specs.add(
                DisplayModeSpec(
                    modeId = mode.modeId,
                    physicalWidth = mode.physicalWidth,
                    physicalHeight = mode.physicalHeight,
                    refreshRate = mode.refreshRate,
                ),
            )
        }
        return Triple(specs, activeWidth, activeHeight)
    }

    private fun findValidSurfaceView(root: View?): SurfaceView? {
        if (root == null) {
            return null
        }
        if (root is SurfaceView) {
            val surface = runCatching { root.holder?.surface }.getOrNull()
            if (surface != null && surface.isValid) {
                return root
            }
        }
        if (root is ViewGroup) {
            for (i in 0 until root.childCount) {
                val found = findValidSurfaceView(root.getChildAt(i))
                if (found != null) {
                    return found
                }
            }
        }
        return null
    }

    @UsedByGodot
    fun getMemoryInfo(): String {
        return runCatching {
            val currentActivity = activity
            if (!isActivityUsable(currentActivity)) {
                return@runCatching "{}"
            }
            val am = currentActivity!!.getSystemService(Context.ACTIVITY_SERVICE) as? ActivityManager
                ?: return@runCatching "{}"
            val memInfo = ActivityManager.MemoryInfo()
            am.getMemoryInfo(memInfo)
            AndroidMemoryInfoHelper.formatJson(
                AndroidMemorySnapshot(
                    availMem = memInfo.availMem,
                    totalMem = memInfo.totalMem,
                    threshold = memInfo.threshold,
                    lowMemory = memInfo.lowMemory,
                ),
            )
        }.getOrElse { "{}" }
    }

    @UsedByGodot
    fun getSupportedRefreshRates(): FloatArray {
        return runCatching {
            val currentActivity = activity
            if (!isActivityUsable(currentActivity)) {
                return@runCatching FloatArray(0)
            }
            val display = resolveActiveDisplay(currentActivity!!) ?: return@runCatching FloatArray(0)
            val (modes, activeWidth, activeHeight) = snapshotDisplayModes(display)
            AndroidDisplayRefreshHelper.collectSupportedRefreshRates(modes, activeWidth, activeHeight)
        }.getOrElse { FloatArray(0) }
    }

    @UsedByGodot
    fun setTargetFrameRate(targetFps: Int): Boolean {
        return refreshRateDispatch.dispatch(
            isMainThread = Looper.myLooper() == Looper.getMainLooper(),
            isUsable = { it === activity && isActivityUsable(it) && it.window != null },
            postToUi = refreshHandler::post,
            onCompleted = { host, applied ->
                // Surface.setFrameRate is a hint. Android may keep the old mode even after success.
                val activeHz = host?.let { resolveActiveDisplay(it)?.refreshRate } ?: 0f
                refreshMonitor.observeActiveRate(activeHz)
                emitSignal(FRAME_RATE_SYNC_COMPLETED, targetFps, applied, activeHz)
            },
        ) { activeActivity, onMissingSurface ->
            runCatching {
                val window = activeActivity.window
                val display = resolveActiveDisplay(activeActivity)
                val (modes, activeWidth, activeHeight) = if (display != null) {
                    snapshotDisplayModes(display)
                } else {
                    Triple(emptyList(), 0, 0)
                }
                val plan = AndroidDisplayRefreshHelper.buildTargetFrameRatePlan(
                    modes = modes,
                    activeWidth = activeWidth,
                    activeHeight = activeHeight,
                    targetFps = targetFps,
                )
                // Android 15 caps games without Swappy at 60 Hz unless the render surface declares
                // its target frame rate explicitly via Surface.setFrameRate().
                val requiresSurfaceApi = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R
                var cachedSurface: Surface? = null
                AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
                    requiresSurfaceApi = requiresSurfaceApi,
                    plan = plan,
                    applyWindowAttributes = {
                        val attrs = window.attributes
                        attrs.preferredDisplayModeId = plan.preferredDisplayModeId
                        @Suppress("DEPRECATION")
                        attrs.preferredRefreshRate = plan.preferredRefreshRate
                        window.attributes = attrs
                        true
                    },
                    hasValidSurface = {
                        val surface = findValidSurfaceView(window.decorView)?.holder?.surface
                        if (surface != null && surface.isValid) {
                            cachedSurface = surface
                            true
                        } else {
                            onMissingSurface()
                            false
                        }
                    },
                    applySurfaceFrameRate = { rate, fixedSource, changeAlways ->
                        val surface = cachedSurface
                        if (surface == null || !surface.isValid) {
                            onMissingSurface()
                            false
                        } else {
                            val compat = if (fixedSource) {
                                Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE
                            } else {
                                Surface.FRAME_RATE_COMPATIBILITY_DEFAULT
                            }
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                                val changeStrategy = if (changeAlways) {
                                    Surface.CHANGE_FRAME_RATE_ALWAYS
                                } else {
                                    Surface.CHANGE_FRAME_RATE_ONLY_IF_SEAMLESS
                                }
                                surface.setFrameRate(rate, compat, changeStrategy)
                            } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                                surface.setFrameRate(rate, compat)
                            }
                            true
                        }
                    },
                )
            }.getOrDefault(false)
        }
    }

    private fun submitIoTask(task: Runnable): Boolean = ioExecutorLifecycle.submit(task)

    private fun emitSaveExported(detail: String, exportToken: Int = -1) {
        val ev = AndroidExportHelpers.buildExportSignalEvent(
            succeeded = true,
            message = detail,
            exportToken = exportToken,
        )
        if (ev.tokenized) {
            emitSignal(SAVE_EXPORTED_WITH_TOKEN_SIGNAL, ev.message, ev.exportToken)
        } else {
            emitSignal(SAVE_EXPORTED_SIGNAL, ev.message)
        }
    }

    private fun emitSaveExportFailed(reason: String, exportToken: Int = -1) {
        val ev = AndroidExportHelpers.buildExportSignalEvent(
            succeeded = false,
            message = reason,
            exportToken = exportToken,
        )
        if (ev.tokenized) {
            emitSignal(SAVE_EXPORT_FAILED_WITH_TOKEN_SIGNAL, ev.message, ev.exportToken)
        } else {
            emitSignal(SAVE_EXPORT_FAILED_SIGNAL, ev.message)
        }
    }

    private fun isActivityUsable(currentActivity: Activity?): Boolean {
        return currentActivity != null && !currentActivity.isFinishing && !currentActivity.isDestroyed
    }

    @UsedByGodot
    fun launch_smart_file_picker(): Boolean {
        val currentActivity = activity
        if (!isActivityUsable(currentActivity)) return false
        val activeActivity = currentActivity!!
        lastImportError.set("")
        activeActivity.runOnUiThread {
            if (isActivityUsable(activeActivity)) {
                AntiSafImportDispatcher.dispatchSmartPicker(activeActivity, REQUEST_CODE_PICK_FILE)
            } else {
                val safeErr = "Android Activity 正在退出，无法打开文件选择器"
                lastImportError.set(safeErr)
                emitSignal(IMPORT_FAILED_SIGNAL, safeErr)
            }
        }
        return true
    }

    @UsedByGodot
    fun launch_mod_file_picker(): Boolean {
        val currentActivity = activity
        if (!isActivityUsable(currentActivity)) return false
        val activeActivity = currentActivity!!
        lastImportError.set("")
        activeActivity.runOnUiThread {
            if (isActivityUsable(activeActivity)) {
                AntiSafImportDispatcher.dispatchSmartPicker(activeActivity, REQUEST_CODE_PICK_MOD)
            } else {
                val safeErr = "Android Activity 正在退出，无法打开文件选择器"
                lastImportError.set(safeErr)
                emitSignal(IMPORT_FAILED_SIGNAL, safeErr)
            }
        }
        return true
    }

    @UsedByGodot
    fun get_last_import_error(): String {
        return AndroidDiagnosticRedactor.redactPaths(lastImportError.get().orEmpty())
    }

    @UsedByGodot
    fun poll_pending_batches(): String {
        val ctx = activity?.applicationContext ?: context ?: return "[]"
        if (orphanSweepScheduled.compareAndSet(false, true)) {
            submitIoTask {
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

    private fun allowedExportRoots(appCtx: Context): List<File?> =
        listOf(appCtx.filesDir, appCtx.cacheDir, appCtx.getExternalFilesDir(null), appCtx.externalCacheDir)

    @UsedByGodot
    fun export_via_sharesheet(sourcePath: String, displayName: String, chooserTitle: String): Boolean =
        exportViaSharesheetInternal(sourcePath, displayName, chooserTitle, -1)

    @UsedByGodot
    fun export_via_sharesheet_with_token(
        sourcePath: String,
        displayName: String,
        chooserTitle: String,
        exportToken: Int,
    ): Boolean = exportViaSharesheetInternal(sourcePath, displayName, chooserTitle, exportToken)

    private fun exportViaSharesheetInternal(
        sourcePath: String,
        displayName: String,
        chooserTitle: String,
        exportToken: Int,
    ): Boolean {
        val currentActivity = activity
        if (!isActivityUsable(currentActivity)) {
            emitSaveExportFailed("Android Activity 不可用", exportToken)
            return false
        }
        val activeActivity = currentActivity!!
        val appCtx = activeActivity.applicationContext
        val sourceFile = AndroidExportHelpers.resolveAllowedExportSource(
            sourcePath = sourcePath,
            allowedRoots = allowedExportRoots(appCtx),
        ) { reason ->
            emitSaveExportFailed(reason, exportToken)
        } ?: return false
        val safeName = StagingSecurityPolicy.sanitizeDisplayName(displayName, 0, null)
        val mimeType = StagingSecurityPolicy.mimeTypeForExportName(safeName)
        val title = chooserTitle.ifBlank { "分享存档" }

        val submitted = submitIoTask {
            try {
                val exportsDir = File(appCtx.cacheDir, SAVE_EXPORTS_DIR_NAME)
                if (!exportsDir.exists() && !exportsDir.mkdirs() && !exportsDir.isDirectory) {
                    emitSaveExportFailed("创建分享暂存根目录失败", exportToken)
                    return@submitIoTask
                }
                cleanupExpiredSaveExports(exportsDir)

                val availableBytes = queryAvailableBytes(exportsDir)
                if (!AndroidExportHelpers.hasEnoughSpaceForExport(availableBytes, sourceFile.length())) {
                    emitSaveExportFailed("可用存储空间不足，无法准备分享文件", exportToken)
                    return@submitIoTask
                }

                val prepared = StagingSecurityPolicy.prepareSharesheetStagedFile(exportsDir, safeName)
                if (prepared == null) {
                    emitSaveExportFailed("创建分享暂存批次目录失败或路径越界", exportToken)
                    return@submitIoTask
                }
                try {
                    copyFileStream(sourceFile, prepared)

                    val authority = "${appCtx.packageName}.saveshare.fileprovider"
                    val contentUri = FileProvider.getUriForFile(appCtx, authority, prepared)

                    val sendIntent = Intent(Intent.ACTION_SEND).apply {
                        type = mimeType
                        putExtra(Intent.EXTRA_STREAM, contentUri)
                        putExtra(Intent.EXTRA_SUBJECT, safeName)
                        clipData = ClipData.newRawUri(safeName, contentUri)
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                    val chooserIntent = Intent.createChooser(sendIntent, title).apply {
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }

                    activeActivity.runOnUiThread {
                        if (!isActivityUsable(activeActivity)) {
                            cleanupStagedSharesheetFile(prepared)
                            emitSaveExportFailed("Android Activity 正在退出，无法打开分享面板", exportToken)
                            return@runOnUiThread
                        }
                        try {
                            activeActivity.startActivity(chooserIntent)
                            emitSaveExported("已打开系统分享面板：$safeName", exportToken)
                        } catch (e: Exception) {
                            cleanupStagedSharesheetFile(prepared)
                            val detail = e.message?.takeIf { it.isNotBlank() } ?: "unknown"
                            emitSaveExportFailed("打开系统分享面板失败：$detail", exportToken)
                        }
                    }
                } catch (e: Exception) {
                    cleanupStagedSharesheetFile(prepared)
                    val detail = e.message?.takeIf { it.isNotBlank() } ?: "unknown"
                    emitSaveExportFailed("准备分享文件失败：$detail", exportToken)
                }
            } catch (e: Exception) {
                val detail = e.message?.takeIf { it.isNotBlank() } ?: "unknown"
                emitSaveExportFailed("准备分享文件失败：$detail", exportToken)
            }
        }
        if (!submitted) {
            emitSaveExportFailed("导入导出服务已关闭", exportToken)
            return false
        }
        return true
    }

    private fun cleanupStagedSharesheetFile(stagedFile: File?) {
        val target = stagedFile ?: return
        runCatching { if (target.exists()) target.delete() }
        val batchDir = target.parentFile ?: return
        runCatching { if (batchDir.isDirectory) batchDir.deleteRecursively() }
    }

    @UsedByGodot
    fun export_to_local_storage(sourcePath: String, displayName: String): Boolean =
        exportToLocalStorageInternal(sourcePath, displayName, -1)

    @UsedByGodot
    fun export_to_local_storage_with_token(
        sourcePath: String,
        displayName: String,
        exportToken: Int,
    ): Boolean = exportToLocalStorageInternal(sourcePath, displayName, exportToken)

    private fun exportToLocalStorageInternal(
        sourcePath: String,
        displayName: String,
        exportToken: Int,
    ): Boolean {
        val currentActivity = activity
        if (!isActivityUsable(currentActivity)) {
            emitSaveExportFailed("Android Activity 不可用", exportToken)
            return false
        }
        val activeActivity = currentActivity!!
        val appCtx = activeActivity.applicationContext
        val sourceFile = AndroidExportHelpers.resolveAllowedExportSource(
            sourcePath = sourcePath,
            allowedRoots = allowedExportRoots(appCtx),
        ) { reason ->
            emitSaveExportFailed(reason, exportToken)
        } ?: return false
        val safeName = StagingSecurityPolicy.sanitizeDisplayName(displayName, 0, null)
        val mimeType = StagingSecurityPolicy.mimeTypeForExportName(safeName)
        val pending = PendingLocalExport(sourceFile.path, safeName, mimeType, exportToken)
        if (!pendingLocalExport.compareAndSet(null, pending)) {
            emitSaveExportFailed("已有本地导出任务正在进行，请稍候", exportToken)
            return false
        }
        val storeFile = PendingLocalExportStore.storeFile(appCtx.cacheDir)
        runCatching { PendingLocalExportStore.save(storeFile, pending) }

        val createDocIntent = Intent(Intent.ACTION_CREATE_DOCUMENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE)
            type = mimeType
            putExtra(Intent.EXTRA_TITLE, safeName)
        }

        activeActivity.runOnUiThread {
            if (!isActivityUsable(activeActivity)) {
                if (pendingLocalExport.compareAndSet(pending, null)) {
                    PendingLocalExportStore.clear(storeFile)
                }
                emitSaveExportFailed("Android Activity 正在退出，无法打开文档保存器", exportToken)
                return@runOnUiThread
            }
            try {
                activeActivity.startActivityForResult(createDocIntent, REQUEST_CODE_EXPORT_SAF)
            } catch (_: ActivityNotFoundException) {
                if (pendingLocalExport.compareAndSet(pending, null)) {
                    PendingLocalExportStore.clear(storeFile)
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    val ok = submitIoTask {
                        exportViaMediaStoreDownloads(appCtx, pending)
                    }
                    if (!ok) {
                        emitSaveExportFailed("导入导出服务已关闭", exportToken)
                    }
                } else {
                    emitSaveExportFailed("当前系统不支持文档保存器", exportToken)
                }
            } catch (e: SecurityException) {
                if (pendingLocalExport.compareAndSet(pending, null)) {
                    PendingLocalExportStore.clear(storeFile)
                }
                val detail = e.message?.takeIf { it.isNotBlank() } ?: "SecurityException"
                emitSaveExportFailed("无法启动文档保存器：$detail", exportToken)
            }
        }
        return true
    }

    override fun onMainActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == REQUEST_CODE_PICK_FILE || requestCode == REQUEST_CODE_PICK_MOD) {
            if (resultCode != Activity.RESULT_OK || data == null) {
                val safeErr = if (resultCode == Activity.RESULT_CANCELED) {
                    "已取消选择文件"
                } else {
                    "未获取到所选文件"
                }
                lastImportError.set(safeErr)
                emitSignal(IMPORT_FAILED_SIGNAL, safeErr)
                return
            }
            val ctx = activity?.applicationContext ?: context ?: return
            val isMod = requestCode == REQUEST_CODE_PICK_MOD
            val mode = if (isMod) StagingSecurityPolicy.ImportMode.MOD else StagingSecurityPolicy.ImportMode.SAVE
            val source = if (isMod) "android_mod_picker" else "android_oem_picker"
            if (!submitIoTask {
                    val outcome = runCatching {
                        UriStagingImporter.importFromIntentDetailed(ctx, data, source, mode)
                    }.getOrElse { ex ->
                        val detail = ex.message?.takeIf { it.isNotBlank() } ?: "unknown"
                        UriStagingImporter.ImportOutcome(null, "导入文件时发生异常：$detail")
                    }
                    if (outcome.batch != null) {
                        lastImportError.set("")
                        emitSignal(IMPORT_BATCH_READY_SIGNAL, outcome.batch.batchId)
                    } else {
                        val safeErr = AndroidDiagnosticRedactor.redactPaths(
                            outcome.errorMessage.ifBlank { "所选文件未通过安全校验" },
                        )
                        lastImportError.set(safeErr)
                        emitSignal(IMPORT_FAILED_SIGNAL, safeErr)
                    }
                }) {
                val safeErr = "导入导出服务已关闭"
                lastImportError.set(safeErr)
                emitSignal(IMPORT_FAILED_SIGNAL, safeErr)
            }
            return
        }

        if (requestCode == REQUEST_CODE_EXPORT_SAF) {
            val ctx = activity?.applicationContext ?: context
            val memPending = pendingLocalExport.getAndSet(null)
            val diskPending = ctx?.let { PendingLocalExportStore.consume(PendingLocalExportStore.storeFile(it.cacheDir)) }
            val pending = memPending ?: diskPending
            val exportToken = pending?.exportToken ?: -1
            if (resultCode != Activity.RESULT_OK || data?.data == null) {
                emitSaveExportFailed("已取消保存", exportToken)
                return
            }
            if (pending == null || ctx == null) {
                emitSaveExportFailed("导出上下文已失效", exportToken)
                return
            }
            val destUri = data.data!!
            if (!submitIoTask {
                    writeExportToContentUri(ctx, pending, destUri)
                }) {
                emitSaveExportFailed("导入导出服务已关闭", exportToken)
            }
            return
        }

        super.onMainActivityResult(requestCode, resultCode, data)
    }

    override fun onMainDestroy() {
        refreshRateDispatch.invalidate()
        refreshHandler.removeCallbacksAndMessages(null)
        refreshMonitor.stop()
        val ctx = activity?.applicationContext ?: context
        if (ctx != null) {
            AndroidLanIpResolver.stopMonitor(ctx)
        }
        pendingLocalExport.set(null)
        ioExecutorLifecycle.shutdownAndReset()
        super.onMainDestroy()
    }

    private fun writeExportToContentUri(context: Context, pending: PendingLocalExport, destUri: Uri) {
        val sourceFile = AndroidExportHelpers.resolveAllowedExportSource(
            sourcePath = pending.sourcePath,
            allowedRoots = allowedExportRoots(context),
        ) { reason ->
            emitSaveExportFailed(reason, pending.exportToken)
        } ?: return
        try {
            val providers = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.packageManager.getPackageInfo(
                    context.packageName,
                    PackageManager.PackageInfoFlags.of(PackageManager.GET_PROVIDERS.toLong()),
                ).providers
            } else {
                @Suppress("DEPRECATION")
                context.packageManager.getPackageInfo(context.packageName, PackageManager.GET_PROVIDERS).providers
            }
            val selfAuthorities = providers.orEmpty().flatMap { it.authority.orEmpty().split(';') }.toSet()
            val error = AndroidExportHelpers.exportDestinationError(
                destUri.scheme, destUri.authority, context.packageName, selfAuthorities,
            ) {
                context.checkUriPermission(
                    destUri, Process.myPid(), Process.myUid(), Intent.FLAG_GRANT_WRITE_URI_PERMISSION,
                ) == PackageManager.PERMISSION_GRANTED
            }
            if (error != null) {
                emitSaveExportFailed(error, pending.exportToken)
                return
            }
            val resolver = context.contentResolver
            val out = AndroidExportHelpers.openOutputStreamWithFallback { mode ->
                resolver.openOutputStream(destUri, mode)
            }
            out.use { target ->
                FileInputStream(sourceFile).use { input ->
                    val buf = ByteArray(STREAM_BUFFER_SIZE)
                    while (true) {
                        val read = input.read(buf)
                        if (read <= 0) break
                        target.write(buf, 0, read)
                    }
                }
                target.flush()
            }
            emitSaveExported("已保存到手机目录：${pending.safeName}", pending.exportToken)
        } catch (_: SecurityException) {
            emitSaveExportFailed("目标文档拒绝写入，请重新选择保存位置", pending.exportToken)
        } catch (e: Exception) {
            emitSaveExportFailed("写入目标文件失败：${e.javaClass.simpleName}", pending.exportToken)
        }
    }

    private fun queryAvailableBytes(dir: File?): Long {
        if (dir == null) {
            return -1L
        }
        return try {
            StatFs(dir.absolutePath).availableBytes
        } catch (_: Exception) {
            -1L
        }
    }

    private fun exportViaMediaStoreDownloads(context: Context, pending: PendingLocalExport) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            emitSaveExportFailed("MediaStore 下载回退仅支持 Android 10+", pending.exportToken)
            return
        }
        val statsDir = runCatching {
            Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS)
        }.getOrNull()?.takeIf { it.exists() }
            ?: runCatching { context.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) }.getOrNull()
            ?: context.cacheDir
        val sourceFile = AndroidExportHelpers.validateExportSourceAndSpace(
            sourcePath = pending.sourcePath,
            allowedRoots = allowedExportRoots(context),
            availableBytes = queryAvailableBytes(statsDir),
        ) { reason ->
            emitSaveExportFailed(reason, pending.exportToken)
        } ?: return
        val resolver = context.contentResolver
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, pending.safeName)
            put(MediaStore.MediaColumns.MIME_TYPE, pending.mimeType)
            put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LWSMF")
            put(MediaStore.MediaColumns.IS_PENDING, 1)
        }
        var insertedUri: Uri? = null
        try {
            insertedUri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: throw IllegalStateException("MediaStore insert returned null")
            val out = resolver.openOutputStream(insertedUri, "w")
                ?: throw IllegalStateException("MediaStore openOutputStream returned null")
            out.use { target ->
                FileInputStream(sourceFile).use { input ->
                    val buf = ByteArray(STREAM_BUFFER_SIZE)
                    while (true) {
                        val read = input.read(buf)
                        if (read <= 0) break
                        target.write(buf, 0, read)
                    }
                }
                target.flush()
            }
            val publishValues = ContentValues().apply {
                put(MediaStore.MediaColumns.IS_PENDING, 0)
            }
            resolver.update(insertedUri, publishValues, null, null)
            emitSaveExported("已保存至下载目录 Downloads/LWSMF：${pending.safeName}", pending.exportToken)
        } catch (e: Exception) {
            if (insertedUri != null) {
                runCatching { resolver.delete(insertedUri, null, null) }
            }
            val detail = e.message?.takeIf { it.isNotBlank() } ?: "unknown"
            emitSaveExportFailed("保存至下载目录失败：$detail", pending.exportToken)
        }
    }

    private fun copyFileStream(sourceFile: File, destFile: File) {
        FileInputStream(sourceFile).use { input ->
            FileOutputStream(destFile).use { out ->
                val buf = ByteArray(STREAM_BUFFER_SIZE)
                while (true) {
                    val read = input.read(buf)
                    if (read <= 0) break
                    out.write(buf, 0, read)
                }
                out.fd.sync()
            }
        }
    }

    private fun cleanupExpiredSaveExports(exportsDir: File) {
        StagingSecurityPolicy.cleanupExpiredSaveExports(exportsDir, SAVE_EXPORTS_MAX_AGE_MS)
    }
}
