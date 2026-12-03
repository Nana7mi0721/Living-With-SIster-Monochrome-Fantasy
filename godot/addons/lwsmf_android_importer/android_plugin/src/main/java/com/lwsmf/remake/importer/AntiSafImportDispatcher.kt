package com.lwsmf.remake.importer

import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent

internal object AntiSafImportDispatcher {
    private const val CHOOSER_TITLE = "选择存档文件"

    internal data class PickerLaunchSpec(
        val tier: Int,
        val action: String,
        val wrapWithChooser: Boolean,
        val chooserTitle: String?,
        val openableCategory: Boolean,
        val mimeType: String,
        val allowMultiple: Boolean,
        val localOnly: Boolean,
    )

    internal fun buildPickerCascadeSpecs(): List<PickerLaunchSpec> = listOf(
        // Direct GET_CONTENT launches system DocumentsUI directly so OEM file managers appear in its sidebar.
        PickerLaunchSpec(
            tier = 1,
            action = Intent.ACTION_GET_CONTENT,
            wrapWithChooser = false,
            chooserTitle = null,
            openableCategory = true,
            mimeType = "*/*",
            allowMultiple = true,
            localOnly = true,
        ),
        PickerLaunchSpec(
            tier = 2,
            action = Intent.ACTION_GET_CONTENT,
            wrapWithChooser = true,
            chooserTitle = CHOOSER_TITLE,
            openableCategory = true,
            mimeType = "*/*",
            allowMultiple = true,
            localOnly = true,
        ),
        PickerLaunchSpec(
            tier = 3,
            action = Intent.ACTION_OPEN_DOCUMENT,
            wrapWithChooser = false,
            chooserTitle = null,
            openableCategory = true,
            mimeType = "*/*",
            allowMultiple = true,
            localOnly = false,
        ),
        PickerLaunchSpec(
            tier = 4,
            action = Intent.ACTION_GET_CONTENT,
            wrapWithChooser = true,
            chooserTitle = CHOOSER_TITLE,
            openableCategory = false,
            mimeType = "*/*",
            allowMultiple = false,
            localOnly = false,
        ),
    )

    internal fun buildIntent(spec: PickerLaunchSpec): Intent {
        val baseIntent = Intent(spec.action).apply {
            if (spec.openableCategory) {
                addCategory(Intent.CATEGORY_OPENABLE)
            }
            type = spec.mimeType
            if (spec.allowMultiple) {
                putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
            }
            if (spec.localOnly) {
                putExtra(Intent.EXTRA_LOCAL_ONLY, true)
            }
        }
        return if (spec.wrapWithChooser) {
            Intent.createChooser(baseIntent, spec.chooserTitle ?: CHOOSER_TITLE)
        } else {
            baseIntent
        }
    }

    internal fun dispatchWithCascade(starter: (PickerLaunchSpec) -> Boolean): Boolean {
        for (spec in buildPickerCascadeSpecs()) {
            if (starter(spec)) {
                return true
            }
        }
        return false
    }

    fun dispatchSmartPicker(activity: Activity, requestCode: Int): Boolean {
        // Drive 4-tier try-catch fallback directly without resolveActivity() to avoid API 30+ false negatives.
        return dispatchWithCascade { spec ->
            tryStartForResult(activity, buildIntent(spec), requestCode)
        }
    }

    private fun tryStartForResult(activity: Activity, intent: Intent, requestCode: Int): Boolean {
        return try {
            activity.startActivityForResult(intent, requestCode)
            true
        } catch (_: ActivityNotFoundException) {
            false
        } catch (_: SecurityException) {
            false
        }
    }
}
