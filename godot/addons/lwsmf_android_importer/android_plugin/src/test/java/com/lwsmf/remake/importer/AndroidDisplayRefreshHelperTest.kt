package com.lwsmf.remake.importer

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AndroidDisplayRefreshHelperTest {
    @Test
    fun collectSupportedRefreshRatesPrefersSameResolutionAndSortsDescending() {
        val modes = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 2, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 120.0f),
            DisplayModeSpec(modeId = 3, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 120.05f),
            DisplayModeSpec(modeId = 4, physicalWidth = 1080, physicalHeight = 2376, refreshRate = 90.0f),
            DisplayModeSpec(modeId = 5, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 0.0f),
            DisplayModeSpec(modeId = 6, physicalWidth = 1440, physicalHeight = 3168, refreshRate = Float.NaN),
        )

        // Active resolution is 1440x3168 (60/120 only); 90 Hz from a different resolution must be excluded.
        val rates = AndroidDisplayRefreshHelper.collectSupportedRefreshRates(modes, 1440, 3168)
        assertArrayEquals(floatArrayOf(120.05f, 60.0f), rates, 0.001f)
    }

    @Test
    fun collectSupportedRefreshRatesFallsBackWhenActiveResolutionMissing() {
        val modes = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 2, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 90.0f),
            DisplayModeSpec(modeId = 3, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 120.0f),
        )

        val rates = AndroidDisplayRefreshHelper.collectSupportedRefreshRates(modes, 0, 0)
        assertArrayEquals(floatArrayOf(120.0f, 90.0f, 60.0f), rates, 0.001f)
    }

    @Test
    fun selectDisplayModeMatches60_90_120PanelAccurately() {
        val modes = listOf(
            DisplayModeSpec(modeId = 10, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 11, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 90.0f),
            DisplayModeSpec(modeId = 12, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 120.0f),
        )

        assertEquals(10, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 60)?.modeId)
        assertEquals(11, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 90)?.modeId)
        assertEquals(12, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 120)?.modeId)
        assertNull(AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 30))
    }

    @Test
    fun selectDisplayModeOn60_120PanelIgnoresDifferentResolution90AndSelects120() {
        val modes = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 2, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 120.0f),
            DisplayModeSpec(modeId = 3, physicalWidth = 1080, physicalHeight = 2376, refreshRate = 90.0f),
        )

        assertEquals(2, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 120)?.modeId)
        // Even if 90 is requested on a 60/120 resolution, never switch physical resolution to mode 3.
        assertEquals(2, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 90)?.modeId)
    }

    @Test
    fun selectDisplayModeSupportsToleranceAndHigherNativeRefreshRates() {
        val panel119 = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 2, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 119.88f),
        )
        assertEquals(2, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(panel119, 1080, 2400, 120)?.modeId)

        val panel144 = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 2, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 144.0f),
        )
        assertEquals(2, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(panel144, 1080, 2400, 120)?.modeId)

        val panel60 = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1080, physicalHeight = 2400, refreshRate = 60.0f),
        )
        assertNull(AndroidDisplayRefreshHelper.selectDisplayModeForTarget(panel60, 1080, 2400, 120))
    }

    @Test
    fun buildTargetFrameRatePlanMatches60AndResetsBelow60() {
        val modes = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 2, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 90.0f),
            DisplayModeSpec(modeId = 3, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 120.0f),
        )

        val highPlan = AndroidDisplayRefreshHelper.buildTargetFrameRatePlan(modes, 1440, 3168, 120)
        assertEquals(3, highPlan.preferredDisplayModeId)
        assertEquals(120.0f, highPlan.preferredRefreshRate, 0.001f)
        assertEquals(120.0f, highPlan.surfaceFrameRate, 0.001f)

        val plan60 = AndroidDisplayRefreshHelper.buildTargetFrameRatePlan(modes, 1440, 3168, 60)
        assertEquals(1, plan60.preferredDisplayModeId)
        assertEquals(60.0f, plan60.preferredRefreshRate, 0.001f)
        assertEquals(60.0f, plan60.surfaceFrameRate, 0.001f)

        for (lowTarget in listOf(30, 15, 0)) {
            val lowPlan = AndroidDisplayRefreshHelper.buildTargetFrameRatePlan(modes, 1440, 3168, lowTarget)
            assertEquals(0, lowPlan.preferredDisplayModeId)
            assertEquals(0.0f, lowPlan.preferredRefreshRate, 0.001f)
            assertEquals(lowTarget.toFloat(), lowPlan.surfaceFrameRate, 0.001f)
        }
        val recordedChangeAlways = mutableListOf<Boolean>()
        AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = true,
            plan = plan60,
            applyWindowAttributes = { true },
            hasValidSurface = { true },
            applySurfaceFrameRate = { _, _, changeAlways -> recordedChangeAlways.add(changeAlways); true },
        )
        AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = true,
            plan = AndroidDisplayRefreshHelper.buildTargetFrameRatePlan(modes, 1440, 3168, 30),
            applyWindowAttributes = { true },
            hasValidSurface = { true },
            applySurfaceFrameRate = { _, _, changeAlways -> recordedChangeAlways.add(changeAlways); true },
        )
        assertEquals(listOf(true, false), recordedChangeAlways)
    }

    @Test
    fun displayListenerOnlyEmitsChangesToTheActiveDisplayUntilUnregistered() {
        val rates = mutableListOf<Float>()
        val monitor = AndroidDisplayRefreshHelper.DisplayRefreshMonitor { rates.add(it) }
        var registrations = 0
        var removals = 0
        fun start(hz: Float) = monitor.start(hz, { registrations++ }, { removals++ })
        start(60f)
        start(90f)
        monitor.onDisplayChanged(1, 2, 120f)
        for (hz in listOf(0f, Float.NaN, Float.POSITIVE_INFINITY, 59.94f, 60.12f)) {
            monitor.onDisplayChanged(2, 2, hz)
        }
        assertTrue(rates.isEmpty())
        for (hz in listOf(60.2f, 120f, 119.9f, 120f, 60f)) {
            monitor.onDisplayChanged(2, 2, hz)
        }
        assertEquals(listOf(60.2f, 120f, 60f), rates)
        monitor.stop()
        monitor.stop()
        monitor.onDisplayChanged(2, 2, 120f)
        assertEquals(3, rates.size)
        assertEquals(1, registrations)
        assertEquals(1, removals)
        start(120f)
        monitor.onDisplayChanged(3, 3, 60f)
        assertEquals(listOf(60.2f, 120f, 60f, 60f), rates)
        monitor.stop()
        assertEquals(2, removals)
    }

    @Test
    fun completionAndDisplayListenerShareTheLatestObservedRate() {
        val rates = mutableListOf<Float>()
        val monitor = AndroidDisplayRefreshHelper.DisplayRefreshMonitor { rates.add(it) }
        monitor.start(120f, {}, {})
        monitor.observeActiveRate(60f)
        monitor.onDisplayChanged(1, 1, 59.94f)
        monitor.onDisplayChanged(1, 1, 120f)
        monitor.observeActiveRate(60f)
        monitor.onDisplayChanged(1, 1, 120f)
        assertEquals(listOf(60f, 120f, 60f, 120f), rates)
    }

    private class DispatchHost {
        val ui = ArrayDeque<Runnable>()
        val deferred = ArrayDeque<Runnable>()
        val completed = mutableListOf<Boolean>()
        var usable = true
        var acceptUi = true
        var acceptDeferred = true
        val coordinator = AndroidDisplayRefreshHelper.RefreshRateDispatchCoordinator<DispatchHost>()

        init {
            coordinator.attach(this)
        }

        fun dispatch(
            isMainThread: Boolean = false,
            applyAction: (onMissingSurface: () -> Unit) -> Boolean,
        ) = coordinator.dispatch(
            isMainThread = isMainThread,
            isUsable = { it.usable },
            postToUi = { acceptUi && ui.add(it) },
            postDeferred = { acceptDeferred && deferred.add(it) },
            onCompleted = { _, applied -> completed.add(applied) },
            applyAction = { _, onMissingSurface -> applyAction(onMissingSurface) },
        )
    }

    @Test
    fun mainThreadReturnsExactApplyResultWithoutPosting() {
        val host = DispatchHost()
        assertTrue(host.dispatch(isMainThread = true) { true })
        assertFalse(host.dispatch(isMainThread = true) { missing ->
            missing()
            false
        })
        assertTrue(host.ui.isEmpty())
        assertTrue(host.deferred.isEmpty())
        assertEquals(listOf(true, false), host.completed)
    }

    @Test
    fun backgroundDispatchReturnsBeforeUiRunsAndDoesNotRetryOtherFailures() {
        val host = DispatchHost()
        var calls = 0
        assertTrue(host.dispatch {
            calls++
            false
        })
        assertEquals(0, calls)
        assertTrue(host.completed.isEmpty())
        host.ui.single().run()
        assertEquals(1, calls)
        assertTrue(host.deferred.isEmpty())
        assertEquals(listOf(false), host.completed)
    }

    @Test
    fun rejectedInitialPostReturnsFalseAndRejectedRetryCompletesWithFailure() {
        val host = DispatchHost()
        host.acceptUi = false
        assertFalse(host.dispatch { error("Rejected UI task") })
        assertTrue(host.completed.isEmpty())
        host.acceptUi = true
        host.acceptDeferred = false
        assertTrue(host.dispatch { missing ->
            missing()
            false
        })
        host.ui.single().run()
        assertTrue(host.deferred.isEmpty())
        assertEquals(listOf(false), host.completed)
    }

    @Test
    fun destroyInvalidatesQueuedAndDeferredWorkEvenIfTheActivityStillLooksUsable() {
        val host = DispatchHost()
        host.dispatch { error("Destroyed before the UI pass") }
        host.coordinator.invalidate()
        assertFalse(host.dispatch { error("No attached Activity") })
        host.coordinator.attach(host)
        host.ui.removeFirst().run()
        var attempts = 0
        host.dispatch { missing ->
            attempts++
            missing()
            false
        }
        host.ui.removeFirst().run()
        host.coordinator.invalidate()
        host.deferred.single().run()
        assertEquals(1, attempts)
        assertTrue(host.completed.isEmpty())
        host.coordinator.attach(host)
        assertTrue(host.dispatch { true })
        host.ui.removeFirst().run()
        assertEquals(listOf(true), host.completed)
    }

    @Test
    fun replacingActivityCancelsPendingWorkWithoutApplyingToEitherWindow() {
        val old = DispatchHost()
        val replacement = DispatchHost()
        old.dispatch { error("Old request must not migrate") }
        old.coordinator.attach(replacement)
        old.ui.single().run()
        assertEquals(listOf(false), old.completed)
        assertTrue(replacement.completed.isEmpty())
    }

    @Test
    fun backgroundDispatchRejectsUnusableActivityAndRechecksBeforeApplying() {
        val host = DispatchHost()
        host.usable = false
        assertFalse(host.dispatch { error("Unusable activity") })
        assertTrue(host.ui.isEmpty())

        host.usable = true
        assertTrue(host.dispatch { error("Activity became unusable") })
        host.usable = false
        host.ui.single().run()
        assertTrue(host.deferred.isEmpty())
    }

    @Test
    fun queuedDispatchCompletesWithFailureWhenActivityBecomesUnusable() {
        val host = DispatchHost()
        var attempts = 0
        assertTrue(host.dispatch {
            attempts++
            true
        })
        host.usable = false
        host.ui.removeFirst().run()
        assertEquals(0, attempts)
        assertTrue(host.ui.isEmpty())
        assertTrue(host.deferred.isEmpty())
        assertEquals(listOf(false), host.completed)
    }

    @Test(timeout = 1000)
    fun rapidRequestsReturnWithoutWaitingAndOnlyApplyLatestRate() {
        val host = DispatchHost()
        val applied = mutableListOf<Int>()
        repeat(10) { index ->
            assertTrue(host.dispatch { applied.add(index) })
        }
        assertTrue(applied.isEmpty())
        host.ui.forEach { it.run() }
        assertEquals(listOf(9), applied)
        assertEquals(listOf(true), host.completed)
        assertTrue(host.deferred.isEmpty())
    }

    @Test
    fun missingSurfaceRetriesOnceWhetherOrNotTheSurfaceBecomesReady() {
        for (readyOnRetry in listOf(true, false)) {
            val host = DispatchHost()
            var surfaceReady = false
            val attempts = mutableListOf<Boolean>()
            host.dispatch { missing ->
                attempts.add(surfaceReady)
                if (!surfaceReady) missing()
                surfaceReady
            }
            host.ui.removeFirst().run()
            assertEquals(listOf(false), attempts)
            assertTrue(host.completed.isEmpty())
            surfaceReady = readyOnRetry
            host.deferred.removeFirst().run()
            assertEquals(listOf(false, readyOnRetry), attempts)
            assertEquals(listOf(readyOnRetry), host.completed)
            assertTrue(host.ui.isEmpty())
            assertTrue(host.deferred.isEmpty())
        }
    }

    @Test
    fun supersededDuringApplyDoesNotScheduleSurfaceRetry() {
        val host = DispatchHost()
        host.dispatch { missing ->
            missing()
            assertTrue(host.dispatch(isMainThread = true) { true })
            false
        }
        host.ui.removeFirst().run()
        assertTrue(host.deferred.isEmpty())
    }

    @Test
    fun newerMainThreadRequestCancelsDeferredSurfaceRetry() {
        val host = DispatchHost()
        val applied = mutableListOf<Int>()
        host.dispatch { missing ->
            applied.add(60)
            missing()
            false
        }
        host.ui.removeFirst().run()
        assertTrue(host.dispatch(isMainThread = true) { applied.add(120) })
        host.deferred.single().run()
        assertEquals(listOf(60, 120), applied)
    }

    @Test
    fun deferredRetrySkipsActivityThatBecameUnusable() {
        val host = DispatchHost()
        var attempts = 0
        host.dispatch { missing ->
            attempts++
            missing()
            false
        }
        host.ui.removeFirst().run()
        host.usable = false
        host.deferred.single().run()
        assertEquals(1, attempts)
    }

    @Test
    fun applyTargetFrameRatePlanReturnsFalseWithoutValidSurfaceOnApi30Plus() {
        val plan = TargetFrameRatePlan(preferredDisplayModeId = 2, preferredRefreshRate = 120f, surfaceFrameRate = 120f)
        var surfaceCalled = false

        val appliedMissingSurface = AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = true,
            plan = plan,
            applyWindowAttributes = { true },
            hasValidSurface = { false },
            applySurfaceFrameRate = { _, _, _ ->
                surfaceCalled = true
                true
            },
        )
        assertFalse(appliedMissingSurface)
        assertFalse(surfaceCalled)

        val appliedSurfaceThrows = AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = true,
            plan = plan,
            applyWindowAttributes = { true },
            hasValidSurface = { true },
            applySurfaceFrameRate = { _, _, _ -> throw IllegalStateException("surface destroyed") },
        )
        assertFalse(appliedSurfaceThrows)

        val appliedWindowThrows = AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = false,
            plan = plan,
            applyWindowAttributes = { throw SecurityException("window detached") },
            hasValidSurface = { false },
            applySurfaceFrameRate = { _, _, _ -> true },
        )
        assertFalse(appliedWindowThrows)
    }

    @Test
    fun applyTargetFrameRatePlanReportsTrueWhenRequiredCallsSucceed() {
        val highPlan = TargetFrameRatePlan(preferredDisplayModeId = 3, preferredRefreshRate = 120f, surfaceFrameRate = 120f)
        var capturedRate = -1f
        var capturedFixed = false
        var capturedAlways = false

        val appliedHigh = AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = true,
            plan = highPlan,
            applyWindowAttributes = { true },
            hasValidSurface = { true },
            applySurfaceFrameRate = { rate, fixed, always ->
                capturedRate = rate
                capturedFixed = fixed
                capturedAlways = always
                true
            },
        )
        assertTrue(appliedHigh)
        assertEquals(120f, capturedRate, 0.001f)
        assertTrue(capturedFixed)
        assertTrue(capturedAlways)

        val resetPlan = TargetFrameRatePlan(preferredDisplayModeId = 0, preferredRefreshRate = 0f, surfaceFrameRate = 0f)
        val appliedReset = AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = true,
            plan = resetPlan,
            applyWindowAttributes = { true },
            hasValidSurface = { true },
            applySurfaceFrameRate = { rate, fixed, always ->
                capturedRate = rate
                capturedFixed = fixed
                capturedAlways = always
                true
            },
        )
        assertTrue(appliedReset)
        assertEquals(0f, capturedRate, 0.001f)
        assertFalse(capturedFixed)
        assertFalse(capturedAlways)

        val appliedLegacy = AndroidDisplayRefreshHelper.applyTargetFrameRatePlan(
            requiresSurfaceApi = false,
            plan = highPlan,
            applyWindowAttributes = { true },
            hasValidSurface = { false },
            applySurfaceFrameRate = { _, _, _ -> false },
        )
        assertTrue(appliedLegacy)
    }

    @Test
    fun androidMemoryInfoHelperFormatsBoundedJsonSnapshot() {
        val json = AndroidMemoryInfoHelper.formatJson(
            AndroidMemorySnapshot(
                availMem = 2_147_483_648L,
                totalMem = 12_884_901_888L,
                threshold = 268_435_456L,
                lowMemory = true,
            ),
        )
        assertTrue(json.contains("\"availMem\":2147483648"))
        assertTrue(json.contains("\"totalMem\":12884901888"))
        assertTrue(json.contains("\"threshold\":268435456"))
        assertTrue(json.contains("\"lowMemory\":true"))

        val clamped = AndroidMemoryInfoHelper.formatJson(
            AndroidMemorySnapshot(
                availMem = -10L,
                totalMem = -20L,
                threshold = -1L,
                lowMemory = false,
            ),
        )
        assertTrue(clamped.contains("\"availMem\":0"))
        assertTrue(clamped.contains("\"totalMem\":0"))
        assertTrue(clamped.contains("\"threshold\":0"))
        assertTrue(clamped.contains("\"lowMemory\":false"))
    }
}
