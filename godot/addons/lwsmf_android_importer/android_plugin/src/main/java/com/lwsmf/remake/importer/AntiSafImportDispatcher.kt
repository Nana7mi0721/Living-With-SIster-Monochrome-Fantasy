package com.lwsmf.remake.importer

import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent

internal object AntiSafImportDispatcher {
    fun dispatchSmartPicker(activity: Activity, requestCode: Int): Boolean {
        // Drive 3-tier try-catch fallback directly without resolveActivity() to avoid API 30+ false negatives.
        val l1GetContentLocal = Intent.createChooser(
            Intent(Intent.ACTION_GET_CONTENT).apply {
                addCategory(Intent.CATEGORY_OPENABLE)
                type = "*/*"
                putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
                putExtra(Intent.EXTRA_LOCAL_ONLY, true)
            },
            "选择存档文件",
        )
        if (tryStartForResult(activity, l1GetContentLocal, requestCode)) {
            return true
        }

        val l2OpenDocument = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE)
            type = "*/*"
            putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
        }
        if (tryStartForResult(activity, l2OpenDocument, requestCode)) {
            return true
        }

        val l3GetContentCompat = Intent.createChooser(
            Intent(Intent.ACTION_GET_CONTENT).apply {
                type = "*/*"
            },
            "选择存档文件",
        )
        if (tryStartForResult(activity, l3GetContentCompat, requestCode)) {
            return true
        }

        return false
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
