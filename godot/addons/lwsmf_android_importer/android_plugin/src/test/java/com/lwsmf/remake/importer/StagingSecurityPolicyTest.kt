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
import java.io.FileOutputStream
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream

class StagingSecurityPolicyTest {
    @Rule
    @JvmField
    val tempFolder = TemporaryFolder()

    @Test
    fun pendingQueueSkipsIdsThatCannotBeAcknowledged() {
        val oversized = "x".repeat(65)
        val index = """[{"batch_id":"$oversized"},{"batch_id":"../bad"},{"batch_id":"ready"}]"""
        assertEquals(listOf("ready"), StagingSecurityPolicy.parseBatchesJson(index).map { it.batchId })
    }

    @Test
    fun sanitizeDisplayNamePrefixesWindowsDevicesBeforeTheFirstDot() {
        for (name in listOf("CON.sav", "nul.json", "com1.zip", "LPT9.rpgsave", "con .sav", "aux.tar.gz", "PrN")) {
            assertEquals("_$name", StagingSecurityPolicy.sanitizeDisplayName(name, 0))
        }
        assertEquals("_NUL", StagingSecurityPolicy.sanitizeDisplayName(" NUL . ", 0))
        assertEquals("_con.sav", StagingSecurityPolicy.sanitizeDisplayName("con.sav. ", 0))
        for (name in listOf("COM0.zip", "LPT10.sav", "console.json", "_CON.sav", "save.AUX.json")) {
            assertEquals(name, StagingSecurityPolicy.sanitizeDisplayName(name, 0))
        }
    }

    @Test
    fun reservedPrefixFitsUtf8LimitAndPreservesFinalExtension() {
        val safe = StagingSecurityPolicy.sanitizeDisplayName("CoM4." + "档".repeat(80) + ".sav", 0)
        assertTrue(safe.startsWith("_CoM4."))
        assertTrue(safe.endsWith(".sav"))
        assertTrue(safe.toByteArray(Charsets.UTF_8).size <= StagingSecurityPolicy.MAX_DISPLAY_NAME_UTF8_BYTES)
    }

    @Test
    fun sanitizeDisplayNameRejectsTraversalAndControlChars() {
        assertEquals("imported_1.dat", StagingSecurityPolicy.sanitizeDisplayName(null, 0, null))
        assertEquals("imported_1.dat", StagingSecurityPolicy.sanitizeDisplayName("..", 0, null))
        assertEquals("imported_2.zip", StagingSecurityPolicy.sanitizeDisplayName("../evil.sav", 1, "application/zip"))
        assertEquals("SaveData01.sav", StagingSecurityPolicy.sanitizeDisplayName("SaveData01.sav", 0, null))
        assertEquals("a_b_c.sav", StagingSecurityPolicy.sanitizeDisplayName("a<b\u0000c.sav", 0, null))

        // Ultra-long extension (>32 UTF-8 bytes) must still stay <= 200 UTF-8 bytes without duplicating the extension.
        val hugeExtName = "a." + "x".repeat(240)
        val sanitizedHugeExt = StagingSecurityPolicy.sanitizeDisplayName(hugeExtName, 0, null)
        val hugeExtBytes = sanitizedHugeExt.toByteArray(Charsets.UTF_8).size
        assertTrue("expected <= 200 UTF-8 bytes, got $hugeExtBytes", hugeExtBytes <= 200)
        assertEquals(1, sanitizedHugeExt.count { it == '.' })

        // Long stem with normal extension must stay <= 200 UTF-8 bytes and preserve extension once.
        val longNormal = "s".repeat(250) + ".sav"
        val sanitizedNormal = StagingSecurityPolicy.sanitizeDisplayName(longNormal, 0, null)
        assertEquals(200, sanitizedNormal.toByteArray(Charsets.UTF_8).size)
        assertTrue(sanitizedNormal.endsWith(".sav"))
    }

    @Test
    fun isWithinDirectoryEnforcesCanonicalContainment() {
        val root = tempFolder.newFolder("staging")
        val inside = File(root, "batch-1/SaveData01.sav")
        inside.parentFile?.mkdirs()
        assertTrue(StagingSecurityPolicy.isWithinDirectory(inside, root))
        assertFalse(StagingSecurityPolicy.isWithinDirectory(root, root))
        assertFalse(StagingSecurityPolicy.isWithinDirectory(File(root, "../outside.sav"), root))
        val siblingPrefix = File(root.parentFile, "staging_evil/SaveData01.sav")
        siblingPrefix.parentFile?.mkdirs()
        assertFalse(StagingSecurityPolicy.isWithinDirectory(siblingPrefix, root))
    }

    @Test
    fun isUriBlockedRejectsSelfProvidersIncludingSaveShareAndPrivateDataDir() {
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
                selfAuthorities = setOf("com.lwsmf.remake.fileprovider", "com.lwsmf.remake.saveshare.fileprovider"),
                privateRoots = listOf(dataDir),
            ),
        )

        assertEquals(
            "self_provider_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "content",
                authority = "com.lwsmf.remake.saveshare.fileprovider",
                path = "/save_exports/SaveData01.sav",
                packageName = "com.lwsmf.remake",
                selfAuthorities = setOf("com.lwsmf.remake.fileprovider", "com.lwsmf.remake.saveshare.fileprovider"),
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

        val userSep = '@'
        assertEquals(
            "self_provider_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "content",
                authority = "0${userSep}com.lwsmf.remake.saveshare.fileprovider",
                path = "/save_exports/SaveData01.sav",
                packageName = "com.lwsmf.remake",
                selfAuthorities = setOf("com.lwsmf.remake.fileprovider", "com.lwsmf.remake.saveshare.fileprovider"),
                privateRoots = listOf(dataDir),
                userInfo = "0",
            ),
        )

        assertEquals(
            "multiuser_authority_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "content",
                authority = "10${userSep}com.android.externalstorage.documents",
                path = "/document/primary:SaveData01.sav",
                packageName = "com.lwsmf.remake",
                selfAuthorities = setOf("com.lwsmf.remake.fileprovider"),
                privateRoots = listOf(dataDir),
                userInfo = "10",
            ),
        )

        assertEquals(
            "system_pseudo_fs_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "file",
                authority = null,
                path = "/proc/self/environ",
                packageName = "com.lwsmf.remake",
                selfAuthorities = emptySet(),
                privateRoots = listOf(dataDir),
            ),
        )

        assertEquals(
            "system_pseudo_fs_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "file",
                authority = null,
                path = "/sys/kernel/notes",
                packageName = "com.lwsmf.remake",
                selfAuthorities = emptySet(),
                privateRoots = listOf(dataDir),
            ),
        )

        assertEquals(
            "system_pseudo_fs_uri",
            StagingSecurityPolicy.isUriBlocked(
                scheme = "file",
                authority = null,
                path = "/dev/zero",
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
                selfAuthorities = setOf("com.lwsmf.remake.fileprovider", "com.lwsmf.remake.saveshare.fileprovider"),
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
        assertEquals("r24_wsv", StagingSecurityPolicy.detectMagic("WOLFSAVE 1\nevent 245\n".toByteArray(), "slot1.wsv"))
        assertEquals("r24_wsv", StagingSecurityPolicy.detectMagic("WOLFSAVE-Z1 1 01234567 H4sI".toByteArray(), "WolfSave_slot01.txt"))
        assertEquals("r24_wsv", StagingSecurityPolicy.detectMagic("WOLFSAVE-B1 3 0659e9e3 H4sI".toByteArray(), "WolfSave_all.txt"))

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
    fun diskSpaceCapsAndMimeMappingMatchContract() {
        val zipHeader = byteArrayOf(0x50, 0x4B, 0x03, 0x04, 0x14, 0x00)
        val fakeZipHeader = "NOT_A_ZIP_ARCHIVE".toByteArray()
        assertEquals(256L * 1024L * 1024L, StagingSecurityPolicy.maxBytesForHead(zipHeader))
        assertEquals(32L * 1024L * 1024L, StagingSecurityPolicy.maxBytesForHead(fakeZipHeader))
        assertEquals(32L * 1024L * 1024L, StagingSecurityPolicy.maxBytesForHead(byteArrayOf(0x50, 0x4B)))
        assertTrue(StagingSecurityPolicy.hasEnoughDiskSpace(2500L, 1000L))
        assertFalse(StagingSecurityPolicy.hasEnoughDiskSpace(2499L, 1000L))
        assertTrue(StagingSecurityPolicy.hasEnoughDiskSpace(64L * 1024L * 1024L, -1L))
        assertFalse(StagingSecurityPolicy.hasEnoughDiskSpace(63L * 1024L * 1024L, -1L))
        assertTrue(
            StagingSecurityPolicy.hasEnoughDiskSpace(
                availableBytes = 640L * 1024L * 1024L,
                declaredSizeBytes = -1L,
                mode = StagingSecurityPolicy.ImportMode.SAVE,
                isZipDetected = true,
            ),
        )
        assertFalse(
            StagingSecurityPolicy.hasEnoughDiskSpace(
                availableBytes = 639L * 1024L * 1024L,
                declaredSizeBytes = -1L,
                mode = StagingSecurityPolicy.ImportMode.SAVE,
                isZipDetected = true,
            ),
        )
        assertTrue(
            StagingSecurityPolicy.hasEnoughDiskSpace(
                availableBytes = 640L * 1024L * 1024L,
                declaredSizeBytes = 0L,
                mode = StagingSecurityPolicy.ImportMode.MOD,
                isZipDetected = true,
            ),
        )
        assertFalse(
            StagingSecurityPolicy.hasEnoughDiskSpace(
                availableBytes = 639L * 1024L * 1024L,
                declaredSizeBytes = 0L,
                mode = StagingSecurityPolicy.ImportMode.MOD,
                isZipDetected = true,
            ),
        )

        assertEquals("application/json", StagingSecurityPolicy.mimeTypeForExportName("save_01.json"))
        assertEquals("application/zip", StagingSecurityPolicy.mimeTypeForExportName("saves.ZIP"))
        assertEquals("application/octet-stream", StagingSecurityPolicy.mimeTypeForExportName("SaveData01.sav"))
        assertEquals("application/octet-stream", StagingSecurityPolicy.mimeTypeForExportName("file1.rpgsave"))
        assertEquals("application/octet-stream", StagingSecurityPolicy.mimeTypeForExportName("slot1.wsv"))
        assertEquals("text/plain", StagingSecurityPolicy.mimeTypeForExportName("WolfSave_all.txt"))
        assertEquals("application/octet-stream", StagingSecurityPolicy.mimeTypeForExportName("unknown.bin"))
    }

    @Test
    fun validateZipArchiveSafetyBlocksZipSlipTooManyEntriesAndAllowsSafeZip() {
        val safeZip = tempFolder.newFile("safe.zip")
        ZipOutputStream(FileOutputStream(safeZip)).use { zos ->
            zos.putNextEntry(ZipEntry("SaveData01.sav"))
            zos.write(ByteArray(128) { 0x41 })
            zos.closeEntry()
        }
        assertNull(StagingSecurityPolicy.validateZipArchiveSafety(safeZip))

        val slipZip = tempFolder.newFile("slip.zip")
        ZipOutputStream(FileOutputStream(slipZip)).use { zos ->
            zos.putNextEntry(ZipEntry("../../evil.sav"))
            zos.write(ByteArray(32) { 0x42 })
            zos.closeEntry()
        }
        assertEquals("zip_slip_path", StagingSecurityPolicy.validateZipArchiveSafety(slipZip))

        val manyZip = tempFolder.newFile("many.zip")
        ZipOutputStream(FileOutputStream(manyZip)).use { zos ->
            for (i in 0 until 1025) {
                zos.putNextEntry(ZipEntry("f_$i.txt"))
                zos.write(0x61)
                zos.closeEntry()
            }
        }
        assertEquals("zip_entry_count_exceeded", StagingSecurityPolicy.validateZipArchiveSafety(manyZip))

        // Verify pure path safety guard rejects absolute paths and NUL bytes.
        val probeRoot = tempFolder.newFolder("zip_probe")
        assertFalse(StagingSecurityPolicy.isSafeZipEntryPath("/etc/passwd", probeRoot, false))
        assertFalse(StagingSecurityPolicy.isSafeZipEntryPath("C:\\evil.sav", probeRoot, false))
        assertFalse(StagingSecurityPolicy.isSafeZipEntryPath("a\u0000b.sav", probeRoot, false))
        assertTrue(StagingSecurityPolicy.isSafeZipEntryPath("sub/save_01.json", probeRoot, false))

        // Verify Central Directory inspection catches CD-only Zip Slip even if local header differs.
        val cdMismatchZip = tempFolder.newFile("cd_mismatch.zip")
        ZipOutputStream(FileOutputStream(cdMismatchZip)).use { zos ->
            zos.putNextEntry(ZipEntry("safe_12345.json"))
            zos.write("{\"ok\":true}".toByteArray())
            zos.closeEntry()
        }
        val zipBytes = cdMismatchZip.readBytes()
        val marker = "safe_12345.json".toByteArray(Charsets.US_ASCII)
        val firstOff = findBytes(zipBytes, marker, 0)
        val cdOff = findBytes(zipBytes, marker, firstOff + 1)
        assertTrue(firstOff >= 0 && cdOff > firstOff)
        val evilName = "../evil_99.json".toByteArray(Charsets.US_ASCII)
        System.arraycopy(evilName, 0, zipBytes, cdOff, evilName.size)
        cdMismatchZip.writeBytes(zipBytes)
        assertEquals("zip_slip_path", StagingSecurityPolicy.validateZipArchiveSafety(cdMismatchZip))

        // Verify LFH/CD entry name mismatch is caught even when both paths are safe and entry counts match.
        val nameMismatchZip = tempFolder.newFile("name_mismatch.zip")
        ZipOutputStream(FileOutputStream(nameMismatchZip)).use { zos ->
            zos.putNextEntry(ZipEntry("safe_12345.json"))
            zos.write("{\"ok\":true}".toByteArray())
            zos.closeEntry()
        }
        val nameMismatchBytes = nameMismatchZip.readBytes()
        val firstNameOff = findBytes(nameMismatchBytes, marker, 0)
        val cdNameOff = findBytes(nameMismatchBytes, marker, firstNameOff + 1)
        assertTrue(firstNameOff >= 0 && cdNameOff > firstNameOff)
        val otherSafeName = "diff_12345.json".toByteArray(Charsets.US_ASCII)
        System.arraycopy(otherSafeName, 0, nameMismatchBytes, cdNameOff, otherSafeName.size)
        nameMismatchZip.writeBytes(nameMismatchBytes)
        assertEquals("zip_cd_mismatch", StagingSecurityPolicy.validateZipArchiveSafety(nameMismatchZip))
    }

    @Test
    fun validateZipArchiveSafetyBlocksCdLfhOffsetMismatchZipBombWithForgedDeclaredSize() {
        val benignZip = tempFolder.newFile("benign_prefix.zip")
        ZipOutputStream(FileOutputStream(benignZip)).use { zos ->
            zos.putNextEntry(ZipEntry("save_01.json"))
            zos.write("{\"ok\":true}".toByteArray())
            zos.closeEntry()
        }
        val benignBytes = benignZip.readBytes()

        val bombZip = tempFolder.newFile("bomb_payload.zip")
        ZipOutputStream(FileOutputStream(bombZip)).use { zos ->
            zos.putNextEntry(ZipEntry("save_01.json"))
            val chunk = ByteArray(1024 * 1024)
            repeat(257) {
                zos.write(chunk)
            }
            zos.closeEntry()
        }
        val bombBytes = bombZip.readBytes()

        val cdSig = byteArrayOf(0x50, 0x4B, 0x01, 0x02)
        val eocdSig = byteArrayOf(0x50, 0x4B, 0x05, 0x06)
        val bombCdStart = findBytes(bombBytes, cdSig, 0)
        val bombEocdStart = findBytes(bombBytes, eocdSig, bombCdStart)
        assertTrue(bombCdStart > 0 && bombEocdStart > bombCdStart)

        // Place the benign ZIP (including its PK\x01\x02 boundary so ZipInputStream stops at 1 benign entry)
        // ahead of the hidden 257 MiB LFH, then point the active CD at the hidden LFH with forged size=11.
        val bombLfhAndData = bombBytes.copyOfRange(0, bombCdStart)
        val bombCdAndEocd = bombBytes.copyOfRange(bombCdStart, bombBytes.size)
        val hiddenLfhOffset = benignBytes.size
        val activeCdOffset = hiddenLfhOffset + bombLfhAndData.size
        val localEocdOffset = bombEocdStart - bombCdStart

        // Forge CD entry's uncompressed size (offset +24) to 11 bytes and point local header offset (+42) to hiddenLfhOffset.
        writeIntLe(bombCdAndEocd, 24, 11)
        writeIntLe(bombCdAndEocd, 42, hiddenLfhOffset)
        // Update EOCD central directory start offset (+16) to activeCdOffset.
        writeIntLe(bombCdAndEocd, localEocdOffset + 16, activeCdOffset)

        val craftedZip = tempFolder.newFile("cd_lfh_offset_mismatch_bomb.zip")
        FileOutputStream(craftedZip).use { out ->
            out.write(benignBytes)
            out.write(bombLfhAndData)
            out.write(bombCdAndEocd)
        }

        assertEquals("zip_bomb_uncompressed_limit", StagingSecurityPolicy.validateZipArchiveSafety(craftedZip))
        assertFalse(StagingSecurityPolicy.hasContiguousLfhLayout(craftedZip, 1))
        assertTrue(StagingSecurityPolicy.hasContiguousLfhLayout(benignZip, 1))
    }

    private fun writeIntLe(buf: ByteArray, offset: Int, value: Int) {
        buf[offset] = (value and 0xFF).toByte()
        buf[offset + 1] = ((value ushr 8) and 0xFF).toByte()
        buf[offset + 2] = ((value ushr 16) and 0xFF).toByte()
        buf[offset + 3] = ((value ushr 24) and 0xFF).toByte()
    }

    private fun findBytes(haystack: ByteArray, needle: ByteArray, fromIndex: Int): Int {
        outer@ for (i in fromIndex..(haystack.size - needle.size)) {
            for (j in needle.indices) {
                if (haystack[i + j] != needle[j]) continue@outer
            }
            return i
        }
        return -1
    }

    @Test
    fun androidLanIpResolverFiltersVirtualInterfacesAndPrioritizesBuckets() {
        assertTrue(AndroidLanIpResolver.isAllowedFallbackInterfaceName("wlan0"))
        assertTrue(AndroidLanIpResolver.isAllowedFallbackInterfaceName("ap0"))
        assertTrue(AndroidLanIpResolver.isAllowedFallbackInterfaceName("softap0"))
        assertTrue(AndroidLanIpResolver.isAllowedFallbackInterfaceName("swlan0"))
        assertTrue(AndroidLanIpResolver.isAllowedFallbackInterfaceName("eth0"))
        assertFalse(AndroidLanIpResolver.isAllowedFallbackInterfaceName("rmnet_data0"))
        assertFalse(AndroidLanIpResolver.isAllowedFallbackInterfaceName("ccmni0"))
        assertFalse(AndroidLanIpResolver.isAllowedFallbackInterfaceName("pdp_ip0"))
        assertFalse(AndroidLanIpResolver.isAllowedFallbackInterfaceName("tun0"))
        assertFalse(AndroidLanIpResolver.isAllowedFallbackInterfaceName("lo"))

        assertTrue(AndroidLanIpResolver.isRfc1918PrivateIpv4("192.168.1.42"))
        assertTrue(AndroidLanIpResolver.isRfc1918PrivateIpv4("172.20.10.1"))
        assertTrue(AndroidLanIpResolver.isRfc1918PrivateIpv4("10.0.0.5"))
        assertFalse(AndroidLanIpResolver.isRfc1918PrivateIpv4("100.64.0.1"))
        assertFalse(AndroidLanIpResolver.isRfc1918PrivateIpv4("169.254.1.2"))
        assertFalse(AndroidLanIpResolver.isRfc1918PrivateIpv4("127.0.0.1"))

        val merged = AndroidLanIpResolver.mergePrioritizedIpv4(
            activeNonVpnIps = listOf("192.168.1.10"),
            callbackCachedIps = listOf("192.168.1.10", "192.168.2.20"),
            legacyWifiIps = listOf("192.168.3.30"),
            hotspotFallbackIps = listOf("192.168.43.1", "100.64.0.5"),
        )
        assertEquals(listOf("192.168.1.10", "192.168.2.20", "192.168.3.30", "192.168.43.1"), merged)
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

    @Test
    fun prepareSharesheetStagedFileUsesUuidSubdirAndPreservesExactFilename() {
        val exportsDir = tempFolder.newFolder("save_exports")
        val first = StagingSecurityPolicy.prepareSharesheetStagedFile(exportsDir, "SaveData01.sav")
        val second = StagingSecurityPolicy.prepareSharesheetStagedFile(exportsDir, "SaveData01.sav")
        assertNotNull(first)
        assertNotNull(second)
        assertEquals("SaveData01.sav", first!!.name)
        assertEquals("SaveData01.sav", second!!.name)
        assertEquals(exportsDir.canonicalFile, first.parentFile?.parentFile?.canonicalFile)
        assertEquals(exportsDir.canonicalFile, second.parentFile?.parentFile?.canonicalFile)
        assertTrue(first.parentFile!!.isDirectory)
        assertTrue(second.parentFile!!.isDirectory)
        assertFalse(first.parentFile!!.name == second.parentFile!!.name)
        assertNull(StagingSecurityPolicy.prepareSharesheetStagedFile(exportsDir, "SaveData01.sav", "../escape"))
        assertNull(StagingSecurityPolicy.prepareSharesheetStagedFile(exportsDir, "../SaveData01.sav", "batch-1"))
    }

    @Test
    fun cleanupExpiredSaveExportsDeletesExpiredSubdirsAndPreservesFreshItems() {
        val exportsDir = tempFolder.newFolder("save_exports_cleanup")
        val nowMs = 200_000_000L
        val maxAgeMs = 86_400_000L

        val expiredBatchDir = File(exportsDir, "11111111-1111-4111-8111-111111111111").apply { mkdirs() }
        val expiredNestedFile = File(expiredBatchDir, "SaveData01.sav").apply { writeText("old-save") }
        expiredNestedFile.setLastModified(nowMs - maxAgeMs - 10_000L)
        expiredBatchDir.setLastModified(nowMs - maxAgeMs - 10_000L)

        val expiredLegacyFile = File(exportsDir, "legacy.sav").apply {
            writeText("legacy")
            setLastModified(nowMs - maxAgeMs - 5_000L)
        }

        val freshBatchDir = File(exportsDir, "22222222-2222-4222-8222-222222222222").apply { mkdirs() }
        val freshNestedFile = File(freshBatchDir, "SaveData02.sav").apply { writeText("fresh-save") }
        freshNestedFile.setLastModified(nowMs - 1_000L)
        freshBatchDir.setLastModified(nowMs - 1_000L)

        StagingSecurityPolicy.cleanupExpiredSaveExports(exportsDir, maxAgeMs, nowMs)

        assertFalse(expiredBatchDir.exists())
        assertFalse(expiredNestedFile.exists())
        assertFalse(expiredLegacyFile.exists())
        assertTrue(freshBatchDir.isDirectory)
        assertTrue(freshNestedFile.isFile)
    }

    @Test
    fun modModeAllowsManyEntryZipWhileSaveModeRejectsOver1024AndModStillRejectsZipSlipAndNonZip() {
        // 1. A 2500-entry valid asset Mod ZIP must be rejected by save mode (>1024) but accepted by mod mode.
        val largeModZip = tempFolder.newFile("color_mod_2500.zip")
        ZipOutputStream(FileOutputStream(largeModZip)).use { zos ->
            val payload = byteArrayOf(1, 2, 3, 4)
            for (i in 0 until 2500) {
                zos.putNextEntry(ZipEntry("Data/Picture/cg/frame_%04d.png".format(i)))
                zos.write(payload)
                zos.closeEntry()
            }
        }
        assertEquals("zip_entry_count_exceeded", StagingSecurityPolicy.validateZipArchiveSafety(largeModZip))
        assertNull(StagingSecurityPolicy.validateModZipArchiveSafety(largeModZip))

        // 2. Mod mode must still strictly reject ZipSlip traversal paths.
        val slipZip = tempFolder.newFile("mod_zipslip.zip")
        ZipOutputStream(FileOutputStream(slipZip)).use { zos ->
            zos.putNextEntry(ZipEntry("../evil.txt"))
            zos.write("nope".toByteArray())
            zos.closeEntry()
        }
        assertEquals("zip_slip_path", StagingSecurityPolicy.validateModZipArchiveSafety(slipZip))

        // 3. Mod mode must strictly reject non-ZIP magic bytes and report 0 byte cap for non-ZIP headers.
        val fakeZip = tempFolder.newFile("fake_mod.zip")
        fakeZip.writeText("NOT_A_ZIP_ARCHIVE_HEADER")
        assertEquals("zip_not_zip_magic", StagingSecurityPolicy.validateModZipArchiveSafety(fakeZip))
        assertEquals(0L, StagingSecurityPolicy.maxBytesForHead("TEXT".toByteArray(), StagingSecurityPolicy.ImportMode.MOD))
        assertEquals(
            StagingSecurityPolicy.MAX_MOD_ZIP_BYTES,
            StagingSecurityPolicy.maxBytesForHead(byteArrayOf(0x50, 0x4B, 0x03, 0x04), StagingSecurityPolicy.ImportMode.MOD),
        )

        // 4. Disk space multiplier: save mode requires 2.5x while mod mode requires 1.25x.
        val hundredMiB = 100L * 1024L * 1024L
        val oneFiftyMiB = 150L * 1024L * 1024L
        assertFalse(StagingSecurityPolicy.hasEnoughDiskSpace(oneFiftyMiB, hundredMiB, StagingSecurityPolicy.ImportMode.SAVE))
        assertTrue(StagingSecurityPolicy.hasEnoughDiskSpace(oneFiftyMiB, hundredMiB, StagingSecurityPolicy.ImportMode.MOD))
        assertFalse(StagingSecurityPolicy.hasEnoughDiskSpace(hundredMiB, hundredMiB, StagingSecurityPolicy.ImportMode.MOD))
    }
}
