package com.routingstudio.routing_studio

import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.net.URI
import java.net.URISyntaxException
import java.nio.ByteBuffer
import java.util.Locale

internal data class UniVpnSite(val host: String, val port: Int, val username: String?) {
    fun fields() = mapOf("host" to host, "port" to port, "username" to username)

    companion object {
        private const val maxBytes = 64 * 1024
        private val hostLabel = Regex("[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", RegexOption.IGNORE_CASE)
        private val ipv6Literal = Regex("[0-9a-f:.]+", RegexOption.IGNORE_CASE)
        private val decimal = Regex("[0-9]+")

        fun create(host: String, port: Int, username: String?): UniVpnSite? {
            if (port !in 1..65535 || !validHost(host)) return null
            val account = username?.trim()?.takeIf(String::isNotEmpty)
            if (account != null && !validUsername(account)) return null
            return UniVpnSite(host.lowercase(Locale.ROOT), port, account)
        }

        fun read(input: InputStream): UniVpnSite? {
            val bytes = ByteArrayOutputStream()
            val buffer = ByteArray(4096)
            while (bytes.size() <= maxBytes) {
                val count = input.read(buffer, 0, minOf(buffer.size, maxBytes + 1 - bytes.size()))
                if (count == -1) break
                bytes.write(buffer, 0, count)
            }
            val data = bytes.toByteArray()
            if (data.isEmpty() || data.size > maxBytes) return null
            val encoded = ByteBuffer.wrap(data)
            val charset = when {
                startsWith(data, 0xef, 0xbb, 0xbf) -> Charsets.UTF_8.also { encoded.position(3) }
                startsWith(data, 0xff, 0xfe) -> Charsets.UTF_16LE.also { encoded.position(2) }
                startsWith(data, 0xfe, 0xff) -> Charsets.UTF_16BE.also { encoded.position(2) }
                else -> Charsets.UTF_8
            }
            val values = mutableMapOf<String, String>()
            val duplicateAccounts = mutableSetOf<String>()
            var inGlobal = false
            for (raw in charset.newDecoder().decode(encoded).lineSequence()) {
                val line = raw.trim()
                if (line.startsWith('[')) {
                    inGlobal = line.equals("[GLOBAL]", ignoreCase = true)
                    continue
                }
                if (!inGlobal || line.startsWith(';') || line.startsWith('#')) continue
                val separator = line.indexOf('=')
                if (separator < 1) continue
                val key = line.substring(0, separator).trim().lowercase(Locale.ROOT)
                if (key != "gatewayaddress" && key != "gatewayport" && key != "username" && key != "profileuser") continue
                if (values.put(key, line.substring(separator + 1).trim()) != null) {
                    if (key == "gatewayaddress" || key == "gatewayport") return null
                    duplicateAccounts.add(key)
                }
            }
            val host = values["gatewayaddress"] ?: return null
            val port = values["gatewayport"]?.takeIf(decimal::matches)?.toIntOrNull() ?: return null
            val accountKey = if ("username" in values) "username" else "profileuser"
            val username = values[accountKey]?.takeIf { accountKey !in duplicateAccounts && validUsername(it) }
            return create(host, port, username)
        }

        private fun startsWith(data: ByteArray, vararg prefix: Int): Boolean =
            data.size >= prefix.size && prefix.indices.all { data[it].toInt() and 0xff == prefix[it] }

        private fun validUsername(username: String): Boolean =
            username.length in 1..128 && username.none { it.isISOControl() || Character.getType(it) == Character.FORMAT.toInt() }

        private fun validHost(host: String): Boolean {
            if (host.length !in 1..253) return false
            if (':' in host) {
                if (!ipv6Literal.matches(host)) return false
                return try {
                    URI("https://[$host]").host != null
                } catch (_: URISyntaxException) {
                    false
                }
            }
            val labels = host.removeSuffix(".").split('.')
            if (labels.all(decimal::matches)) {
                return labels.size == 4 && labels.all {
                    it.length <= 3 && (it == "0" || !it.startsWith('0')) && it.toInt() <= 255
                }
            }
            return labels.all(hostLabel::matches)
        }
    }
}
