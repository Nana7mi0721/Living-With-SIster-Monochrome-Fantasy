package com.lwsmf.remake.importer

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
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

        assertEquals(11, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 90)?.modeId)
        assertEquals(12, AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 120)?.modeId)
        assertNull(AndroidDisplayRefreshHelper.selectDisplayModeForTarget(modes, 1440, 3168, 60))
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
    fun buildTargetFrameRatePlanResetsModeAndRatesAtOrBelow60() {
        val modes = listOf(
            DisplayModeSpec(modeId = 1, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 60.0f),
            DisplayModeSpec(modeId = 2, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 90.0f),
            DisplayModeSpec(modeId = 3, physicalWidth = 1440, physicalHeight = 3168, refreshRate = 120.0f),
        )

        val highPlan = AndroidDisplayRefreshHelper.buildTargetFrameRatePlan(modes, 1440, 3168, 120)
        assertEquals(3, highPlan.preferredDisplayModeId)
        assertEquals(120.0f, highPlan.preferredRefreshRate, 0.001f)
        assertEquals(120.0f, highPlan.surfaceFrameRate, 0.001f)

        for (lowTarget in listOf(60, 30, 15, 0)) {
            val resetPlan = AndroidDisplayRefreshHelper.buildTargetFrameRatePlan(modes, 1440, 3168, lowTarget)
            assertEquals(0, resetPlan.preferredDisplayModeId)
            assertEquals(0.0f, resetPlan.preferredRefreshRate, 0.001f)
            assertEquals(0.0f, resetPlan.surfaceFrameRate, 0.001f)
        }
    }
}
