package com.routingstudio.routing_studio

import android.content.Context
import android.util.AtomicFile
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.InputStream

internal class VpnProfileStore(context: Context) {
    private val profile = AtomicFile(File(context.noBackupFilesDir, "routing-vpn-profile.yml"))

    fun exists(): Boolean = profile.baseFile.isFile

    fun read(): ByteArray = profile.baseFile.inputStream().use(::readProfile)

    fun previewImport(source: InputStream): ImportPreview {
        val data = readProfile(source)
        val parsed = AndroidRoutingProfile.parse(data)
        return ImportPreview(data, parsed.proxies.size)
    }

    fun confirmImport(preview: ImportPreview) = write(preview.data)

    data class ImportPreview(val data: ByteArray, val outlets: Int)

    fun quickRuleOutlets(): List<String> = AndroidRoutingProfile.parse(read()).outlets

    fun prependQuickRule(app: String, domain: String, outlet: String) {
        val previous = read()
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

    private companion object {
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
