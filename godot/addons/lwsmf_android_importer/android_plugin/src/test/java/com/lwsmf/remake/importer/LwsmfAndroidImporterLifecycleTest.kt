package com.lwsmf.remake.importer

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotSame
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class LwsmfAndroidImporterLifecycleTest {
    @Test
    fun ioExecutorRecreatedCleanlyAfterOnMainDestroyAndExternalShutdown() {
        val createdCount = AtomicInteger(0)
        val lifecycle = IoExecutorLifecycle {
            createdCount.incrementAndGet()
            java.util.concurrent.Executors.newSingleThreadExecutor()
        }

        assertNull(lifecycle.currentExecutorOrNull())

        val firstExecutor = lifecycle.getOrCreateIoExecutor()
        assertFalse(firstExecutor.isShutdown)
        assertSame(firstExecutor, lifecycle.getOrCreateIoExecutor())
        assertEquals(1, createdCount.get())

        val firstLatch = CountDownLatch(1)
        assertTrue(lifecycle.submit { firstLatch.countDown() })
        assertTrue(firstLatch.await(5, TimeUnit.SECONDS))

        // Simulate LwsmfAndroidImporter.onMainDestroy() during Activity teardown in a warm process.
        lifecycle.shutdownAndReset()
        assertNull(lifecycle.currentExecutorOrNull())
        assertTrue(firstExecutor.isShutdown)

        // Subsequent Activity recreation must lazily allocate a fresh ExecutorService and run tasks.
        val secondExecutor = lifecycle.getOrCreateIoExecutor()
        assertNotSame(firstExecutor, secondExecutor)
        assertFalse(secondExecutor.isShutdown)
        assertEquals(2, createdCount.get())

        val secondLatch = CountDownLatch(1)
        assertTrue(lifecycle.submit { secondLatch.countDown() })
        assertTrue(secondLatch.await(5, TimeUnit.SECONDS))

        // Even if the underlying executor is shut down externally, getOrCreateIoExecutor() recovers.
        secondExecutor.shutdown()
        assertTrue(secondExecutor.isShutdown)
        val thirdExecutor = lifecycle.getOrCreateIoExecutor()
        assertNotSame(secondExecutor, thirdExecutor)
        assertFalse(thirdExecutor.isShutdown)
        assertEquals(3, createdCount.get())

        lifecycle.shutdownAndReset()
        assertNull(lifecycle.currentExecutorOrNull())
        assertTrue(thirdExecutor.isShutdown)
    }
}
