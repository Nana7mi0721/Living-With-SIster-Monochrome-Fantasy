package com.lwsmf.remake.importer

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.io.IOException

class Round3AndroidAuditTest {
    @Rule
    @JvmField
    val tempFolder = TemporaryFolder()

    @Test
    fun redactDiagnosticPathsRedactsAppAndEmulatedStoragePaths() {
        assertEquals("", AndroidDiagnosticRedactor.redactPaths(null))
        assertEquals("", AndroidDiagnosticRedactor.redactPaths(""))

        val dataUserMsg = "写入目标文件失败：/data/user/0/com.lwsmf.remake/cache/save_exports/b1/Save01.sav (EACCES)"
        val redactedDataUser = AndroidDiagnosticRedactor.redactPaths(dataUserMsg)
        assertFalse(redactedDataUser.contains("/data/user/"))
        assertFalse(redactedDataUser.contains("com.lwsmf.remake"))
        assertEquals("写入目标文件失败：<APP_DIR>/cache/save_exports/b1/Save01.sav (EACCES)", redactedDataUser)

        val multiUserMsg = "open failed: '/data/user/10/com.lwsmf.remake'"
        assertEquals("open failed: '<APP_DIR>'", AndroidDiagnosticRedactor.redactPaths(multiUserMsg))

        val dataDataMsg = "open failed: /data/data/com.lwsmf.remake/files/SaveData01.sav: Permission denied"
        val redactedDataData = AndroidDiagnosticRedactor.redactPaths(dataDataMsg)
        assertFalse(redactedDataData.contains("/data/data/"))
        assertFalse(redactedDataData.contains("com.lwsmf.remake"))
        assertEquals("open failed: <APP_DIR>/files/SaveData01.sav: Permission denied", redactedDataData)

        val storageMsg = "保存至下载目录失败：/storage/emulated/0/Download/LWSMF/Save01.zip"
        val redactedStorage = AndroidDiagnosticRedactor.redactPaths(storageMsg)
        assertFalse(redactedStorage.contains("/storage/emulated/"))
        assertEquals("保存至下载目录失败：<STORAGE>/Download/LWSMF/Save01.zip", redactedStorage)

        val combined = "copy /data/user/0/com.lwsmf.remake/cache/a.sav -> /storage/emulated/10/Download/b.sav failed"
        val redactedCombined = AndroidDiagnosticRedactor.redactPaths(combined)
        assertEquals("copy <APP_DIR>/cache/a.sav -> <STORAGE>/Download/b.sav failed", redactedCombined)

        val safeMsg = "打开系统分享面板失败：SecurityException"
        assertEquals(safeMsg, AndroidDiagnosticRedactor.redactPaths(safeMsg))
    }

    @Test
    fun readBatchesLockedThrowsIoExceptionWithoutWipingExistingBatches() {
        val stagingDir = tempFolder.newFolder("import_staging")
        val indexFile = File(stagingDir, "pending_imports.json")

        val existingBatch = StagingSecurityPolicy.ImportBatchPayload(
            schemaVersion = StagingSecurityPolicy.SCHEMA_VERSION,
            batchId = "batch-existing-001",
            source = "android_share_trampoline",
            timestampUtcMs = 1_700_000_000_000L,
            files = listOf(
                StagingSecurityPolicy.StagedFileEntry(
                    stagingPath = "/tmp/staging/SaveData01.sav",
                    displayName = "SaveData01.sav",
                    declaredMime = "application/octet-stream",
                    detectedMagic = "wolf_sav",
                    sizeBytes = 1024L,
                    sha256 = "abc123",
                ),
            ),
            warnings = emptyList(),
        )
        StagingSecurityPolicy.atomicWriteText(
            indexFile,
            StagingSecurityPolicy.batchesToJsonArrayString(listOf(existingBatch)),
        )
        val originalJson = indexFile.readText(Charsets.UTF_8)

        try {
            UriStagingImporter.readBatchesLocked(indexFile) {
                throw IOException("simulated transient read I/O failure")
            }
            fail("Expected IOException from readBatchesLocked")
        } catch (expected: IOException) {
            assertTrue(expected.message!!.contains("simulated transient read I/O failure"))
        }

        val incomingBatch = existingBatch.copy(batchId = "batch-new-002")
        try {
            UriStagingImporter.appendBatchLocked(indexFile, incomingBatch) {
                throw IOException("simulated transient read I/O failure")
            }
            fail("Expected IOException from appendBatchLocked")
        } catch (expected: IOException) {
            assertTrue(expected.message!!.contains("simulated transient read I/O failure"))
        }

        // Verify the transient I/O error aborted the write and left pending_imports.json intact.
        assertEquals(originalJson, indexFile.readText(Charsets.UTF_8))
        val parsedAfterFailure = UriStagingImporter.readBatchesLocked(indexFile)
        assertEquals(1, parsedAfterFailure.size)
        assertEquals("batch-existing-001", parsedAfterFailure[0].batchId)
    }

    @Test
    fun readBatchesLockedResetsOnlyOnCorruptJsonException() {
        val stagingDir = tempFolder.newFolder("import_staging_corrupt")
        val indexFile = File(stagingDir, "pending_imports.json")
        StagingSecurityPolicy.atomicWriteText(indexFile, "{not-valid-json")

        val resetList = UriStagingImporter.readBatchesLocked(indexFile)
        assertTrue(resetList.isEmpty())

        val newBatch = StagingSecurityPolicy.ImportBatchPayload(
            schemaVersion = StagingSecurityPolicy.SCHEMA_VERSION,
            batchId = "batch-recovered-003",
            source = "android_oem_picker",
            timestampUtcMs = 1_700_000_000_123L,
            files = emptyList(),
            warnings = emptyList(),
        )
        UriStagingImporter.appendBatchLocked(indexFile, newBatch)

        val persisted = UriStagingImporter.readBatchesLocked(indexFile)
        assertEquals(1, persisted.size)
        assertEquals("batch-recovered-003", persisted[0].batchId)
    }
}
