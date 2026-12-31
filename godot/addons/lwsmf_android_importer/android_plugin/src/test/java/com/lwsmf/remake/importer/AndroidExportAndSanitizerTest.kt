package com.lwsmf.remake.importer

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.net.URI
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class AndroidExportAndSanitizerTest {
    private fun destinationError(raw: String, hasWriteGrant: () -> Boolean): String? {
        val uri = URI(raw)
        return AndroidExportHelpers.exportDestinationError(
            uri.scheme, uri.authority, "com.lwsmf.remake", setOf("private.alias"), hasWriteGrant,
        )
    }

    @Test
    fun exportRejectsNonContentAndSelfProvidersBeforeCheckingPermission() {
        val userSeparator = '@'
        for (raw in listOf(
            "file:///storage/emulated/0/Download/save.json",
            "https://example.org/save.json",
            "content:///missing-authority",
            "content://com.lwsmf.remake/save",
            "content://COM.LWSMF.REMAKE.saveshare.fileprovider/save",
            "content://0${userSeparator}com.lwsmf.remake.fileprovider/save",
            "content://private.alias/save",
        )) {
            assertFalse(raw, destinationError(raw) { error("unexpected permission check") }.isNullOrBlank())
        }
    }

    @Test
    fun exportRequiresWriteGrantForExternalDocument() {
        val destination = "content://com.android.externalstorage.documents/document/primary%3ADownload%2Fsave.json"
        assertTrue(destinationError(destination) { false }?.contains("写入权限") == true)
        assertNull(destinationError(destination) { true })
    }

    @Test
    fun exportDoesNotRetryPermissionFailuresWithAnotherMode() {
        val attempted = mutableListOf<String>()
        try {
            AndroidExportHelpers.openOutputStreamWithFallback { mode ->
                attempted.add(mode)
                throw SecurityException()
            }
            fail("Expected the provider's permission failure")
        } catch (_: SecurityException) {
            assertEquals(listOf("wt"), attempted)
        }
    }

    private fun assertValidUtf16AndUtf8(value: String, maxUtf8Bytes: Int) {
        val utf8 = value.toByteArray(Charsets.UTF_8)
        assertTrue("UTF-8 byte length ${utf8.size} exceeds $maxUtf8Bytes", utf8.size <= maxUtf8Bytes)
        assertEquals(value, String(utf8, Charsets.UTF_8))
        assertFalse(value.contains('\uFFFD'))

        var i = 0
        while (i < value.length) {
            val ch = value[i]
            if (Character.isHighSurrogate(ch)) {
                assertTrue("Unpaired high surrogate at index $i", i + 1 < value.length && Character.isLowSurrogate(value[i + 1]))
                i += 2
            } else {
                assertFalse("Unpaired low surrogate at index $i", Character.isLowSurrogate(ch))
                i += 1
            }
        }
    }

    @Test
    fun sanitizeDisplayNameTruncatesCjkAndEmojiByUtf8BytesPreservingExtension() {
        val cjkRaw = "存档文件".repeat(30) + ".rpgsave" // 120 CJK chars = 360 UTF-8 bytes + 8 bytes ext
        val sanitizedCjk = StagingSecurityPolicy.sanitizeDisplayName(cjkRaw, 0, null)
        assertValidUtf16AndUtf8(sanitizedCjk, 200)
        assertTrue(sanitizedCjk.endsWith(".rpgsave"))
        assertTrue(sanitizedCjk.toByteArray(Charsets.UTF_8).size in 197..200)

        val emojiRaw = "\uD83D\uDE00".repeat(80) + ".sav" // 80 4-byte emojis = 320 UTF-8 bytes + 4 bytes ext
        val sanitizedEmoji = StagingSecurityPolicy.sanitizeDisplayName(emojiRaw, 0, null)
        assertValidUtf16AndUtf8(sanitizedEmoji, 200)
        assertTrue(sanitizedEmoji.endsWith(".sav"))
        assertEquals(200, sanitizedEmoji.toByteArray(Charsets.UTF_8).size)

        val mixedRaw = ("测试\uD83C\uDF1F" + "a").repeat(40) + ".json"
        val sanitizedMixed = StagingSecurityPolicy.sanitizeDisplayName(mixedRaw, 0, null)
        assertValidUtf16AndUtf8(sanitizedMixed, 200)
        assertTrue(sanitizedMixed.endsWith(".json"))

        // Unpaired surrogates in short inputs are stripped cleanly as well.
        val brokenInput = "save_\uD83D_01.sav"
        val sanitizedBroken = StagingSecurityPolicy.sanitizeDisplayName(brokenInput, 0, null)
        assertValidUtf16AndUtf8(sanitizedBroken, 200)
        assertEquals("save__01.sav", sanitizedBroken)
    }

    @Test
    fun openOutputStreamWithFallbackFallsBackToWriteWhenWtThrowsOrReturnsNull() {
        val attemptedModesThrow = mutableListOf<String>()
        val fallbackOut = ByteArrayOutputStream()
        val chosenFromThrow = AndroidExportHelpers.openOutputStreamWithFallback { mode ->
            attemptedModesThrow.add(mode)
            if (mode == "wt") {
                throw FileNotFoundException("Unsupported mode: wt")
            }
            fallbackOut
        }
        assertEquals(listOf("wt", "w"), attemptedModesThrow)
        assertSame(fallbackOut, chosenFromThrow)

        val attemptedModesNull = mutableListOf<String>()
        val fallbackOut2 = ByteArrayOutputStream()
        val chosenFromNull = AndroidExportHelpers.openOutputStreamWithFallback { mode ->
            attemptedModesNull.add(mode)
            if (mode == "wt") null else fallbackOut2
        }
        assertEquals(listOf("wt", "w"), attemptedModesNull)
        assertSame(fallbackOut2, chosenFromNull)

        try {
            AndroidExportHelpers.openOutputStreamWithFallback { null }
            fail("Expected IllegalStateException when both wt and w return null")
        } catch (expected: IllegalStateException) {
            assertTrue(expected.message!!.contains("null"))
        }
    }

    @Test
    fun tryResolveCanonicalSourcePathCatchesIoExceptionWithoutThrowing() {
        var capturedError: String? = null
        val resolved = AndroidExportHelpers.tryResolveCanonicalSourcePath(
            sourceFile = File("SaveData01.sav"),
            canonicalizer = { throw IOException("simulated canonicalPath failure") },
            onError = { capturedError = it },
        )
        assertNull(resolved)
        assertTrue(capturedError != null && capturedError!!.contains("simulated canonicalPath failure"))

        var okError: String? = null
        val okPath = AndroidExportHelpers.tryResolveCanonicalSourcePath(
            sourceFile = File("SaveData01.sav"),
            canonicalizer = { "/cache/SaveData01.sav" },
            onError = { okError = it },
        )
        assertEquals("/cache/SaveData01.sav", okPath)
        assertNull(okError)
    }

    @Test
    fun resolveAllowedExportSourceEnforcesAllowedDirectoryBoundary() {
        val sandbox = java.nio.file.Files.createTempDirectory("lwsmf_android_export_bound_").toFile()
        try {
            val filesDir = File(sandbox, "files").apply { mkdirs() }
            val cacheDir = File(sandbox, "cache").apply { mkdirs() }
            val siblingEvilDir = File(sandbox, "files_evil").apply { mkdirs() }

            val validSave = File(filesDir, "exports/save_01.json").apply {
                parentFile?.mkdirs()
                writeText("{\"slot\":1}")
            }
            val emptySave = File(cacheDir, "empty.json").apply { writeText("") }
            val siblingSave = File(siblingEvilDir, "leak.json").apply { writeText("secret") }
            val traversalPath = File(filesDir, "../files_evil/leak.json").path

            var err: String? = null
            val ok = AndroidExportHelpers.resolveAllowedExportSource(
                sourcePath = validSave.path,
                allowedRoots = listOf(filesDir, cacheDir, null),
                onError = { err = it },
            )
            assertEquals(validSave.canonicalFile, ok)
            assertNull(err)

            err = null
            assertNull(
                AndroidExportHelpers.resolveAllowedExportSource(
                    sourcePath = siblingSave.path,
                    allowedRoots = listOf(filesDir, cacheDir),
                    onError = { err = it },
                ),
            )
            assertTrue(err != null && err!!.contains("越界"))

            err = null
            assertNull(
                AndroidExportHelpers.resolveAllowedExportSource(
                    sourcePath = traversalPath,
                    allowedRoots = listOf(filesDir, cacheDir),
                    onError = { err = it },
                ),
            )
            assertTrue(err != null && err!!.contains("越界"))

            err = null
            assertNull(
                AndroidExportHelpers.resolveAllowedExportSource(
                    sourcePath = emptySave.path,
                    allowedRoots = listOf(filesDir, cacheDir),
                    onError = { err = it },
                ),
            )
            assertTrue(err != null && err!!.contains("不存在或为空"))
        } finally {
            sandbox.deleteRecursively()
        }
    }

    @Test
    fun uriStagingImporterQuotaEnforcesMaxBatchesAndTotalBytes() {
        val stagingRoot = java.nio.file.Files.createTempDirectory("lwsmf_android_quota_").toFile()
        try {
            val indexFile = File(stagingRoot, "pending_imports.json")
            fun makePayload(id: String) = StagingSecurityPolicy.ImportBatchPayload(
                batchId = id,
                source = "android_share",
                timestampUtcMs = 1L,
                files = listOf(
                    StagingSecurityPolicy.StagedFileEntry(
                        stagingPath = File(stagingRoot, "$id/save.json").path,
                        displayName = "save.json",
                        declaredMime = "application/json",
                        detectedMagic = "json",
                        sizeBytes = 1024L,
                        sha256 = "0".repeat(64),
                    ),
                ),
                warnings = emptyList(),
            )

            assertNull(
                UriStagingImporter.appendBatchWithQuotaLocked(
                    indexFile = indexFile,
                    stagingRoot = stagingRoot,
                    payload = makePayload("b1"),
                    newBatchBytes = 1024L,
                    maxPendingBatches = 2,
                    maxTotalStagingBytes = 4096L,
                ),
            )
            assertNull(
                UriStagingImporter.appendBatchWithQuotaLocked(
                    indexFile = indexFile,
                    stagingRoot = stagingRoot,
                    payload = makePayload("b2"),
                    newBatchBytes = 1024L,
                    maxPendingBatches = 2,
                    maxTotalStagingBytes = 4096L,
                ),
            )
            val batchCapErr = UriStagingImporter.appendBatchWithQuotaLocked(
                indexFile = indexFile,
                stagingRoot = stagingRoot,
                payload = makePayload("b3"),
                newBatchBytes = 1024L,
                maxPendingBatches = 2,
                maxTotalStagingBytes = 4096L,
            )
            assertTrue(batchCapErr != null && batchCapErr.contains("上限"))

            val byteCapErr = UriStagingImporter.appendBatchWithQuotaLocked(
                indexFile = indexFile,
                stagingRoot = stagingRoot,
                payload = makePayload("b4"),
                newBatchBytes = 8192L,
                maxPendingBatches = 10,
                maxTotalStagingBytes = 4096L,
            )
            assertTrue(byteCapErr != null && byteCapErr.contains("暂存空间"))
        } finally {
            stagingRoot.deleteRecursively()
        }
    }

    @Test
    fun precheckAndStageBatchLeavesZeroFilesWhenOverBatchOrByteQuota() {
        val stagingRoot = java.nio.file.Files.createTempDirectory("lwsmf_android_precheck_").toFile()
        try {
            val indexFile = File(stagingRoot, "pending_imports.json")
            val existingPayload = StagingSecurityPolicy.ImportBatchPayload(
                batchId = "existing-1",
                source = "android_share",
                timestampUtcMs = 1L,
                files = listOf(
                    StagingSecurityPolicy.StagedFileEntry(
                        stagingPath = File(stagingRoot, "existing-1/save.json").path,
                        displayName = "save.json",
                        declaredMime = "application/json",
                        detectedMagic = "json_text",
                        sizeBytes = 3000L,
                        sha256 = "0".repeat(64),
                    ),
                ),
                warnings = emptyList(),
            )
            val existingDir = File(stagingRoot, "existing-1").apply { mkdirs() }
            File(existingDir, "save.json").writeBytes(ByteArray(3000) { 0x41 })
            StagingSecurityPolicy.atomicWriteText(
                indexFile,
                StagingSecurityPolicy.batchesToJsonArrayString(listOf(existingPayload)),
            )

            // Batch count already at limit: stageBatch must not be invoked and no new file/dir created.
            var stageInvoked = false
            val batchCapOutcome = UriStagingImporter.precheckAndStageBatch(
                indexFile = indexFile,
                stagingRoot = stagingRoot,
                declaredIncomingBytes = 100L,
                maxPendingBatches = 1,
                maxTotalStagingBytes = 8192L,
                stageBatch = {
                    stageInvoked = true
                    null
                },
            )
            assertNull(batchCapOutcome.batch)
            assertTrue(batchCapOutcome.errorMessage.contains("上限"))
            assertFalse(stageInvoked)
            assertEquals(setOf("pending_imports.json", "existing-1"), stagingRoot.list()?.toSet())

            // Byte quota would be exceeded: stageBatch must not be invoked and no new file/dir created.
            stageInvoked = false
            val byteCapOutcome = UriStagingImporter.precheckAndStageBatch(
                indexFile = indexFile,
                stagingRoot = stagingRoot,
                declaredIncomingBytes = 2000L,
                maxPendingBatches = 5,
                maxTotalStagingBytes = 4096L,
                stageBatch = {
                    stageInvoked = true
                    null
                },
            )
            assertNull(byteCapOutcome.batch)
            assertTrue(byteCapOutcome.errorMessage.contains("暂存空间"))
            assertFalse(stageInvoked)
            assertEquals(setOf("pending_imports.json", "existing-1"), stagingRoot.list()?.toSet())

            // Unknown declared size fits under precheck, but if actual written batch exceeds cap on commit it is cleaned up.
            var remainingSeen = -1L
            val raceOutcome = UriStagingImporter.precheckAndStageBatch(
                indexFile = indexFile,
                stagingRoot = stagingRoot,
                declaredIncomingBytes = 0L,
                maxPendingBatches = 5,
                maxTotalStagingBytes = 4096L,
                stageBatch = { remaining ->
                    remainingSeen = remaining
                    val dir = File(stagingRoot, "overflow-batch").apply { mkdirs() }
                    File(dir, "big.bin").writeBytes(ByteArray(2000) { 0x42 })
                    dir to existingPayload.copy(batchId = "overflow-batch")
                },
            )
            assertEquals(1096L, remainingSeen)
            assertNull(raceOutcome.batch)
            assertTrue(raceOutcome.errorMessage.contains("暂存空间"))
            assertFalse(File(stagingRoot, "overflow-batch").exists())
            assertEquals(setOf("pending_imports.json", "existing-1"), stagingRoot.list()?.toSet())
        } finally {
            stagingRoot.deleteRecursively()
        }
    }

    @Test
    fun validateExportSourceAndSpaceReusesPathBoundaryAndChecksFreeSpace() {
        val sandbox = java.nio.file.Files.createTempDirectory("lwsmf_android_export_space_").toFile()
        try {
            val filesDir = File(sandbox, "files").apply { mkdirs() }
            val outsideDir = File(sandbox, "outside").apply { mkdirs() }
            val validFile = File(filesDir, "save_01.json").apply { writeBytes(ByteArray(1024) { 0x7B }) }
            val outsideFile = File(outsideDir, "secret.json").apply { writeBytes(ByteArray(64) { 0x7B }) }

            var err: String? = null
            assertNull(
                AndroidExportHelpers.validateExportSourceAndSpace(
                    sourcePath = outsideFile.path,
                    allowedRoots = listOf(filesDir),
                    availableBytes = 10_000L,
                    onError = { err = it },
                ),
            )
            assertTrue(err != null && err!!.contains("越界"))

            err = null
            assertNull(
                AndroidExportHelpers.validateExportSourceAndSpace(
                    sourcePath = validFile.path,
                    allowedRoots = listOf(filesDir),
                    availableBytes = 1023L,
                    onError = { err = it },
                ),
            )
            assertTrue(err != null && err!!.contains("空间不足"))

            err = null
            assertEquals(
                validFile.canonicalFile,
                AndroidExportHelpers.validateExportSourceAndSpace(
                    sourcePath = validFile.path,
                    allowedRoots = listOf(filesDir),
                    availableBytes = 1024L,
                    onError = { err = it },
                ),
            )
            assertNull(err)

            assertFalse(AndroidExportHelpers.hasEnoughSpaceForExport(-1L, 100L))
            assertFalse(AndroidExportHelpers.hasEnoughSpaceForExport(100L, 0L))
            assertTrue(AndroidExportHelpers.hasEnoughSpaceForExport(100L, 100L))
        } finally {
            sandbox.deleteRecursively()
        }
    }

    @Test
    fun androidLanIpResolverCallbackRaceGuardIsProtectedByMonitorLock() {
        val gen1 = AndroidLanIpResolver.beginMonitorSessionForTest()
        assertTrue(AndroidLanIpResolver.tryApplyLinkPropertiesForGeneration(gen1, "net-1", listOf("192.168.1.50")))
        assertEquals(mapOf("net-1" to listOf("192.168.1.50")), AndroidLanIpResolver.snapshotCachedWifiAddressesForTest())

        // Coordinate an in-flight callback holding monitorLock while stop/end waits on monitorLock.
        val enteredLock = CountDownLatch(1)
        val allowExitLock = CountDownLatch(1)
        val pool = Executors.newFixedThreadPool(2)
        try {
            val callbackFuture = pool.submit<Boolean> {
                AndroidLanIpResolver.tryApplyLinkPropertiesForGeneration(
                    expectedGeneration = gen1,
                    networkKey = "net-1",
                    ipv4s = listOf("192.168.1.51"),
                    onInsideLock = {
                        enteredLock.countDown()
                        allowExitLock.await(5, TimeUnit.SECONDS)
                    },
                )
            }
            assertTrue(enteredLock.await(5, TimeUnit.SECONDS))

            val stopStarted = CountDownLatch(1)
            val stopFinished = CountDownLatch(1)
            val stopFuture = pool.submit {
                stopStarted.countDown()
                AndroidLanIpResolver.endMonitorSessionForTest()
                stopFinished.countDown()
            }
            assertTrue(stopStarted.await(5, TimeUnit.SECONDS))
            // endMonitorSessionForTest must wait on monitorLock until the active callback releases it.
            assertFalse(stopFinished.await(100, TimeUnit.MILLISECONDS))

            allowExitLock.countDown()
            assertTrue(callbackFuture.get(5, TimeUnit.SECONDS))
            stopFuture.get(5, TimeUnit.SECONDS)
            assertTrue(stopFinished.await(5, TimeUnit.SECONDS))

            // Cache must remain empty and any late callback for gen1 must be rejected.
            assertTrue(AndroidLanIpResolver.snapshotCachedWifiAddressesForTest().isEmpty())
            assertFalse(AndroidLanIpResolver.tryApplyLinkPropertiesForGeneration(gen1, "net-1", listOf("192.168.1.99")))
            assertFalse(AndroidLanIpResolver.tryHandleLostForGeneration(gen1, "net-1"))
            assertTrue(AndroidLanIpResolver.snapshotCachedWifiAddressesForTest().isEmpty())
        } finally {
            pool.shutdownNow()
            AndroidLanIpResolver.endMonitorSessionForTest()
        }
    }

    @Test
    fun pendingLocalExportStorePersistsAcrossActivityRecreationAndCleansUpOnConsume() {
        val sandbox = java.nio.file.Files.createTempDirectory("lwsmf_pending_export_").toFile()
        try {
            val storeFile = PendingLocalExportStore.storeFile(sandbox)
            val original = PendingLocalExport(
                sourcePath = File(sandbox, "save_01.json").path,
                safeName = "save_01.json",
                mimeType = "application/json",
            )
            PendingLocalExportStore.save(storeFile, original)
            assertTrue(storeFile.isFile)

            val restored = PendingLocalExportStore.consume(storeFile)
            assertEquals(original, restored)
            assertFalse(storeFile.exists())
            assertNull(PendingLocalExportStore.consume(storeFile))

            // Corrupt store payload returns null and still deletes the stale file.
            storeFile.writeText("{not-json")
            assertNull(PendingLocalExportStore.consume(storeFile))
            assertFalse(storeFile.exists())
        } finally {
            sandbox.deleteRecursively()
        }
    }

    @Test
    fun exportTokenSignalRoutingAndPendingStorePreserveTokens() {
        val sandbox = java.nio.file.Files.createTempDirectory("lwsmf_pending_token_").toFile()
        try {
            val storeFile = PendingLocalExportStore.storeFile(sandbox)
            val tokenized = PendingLocalExport(
                sourcePath = File(sandbox, "save_02.json").path,
                safeName = "save_02.json",
                mimeType = "application/json",
                exportToken = 42,
            )
            PendingLocalExportStore.save(storeFile, tokenized)
            val restored = PendingLocalExportStore.consume(storeFile)
            assertEquals(tokenized, restored)
            assertEquals(42, restored?.exportToken)

            // Legacy JSON without export_token defaults cleanly to -1.
            storeFile.writeText(
                """{"source_path":"/cache/save_03.json","safe_name":"save_03.json","mime_type":"application/json"}""",
            )
            val legacy = PendingLocalExportStore.consume(storeFile)
            assertEquals(-1, legacy?.exportToken)
        } finally {
            sandbox.deleteRecursively()
        }

        val okTok = AndroidExportHelpers.buildExportSignalEvent(
            succeeded = true,
            message = "已保存：/data/user/0/com.lwsmf.app/cache/save_01.json",
            exportToken = 17,
        )
        assertEquals("save_exported_with_token", okTok.signalName)
        assertTrue(okTok.tokenized)
        assertEquals(17, okTok.exportToken)
        assertFalse(okTok.message.contains("/data/user/0"))

        val failTok = AndroidExportHelpers.buildExportSignalEvent(
            succeeded = false,
            message = "写入失败：/storage/emulated/0/Download/a.zip",
            exportToken = 18,
        )
        assertEquals("save_export_failed_with_token", failTok.signalName)
        assertTrue(failTok.tokenized)
        assertEquals(18, failTok.exportToken)
        assertFalse(failTok.message.contains("/storage/emulated/0"))

        val okLegacy = AndroidExportHelpers.buildExportSignalEvent(true, "已保存", -1)
        assertEquals("save_exported", okLegacy.signalName)
        assertFalse(okLegacy.tokenized)
        assertEquals(-1, okLegacy.exportToken)

        val failLegacy = AndroidExportHelpers.buildExportSignalEvent(false, "已取消", 0)
        assertEquals("save_export_failed", failLegacy.signalName)
        assertFalse(failLegacy.tokenized)
        assertEquals(-1, failLegacy.exportToken)
    }
}
