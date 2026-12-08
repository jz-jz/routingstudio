package com.routingstudio.routing_studio

import android.content.Context
import android.util.AtomicFile
import android.system.ErrnoException
import android.system.OsConstants
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileNotFoundException
import java.io.InputStream
import java.io.RandomAccessFile

internal class VpnProfileStore(context: Context) {
    private val profile = AtomicFile(File(context.noBackupFilesDir, "routing-vpn-profile.yml"))
    private val lockFile = File(context.noBackupFilesDir, "routing-vpn-profile.lock")
    private val selectionFile = AtomicFile(File(context.noBackupFilesDir, "routing-vpn-selections.json"))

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

    fun ensureDefault() = locked {
        try {
            profile.openRead().use { Unit }
        } catch (missing: FileNotFoundException) {
            if ((missing.cause as? ErrnoException)?.errno != OsConstants.ENOENT) throw missing
            write("proxies: []\nrules:\n  - MATCH,DIRECT\n".toByteArray())
        }
    }

    fun load(): ActiveProfile = locked {
        ActiveProfile(AndroidRoutingProfile.parse(readCurrent()), readSelections())
    }

    data class ActiveProfile(val profile: AndroidRoutingProfile, val selections: Map<String, String>) {
        val ipv6Mode: String get() = selections[ipv6Override] ?: "source"
        val enableIpv6: Boolean get() = when (ipv6Mode) {
            "enabled" -> true
            "disabled" -> false
            else -> profile.ipv6
        }
    }

    fun summary(): Map<String, Any> = load().let { current ->
        val (config, selections) = current
        mapOf("rules" to config.ruleText.take(200), "ruleCount" to config.ruleText.size,
            "outlets" to config.outlets, "defaultOutlet" to config.defaultOutlet,
            "ipv6Mode" to current.ipv6Mode, "ipv6" to current.enableIpv6,
            "groups" to config.groups.map { (name, members) ->
                mapOf("name" to name, "members" to members,
                    "selected" to (selections[name]?.takeIf { it in members } ?: members.first()))
            })
    }

    fun selectGroup(group: String, outlet: String) = locked {
        val config = AndroidRoutingProfile.parse(readCurrent())
        if (outlet !in config.groups[group].orEmpty()) throw QuickRuleRejected(IllegalArgumentException("无效策略组出口。"))
        val updated = readSelections().filter { (name, selected) ->
            name == ipv6Override || selected in config.groups[name].orEmpty()
        }.toMutableMap()
        updated[group] = outlet
        write(JSONObject(updated).toString().toByteArray(), selectionFile)
    }

    fun setIpv6(mode: String) = locked {
        if (mode !in listOf("source", "enabled", "disabled")) {
            throw QuickRuleRejected(IllegalArgumentException("无效 IPv6 设置。"))
        }
        val updated = readSelections().toMutableMap()
        if (mode == "source") updated.remove(ipv6Override) else updated[ipv6Override] = mode
        write(JSONObject(updated).toString().toByteArray(), selectionFile)
    }

    private fun readSelections(): Map<String, String> {
        val bytes = try {
            selectionFile.openRead().use(::readProfile)
        } catch (missing: FileNotFoundException) {
            if ((missing.cause as? ErrnoException)?.errno != OsConstants.ENOENT) throw missing
            return emptyMap()
        }
        try {
            val objectValue = JSONObject(bytes.decodeToString())
            return objectValue.keys().asSequence().associateWith { objectValue.getString(it) }
        } catch (invalid: org.json.JSONException) {
            throw java.io.IOException("无效策略选择文件。", invalid)
        }
    }

    private fun readCurrent(): ByteArray = profile.openRead().use(::readProfile)

    fun previewImport(source: InputStream): ImportPreview {
        val data = readProfile(source)
        val parsed = AndroidRoutingProfile.parse(data)
        return ImportPreview(data, parsed.proxies.size, parsed.groups.size, parsed.ruleText.size)
    }

    fun confirmImport(preview: ImportPreview) = locked { write(preview.data) }

    data class ImportPreview(val data: ByteArray, val outlets: Int, val groups: Int, val rules: Int) {
        fun fields() = mapOf("outlets" to outlets, "groups" to groups, "rules" to rules)
    }

    fun quickRuleOutlets(): List<String> = AndroidRoutingProfile.parse(read()).outlets

    fun prependQuickRule(app: String, domain: String, outlet: String, cidr: String = "", port: String = "") = locked {
        val previous = readCurrent()
        val parsed = AndroidRoutingProfile.parse(previous)
        val updated = try {
            parsed.prepend(app, domain, outlet, cidr, port)
        } catch (failure: IllegalArgumentException) {
            throw QuickRuleRejected(failure)
        }
        if (!previous.contentEquals(updated)) write(updated)
    }

    private fun write(data: ByteArray, target: AtomicFile = profile) {
        val output = target.startWrite()
        try {
            output.write(data)
            target.finishWrite(output)
        } catch (failure: java.io.IOException) {
            target.failWrite(output)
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
        private const val ipv6Override = "android:ipv6"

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
