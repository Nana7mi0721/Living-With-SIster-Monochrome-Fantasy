package com.lwsmf.remake.importer

import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.util.Locale
import java.util.UUID
import java.util.zip.ZipFile
import java.util.zip.ZipInputStream

internal object StagingSecurityPolicy {
    const val SCHEMA_VERSION = 1
    const val MAX_BATCH_FILES = 20
    const val MAX_PENDING_BATCHES = 16
    const val MAX_TOTAL_STAGING_BYTES = 768L * 1024L * 1024L
    const val MAX_SINGLE_SAVE_BYTES = 32L * 1024L * 1024L
    const val MAX_SINGLE_ZIP_BYTES = 256L * 1024L * 1024L
    const val MAX_BATCH_BYTES = 256L * 1024L * 1024L
    const val MAX_ZIP_ENTRIES = 1024
    const val MAX_ZIP_TOTAL_UNCOMPRESSED_BYTES = 256L * 1024L * 1024L
    const val MAX_MOD_ZIP_BYTES = 512L * 1024L * 1024L
    const val MAX_MOD_ZIP_ENTRIES = 32768
    const val MIN_FREE_BYTES_UNKNOWN_SIZE = 64L * 1024L * 1024L
    const val MIN_FREE_BYTES_UNKNOWN_SIZE_MOD = 640L * 1024L * 1024L
    const val MAX_DISPLAY_NAME_UTF8_BYTES = 200

    enum class ImportMode {
        SAVE,
        MOD,
    }

    data class StagedFileEntry(
        val stagingPath: String,
        val displayName: String,
        val declaredMime: String,
        val detectedMagic: String,
        val sizeBytes: Long,
        val sha256: String,
    )

    data class ImportBatchPayload(
        val schemaVersion: Int = SCHEMA_VERSION,
        val batchId: String,
        val source: String,
        val timestampUtcMs: Long,
        val files: List<StagedFileEntry>,
        val warnings: List<String>,
    )

    fun sanitizeDisplayName(
        rawName: String?,
        fallbackIndex: Int,
        mimeType: String? = null,
    ): String {
        val fallbackExt = extensionForMime(mimeType)
        val fallback = "imported_${fallbackIndex + 1}$fallbackExt"
        if (rawName.isNullOrBlank()) {
            return fallback
        }

        val normalized = rawName.replace('\\', '/')
        val rawSegments = normalized.split('/').filter { it.isNotEmpty() }
        if (rawSegments.isEmpty()) {
            return fallback
        }
        // Reject explicit traversal payloads rather than silently extracting a sibling leaf.
        if (rawSegments.any { it == ".." || it.contains("..") }) {
            return fallback
        }

        var leaf = rawSegments.last().trim()
        if (leaf.contains(':')) {
            val afterColon = leaf.substringAfterLast(':').trim()
            if (afterColon.isNotEmpty()) {
                leaf = afterColon
            }
        }

        val cleanedBuilder = StringBuilder(leaf.length)
        var idx = 0
        while (idx < leaf.length) {
            val cp = leaf.codePointAt(idx)
            val charCount = Character.charCount(cp)
            if (Character.isSurrogate(leaf[idx]) && charCount == 1) {
                idx += 1
                continue
            }
            if (cp < 0x20 || cp == 0x7F || (cp < 0x80 && cp.toChar() in "<>:\"/\\|?*")) {
                cleanedBuilder.append('_')
            } else {
                cleanedBuilder.appendCodePoint(cp)
            }
            idx += charCount
        }
        var cleaned = cleanedBuilder.toString().trim().trim('.')
        if (cleaned.isEmpty() || cleaned == "." || cleaned == ".." || cleaned.contains("..")) {
            return fallback
        }

        if (cleaned.toByteArray(Charsets.UTF_8).size > MAX_DISPLAY_NAME_UTF8_BYTES) {
            val dotIdx = cleaned.lastIndexOf('.')
            if (dotIdx in 1 until cleaned.length - 1) {
                val ext = cleaned.substring(dotIdx)
                val extBytes = ext.toByteArray(Charsets.UTF_8).size
                if (extBytes in 2..32) {
                    val stem = cleaned.substring(0, dotIdx)
                    val cutStem = truncateUtf8Scalars(stem, MAX_DISPLAY_NAME_UTF8_BYTES - extBytes).trimEnd('.')
                    cleaned = if (cutStem.isNotEmpty()) {
                        cutStem + ext
                    } else {
                        truncateUtf8Scalars(cleaned, MAX_DISPLAY_NAME_UTF8_BYTES).trimEnd('.')
                    }
                } else {
                    cleaned = truncateUtf8Scalars(cleaned, MAX_DISPLAY_NAME_UTF8_BYTES).trimEnd('.')
                }
            } else {
                cleaned = truncateUtf8Scalars(cleaned, MAX_DISPLAY_NAME_UTF8_BYTES).trimEnd('.')
            }
            if (cleaned.isEmpty() || cleaned == "." || cleaned == "..") {
                return fallback
            }
        }
        return cleaned
    }

    private fun truncateUtf8Scalars(input: String, maxBytes: Int): String {
        if (maxBytes <= 0 || input.isEmpty()) {
            return ""
        }
        val out = StringBuilder(input.length.coerceAtMost(maxBytes))
        var usedBytes = 0
        var i = 0
        while (i < input.length) {
            val cp = input.codePointAt(i)
            val charCount = Character.charCount(cp)
            if (Character.isSurrogate(input[i]) && charCount == 1) {
                i += 1
                continue
            }
            val cpUtf8Bytes = when {
                cp <= 0x7F -> 1
                cp <= 0x7FF -> 2
                cp <= 0xFFFF -> 3
                else -> 4
            }
            if (usedBytes + cpUtf8Bytes > maxBytes) {
                break
            }
            out.appendCodePoint(cp)
            usedBytes += cpUtf8Bytes
            i += charCount
        }
        return out.toString()
    }

    private fun extensionForMime(mimeType: String?): String {
        val lower = mimeType?.lowercase(Locale.ROOT)?.trim().orEmpty()
        return when {
            lower == "application/zip" || lower == "application/x-zip-compressed" -> ".zip"
            lower == "application/json" || lower == "text/json" -> ".json"
            else -> ".dat"
        }
    }

    // Pure java.io.File keeps compatibility with minSdk = 24 without core-library desugaring.
    fun isWithinDirectory(candidateFile: File, rootDir: File): Boolean {
        return try {
            val rootPath = rootDir.canonicalPath.trimEnd(File.separatorChar)
            val candPath = candidateFile.canonicalPath
            if (rootPath.isEmpty()) {
                candPath.startsWith(File.separator) && candPath.length > 1
            } else {
                candPath.startsWith(rootPath + File.separator)
            }
        } catch (_: Exception) {
            false
        }
    }

    private val BLOCKED_SYSTEM_ROOTS = arrayOf("/proc", "/sys", "/dev")

    fun isUriBlocked(
        scheme: String?,
        authority: String?,
        path: String?,
        packageName: String,
        selfAuthorities: Set<String>,
        privateRoots: List<File>,
        userInfo: String? = null,
    ): String? {
        val lowerScheme = scheme?.lowercase(Locale.ROOT)?.trim().orEmpty()
        if (lowerScheme != "content" && lowerScheme != "file") {
            return "unsupported_scheme"
        }

        if (lowerScheme == "content") {
            val lowerAuth = authority?.lowercase(Locale.ROOT)?.trim().orEmpty()
            val lowerPkg = packageName.lowercase(Locale.ROOT).trim()
            if (lowerAuth.isEmpty()) {
                return "empty_authority"
            }
            val hasUserInfo = !userInfo.isNullOrEmpty() || lowerAuth.contains('@')
            val hostAuth = if (lowerAuth.contains('@')) lowerAuth.substringAfterLast('@') else lowerAuth
            if (hostAuth.isEmpty()) {
                return "empty_authority"
            }
            if (lowerPkg.isNotEmpty() && (hostAuth == lowerPkg || hostAuth.startsWith("$lowerPkg."))) {
                return "self_provider_uri"
            }
            if (selfAuthorities.any { it.lowercase(Locale.ROOT).trim() == hostAuth }) {
                return "self_provider_uri"
            }
            if (hasUserInfo) {
                return "multiuser_authority_uri"
            }
            return null
        }

        if (path.isNullOrBlank()) {
            return "empty_file_path"
        }
        val rawNorm = path.replace('\\', '/').trim().trimEnd('/')
        for (sysRoot in BLOCKED_SYSTEM_ROOTS) {
            if (rawNorm == sysRoot || rawNorm.startsWith("$sysRoot/")) {
                return "system_pseudo_fs_uri"
            }
        }
        return try {
            val targetPath = File(path).canonicalPath.trimEnd(File.separatorChar)
            val targetSlash = targetPath.replace('\\', '/')
            for (sysRoot in BLOCKED_SYSTEM_ROOTS) {
                if (targetSlash == sysRoot || targetSlash.startsWith("$sysRoot/")) {
                    return "system_pseudo_fs_uri"
                }
            }
            for (root in privateRoots) {
                val rootPath = root.canonicalPath.trimEnd(File.separatorChar)
                if (targetPath == rootPath ||
                    (rootPath.isNotEmpty() && targetPath.startsWith(rootPath + File.separator))
                ) {
                    return "private_data_dir_uri"
                }
            }
            null
        } catch (_: Exception) {
            "unresolvable_file_path"
        }
    }

    fun isZipMagic(head: ByteArray): Boolean {
        if (head.size < 4) {
            return false
        }
        if (head[0] != 0x50.toByte() || head[1] != 0x4B.toByte()) {
            return false
        }
        val b2 = head[2].toInt() and 0xFF
        val b3 = head[3].toInt() and 0xFF
        return (b2 == 0x03 && b3 == 0x04) || (b2 == 0x05 && b3 == 0x06) || (b2 == 0x07 && b3 == 0x08)
    }

    // Only verified 4-byte ZIP magic unlocks the 256 MiB (save) or 512 MiB (mod) cap.
    fun maxBytesForHead(head: ByteArray, mode: ImportMode = ImportMode.SAVE): Long {
        if (mode == ImportMode.MOD) {
            return if (isZipMagic(head)) MAX_MOD_ZIP_BYTES else 0L
        }
        return if (isZipMagic(head)) MAX_SINGLE_ZIP_BYTES else MAX_SINGLE_SAVE_BYTES
    }

    fun mimeTypeForExportName(displayName: String): String {
        val lower = displayName.lowercase(Locale.ROOT).trim()
        return when {
            lower.endsWith(".json") -> "application/json"
            lower.endsWith(".zip") -> "application/zip"
            lower.endsWith(".sav") || lower.endsWith(".rpgsave") -> "application/octet-stream"
            else -> "application/octet-stream"
        }
    }

    private fun normalizeZipEntryName(rawName: String): String = rawName.replace('\\', '/')

    // CERT IDS04-J preflight: verify entry count, CD/LFH name parity, canonical containment, and true streamed uncompressed bytes.
    fun validateZipArchiveSafety(zipFile: File): String? {
        if (!zipFile.isFile) {
            return "zip_file_missing"
        }
        val virtualRoot = File(zipFile.parentFile ?: File("."), "__zip_probe__")
        val buffer = ByteArray(16 * 1024)
        var entryCount = 0
        var totalUncompressed = 0L

        return try {
            // Pass 1: inspect Central Directory via ZipFile, streaming true entry bytes rather than trusting cdEntry.size.
            var cdEntryCount = 0
            var cdTotalUncompressed = 0L
            val cdEntryNameCounts = HashMap<String, Int>()
            ZipFile(zipFile).use { zf ->
                val entries = zf.entries()
                while (entries.hasMoreElements()) {
                    val cdEntry = entries.nextElement()
                    cdEntryCount++
                    if (cdEntryCount > MAX_ZIP_ENTRIES) {
                        return "zip_entry_count_exceeded"
                    }
                    val cdName = cdEntry.name.orEmpty()
                    if (!isSafeZipEntryPath(cdName, virtualRoot, cdEntry.isDirectory)) {
                        return "zip_slip_path"
                    }
                    val normalizedCdName = normalizeZipEntryName(cdName)
                    cdEntryNameCounts[normalizedCdName] = (cdEntryNameCounts[normalizedCdName] ?: 0) + 1

                    val declared = cdEntry.size
                    if (declared > MAX_ZIP_TOTAL_UNCOMPRESSED_BYTES) {
                        return "zip_bomb_uncompressed_limit"
                    }
                    var cdEntryUncompressed = 0L
                    val cdStream = zf.getInputStream(cdEntry) ?: return "zip_invalid_archive"
                    cdStream.use { stream ->
                        while (true) {
                            val read = stream.read(buffer)
                            if (read <= 0) {
                                break
                            }
                            cdEntryUncompressed += read.toLong()
                            if (cdEntryUncompressed > MAX_ZIP_TOTAL_UNCOMPRESSED_BYTES) {
                                return "zip_bomb_uncompressed_limit"
                            }
                            cdTotalUncompressed += read.toLong()
                            if (cdTotalUncompressed > MAX_ZIP_TOTAL_UNCOMPRESSED_BYTES) {
                                return "zip_bomb_uncompressed_limit"
                            }
                        }
                    }
                }
            }
            if (cdEntryCount == 0) {
                return "zip_empty_archive"
            }

            // Pass 2: stream Local File Headers sequentially and require exact LFH/CD entry name set & count parity.
            val lfhEntryNameCounts = HashMap<String, Int>()
            ZipInputStream(BufferedInputStream(FileInputStream(zipFile))).use { zis ->
                while (true) {
                    val entry = zis.nextEntry ?: break
                    entryCount++
                    if (entryCount > MAX_ZIP_ENTRIES) {
                        return "zip_entry_count_exceeded"
                    }
                    val rawEntryName = entry.name.orEmpty()
                    if (!isSafeZipEntryPath(rawEntryName, virtualRoot, entry.isDirectory)) {
                        return "zip_slip_path"
                    }
                    val normalizedLfhName = normalizeZipEntryName(rawEntryName)
                    if (normalizedLfhName !in cdEntryNameCounts) {
                        return "zip_cd_mismatch"
                    }
                    lfhEntryNameCounts[normalizedLfhName] = (lfhEntryNameCounts[normalizedLfhName] ?: 0) + 1

                    var entryUncompressed = 0L
                    while (true) {
                        val read = zis.read(buffer)
                        if (read <= 0) {
                            break
                        }
                        entryUncompressed += read.toLong()
                        if (entryUncompressed > MAX_ZIP_TOTAL_UNCOMPRESSED_BYTES) {
                            return "zip_bomb_uncompressed_limit"
                        }
                        totalUncompressed += read.toLong()
                        if (totalUncompressed > MAX_ZIP_TOTAL_UNCOMPRESSED_BYTES) {
                            return "zip_bomb_uncompressed_limit"
                        }
                    }
                    zis.closeEntry()
                }
            }
            if (entryCount == 0) {
                "zip_empty_archive"
            } else if (entryCount != cdEntryCount || lfhEntryNameCounts != cdEntryNameCounts) {
                "zip_cd_mismatch"
            } else {
                null
            }
        } catch (_: Exception) {
            "zip_invalid_archive"
        }
    }

    // Mod ZIPs are mounted read-only on demand without full extraction; fast-check Central Directory metadata only.
    fun validateModZipArchiveSafety(zipFile: File): String? {
        if (!zipFile.isFile) {
            return "zip_file_missing"
        }
        val fileLen = zipFile.length()
        if (fileLen <= 0L) {
            return "zip_empty_archive"
        }
        if (fileLen > MAX_MOD_ZIP_BYTES) {
            return "zip_size_exceeded"
        }
        val head = ByteArray(4)
        val headRead = try {
            FileInputStream(zipFile).use { it.read(head) }
        } catch (_: Exception) {
            -1
        }
        if (headRead < 4 || !isZipMagic(head)) {
            return "zip_not_zip_magic"
        }

        val virtualRoot = File(zipFile.parentFile ?: File("."), "__zip_probe__")
        return try {
            var cdEntryCount = 0
            ZipFile(zipFile).use { zf ->
                val entries = zf.entries()
                while (entries.hasMoreElements()) {
                    val cdEntry = entries.nextElement()
                    cdEntryCount++
                    if (cdEntryCount > MAX_MOD_ZIP_ENTRIES) {
                        return "zip_entry_count_exceeded"
                    }
                    val cdName = cdEntry.name.orEmpty()
                    if (!isSafeZipEntryPath(cdName, virtualRoot, cdEntry.isDirectory)) {
                        return "zip_slip_path"
                    }
                }
            }
            if (cdEntryCount == 0) {
                "zip_empty_archive"
            } else {
                null
            }
        } catch (_: Exception) {
            "zip_invalid_archive"
        }
    }

    fun formatStagingErrorReason(code: String, mode: ImportMode = ImportMode.SAVE): String {
        val maxMiB = if (mode == ImportMode.MOD) MAX_MOD_ZIP_BYTES / (1024L * 1024L) else MAX_SINGLE_ZIP_BYTES / (1024L * 1024L)
        return when (code) {
            "zip_not_zip_magic" -> "不是有效的 .zip 压缩包"
            "zip_slip_path" -> "压缩包包含非法路径"
            "zip_entry_count_exceeded" -> "压缩包条目数量超过安全上限"
            "zip_size_exceeded" -> "文件超过 $maxMiB MiB 上限"
            "zip_empty_archive" -> "压缩包为空"
            "zip_bomb_uncompressed_limit" -> "压缩包解压体积超过安全上限"
            "zip_cd_mismatch" -> "压缩包目录头与文件头不一致"
            else -> "压缩包已损坏或格式无效 ($code)"
        }
    }

    internal fun isSafeZipEntryPath(rawName: String, virtualRoot: File, isDirectory: Boolean): Boolean {
        if (rawName.isEmpty() || rawName.indexOf('\u0000') >= 0) {
            return false
        }
        if (rawName.startsWith("/") || rawName.startsWith("\\")) {
            return false
        }
        if (rawName.length >= 2 && rawName[1] == ':') {
            return false
        }
        val normalized = rawName.replace('\\', '/')
        val segments = normalized.split('/')
        if (segments.any { it == ".." }) {
            return false
        }
        val probe = File(virtualRoot, normalized)
        if (isDirectory && probe.canonicalPath.trimEnd(File.separatorChar) == virtualRoot.canonicalPath.trimEnd(File.separatorChar)) {
            return false
        }
        return isWithinDirectory(probe, virtualRoot)
    }

    fun hasEnoughDiskSpace(
        availableBytes: Long,
        declaredSizeBytes: Long,
        mode: ImportMode = ImportMode.SAVE,
    ): Boolean {
        if (availableBytes < 0L) {
            return false
        }
        if (declaredSizeBytes <= 0L) {
            // Unknown-length Mod archives may still reach the Mod ZIP ceiling, so reserve that headroom too.
            val floor = if (mode == ImportMode.MOD) MIN_FREE_BYTES_UNKNOWN_SIZE_MOD else MIN_FREE_BYTES_UNKNOWN_SIZE
            return availableBytes >= floor
        }
        val required = if (mode == ImportMode.MOD) {
            declaredSizeBytes + (declaredSizeBytes / 4L) + if (declaredSizeBytes % 4L != 0L) 1L else 0L
        } else {
            (declaredSizeBytes / 2L) * 5L + if (declaredSizeBytes % 2L == 1L) 3L else 0L
        }
        return availableBytes >= required
    }

    fun detectMagic(head: ByteArray, displayName: String): String {
        if (head.isEmpty()) {
            return "unknown"
        }
        if (isZipMagic(head)) {
            return "zip"
        }

        var idx = 0
        if (head.size >= 3 &&
            head[0] == 0xEF.toByte() &&
            head[1] == 0xBB.toByte() &&
            head[2] == 0xBF.toByte()
        ) {
            idx = 3
        }
        while (idx < head.size) {
            val b = head[idx].toInt() and 0xFF
            if (b == 0x20 || b == 0x09 || b == 0x0A || b == 0x0D) {
                idx++
                continue
            }
            if (b == 0x7B || b == 0x5B) {
                return "json_text"
            }
            break
        }

        if (looksLikeWolfSavHead(head)) {
            return "wolf_sav"
        }

        val lowerName = displayName.lowercase(Locale.ROOT)
        if (isPureBase64OrText(head)) {
            val asciiHead = String(head, Charsets.US_ASCII).trimStart()
            if (lowerName.endsWith(".rpgsave") || asciiHead.startsWith("N4Ig")) {
                return "hbox_rpgsave"
            }
        }
        return "unknown"
    }

    private fun isPureBase64OrText(buf: ByteArray): Boolean {
        if (buf.isEmpty()) {
            return false
        }
        for (raw in buf) {
            val b = raw.toInt() and 0xFF
            val isAlnum = (b in 0x30..0x39) || (b in 0x41..0x5A) || (b in 0x61..0x7A)
            val isB64Sym = b == 0x2B || b == 0x2F || b == 0x3D || b == 0x2D || b == 0x5F
            val isWs = b == 0x20 || b == 0x09 || b == 0x0A || b == 0x0D
            if (!isAlnum && !isB64Sym && !isWs) {
                return false
            }
        }
        return true
    }

    // WOLF .sav encrypts byte 0x14 (StartByte = 0x19) via 3 LCG passes seeded by raw[0], raw[3], raw[9].
    private fun looksLikeWolfSavHead(head: ByteArray): Boolean {
        if (head.size <= 0x14 || isPureBase64OrText(head)) {
            return false
        }
        var dec20 = head[0x14].toInt() and 0xFF
        val seeds = intArrayOf(
            head[0].toInt() and 0xFF,
            head[3].toInt() and 0xFF,
            head[9].toInt() and 0xFF,
        )
        for (seedByte in seeds) {
            val state = (seedByte.toLong() * 214013L + 2531011L) and 0xFFFFFFFFL
            val randVal = ((state ushr 16) and 0x7FFFL).toInt()
            dec20 = dec20 xor ((randVal ushr 12) and 0xFF)
        }
        return dec20 == 0x19
    }

    fun batchToJsonObject(batch: ImportBatchPayload): JSONObject {
        val obj = JSONObject()
        obj.put("schema_version", batch.schemaVersion)
        obj.put("batch_id", batch.batchId)
        obj.put("source", batch.source)
        obj.put("timestamp_utc_ms", batch.timestampUtcMs)

        val filesArr = JSONArray()
        for (entry in batch.files) {
            val fObj = JSONObject()
            fObj.put("staging_path", entry.stagingPath)
            fObj.put("display_name", entry.displayName)
            fObj.put("declared_mime", entry.declaredMime)
            fObj.put("detected_magic", entry.detectedMagic)
            fObj.put("size_bytes", entry.sizeBytes)
            fObj.put("sha256", entry.sha256)
            filesArr.put(fObj)
        }
        obj.put("files", filesArr)

        val warningsArr = JSONArray()
        for (warning in batch.warnings) {
            warningsArr.put(warning)
        }
        obj.put("warnings", warningsArr)
        return obj
    }

    fun batchesToJsonArrayString(batches: List<ImportBatchPayload>): String {
        val arr = JSONArray()
        for (batch in batches) {
            arr.put(batchToJsonObject(batch))
        }
        return arr.toString()
    }

    fun parseBatchesJson(rawJson: String): MutableList<ImportBatchPayload> {
        val result = mutableListOf<ImportBatchPayload>()
        val trimmed = rawJson.trim()
        if (trimmed.isEmpty()) {
            return result
        }
        val arr = when {
            trimmed.startsWith("[") -> JSONArray(trimmed)
            trimmed.startsWith("{") -> {
                val root = JSONObject(trimmed)
                root.optJSONArray("batches") ?: JSONArray().apply { put(root) }
            }
            else -> return result
        }
        for (i in 0 until arr.length()) {
            val obj = arr.optJSONObject(i) ?: continue
            val batchId = obj.optString("batch_id", "").trim()
            if (batchId.isEmpty()) {
                continue
            }
            val files = mutableListOf<StagedFileEntry>()
            val filesArr = obj.optJSONArray("files")
            if (filesArr != null) {
                for (j in 0 until filesArr.length()) {
                    val fObj = filesArr.optJSONObject(j) ?: continue
                    files.add(
                        StagedFileEntry(
                            stagingPath = fObj.optString("staging_path", ""),
                            displayName = fObj.optString("display_name", ""),
                            declaredMime = fObj.optString("declared_mime", "application/octet-stream"),
                            detectedMagic = fObj.optString("detected_magic", "unknown"),
                            sizeBytes = fObj.optLong("size_bytes", 0L),
                            sha256 = fObj.optString("sha256", ""),
                        )
                    )
                }
            }
            val warnings = mutableListOf<String>()
            val warnArr = obj.optJSONArray("warnings")
            if (warnArr != null) {
                for (k in 0 until warnArr.length()) {
                    val w = warnArr.optString(k, "")
                    if (w.isNotEmpty()) {
                        warnings.add(w)
                    }
                }
            }
            result.add(
                ImportBatchPayload(
                    schemaVersion = obj.optInt("schema_version", SCHEMA_VERSION),
                    batchId = batchId,
                    source = obj.optString("source", "unknown"),
                    timestampUtcMs = obj.optLong("timestamp_utc_ms", 0L),
                    files = files,
                    warnings = warnings,
                )
            )
        }
        return result
    }

    fun isSafeBatchId(batchId: String): Boolean {
        if (batchId.isBlank() || batchId.length > 96) {
            return false
        }
        if (batchId == "." || batchId == ".." || batchId.contains("..")) {
            return false
        }
        for (ch in batchId) {
            val ok = (ch in 'a'..'z') || (ch in 'A'..'Z') || (ch in '0'..'9') || ch == '-' || ch == '_'
            if (!ok) {
                return false
            }
        }
        return true
    }

    fun atomicWriteText(targetFile: File, content: String) {
        val parent = targetFile.parentFile
        if (parent != null && !parent.exists()) {
            parent.mkdirs()
        }
        val tmpFile = File(targetFile.parentFile, "${targetFile.name}.tmp.${System.nanoTime()}")
        try {
            FileOutputStream(tmpFile).use { fos ->
                fos.write(content.toByteArray(Charsets.UTF_8))
                fos.fd.sync()
            }
            if (!tmpFile.renameTo(targetFile)) {
                if (targetFile.exists()) {
                    targetFile.delete()
                }
                if (!tmpFile.renameTo(targetFile)) {
                    FileInputStream(tmpFile).use { input ->
                        FileOutputStream(targetFile).use { out ->
                            val buf = ByteArray(8192)
                            while (true) {
                                val read = input.read(buf)
                                if (read <= 0) break
                                out.write(buf, 0, read)
                            }
                            out.fd.sync()
                        }
                    }
                }
            }
        } finally {
            if (tmpFile.exists()) {
                tmpFile.delete()
            }
        }
    }

    /** Isolates each sharesheet export under a UUID directory so FileProvider preserves the exact DISPLAY_NAME. */
    internal fun prepareSharesheetStagedFile(
        exportsDir: File,
        safeName: String,
        batchId: String = UUID.randomUUID().toString(),
    ): File? {
        if (!isSafeBatchId(batchId)) {
            return null
        }
        if (!exportsDir.exists() && !exportsDir.mkdirs() && !exportsDir.isDirectory) {
            return null
        }
        val exportBatchDir = File(exportsDir, batchId)
        if (!isWithinDirectory(exportBatchDir, exportsDir)) {
            return null
        }
        if (!exportBatchDir.mkdirs() && !exportBatchDir.isDirectory) {
            return null
        }
        val stagedFile = File(exportBatchDir, safeName)
        if (!isWithinDirectory(stagedFile, exportBatchDir)) {
            return null
        }
        return stagedFile
    }

    internal fun cleanupExpiredSaveExports(
        exportsDir: File,
        maxAgeMs: Long,
        nowMs: Long = System.currentTimeMillis(),
    ) {
        val cutoff = nowMs - maxAgeMs
        val children = exportsDir.listFiles() ?: return
        for (child in children) {
            if (child.lastModified() >= cutoff) {
                continue
            }
            if (child.isDirectory) {
                runCatching { child.deleteRecursively() }
            } else if (child.isFile) {
                runCatching { child.delete() }
            }
        }
    }
}
