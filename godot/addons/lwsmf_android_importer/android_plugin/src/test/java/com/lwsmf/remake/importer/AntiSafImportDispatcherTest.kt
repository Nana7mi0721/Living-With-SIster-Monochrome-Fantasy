package com.lwsmf.remake.importer

import android.content.Intent
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AntiSafImportDispatcherTest {
    @Test
    fun buildPickerCascadeSpecsDefinesExpectedFourTierDocumentsUiOrder() {
        val specs = AntiSafImportDispatcher.buildPickerCascadeSpecs()
        assertEquals(4, specs.size)

        val l1 = specs[0]
        assertEquals(1, l1.tier)
        assertEquals(Intent.ACTION_GET_CONTENT, l1.action)
        assertFalse(l1.wrapWithChooser)
        assertNull(l1.chooserTitle)
        assertTrue(l1.openableCategory)
        assertEquals("*/*", l1.mimeType)
        assertTrue(l1.allowMultiple)
        assertTrue(l1.localOnly)

        val l2 = specs[1]
        assertEquals(2, l2.tier)
        assertEquals(Intent.ACTION_GET_CONTENT, l2.action)
        assertTrue(l2.wrapWithChooser)
        assertEquals("选择存档文件", l2.chooserTitle)
        assertTrue(l2.openableCategory)
        assertEquals("*/*", l2.mimeType)
        assertTrue(l2.allowMultiple)
        assertTrue(l2.localOnly)

        val l3 = specs[2]
        assertEquals(3, l3.tier)
        assertEquals(Intent.ACTION_OPEN_DOCUMENT, l3.action)
        assertFalse(l3.wrapWithChooser)
        assertNull(l3.chooserTitle)
        assertTrue(l3.openableCategory)
        assertEquals("*/*", l3.mimeType)
        assertTrue(l3.allowMultiple)
        assertFalse(l3.localOnly)

        val l4 = specs[3]
        assertEquals(4, l4.tier)
        assertEquals(Intent.ACTION_GET_CONTENT, l4.action)
        assertTrue(l4.wrapWithChooser)
        assertEquals("选择存档文件", l4.chooserTitle)
        assertFalse(l4.openableCategory)
        assertEquals("*/*", l4.mimeType)
        assertFalse(l4.allowMultiple)
        assertFalse(l4.localOnly)
    }

    @Test
    fun dispatchWithCascadeStopsAtFirstSuccessfulTierAndFallsThroughWhenAllFail() {
        val attemptsWhenL1Succeeds = mutableListOf<Int>()
        assertTrue(
            AntiSafImportDispatcher.dispatchWithCascade { spec ->
                attemptsWhenL1Succeeds.add(spec.tier)
                spec.tier == 1
            },
        )
        assertEquals(listOf(1), attemptsWhenL1Succeeds)

        val attemptsWhenL3Succeeds = mutableListOf<Int>()
        assertTrue(
            AntiSafImportDispatcher.dispatchWithCascade { spec ->
                attemptsWhenL3Succeeds.add(spec.tier)
                spec.tier == 3
            },
        )
        assertEquals(listOf(1, 2, 3), attemptsWhenL3Succeeds)

        val attemptsWhenL4Succeeds = mutableListOf<Int>()
        assertTrue(
            AntiSafImportDispatcher.dispatchWithCascade { spec ->
                attemptsWhenL4Succeeds.add(spec.tier)
                spec.tier == 4
            },
        )
        assertEquals(listOf(1, 2, 3, 4), attemptsWhenL4Succeeds)

        val attemptsWhenAllFail = mutableListOf<Int>()
        assertFalse(
            AntiSafImportDispatcher.dispatchWithCascade { spec ->
                attemptsWhenAllFail.add(spec.tier)
                false
            },
        )
        assertEquals(listOf(1, 2, 3, 4), attemptsWhenAllFail)
    }
}
