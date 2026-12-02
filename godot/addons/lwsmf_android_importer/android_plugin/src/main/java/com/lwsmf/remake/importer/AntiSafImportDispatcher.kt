package com.lwsmf.remake.importer

import android.app.Activity
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import java.util.Locale

internal object AntiSafImportDispatcher {
    private val OEM_FILE_MANAGER_PACKAGES: List<Pair<Set<String>, List<String>>> = listOf(
        setOf("xiaomi", "redmi", "poco", "blackshark") to listOf(
            "com.android.fileexplorer",
            "com.mi.android.globalFileexplorer",
        ),
        setOf("huawei") to listOf("com.huawei.filemanager"),
        setOf("honor") to listOf("com.hihonor.filemanager", "com.huawei.filemanager"),
        setOf("oppo", "oneplus", "realme") to listOf("com.coloros.filemanager"),
        setOf("vivo", "iqoo") to listOf("com.android.filemanager"),
        setOf("samsung") to listOf("com.sec.android.app.myfiles"),
    )

    internal fun candidatePackagesForDevice(manufacturer: String, brand: String): List<String> {
        val keys = setOf(
            manufacturer.lowercase(Locale.ROOT).trim(),
            brand.lowercase(Locale.ROOT).trim(),
        )
        val out = LinkedHashSet<String>()
        for ((oemKeys, packages) in OEM_FILE_MANAGER_PACKAGES) {
            if (keys.any { it in oemKeys }) {
                out.addAll(packages)
            }
        }
        return out.toList()
    }

    fun dispatchSmartPicker(activity: Activity, requestCode: Int): Boolean {
        val pm = activity.packageManager

        // Step 1: Prefer OEM file manager via ACTION_GET_CONTENT to bypass stripped AOSP DocumentsUI.
        val oemPackages = candidatePackagesForDevice(Build.MANUFACTURER.orEmpty(), Build.BRAND.orEmpty())
        for (pkg in oemPackages) {
            val oemIntent = buildGetContentIntent().apply { setPackage(pkg) }
            if (pm.resolveActivity(oemIntent, PackageManager.MATCH_DEFAULT_ONLY) != null) {
                if (tryStartForResult(activity, oemIntent, requestCode)) {
                    return true
                }
            }
        }

        // Step 2: Generic ACTION_GET_CONTENT chooser (exposes ZArchiver / MT / OEM pickers).
        val genericGetContent = buildGetContentIntent()
        if (pm.resolveActivity(genericGetContent, PackageManager.MATCH_DEFAULT_ONLY) != null) {
            val chooser = Intent.createChooser(genericGetContent, "选择存档文件")
            if (tryStartForResult(activity, chooser, requestCode)) {
                return true
            }
        }

        // Step 3: Fallback to system SAF ACTION_OPEN_DOCUMENT.
        val openDocIntent = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
            type = "*/*"
            addCategory(Intent.CATEGORY_OPENABLE)
            putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
        }
        if (tryStartForResult(activity, openDocIntent, requestCode)) {
            return true
        }

        // Step 4: Caller falls back to LAN QR upload or reverse share guidance.
        return false
    }

    private fun buildGetContentIntent(): Intent {
        return Intent(Intent.ACTION_GET_CONTENT).apply {
            type = "*/*"
            addCategory(Intent.CATEGORY_OPENABLE)
            putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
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
