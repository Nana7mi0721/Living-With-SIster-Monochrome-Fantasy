package com.lwsmf.remake

import android.content.ContentResolver
import android.content.Context
import android.content.res.AssetManager
import android.net.Uri
import java.io.DataInputStream
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.util.zip.CRC32
import java.util.zip.ZipFile

internal object HostFiles {
    private const val SAVE_LIMIT = 32L * 1024 * 1024
    private const val ZIP_LIMIT = 256L * 1024 * 1024
    private const val ZIP_HEADER = 0x504b0304

    fun stageAssets(context: Context): File {
        val root = context.filesDir.resolve("bundled-data")
        check(root.mkdirs() || root.isDirectory)
        val revision = context.packageManager.getPackageInfo(context.packageName, 0).lastUpdateTime
        val ready = root.resolve(revision.toString())
        if (!ready.isDirectory) {
            val pending = root.resolve("incoming")
            check(pending.deleteRecursively())
            try {
                copyTree(context.assets, "game", pending)
                Files.move(pending.toPath(), ready.toPath(), StandardCopyOption.ATOMIC_MOVE)
            } finally {
                pending.deleteRecursively()
            }
        }
        root.listFiles()?.filter { it != ready && it.name.toLongOrNull() != null }?.forEach { it.deleteRecursively() }
        return ready
    }

    private fun copyTree(assets: AssetManager, path: String, directory: File) {
        check(directory.mkdir())
        for (name in requireNotNull(assets.list(path))) {
            if (name.equals("Save", ignoreCase = true) || name == "media.pak") continue
            require(name !in listOf(".", "..") && '/' !in name && '\\' !in name)
            val source = "$path/$name"
            val target = directory.resolve(name)
            if (requireNotNull(assets.list(source)).isNotEmpty()) {
                copyTree(assets, source, target)
            } else {
                assets.open(source).use { input -> target.outputStream().use { input.copyTo(it) } }
            }
        }
    }

    fun importSave(context: Context, uri: Uri, consume: (String) -> Boolean) {
        require(uri.scheme == ContentResolver.SCHEME_CONTENT)
        withStaging(context, "save-imports") { file ->
            val archive = requireNotNull(context.contentResolver.openInputStream(uri)).buffered().use { input ->
                input.mark(4)
                val isZip = DataInputStream(input).readInt() == ZIP_HEADER
                input.reset()
                val limit = if (isZip) ZIP_LIMIT else SAVE_LIMIT
                file.outputStream().use { copyBounded(input, it, limit) }
                isZip
            }
            if (archive) verifyArchive(file)
            check(consume(file.absolutePath))
        }
    }

    fun exportSave(context: Context, uri: Uri, produce: (String) -> Boolean) {
        require(uri.scheme == ContentResolver.SCHEME_CONTENT)
        withStaging(context, "save-exports") { file ->
            check(produce(file.absolutePath))
            require(file.length() in 1..ZIP_LIMIT)
            verifyArchive(file)
            file.inputStream().use { input ->
                requireNotNull(context.contentResolver.openOutputStream(uri, "wt")).use { output ->
                    copyBounded(input, output, ZIP_LIMIT)
                }
            }
        }
    }

    private fun withStaging(context: Context, name: String, operation: (File) -> Unit) {
        val directory = context.cacheDir.resolve(name)
        check(directory.mkdirs() || directory.isDirectory)
        val file = directory.resolve("transfer.tmp")
        Files.deleteIfExists(file.toPath())
        check(file.createNewFile())
        try {
            operation(file)
        } finally {
            file.delete()
        }
    }

    private fun copyBounded(input: InputStream, output: OutputStream, limit: Long) {
        val buffer = ByteArray(65536)
        var total = 0L
        while (true) {
            val count = input.read(buffer)
            if (count < 0) break
            total += count
            require(count > 0 && total <= limit)
            output.write(buffer, 0, count)
        }
        require(total > 0)
    }

    private fun verifyArchive(file: File) {
        ZipFile(file).use { zip ->
            require(zip.size() in 1..1024)
            val names = mutableSetOf<String>()
            val buffer = ByteArray(65536)
            var remaining = ZIP_LIMIT
            for (entry in zip.entries()) {
                val path = entry.name.removeSuffix("/")
                require('\\' !in path && ':' !in path && '\u0000' !in path && names.add(path))
                require(path.split('/').none { it.isEmpty() || it == "." || it == ".." })
                require(entry.size in 0..remaining)
                val crc = CRC32()
                var size = 0L
                zip.getInputStream(entry).use { input ->
                    while (true) {
                        val count = input.read(buffer)
                        if (count < 0) break
                        size += count
                        require(count > 0 && size <= entry.size)
                        crc.update(buffer, 0, count)
                    }
                }
                require(size == entry.size && crc.value == entry.crc)
                remaining -= size
            }
            require(remaining < ZIP_LIMIT)
        }
    }
}
