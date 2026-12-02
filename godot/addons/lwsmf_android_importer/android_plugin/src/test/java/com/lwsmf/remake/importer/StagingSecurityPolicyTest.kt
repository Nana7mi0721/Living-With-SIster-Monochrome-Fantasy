package com.lwsmf.remake.importer

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

class StagingSecurityPolicyTest {
    @Rule
    @JvmField
    val tempFolder = TemporaryFolder()

    @Test
    fun sanitizeDisplayNameRejectsTraversalAndControlChars() {
        assertEquals("imported_1.dat", StagingSecurityPolicy.sanitizeDisplayName(null, 0, null))
        assertEquals("imported_1.dat", StagingSecurityPolicy.sanitizeDisplayName("..", 0, null))
        assertEquals("imported_2.zip", StagingSecurityPolicy.sanitizeDisplayName("../evil.sav", 1, "application/zip"))
        assertEquals("SaveData01.sav", StagingSecurityPolicy.sanitizeDisplayName("SaveData01.sav", 0, null))
        assertEquals("a_b_c.sav", StagingSecurityPolicy.sanitizeDisplayName("a<b\u0000c.sav", 0, null))
    }

    @Test
    fun isWithinDirectoryEnforcesCanonicalContainment() {
        val root = tempFolder.newFolder("staging")
        val inside = File(root, "batch-1/SaveData01.sav")
        inside.parentFile?.mkdirs()
        assertTrue(StagingSecurityPolicy.isWithinDirectory(inside, root))
        assertFalse(StagingSecurityPolicy.isWithinDirectory(root, root))
        assertFalse(StagingSecurityPolicy.isWithinDirectory(File(root, "../outside.sav"), root))
        // Guard against sibling prefix collision (e.g. staging_evil vs staging).
        val siblingPrefix = File(root.parentFile, "staging_evil/SaveData01.sav")
        siblingPrefix.parentFile?.mkdirs()
        assertFalse(StagingSecurityPolicy.isWithinDirectory(siblingPrefix, root))
    }

    @Test
    fun isUriBlockedRejectsSelfProviderAndPrivateDataDir() {
        val dataDir = tempFolder.newFolder("appdata")
        val cacheFile = File(dataDir, "cache/secret.sav")
        cacheFile.parentFile?.mkdirs()

        assertEquals(
            "self_provider_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "content",
                authority = "com.lwsmf.remake.fileprovider",
                path = "/shared/SaveData01.sav",
                packageName = "com.lwsmf.remake",
                selfAuthorities = setOf("com.lwsmf.remake.fileprovider"),
                privateRoots = listOf(dataDir),
            ),
        )

        assertEquals(
            "private_data_dir_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "file",
                authority = null,
                path = cacheFile.absolutePath,
                packageName = "com.lwsmf.remake",
                selfAuthorities = emptySet(),
                privateRoots = listOf(dataDir),
            ),
        )

        assertNull(
            StagingSecurityPolicy.isUriBlocked(
                scheme = "content",
                authority = "com.android.externalstorage.documents",
                path = "/document/primary:SaveData01.sav",
                packageName = "com.lwsmf.remake",
                selfAuthorities = setOf("com.lwsmf.remake.fileprovider"),
                privateRoots = listOf(dataDir),
            ),
        )
    }

    @Test
    fun detectMagicMatchesZipJsonWolfSavAndHboxRpgsave() {
        assertEquals("zip", StagingSecurityPolicy.detectMagic(byteArrayOf(0x50, 0x4B, 0x03, 0x04), "pack.zip"))
        assertEquals("zip", StagingSecurityPolicy.detectMagic(byteArrayOf(0x50, 0x4B, 0x05, 0x06), "empty.dat"))
        assertEquals("zip", StagingSecurityPolicy.detectMagic(byteArrayOf(0x50, 0x4B, 0x07, 0x08), "spanned"))
        assertEquals("unknown", StagingSecurityPolicy.detectMagic(byteArrayOf(0x50, 0x4B), "short_pk.zip"))
        assertEquals("unknown", StagingSecurityPolicy.detectMagic(byteArrayOf(0x50, 0x4B, 0x01, 0x02), "fake.zip"))
        assertEquals("json_text", StagingSecurityPolicy.detectMagic("  {\"slot\":1}".toByteArray(), "save_01.json"))
        assertEquals("hbox_rpgsave", StagingSecurityPolicy.detectMagic("N4Igrgdg".toByteArray(), "file1.rpgsave"))

        // Construct minimal valid WOLF .sav header where 3 LCG passes decrypt raw[0x14] to 0x19.
        val wolfHead = ByteArray(32)
        wolfHead[0] = 0x12
        wolfHead[3] = 0x34
        wolfHead[9] = 0x56
        wolfHead[10] = 0x00 // ensure non-Base64 binary byte
        var enc20 = 0x19
        for (seed in intArrayOf(0x12, 0x34, 0x56)) {
            val state = (seed.toLong() * 214013L + 2531011L) and 0xFFFFFFFFL
            val randVal = ((state ushr 16) and 0x7FFFL).toInt()
            enc20 = enc20 xor ((randVal ushr 12) and 0xFF)
        }
        wolfHead[0x14] = enc20.toByte()
        assertEquals("wolf_sav", StagingSecurityPolicy.detectMagic(wolfHead, "SaveData01.sav"))
    }

    @Test
    fun diskSpaceAndSizeCapsMatchContract() {
        val zipHeader = byteArrayOf(0x50, 0x4B, 0x03, 0x04, 0x14, 0x00)
        val fakeZipHeader = "NOT_A_ZIP_ARCHIVE".toByteArray()
        assertEquals(256L * 1024L * 1024L, StagingSecurityPolicy.maxBytesForHead(zipHeader))
        assertEquals(32L * 1024L * 1024L, StagingSecurityPolicy.maxBytesForHead(fakeZipHeader))
        assertEquals(32L * 1024L * 1024L, StagingSecurityPolicy.maxBytesForHead(byteArrayOf(0x50, 0x4B)))
        assertTrue(StagingSecurityPolicy.hasEnoughDiskSpace(2500L, 1000L))
        assertFalse(StagingSecurityPolicy.hasEnoughDiskSpace(2499L, 1000L))
        assertTrue(StagingSecurityPolicy.hasEnoughDiskSpace(64L * 1024L * 1024L, -1L))
        assertFalse(StagingSecurityPolicy.hasEnoughDiskSpace(63L * 1024L * 1024L, -1L))
    }

    @Test
    fun atomicWriteTextReplacesTargetWithoutResidualTempFiles() {
        val dir = tempFolder.newFolder("atomic")
        val target = File(dir, "pending_imports.json")
        StagingSecurityPolicy.atomicWriteText(target, "{\"v\":1}")
        assertEquals("{\"v\":1}", target.readText(Charsets.UTF_8))
        StagingSecurityPolicy.atomicWriteText(target, "{\"v\":2}")
        assertEquals("{\"v\":2}", target.readText(Charsets.UTF_8))
        val leftover = dir.listFiles()?.filter { it.name.contains(".tmp.") }.orEmpty()
        assertTrue(leftover.isEmpty())
    }

    @Test
    fun batchPayloadJsonRoundTripPreservesSchema() {
        val batch = StagingSecurityPolicy.ImportBatchPayload(
            schemaVersion = 1,
            batchId = "batch-123",
            source = "android_share_trampoline",
            timestampUtcMs = 1796184720000L,
            files = listOf(
                StagingSecurityPolicy.StagedFileEntry(
                    stagingPath = "/data/user/0/com.lwsmf.remake/cache/import_staging/batch-123/SaveData01.sav",
                    displayName = "SaveData01.sav",
                    declaredMime = "application/octet-stream",
                    detectedMagic = "wolf_sav",
                    sizeBytes = 387265L,
                    sha256 = "abc123",
                ),
            ),
            warnings = listOf("sample warning"),
        )
        val encoded = StagingSecurityPolicy.batchesToJsonArrayString(listOf(batch))
        val parsed = StagingSecurityPolicy.parseBatchesJson(encoded)
        assertEquals(1, parsed.size)
        val restored = parsed.firstOrNull()
        assertNotNull(restored)
        assertEquals("batch-123", restored?.batchId)
        assertEquals("android_share_trampoline", restored?.source)
        assertEquals(1, restored?.files?.size)
        assertEquals("wolf_sav", restored?.files?.first()?.detectedMagic)
        assertEquals(listOf("sample warning"), restored?.warnings)
    }
}
