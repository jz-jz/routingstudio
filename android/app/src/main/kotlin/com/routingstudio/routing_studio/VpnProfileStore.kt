package com.routingstudio.routing_studio

import android.content.Context
import android.util.AtomicFile
import android.system.ErrnoException
import android.system.OsConstants
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileNotFoundException
import java.io.InputStream
import java.io.RandomAccessFile

internal class VpnProfileStore(context: Context) {
    private val profile = AtomicFile(File(context.noBackupFilesDir, "routing-vpn-profile.yml"))
    private val lockFile = File(context.noBackupFilesDir, "routing-vpn-profile.lock")

    fun exists(): Boolean = locked {
        try {
            // openRead 会恢复尚未完成的原子写入，不能绕过它直接判断 baseFile。
            profile.openRead().use { true }
        } catch (missing: FileNotFoundException) {
            if ((missing.cause as? ErrnoException)?.errno != OsConstants.ENOENT) throw missing
            false
        }
    }

    fun read(): ByteArray = locked { readCurrent() }

    private fun readCurrent(): ByteArray = profile.openRead().use(::readProfile)

    fun previewImport(source: InputStream): ImportPreview {
        val data = readProfile(source)
        val parsed = AndroidRoutingProfile.parse(data)
        return ImportPreview(data, parsed.proxies.size)
    }

    fun confirmImport(preview: ImportPreview) = locked { write(preview.data) }

    data class ImportPreview(val data: ByteArray, val outlets: Int)

    fun quickRuleOutlets(): List<String> = AndroidRoutingProfile.parse(read()).outlets

    fun prependQuickRule(app: String, domain: String, outlet: String) = locked {
        val previous = readCurrent()
        val parsed = AndroidRoutingProfile.parse(previous)
        val updated = try {
            parsed.prepend(app, domain, outlet)
        } catch (failure: IllegalArgumentException) {
            throw QuickRuleRejected(failure)
        }
        if (!previous.contentEquals(updated)) write(updated)
    }

    private fun write(data: ByteArray) {
        val output = profile.startWrite()
        try {
            output.write(data)
            profile.finishWrite(output)
        } catch (failure: java.io.IOException) {
            profile.failWrite(output)
            throw failure
        }
    }

    private fun <T> locked(action: () -> T): T = synchronized(processLock) {
        // AtomicFile 只保证提交/恢复；同进程多实例与 VPN 独立进程仍须串行读写。
        RandomAccessFile(lockFile, "rw").use { file ->
            file.channel.lock().use { action() }
        }
    }

    private companion object {
        val processLock = Any()
        const val maxBytes = 1_048_576

        fun readProfile(source: InputStream): ByteArray {
            val output = ByteArrayOutputStream()
            val buffer = ByteArray(8192)
            var remaining = maxBytes + 1
            while (remaining > 0) {
                val count = source.read(buffer, 0, minOf(buffer.size, remaining))
                if (count == -1) break
                output.write(buffer, 0, count)
                remaining -= count
            }
            require(output.size() in 1..maxBytes) { "配置为空或超过 1 MiB。" }
            return output.toByteArray()
        }
    }
}

internal class QuickRuleRejected(cause: IllegalArgumentException) : Exception(cause)
