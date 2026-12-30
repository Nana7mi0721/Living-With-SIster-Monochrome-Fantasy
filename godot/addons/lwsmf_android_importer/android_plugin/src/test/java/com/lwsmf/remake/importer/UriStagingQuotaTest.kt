package com.lwsmf.remake.importer

import com.lwsmf.remake.importer.StagingSecurityPolicy.ImportBatchPayload
import com.lwsmf.remake.importer.StagingSecurityPolicy.StagedFileEntry
import com.lwsmf.remake.importer.UriStagingImporter.BatchReservation
import com.lwsmf.remake.importer.UriStagingImporter.ImportOutcome
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.CancellationException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.CyclicBarrier
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class UriStagingQuotaTest {
    @Rule
    @JvmField
    val temp = TemporaryFolder()

    private val root get() = temp.root
    private val index get() = File(root, "pending_imports.json")

    private fun batch(
        limit: Long,
        declared: Long = 0L,
        directory: File = root,
        slots: Int = 16,
        readText: (File) -> String = { it.readText() },
        copy: BatchReservation.() -> List<StagedFileEntry>,
    ): ImportOutcome = UriStagingImporter.precheckAndStageBatch(
        indexFile = File(directory, index.name),
        stagingRoot = directory,
        declaredIncomingBytes = declared,
        maxTotalStagingBytes = limit,
        maxPendingBatches = slots,
        readText = readText,
        stageBatch = {
            assertTrue(batchDir.mkdir())
            val files = copy()
            if (files.isEmpty()) null else batchDir to ImportBatchPayload(
                batchId = batchDir.name,
                source = "android_share_trampoline",
                timestampUtcMs = 1L,
                files = files,
                warnings = emptyList(),
            )
        },
    )

    private fun BatchReservation.copyStream(
        input: InputStream,
        declared: Long = -1L,
        name: String = "save.json",
        afdLen: Long = -1L,
        budget: Long = StagingSecurityPolicy.MAX_BATCH_BYTES,
        warnings: MutableList<String> = mutableListOf(),
        onDenied: () -> Unit = {},
    ) = stageFile(declared.coerceAtLeast(0L)) { reserve ->
        UriStagingImporter.stageStream(
            inputStream = input,
            destFile = File(batchDir, name),
            declaredMime = "application/json",
            declaredSize = declared,
            afdLen = afdLen,
            availableBytes = Long.MAX_VALUE,
            remainingBatchBudget = budget,
            reserveThrough = { size ->
                try {
                    reserve(size)
                } catch (e: Exception) {
                    onDenied()
                    throw e
                }
            },
            warnings = warnings,
        )
    }

    private fun stream(size: Int, chunk: Int = size, beforeRead: (Int) -> Unit = {}) =
        object : ByteArrayInputStream(ByteArray(size) { 0x41 }) {
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                beforeRead(pos)
                return super.read(buffer, offset, minOf(length, chunk))
            }
        }

    private fun checkUnknownRace(successes: Int) {
        val workers = 4
        val chunk = 4096
        val existingBytes = 17L
        File(root, "previous.sav").writeBytes(ByteArray(existingBytes.toInt()))
        val limit = existingBytes + (workers + successes) * chunk
        val start = CyclicBarrier(workers)
        val firstChunksWritten = CyclicBarrier(workers)
        // Hold denied writers before cleanup and accepted writers at EOF to observe the actual peak.
        val peak = CyclicBarrier(workers) {
            assertEquals(limit, UriStagingImporter.computeStagingBytes(root))
            assertEquals(limit - existingBytes, UriStagingImporter.inFlightBytes(root))
        }
        val pool = Executors.newFixedThreadPool(workers)
        try {
            val tasks = List(workers) {
                pool.submit<ImportOutcome> {
                    batch(limit, slots = workers) {
                        val input = stream(2 * chunk, chunk) { position ->
                            when (position) {
                                0 -> start.await(10, TimeUnit.SECONDS)
                                chunk -> firstChunksWritten.await(10, TimeUnit.SECONDS)
                                2 * chunk -> peak.await(10, TimeUnit.SECONDS)
                            }
                        }
                        listOfNotNull(copyStream(input) { peak.await(10, TimeUnit.SECONDS) })
                    }
                }
            }
            val results = tasks.map { it.get(30, TimeUnit.SECONDS) }
            assertEquals(successes, results.count { it.batch != null })
            assertEquals(successes, UriStagingImporter.readBatchesLocked(index).size)
            assertEquals(successes, root.listFiles()!!.count { it.isDirectory })
            assertEquals(existingBytes + successes * 2 * chunk, UriStagingImporter.computeStagingBytes(root))
            assertEquals(0L, UriStagingImporter.inFlightBytes(root))
        } finally {
            pool.shutdownNow()
        }
    }

    @Test
    fun concurrentUnknownStreamsNeverWritePastTheSharedQuota() = checkUnknownRace(2)

    @Test
    fun concurrentUnknownStreamsAllCommitWhenTheyExactlyFit() = checkUnknownRace(4)

    @Test
    fun partiallyWrittenKnownFileIsChargedOnceAcrossCanonicalAliases() {
        val paused = CountDownLatch(1)
        val resume = CountDownLatch(1)
        val pool = Executors.newSingleThreadExecutor()
        try {
            val known = pool.submit<ImportOutcome> {
                batch(12, declared = 8, directory = File(root, ".")) {
                    assertEquals(8L, UriStagingImporter.inFlightBytes(root))
                    val input = stream(8, 4) { position ->
                        if (position == 4) {
                            paused.countDown()
                            assertTrue(resume.await(10, TimeUnit.SECONDS))
                        }
                    }
                    listOfNotNull(copyStream(input, declared = 8))
                }
            }
            assertTrue(paused.await(10, TimeUnit.SECONDS))
            assertEquals(4L, UriStagingImporter.computeStagingBytes(root))
            assertEquals(8L, UriStagingImporter.inFlightBytes(root))
            assertNull(batch(12, declared = 5) { error("Insufficient unreserved bytes") }.batch)
            assertNotNull(batch(12) { listOfNotNull(copyStream(stream(4))) }.batch)
            assertNull(batch(12) { error("No remaining bytes") }.batch)
            resume.countDown()
            assertNotNull(known.get(10, TimeUnit.SECONDS).batch)
            assertEquals(12L, UriStagingImporter.computeStagingBytes(root))
            assertEquals(2, UriStagingImporter.readBatchesLocked(index).size)
            assertEquals(0L, UriStagingImporter.inFlightBytes(root))
        } finally {
            resume.countDown()
            pool.shutdownNow()
        }
    }

    private fun assertFullQuotaReusable() {
        assertEquals(0L, UriStagingImporter.inFlightBytes(root))
        assertEquals(0L, UriStagingImporter.computeStagingBytes(root))
        assertFalse(root.listFiles()!!.any { it.isDirectory })
        assertNotNull(batch(8, declared = 8, slots = 1) { listOfNotNull(copyStream(stream(8), 8)) }.batch)
        assertEquals(0L, UriStagingImporter.inFlightBytes(root))
    }

    @Test
    fun understatedLengthReservesExtraChunksAndStopsBeforeTheFirstExcessByte() {
        val warnings = mutableListOf<String>()
        var deniedAt = -1L
        val outcome = batch(8, declared = 2) {
            val input = stream(9, 4) { position ->
                if (position > 0) assertEquals(position.toLong(), UriStagingImporter.inFlightBytes(root))
            }
            val file = copyStream(input, declared = 2, warnings = warnings) {
                deniedAt = File(batchDir, "save.json").length()
            }
            assertEquals(0L, UriStagingImporter.inFlightBytes(root))
            listOfNotNull(file)
        }
        assertNull(outcome.batch)
        assertEquals(8L, deniedAt)
        assertTrue(warnings.single().contains("暂存空间"))
        assertFullQuotaReusable()
    }

    @Test
    fun unknownStreamCannotConsumeBytesReservedForLaterFiles() {
        val outcome = batch(12, declared = 9) {
            assertNull(copyStream(stream(4, 2)))
            assertEquals(9L, UriStagingImporter.inFlightBytes(root))
            val short = copyStream(stream(3), declared = 6, name = "short.json")
            assertEquals(6L, UriStagingImporter.inFlightBytes(root))
            val descriptor = stream(6) { assertEquals(12L, UriStagingImporter.inFlightBytes(root)) }
            val unknown = copyStream(descriptor, afdLen = 6)
            val last = copyStream(stream(3), declared = 3, name = "last.json")
            listOfNotNull(short, unknown, last)
        }
        assertEquals(listOf(3L, 6L, 3L), outcome.batch!!.files.map { it.sizeBytes })
        assertEquals(12L, UriStagingImporter.computeStagingBytes(root))
        assertEquals(0L, UriStagingImporter.inFlightBytes(root))
    }

    @Test
    fun readFailureRemovesPartialFileAndReleasesDeclaredBytes() {
        val warnings = mutableListOf<String>()
        val outcome = batch(8, declared = 8) {
            val input = stream(8, 4) { if (it == 4) throw IOException("provider details") }
            listOfNotNull(copyStream(input, declared = 8, warnings = warnings))
        }
        assertNull(outcome.batch)
        assertFalse(warnings.single().contains("provider details"))
        assertFullQuotaReusable()
    }

    @Test
    fun cancellationDuringCopyReleasesTheSlotAndPartialBytes() {
        assertThrows(CancellationException::class.java) {
            batch(8, slots = 1) {
                val input = stream(8, 4) { if (it == 4) throw CancellationException() }
                listOfNotNull(copyStream(input))
            }
        }
        assertFullQuotaReusable()
    }

    @Test
    fun batchLimitAndArchiveRejectionReleaseBytesBeforeTheNextFile() {
        val outcome = batch(8) {
            assertNull(copyStream(stream(8, 4), budget = 7))
            assertEquals(0L, UriStagingImporter.inFlightBytes(root))
            assertNull(copyStream(byteArrayOf(0x50, 0x4b, 3, 4).inputStream()))
            assertEquals(0L, UriStagingImporter.inFlightBytes(root))
            emptyList()
        }
        assertNull(outcome.batch)
        assertFullQuotaReusable()
    }

    @Test
    fun indexReadFailureAtPublicationRollsBackTheCompletedCopy() {
        index.writeText("[]")
        var reads = 0
        assertThrows(IOException::class.java) {
            batch(8, readText = {
                if (++reads == 2) throw IOException("Index unavailable")
                it.readText()
            }) {
                listOfNotNull(copyStream(stream(8)))
            }
        }
        assertEquals(2, reads)
        assertEquals("[]", index.readText())
        assertFullQuotaReusable()
    }

    @Test
    fun acknowledgementFreesCommittedSpaceButCannotDeleteAnActiveBatch() {
        val first = batch(8) { listOfNotNull(copyStream(stream(4))) }.batch!!
        val second = batch(8) {
            val input = stream(8, 4) { position ->
                if (position == 4) {
                    assertFalse(UriStagingImporter.ackBatch(root, batchDir.name))
                    assertEquals(4L, File(batchDir, "save.json").length())
                    assertTrue(UriStagingImporter.ackBatch(root, first.batchId))
                    assertEquals(4L, UriStagingImporter.inFlightBytes(root))
                }
            }
            listOfNotNull(copyStream(input))
        }
        assertEquals(second.batch, UriStagingImporter.readBatchesLocked(index).single())
        assertEquals(8L, UriStagingImporter.computeStagingBytes(root))
        assertEquals(0L, UriStagingImporter.inFlightBytes(root))
    }

    @Test
    fun independentStagingRootsHaveSeparateByteAndSlotLimits() {
        val left = temp.newFolder("left")
        val right = temp.newFolder("right")
        val first = batch(8, declared = 8, directory = left, slots = 1) {
            val second = batch(8, directory = right, slots = 1) {
                listOfNotNull(copyStream(stream(8)))
            }
            assertNotNull(second.batch)
            assertEquals(0L, UriStagingImporter.inFlightBytes(right))
            assertEquals(8L, UriStagingImporter.inFlightBytes(left))
            listOfNotNull(copyStream(stream(8), declared = 8))
        }
        assertNotNull(first.batch)
        assertEquals(0L, UriStagingImporter.inFlightBytes(left))
    }

    @Test
    fun cleanupSkipsActiveDirectoriesAndAccountsForFreedDiskSpace() {
        val orphan = temp.newFolder("orphan")
        File(orphan, "old.sav").writeBytes(ByteArray(4))
        assertTrue(orphan.setLastModified(1000L))
        val outcome = batch(8, slots = 1) {
            assertTrue(batchDir.setLastModified(1000L))
            assertNull(batch(8, slots = 1) { error("No free queue slot") }.batch)
            assertEquals(1, UriStagingImporter.cleanupOrphanStagingDirs(root, 1))
            assertTrue(batchDir.isDirectory)
            assertFalse(orphan.exists())
            listOfNotNull(copyStream(stream(8), name = index.name))
        }
        assertNotNull(outcome.batch)
        assertEquals(8L, UriStagingImporter.computeStagingBytes(root))
        assertNull(batch(8) { error("Nested metadata name is payload") }.batch)
        assertEquals(0L, UriStagingImporter.inFlightBytes(root))
    }
}
