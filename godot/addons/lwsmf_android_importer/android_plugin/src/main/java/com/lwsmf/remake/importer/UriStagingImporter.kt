package com.lwsmf.remake.importer

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.StatFs
import android.provider.OpenableColumns
import android.util.Log
import androidx.core.content.IntentCompat
import org.json.JSONException
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.security.MessageDigest
import java.util.Locale
import java.util.UUID
import java.util.concurrent.CancellationException

internal object UriStagingImporter {
    private const val TAG = "LwsmfUriStaging"
    private const val STAGING_ROOT_NAME = "import_staging"
    private const val QUEUE_INDEX_FILE = "pending_imports.json"
    private const val STREAM_BUFFER_SIZE = 64 * 1024
    private const val MAGIC_HEAD_BYTES = 64

    private val queueLock = Any()
    private val quotas = mutableMapOf<File, RootQuota>()

    // Active directories are charged solely through their reservations, even during a partial write.
    private class RootQuota(val root: File) {
        val active = mutableMapOf<String, BatchReservation>()
        val reservedBytes get() = active.values.sumOf { it.reservedBytes }
        // Only publication, rollback, acknowledgement and cleanup change the inactive payload.
        var diskBytes: Long? = null

        fun remaining(limit: Long): Long {
            val stored = diskBytes ?: computeStagingBytes(root, active.keys).also { diskBytes = it }
            return limit - stored - reservedBytes
        }

        fun release(batchId: String) {
            active.remove(batchId)
            diskBytes = null
            if (active.isEmpty()) quotas.remove(root)
        }
    }

    internal class BatchReservation(
        private val root: File,
        private val limit: Long,
        declaredBytes: Long,
    ) {
        val batchDir = File(root, UUID.randomUUID().toString())
        var reservedBytes = declaredBytes.coerceAtLeast(0L)
            private set

        // One worker stages files in order. Preserve the declarations of all later files.
        fun stageFile(
            declaredBytes: Long,
            copy: (reserveThrough: (Long) -> Unit) -> StagingSecurityPolicy.StagedFileEntry?,
        ): StagingSecurityPolicy.StagedFileEntry? {
            val otherBytes = reservedBytes - declaredBytes
            val entry = copy { size ->
                val extra = otherBytes + size - reservedBytes
                if (extra > 0L) {
                    synchronized(queueLock) {
                        val quota = quotas.getValue(root)
                        if (extra > quota.remaining(limit)) throw StagingQuotaExceededException()
                        reservedBytes += extra
                    }
                }
            }
            synchronized(queueLock) {
                reservedBytes = otherBytes + (entry?.sizeBytes ?: 0L)
            }
            return entry
        }
    }

    internal fun inFlightBytes(stagingRoot: File): Long = synchronized(queueLock) {
        quotas[stagingRoot.canonicalFile]?.reservedBytes ?: 0L
    }

    fun extractUrisFromIntent(intent: Intent): List<Uri> {
        val collected = LinkedHashSet<Uri>()

        val clip = intent.clipData
        if (clip != null) {
            for (i in 0 until clip.itemCount) {
                val itemUri = clip.getItemAt(i)?.uri
                if (itemUri != null) {
                    collected.add(itemUri)
                }
            }
        }

        if (collected.isEmpty()) {
            when (intent.action) {
                Intent.ACTION_SEND -> {
                    val extraUri = IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)
                    if (extraUri != null) {
                        collected.add(extraUri)
                    }
                }
                Intent.ACTION_SEND_MULTIPLE -> {
                    val extraUris = IntentCompat.getParcelableArrayListExtra(
                        intent,
                        Intent.EXTRA_STREAM,
                        Uri::class.java,
                    )
                    if (extraUris != null) {
                        for (uri in extraUris) {
                            if (uri != null) {
                                collected.add(uri)
                            }
                        }
                    }
                }
            }
        }

        if (collected.isEmpty()) {
            intent.data?.let { collected.add(it) }
        }
        return collected.toList()
    }

    data class ImportOutcome(
        val batch: StagingSecurityPolicy.ImportBatchPayload?,
        val errorMessage: String = "",
    )

    fun importFromIntent(
        context: Context,
        intent: Intent,
        source: String,
        mode: StagingSecurityPolicy.ImportMode = StagingSecurityPolicy.ImportMode.SAVE,
    ): StagingSecurityPolicy.ImportBatchPayload? {
        return importFromIntentDetailed(context, intent, source, mode).batch
    }

    fun importFromIntentDetailed(
        context: Context,
        intent: Intent,
        source: String,
        mode: StagingSecurityPolicy.ImportMode = StagingSecurityPolicy.ImportMode.SAVE,
    ): ImportOutcome {
        val rawUris = extractUrisFromIntent(intent)
        if (rawUris.isEmpty()) {
            return ImportOutcome(null, "未选择任何文件")
        }

        val appCtx = context.applicationContext
        val stagingRoot = File(appCtx.cacheDir, STAGING_ROOT_NAME)
        if (!stagingRoot.exists()) {
            stagingRoot.mkdirs()
        }

        val selfAuthorities = collectSelfAuthorities(appCtx)
        val privateRoots = collectPrivateRoots(appCtx)
        val pkgName = appCtx.packageName.orEmpty()

        val warnings = mutableListOf<String>()
        val urisToProcess = if (rawUris.size > StagingSecurityPolicy.MAX_BATCH_FILES) {
            warnings.add("文件数量超过单批上限 ${StagingSecurityPolicy.MAX_BATCH_FILES}，仅保留前 ${StagingSecurityPolicy.MAX_BATCH_FILES} 个文件")
            rawUris.take(StagingSecurityPolicy.MAX_BATCH_FILES)
        } else {
            rawUris
        }

        val isModMode = mode == StagingSecurityPolicy.ImportMode.MOD
        val preflightUpperBound = if (isModMode) StagingSecurityPolicy.MAX_MOD_ZIP_BYTES else StagingSecurityPolicy.MAX_SINGLE_ZIP_BYTES
        val preflightItems = mutableListOf<PreflightUriItem>()
        var declaredIncomingBytes = 0L

        for ((index, uri) in urisToProcess.withIndex()) {
            val blockReason = StagingSecurityPolicy.isUriBlocked(
                scheme = uri.scheme,
                authority = uri.authority,
                path = uri.path,
                packageName = pkgName,
                selfAuthorities = selfAuthorities,
                privateRoots = privateRoots,
                userInfo = uri.userInfo,
            )
            if (blockReason != null) {
                warnings.add("已拦截非法来源 URI ($blockReason)")
                continue
            }
            val meta = queryUriMetadata(appCtx, uri)
            val declared = meta.declaredSize.takeIf { it in 1L..preflightUpperBound } ?: 0L
            preflightItems.add(PreflightUriItem(index, uri, meta, declared))
            declaredIncomingBytes += declared
        }

        if (preflightItems.isEmpty()) {
            val reason = warnings.firstOrNull()?.takeIf { it.isNotBlank() } ?: "所选文件未通过安全校验"
            return ImportOutcome(null, reason)
        }

        val indexFile = File(stagingRoot, QUEUE_INDEX_FILE)
        return try {
            precheckAndStageBatch(
                indexFile = indexFile,
                stagingRoot = stagingRoot,
                declaredIncomingBytes = declaredIncomingBytes,
                stageBatch = {
                    if (!batchDir.mkdir()) {
                        warnings.add("创建临时暂存目录失败")
                        return@precheckAndStageBatch null
                    }
                    val stagedFiles = mutableListOf<StagingSecurityPolicy.StagedFileEntry>()
                    var batchBytes = 0L
                    for (item in preflightItems) {
                        val entry = stageFile(item.reservedBytes) { reserveThrough ->
                            stageSingleUri(
                                context = appCtx,
                                uri = item.uri,
                                meta = item.meta,
                                intentMime = intent.type,
                                index = item.index,
                                stagingRoot = stagingRoot,
                                batchDir = batchDir,
                                currentBatchBytes = batchBytes,
                                reserveThrough = reserveThrough,
                                warnings = warnings,
                                mode = mode,
                            )
                        }
                        if (entry != null) {
                            stagedFiles.add(entry)
                            batchBytes += entry.sizeBytes
                        }
                    }

                    if (stagedFiles.isEmpty()) {
                        return@precheckAndStageBatch null
                    }

                    val payload = StagingSecurityPolicy.ImportBatchPayload(
                        schemaVersion = StagingSecurityPolicy.SCHEMA_VERSION,
                        batchId = batchDir.name,
                        source = source,
                        timestampUtcMs = System.currentTimeMillis(),
                        files = stagedFiles,
                        warnings = warnings,
                    )
                    batchDir to payload
                },
                onStageEmpty = {
                    warnings.firstOrNull()?.takeIf { it.isNotBlank() } ?: "所选文件未通过安全校验"
                },
            )
        } catch (_: IOException) {
            runCatching { Log.w(TAG, "Aborted staging queue append due to I/O error") }
            ImportOutcome(null, "写入暂存队列失败，请重试")
        }
    }

    private fun queueFullMessage(limit: Int) =
        "待处理导入队列已达上限（最多 $limit 批），请先回到游戏内处理现有文件"

    private fun quotaExceededMessage(limit: Long) =
        "暂存空间总占用超出 ${limit / (1024L * 1024L)} MiB 上限，请先在游戏内处理或清空待导入文件"

    internal fun precheckAndStageBatch(
        indexFile: File,
        stagingRoot: File,
        declaredIncomingBytes: Long,
        maxPendingBatches: Int = StagingSecurityPolicy.MAX_PENDING_BATCHES,
        maxTotalStagingBytes: Long = StagingSecurityPolicy.MAX_TOTAL_STAGING_BYTES,
        readText: (File) -> String = { it.readText(Charsets.UTF_8) },
        stageBatch: BatchReservation.(remainingStagingBytes: Long) -> Pair<File, StagingSecurityPolicy.ImportBatchPayload>?,
        onStageEmpty: () -> String = { "所选文件未通过安全校验" },
    ): ImportOutcome {
        val root = stagingRoot.canonicalFile
        val reservation = BatchReservation(root, maxTotalStagingBytes, declaredIncomingBytes)
        val batchDir = reservation.batchDir
        val quota: RootQuota
        val remaining = synchronized(queueLock) {
            quota = quotas[root] ?: RootQuota(root)
            val existing = readBatchesLocked(indexFile, readText)
            if (existing.size + quota.active.size >= maxPendingBatches) {
                return ImportOutcome(null, queueFullMessage(maxPendingBatches))
            }
            quota.diskBytes = null
            val available = quota.remaining(maxTotalStagingBytes)
            if (available <= 0L || reservation.reservedBytes > available) {
                return ImportOutcome(null, quotaExceededMessage(maxTotalStagingBytes))
            }
            if (batchDir.exists() || !StagingSecurityPolicy.isWithinDirectory(batchDir, root)) {
                return ImportOutcome(null, "临时暂存目录路径非法")
            }
            quotas[root] = quota
            quota.active[batchDir.name] = reservation
            available
        }

        var staged: Pair<File, StagingSecurityPolicy.ImportBatchPayload>? = null
        try {
            staged = reservation.stageBatch(remaining)
        } finally {
            if (staged == null) {
                synchronized(queueLock) {
                    quota.release(batchDir.name)
                    batchDir.deleteRecursively()
                }
            }
        }
        val (dir, payload) = staged ?: return ImportOutcome(null, onStageEmpty())
        synchronized(queueLock) {
            var committed = false
            try {
                val quotaErr = appendBatchWithQuotaLocked(
                    indexFile = indexFile,
                    stagingRoot = root,
                    payload = payload,
                    newBatchBytes = payload.files.sumOf { it.sizeBytes.coerceAtLeast(0L) },
                    maxPendingBatches = maxPendingBatches,
                    maxTotalStagingBytes = maxTotalStagingBytes,
                    readText = readText,
                )
                if (quotaErr != null) return ImportOutcome(null, quotaErr)
                committed = true
                return ImportOutcome(payload)
            } finally {
                quota.release(batchDir.name)
                if (!committed) dir.deleteRecursively()
            }
        }
    }

    internal fun computeStagingBytes(stagingRoot: File, active: Set<String> = emptySet()): Long {
        if (!stagingRoot.isDirectory) return 0L
        var total = 0L
        stagingRoot.walkTopDown()
            .onEnter { it.parentFile != stagingRoot || it.name !in active }
            .onFail { _, error -> throw error }
            .forEach { f ->
                if (!f.isFile) return@forEach
                if (f.parentFile == stagingRoot && isStagingMetadataFile(f.name)) return@forEach
                total += f.length().coerceAtLeast(0L)
            }
        return total
    }

    internal fun isStagingMetadataFile(name: String): Boolean {
        if (name == QUEUE_INDEX_FILE) return true
        return name.startsWith(QUEUE_INDEX_FILE + ".corrupt.")
    }

    internal fun appendBatchWithQuotaLocked(
        indexFile: File,
        stagingRoot: File,
        payload: StagingSecurityPolicy.ImportBatchPayload,
        newBatchBytes: Long,
        maxPendingBatches: Int = StagingSecurityPolicy.MAX_PENDING_BATCHES,
        maxTotalStagingBytes: Long = StagingSecurityPolicy.MAX_TOTAL_STAGING_BYTES,
        readText: (File) -> String = { it.readText(Charsets.UTF_8) },
    ): String? {
        val existing = readBatchesLocked(indexFile, readText)
        val root = stagingRoot.canonicalFile
        // The completed directory is stable. Count it on disk while other writers stay reserved.
        val otherWriters = quotas[root]?.active.orEmpty() - payload.batchId
        if (existing.size + otherWriters.size >= maxPendingBatches) {
            return queueFullMessage(maxPendingBatches)
        }
        val diskBytes = computeStagingBytes(root, otherWriters.keys)
        val reservedBytes = otherWriters.values.sumOf { it.reservedBytes }
        if (maxOf(diskBytes, newBatchBytes) > maxTotalStagingBytes - reservedBytes) {
            return quotaExceededMessage(maxTotalStagingBytes)
        }
        existing.add(payload)
        StagingSecurityPolicy.atomicWriteText(
            indexFile,
            StagingSecurityPolicy.batchesToJsonArrayString(existing),
        )
        return null
    }

    internal fun appendBatchLocked(
        indexFile: File,
        payload: StagingSecurityPolicy.ImportBatchPayload,
        readText: (File) -> String = { it.readText(Charsets.UTF_8) },
    ) {
        val existing = readBatchesLocked(indexFile, readText)
        existing.add(payload)
        StagingSecurityPolicy.atomicWriteText(
            indexFile,
            StagingSecurityPolicy.batchesToJsonArrayString(existing),
        )
    }

    fun pollPendingBatchesJson(context: Context): String {
        val stagingRoot = File(context.applicationContext.cacheDir, STAGING_ROOT_NAME)
        val indexFile = File(stagingRoot, QUEUE_INDEX_FILE)
        return try {
            synchronized(queueLock) {
                val batches = readBatchesLocked(indexFile)
                StagingSecurityPolicy.batchesToJsonArrayString(batches)
            }
        } catch (_: IOException) {
            runCatching { Log.w(TAG, "Transient I/O error polling pending_imports.json") }
            "[]"
        }
    }

    fun ackBatch(context: Context, batchId: String): Boolean {
        return ackBatch(File(context.applicationContext.cacheDir, STAGING_ROOT_NAME), batchId)
    }

    internal fun ackBatch(stagingRoot: File, batchId: String): Boolean {
        val cleanId = batchId.trim()
        if (!StagingSecurityPolicy.isSafeBatchId(cleanId)) {
            return false
        }
        val indexFile = File(stagingRoot, QUEUE_INDEX_FILE)
        val batchDir = File(stagingRoot, cleanId)

        return try {
            synchronized(queueLock) {
                val quota = quotas[stagingRoot.canonicalFile]
                if (quota?.active?.containsKey(cleanId) == true) return false
                val existing = readBatchesLocked(indexFile)
                val remaining = existing.filter { it.batchId != cleanId }
                val removed = remaining.size != existing.size
                if (removed) {
                    StagingSecurityPolicy.atomicWriteText(
                        indexFile,
                        StagingSecurityPolicy.batchesToJsonArrayString(remaining),
                    )
                }
                if (batchDir.exists() && StagingSecurityPolicy.isWithinDirectory(batchDir, stagingRoot)) {
                    quota?.diskBytes = null
                    batchDir.deleteRecursively()
                }
                removed
            }
        } catch (_: IOException) {
            runCatching { Log.w(TAG, "Aborted ackBatch due to transient I/O error") }
            false
        }
    }

    fun cleanupOrphanStagingDirs(context: Context, maxAgeHours: Int = 24): Int {
        val stagingRoot = File(context.applicationContext.cacheDir, STAGING_ROOT_NAME)
        return cleanupOrphanStagingDirs(stagingRoot, maxAgeHours)
    }

    internal fun cleanupOrphanStagingDirs(stagingRoot: File, maxAgeHours: Int): Int {
        if (!stagingRoot.isDirectory) {
            return 0
        }
        val maxAgeMs = maxAgeHours.coerceAtLeast(1).toLong() * 3600L * 1000L
        val cutoffMs = System.currentTimeMillis() - maxAgeMs

        var deleted = 0
        try {
            val activeIds = synchronized(queueLock) {
                val indexFile = File(stagingRoot, QUEUE_INDEX_FILE)
                val quota = quotas[stagingRoot.canonicalFile]
                val ids = readBatchesLocked(indexFile).map { it.batchId }.toSet() + quota?.active?.keys.orEmpty()
                quota?.diskBytes = null
                ids
            }
            val children = stagingRoot.listFiles() ?: return 0
            for (child in children) {
                if (child.name == QUEUE_INDEX_FILE) {
                    continue
                }
                if (child.name.startsWith("$QUEUE_INDEX_FILE.tmp.") && child.lastModified() < cutoffMs) {
                    if (StagingSecurityPolicy.isWithinDirectory(child, stagingRoot) && child.delete()) {
                        deleted++
                    }
                    continue
                }
                if (child.isDirectory && child.name !in activeIds && child.lastModified() < cutoffMs) {
                    if (StagingSecurityPolicy.isWithinDirectory(child, stagingRoot) && child.deleteRecursively()) {
                        deleted++
                    }
                }
            }
        } catch (_: IOException) {
            runCatching { Log.w(TAG, "Aborted orphan cleanup due to transient I/O error") }
            return 0
        }
        return deleted
    }

    internal fun readBatchesLocked(
        indexFile: File,
        readText: (File) -> String = { it.readText(Charsets.UTF_8) },
    ): MutableList<StagingSecurityPolicy.ImportBatchPayload> {
        if (!indexFile.isFile) {
            return mutableListOf()
        }
        return try {
            val raw = readText(indexFile)
            StagingSecurityPolicy.parseBatchesJson(raw)
        } catch (_: JSONException) {
            runCatching { Log.w(TAG, "Corrupt pending_imports.json reset") }
            backupCorruptIndexFile(indexFile)
            mutableListOf()
        }
    }

    private fun backupCorruptIndexFile(indexFile: File) {
        runCatching {
            if (!indexFile.isFile) return@runCatching
            val parent = indexFile.parentFile ?: return@runCatching
            val backup = File(parent, "${indexFile.name}.corrupt.${System.currentTimeMillis()}")
            if (!indexFile.renameTo(backup)) {
                indexFile.copyTo(backup, overwrite = true)
            }
        }
    }

    private data class UriMetadata(val displayName: String?, val declaredSize: Long)
    private data class PreflightUriItem(val index: Int, val uri: Uri, val meta: UriMetadata, val reservedBytes: Long)

    private fun queryUriMetadata(context: Context, uri: Uri): UriMetadata {
        var displayName: String? = null
        var declaredSize = -1L
        try {
            context.contentResolver.query(
                uri,
                arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE),
                null,
                null,
                null,
            )?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val nameIdx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    if (nameIdx >= 0 && !cursor.isNull(nameIdx)) {
                        displayName = cursor.getString(nameIdx)
                    }
                    val sizeIdx = cursor.getColumnIndex(OpenableColumns.SIZE)
                    if (sizeIdx >= 0 && !cursor.isNull(sizeIdx)) {
                        declaredSize = cursor.getLong(sizeIdx)
                    }
                }
            }
        } catch (_: Exception) {
            // MIUI 14+ or restricted document providers may return null or throw on OpenableColumns query.
        }
        if (displayName.isNullOrBlank()) {
            displayName = uri.lastPathSegment
        }
        return UriMetadata(displayName = displayName, declaredSize = declaredSize)
    }

    private fun stageSingleUri(
        context: Context,
        uri: Uri,
        meta: UriMetadata,
        intentMime: String?,
        index: Int,
        stagingRoot: File,
        batchDir: File,
        currentBatchBytes: Long,
        reserveThrough: (Long) -> Unit,
        warnings: MutableList<String>,
        mode: StagingSecurityPolicy.ImportMode = StagingSecurityPolicy.ImportMode.SAVE,
    ): StagingSecurityPolicy.StagedFileEntry? {
        val resolver = context.contentResolver
        val declaredMime = try {
            resolver.getType(uri)?.takeIf { it.isNotBlank() }
        } catch (_: Exception) {
            null
        } ?: intentMime?.takeIf { it.isNotBlank() } ?: "application/octet-stream"

        val isModMode = mode == StagingSecurityPolicy.ImportMode.MOD
        val safeName = StagingSecurityPolicy.sanitizeDisplayName(meta.displayName, index, declaredMime)
        val preflightUpperBound = if (isModMode) StagingSecurityPolicy.MAX_MOD_ZIP_BYTES else StagingSecurityPolicy.MAX_SINGLE_ZIP_BYTES
        val batchCapBytes = if (isModMode) StagingSecurityPolicy.MAX_MOD_ZIP_BYTES else StagingSecurityPolicy.MAX_BATCH_BYTES
        val remainingBatchBudget = batchCapBytes - currentBatchBytes
        val spaceRatioLabel = if (isModMode) "1.25" else "2.5"
        val maxMiB = preflightUpperBound / (1024L * 1024L)

        if (meta.declaredSize > preflightUpperBound) {
            warnings.add("文件超过 $maxMiB MiB 上限：$safeName")
            return null
        }
        if (meta.declaredSize > 0L && meta.declaredSize > remainingBatchBudget) {
            warnings.add("文件 $safeName 超出单批次或暂存空间限制")
            return null
        }

        val availableBytes = try {
            StatFs(stagingRoot.absolutePath).availableBytes
        } catch (_: Exception) {
            -1L
        }
        if (!StagingSecurityPolicy.hasEnoughDiskSpace(availableBytes, meta.declaredSize, mode)) {
            warnings.add("可用存储空间不足（需 >= $spaceRatioLabel 倍文件大小）")
            return null
        }

        val destFile = resolveUniqueDestFile(batchDir, safeName)
        if (!StagingSecurityPolicy.isWithinDirectory(destFile, batchDir)) {
            warnings.add("拦截非法目标路径: $safeName")
            return null
        }

        var afdToClose: android.content.res.AssetFileDescriptor? = null
        val inputStream: InputStream = try {
            resolver.openInputStream(uri)
        } catch (_: Exception) {
            null
        } ?: try {
            // vivo/Funtouch providers sometimes reject openInputStream while allowing AssetFileDescriptor.
            afdToClose = resolver.openAssetFileDescriptor(uri, "r")
            afdToClose?.createInputStream()
        } catch (_: Exception) {
            Log.w(TAG, "Failed to open AssetFileDescriptor for URI")
            null
        } ?: run {
            afdToClose?.let { runCatching { it.close() } }
            warnings.add("无法读取所选文件流: $safeName")
            return null
        }

        return try {
            stageStream(
                inputStream, destFile, declaredMime, meta.declaredSize, afdToClose?.length ?: -1L,
                availableBytes, remainingBatchBudget, reserveThrough, warnings, mode,
            )
        } finally {
            runCatching { inputStream.close() }
            afdToClose?.let { runCatching { it.close() } }
        }
    }

    internal fun stageStream(
        inputStream: InputStream,
        destFile: File,
        declaredMime: String,
        declaredSize: Long,
        afdLen: Long,
        availableBytes: Long,
        remainingBatchBudget: Long,
        reserveThrough: (Long) -> Unit,
        warnings: MutableList<String>,
        mode: StagingSecurityPolicy.ImportMode = StagingSecurityPolicy.ImportMode.SAVE,
    ): StagingSecurityPolicy.StagedFileEntry? {
        val isModMode = mode == StagingSecurityPolicy.ImportMode.MOD
        val safeName = destFile.name
        val preflightUpperBound = if (isModMode) StagingSecurityPolicy.MAX_MOD_ZIP_BYTES else StagingSecurityPolicy.MAX_SINGLE_ZIP_BYTES
        val maxMiB = preflightUpperBound / (1024L * 1024L)
        var accepted = false
        try {
            if (afdLen > 0L && afdLen > declaredSize) {
                if (afdLen > preflightUpperBound || afdLen > remainingBatchBudget) {
                    warnings.add("文件超过 $maxMiB MiB 上限：$safeName")
                    return null
                }
                if (!StagingSecurityPolicy.hasEnoughDiskSpace(availableBytes, afdLen, mode)) {
                    val spaceRatioLabel = if (isModMode) "1.25" else "2.5"
                    warnings.add("可用存储空间不足（需 >= $spaceRatioLabel 倍文件大小）")
                    return null
                }
                reserveThrough(afdLen)
            }

            val buffer = ByteArray(STREAM_BUFFER_SIZE)
            val digest = MessageDigest.getInstance("SHA-256")
            val headCapture = ByteArray(MAGIC_HEAD_BYTES)
            var headLen = 0
            var totalBytes = 0L
            var enforcedFileLimit = if (isModMode) StagingSecurityPolicy.MAX_MOD_ZIP_BYTES else StagingSecurityPolicy.MAX_SINGLE_SAVE_BYTES
            var magicLimitChecked = false

            FileOutputStream(destFile).use { out ->
                while (true) {
                    if (Thread.currentThread().isInterrupted) throw CancellationException()
                    val read = inputStream.read(buffer)
                    if (read == -1) break
                    if (read !in 1..buffer.size) throw IOException("Invalid stream read length")
                    if (headLen < MAGIC_HEAD_BYTES) {
                        val copyLen = minOf(read, MAGIC_HEAD_BYTES - headLen)
                        System.arraycopy(buffer, 0, headCapture, headLen, copyLen)
                        headLen += copyLen
                    }
                    if (!magicLimitChecked && headLen >= 4) {
                        val headPrefix = headCapture.copyOf(4)
                        val isZipHead = StagingSecurityPolicy.isZipMagic(headPrefix)
                        enforcedFileLimit = StagingSecurityPolicy.maxBytesForHead(headPrefix, mode)
                        magicLimitChecked = true
                        if (isModMode && enforcedFileLimit <= 0L) {
                            throw InvalidModZipException("不是有效的 .zip 压缩包：$safeName")
                        }
                        if (declaredSize > enforcedFileLimit || afdLen > enforcedFileLimit) {
                            throw LimitExceededException("exceeded_size_cap")
                        }
                        if (!isModMode && isZipHead && declaredSize <= 0L && afdLen <= 0L) {
                            if (!StagingSecurityPolicy.hasEnoughDiskSpace(
                                    availableBytes = availableBytes,
                                    declaredSizeBytes = -1L,
                                    mode = mode,
                                    isZipDetected = true,
                                )
                            ) {
                                throw InsufficientSpaceException("可用存储空间不足（未知大小 ZIP 需 >= 640 MiB）")
                            }
                        }
                    }
                    totalBytes += read.toLong()
                    if (totalBytes > enforcedFileLimit || totalBytes > remainingBatchBudget) {
                        throw LimitExceededException("exceeded_size_cap")
                    }
                    reserveThrough(totalBytes)
                    digest.update(buffer, 0, read)
                    out.write(buffer, 0, read)
                }
                out.fd.sync()
            }

            if (totalBytes <= 0L) {
                warnings.add("跳过空文件: $safeName")
                return null
            }

            val headSlice = if (headLen == MAGIC_HEAD_BYTES) headCapture else headCapture.copyOf(headLen)
            val magic = StagingSecurityPolicy.detectMagic(headSlice, destFile.name)
            if (isModMode) {
                if (magic != "zip") {
                    warnings.add("不是有效的 .zip 压缩包：$safeName")
                    return null
                }
                val zipErr = StagingSecurityPolicy.validateModZipArchiveSafety(destFile)
                if (zipErr != null) {
                    warnings.add("${StagingSecurityPolicy.formatStagingErrorReason(zipErr, mode)}：$safeName")
                    return null
                }
            } else if (magic == "zip") {
                val zipErr = StagingSecurityPolicy.validateZipArchiveSafety(destFile)
                if (zipErr != null) {
                    warnings.add("${StagingSecurityPolicy.formatStagingErrorReason(zipErr, mode)}：$safeName")
                    return null
                }
            }
            val shaHex = digest.digest().joinToString("") { "%02x".format(Locale.ROOT, it) }
            return StagingSecurityPolicy.StagedFileEntry(
                stagingPath = destFile.canonicalPath,
                displayName = destFile.name,
                declaredMime = declaredMime,
                detectedMagic = magic,
                sizeBytes = totalBytes,
                sha256 = shaHex,
            ).also { accepted = true }
        } catch (e: CancellationException) {
            throw e
        } catch (_: StagingQuotaExceededException) {
            warnings.add("文件 $safeName 超出暂存空间限制")
            return null
        } catch (e: InvalidModZipException) {
            warnings.add(e.message ?: "不是有效的 .zip 压缩包：$safeName")
            return null
        } catch (e: InsufficientSpaceException) {
            warnings.add(e.message ?: "可用存储空间不足：$safeName")
            return null
        } catch (_: LimitExceededException) {
            val limitMsg = if (isModMode) "文件超过 $maxMiB MiB 上限：$safeName" else "文件 $safeName 超过 256 MiB / 32 MiB 大小限制，已中止并清理半成品"
            warnings.add(limitMsg)
            return null
        } catch (_: Exception) {
            runCatching { Log.w(TAG, "Failed staging URI") }
            warnings.add("拷贝文件失败，已清理半成品: $safeName")
            return null
        } finally {
            if (!accepted && destFile.exists() && !destFile.delete()) {
                throw IOException("Failed to remove partial staging file")
            }
        }
    }

    private fun resolveUniqueDestFile(batchDir: File, fileName: String): File {
        var candidate = File(batchDir, fileName)
        if (!candidate.exists()) {
            return candidate
        }
        val dotIdx = fileName.lastIndexOf('.')
        val stem = if (dotIdx > 0) fileName.substring(0, dotIdx) else fileName
        val ext = if (dotIdx > 0) fileName.substring(dotIdx) else ""
        var counter = 1
        while (candidate.exists()) {
            candidate = File(batchDir, "${stem}_${counter}$ext")
            counter++
        }
        return candidate
    }

    private fun collectSelfAuthorities(context: Context): Set<String> {
        val authorities = HashSet<String>()
        val pkgName = context.packageName.orEmpty()
        if (pkgName.isNotEmpty()) {
            authorities.add(pkgName)
            authorities.add("$pkgName.fileprovider")
            authorities.add("$pkgName.saveshare.fileprovider")
        }
        try {
            val pm = context.packageManager
            val pkgInfo = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                pm.getPackageInfo(
                    pkgName,
                    PackageManager.PackageInfoFlags.of(PackageManager.GET_PROVIDERS.toLong()),
                )
            } else {
                @Suppress("DEPRECATION")
                pm.getPackageInfo(pkgName, PackageManager.GET_PROVIDERS)
            }
            pkgInfo.providers?.forEach { provider ->
                provider.authority?.split(';')?.forEach { auth ->
                    val trimmed = auth.trim()
                    if (trimmed.isNotEmpty()) {
                        authorities.add(trimmed)
                    }
                }
            }
        } catch (_: Exception) {
            // Keep default packageName.fileprovider guard even if PackageManager query fails.
        }
        return authorities
    }

    private fun collectPrivateRoots(context: Context): List<File> {
        val roots = ArrayList<File>(8)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            context.dataDir?.let { roots.add(it) }
        }
        context.filesDir?.let { roots.add(it) }
        context.cacheDir?.let { roots.add(it) }
        context.codeCacheDir?.let { roots.add(it) }
        context.noBackupFilesDir?.let { roots.add(it) }
        runCatching { context.getExternalFilesDir(null) }.getOrNull()?.let { roots.add(it) }
        runCatching { context.externalCacheDir }.getOrNull()?.let { roots.add(it) }
        runCatching { context.getExternalFilesDirs(null) }.getOrNull()?.filterNotNull()?.forEach { roots.add(it) }
        runCatching { context.externalCacheDirs }.getOrNull()?.filterNotNull()?.forEach { roots.add(it) }
        return roots
    }

    private class StagingQuotaExceededException : Exception()
    private class LimitExceededException(message: String) : Exception(message)
    private class InvalidModZipException(message: String) : Exception(message)
    private class InsufficientSpaceException(message: String) : Exception(message)
}
