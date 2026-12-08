package com.routingstudio.routing_studio

import java.io.DataInputStream
import java.io.IOException
import java.io.OutputStream
import java.net.Inet4Address
import java.net.InetAddress
import java.nio.CharBuffer
import java.security.MessageDigest
import java.util.Locale

internal class UniVpnFailure(val code: String, message: String) : IOException(message)

internal object AndroidUniVpnProtocol {
    private const val magic = 0xc192a4d6.toInt()
    private const val legacyMagic = 0xfefcefbe.toInt()
    const val LEGACY_DATA = 2
    const val LEGACY_KEEPALIVE = 7
    const val V1_DATA = 0x66
    const val V1_DATA_KEEPALIVE = 0x65
    const val V1_CONTROL_KEEPALIVE = 6

    data class Lease(val address: Inet4Address, val dns: List<Inet4Address>)
    data class Frame(val command: Int, val payload: ByteArray)

    fun hello(input: DataInputStream, output: OutputStream, domain: String): Boolean {
        val request = ByteArray(340)
        request.setInt(0, legacyMagic)
        request.setInt(4, magic)
        request.setWord(12, 0x1d)
        request.setWord(14, 324)
        domain.toByteArray().also {
            require(it.size in 1..256)
            it.copyInto(request, 80)
        }
        request[337] = 1
        output.write(request)
        val header = input.bytes(8)
        if (header.int(0) == legacyMagic && header.int(4) == magic) {
            val tail = input.bytes(8)
            if (tail.word(4) != 0x1d || tail.word(6) !in 4..4096) invalid()
            input.bytes(tail.word(6)).fill(0)
            return true
        }
        if (header.int(0) != magic || header[4] != 1.toByte() || header[5] != 0.toByte() ||
            header.word(6) != 4 || input.readInt() != 0) invalid()
        return false
    }

    fun authenticateLegacy(input: DataInputStream, output: OutputStream, site: UniVpnSite, password: CharArray): Int {
        val authority = if (':' in site.host) "[${site.host}]:${site.port}" else "${site.host}:${site.port}"
        val mac = mac(site, false)
        val prefix = "GET /netextension/netextensionlogin.html?SelectLanguage=0&UserName=".toByteArray()
        val separator = "&Password=".toByteArray()
        val suffix = ("&MacAddress=$mac&SVN_Seco_AaA=1 HTTP/1.1\r\nAccept: */*\r\nAccept-Language: zh-cn\r\n" +
            "User-Agent: Mozilla/4.0 (compatible; MSIE 6.0; NT 5.1; SV1)\r\n" +
            "OS=Windows64\r\nHost: $authority\r\nConnection: close\r\n\r\n").toByteArray()
        val user = escaped(checkNotNull(site.username).toByteArray(), legacy = true)
        try {
            val pass = escaped(password.utf8(), legacy = true)
            try {
                val request = ByteArray(prefix.size + user.size + separator.size + pass.size + suffix.size)
                try {
                    // 一次分配请求，避免拼接时遗留含密码的中间数组。
                    var offset = 0
                    for (part in arrayOf(prefix, user, separator, pass, suffix)) {
                        part.copyInto(request, offset)
                        offset += part.size
                    }
                    output.write(request)
                } finally {
                    request.fill(0)
                }
            } finally {
                pass.fill(0)
            }
        } finally {
            user.fill(0)
        }
        if (input.readInt() != 0xf0f0f0f0.toInt()) invalid()
        if (input.readInt() < 0) auth()
        val body = input.bytes(40)
        val session = try { body.int(36) } finally { body.fill(0) }
        if (session == 0 || session == -1) auth()
        // 必须读到 EOF，否则关闭仍有未读字节的连接会让旧网关撤销会话。
        val tail = ByteArray(4096)
        try {
            var total = 48
            while (true) {
                val count = input.read(tail)
                if (count < 0) break
                total += count
                if (total > 65536) invalid()
            }
        } finally {
            tail.fill(0)
        }
        return session
    }

    fun legacyLease(input: DataInputStream, output: OutputStream, session: Int): Lease {
        write(output, 6, ByteArray(4), session)
        write(output, 3, ByteArray(0), session)
        val acl = input.bytes(16)
        expectLegacy(acl, 6)
        val big = acl.word(14)
        val little = (big ushr 8) or ((big and 255) shl 8)
        val shorter = minOf(big, little)
        val longer = maxOf(big, little)
        val boundary = ByteArray(longer + 16)
        try {
            input.readFully(boundary, 0, shorter + 16)
            var offset = shorter
            if (legacyHeader(boundary, offset, 8)) auth()
            if (!isLease(boundary, offset) && shorter != longer) {
                input.readFully(boundary, shorter + 16, longer - shorter)
                offset = longer
            }
            if (legacyHeader(boundary, offset, 8)) auth()
            if (!isLease(boundary, offset)) invalid()
            val body = input.bytes(boundary.word(offset + 14))
            try {
                val address = address(body, 0)
                prefix(body.int(4))
                val count = body.int(184)
                if (count !in 0..1024 || body.size < 188 + count * 12) invalid()
                repeat(count) {
                    val entry = 188 + it * 12
                    val mask = body.int(entry + 4)
                    prefix(mask)
                    if (body.int(entry) and mask.inv() != 0) invalid()
                }
                return Lease(address, (0..2).map { 160 + it * 4 }.filter { body.int(it) != 0 }
                    .map { address(body, it) })
            } finally {
                body.fill(0)
            }
        } finally {
            boundary.fill(0)
        }
    }

    fun authenticateV1(
        input: DataInputStream,
        output: OutputStream,
        site: UniVpnSite,
        domain: String,
        password: CharArray,
        requestOtp: () -> CharArray,
    ): ByteArray {
        val user = escaped(checkNotNull(site.username).toByteArray(), legacy = false)
        val pass = escaped(password.utf8(), legacy = false)
        val mac = mac(site, true).toByteArray()
        val payload = ByteArray(260 + 12 + user.size + pass.size + mac.size)
        try {
            domain.toByteArray().copyInto(payload)
            var offset = 260
            for ((index, value) in listOf(user, pass, mac).withIndex()) {
                payload.setWord(offset, index + 1)
                payload.setWord(offset + 2, value.size)
                value.copyInto(payload, offset + 4)
                offset += value.size + 4
            }
            write(output, 1, payload)
        } finally {
            user.fill(0)
            pass.fill(0)
            payload.fill(0)
        }
        readAuth(input, true)?.let { return it }
        val answer = requestOtp()
        val bytes = try { answer.utf8() } finally { answer.fill('\u0000') }
        val response = ByteArray(33)
        try {
            if (bytes.size !in 1..32) throw UniVpnFailure("otp_invalid", "验证码须为 1 至 32 个 UTF-8 字节。")
            response[0] = 1
            bytes.copyInto(response, 1)
            write(output, 2, response)
        } finally {
            bytes.fill(0)
            response.fill(0)
        }
        return checkNotNull(readAuth(input, false))
    }

    fun leaseV1(input: DataInputStream, output: OutputStream, token: ByteArray): Lease {
        write(output, 3, token)
        val body = reply(input, 3)
        try {
            if (body.size < 4 || body[0] != 0.toByte()) invalid()
            var address: Inet4Address? = null
            tlvs(body, 4) { type, start, size ->
                when (type) {
                    1 -> {
                        if (address != null || size != 5 || body[start + 4].toInt() !in 0..32) invalid()
                        address = address(body, start)
                    }
                    6 -> {
                        if (size % 5 != 0) invalid()
                        for (entry in start until start + size step 5) {
                            val bits = body[entry + 4].toInt()
                            if (bits !in 0..32) invalid()
                            val hostMask = if (bits == 32) 0 else -1 ushr bits
                            if (body.int(entry) and hostMask != 0) invalid()
                        }
                    }
                }
            }
            return Lease(address ?: invalid(), emptyList())
        } finally {
            body.fill(0)
        }
    }

    fun bindV1(input: DataInputStream, output: OutputStream, token: ByteArray) {
        write(output, 0x64, token)
        val body = reply(input, 0x64)
        try {
            if (body.size != 1 || body[0] != 0.toByte()) auth()
        } finally {
            body.fill(0)
        }
    }

    fun write(output: OutputStream, command: Int, body: ByteArray, legacySession: Int = 0) {
        require(body.size <= 65535)
        val header = if (legacySession == 0) 8 else 16
        val frame = ByteArray(header + body.size)
        if (legacySession == 0) {
            frame.setInt(0, magic)
            frame[4] = 1
            frame[5] = command.toByte()
        } else {
            frame.setInt(0, legacyMagic)
            frame.setInt(4, magic)
            frame.setInt(8, legacySession)
            frame.setWord(12, command)
        }
        frame.setWord(header - 2, body.size)
        body.copyInto(frame, header)
        try {
            // 旧网关要求短控制帧完整交给同一次 TLS 写入。
            output.write(frame)
        } finally {
            frame.fill(0)
        }
    }

    fun read(input: DataInputStream, legacy: Boolean): Frame {
        val header = input.bytes(if (legacy) 16 else 8)
        return if (legacy) {
            if (header.int(0) != legacyMagic || header.int(4) != magic) invalid()
            Frame(header.word(12), input.bytes(header.word(14)))
        } else {
            if (header.int(0) != magic || header[4] != 1.toByte()) invalid()
            Frame(header[5].toInt() and 255, input.bytes(header.word(6)))
        }
    }

    fun ipv4Payload(payload: ByteArray, legacy: Boolean): ByteArray {
        val offset = if (legacy) if (completeIpv4(payload, 0)) 0 else 2 else 8
        if (!completeIpv4(payload, offset)) invalid()
        return payload.copyOfRange(offset, payload.size)
    }

    private fun completeIpv4(bytes: ByteArray, offset: Int): Boolean {
        if (bytes.size - offset !in 20..65527 || bytes[offset].toInt() ushr 4 != 4) return false
        val header = (bytes[offset].toInt() and 15) * 4
        return header in 20..bytes.size - offset && bytes.word(offset + 2) == bytes.size - offset
    }

    private fun readAuth(input: DataInputStream, allowOtp: Boolean): ByteArray? {
        val body = reply(input, 1)
        try {
            if (body.size < 8) invalid()
            val result = body.int(0)
            if (result != 0 && (result != 1 || !allowOtp)) auth()
            var tokenOffset = -1
            var challenge = false
            tlvs(body, 8) { type, start, size ->
                when {
                    result == 0 && type == 3 && size == 32 && tokenOffset < 0 -> tokenOffset = start
                    result == 1 && type == 2 && size == 1 && body[start] == 1.toByte() && !challenge -> challenge = true
                    else -> throw UniVpnFailure("auth_unsupported", "网关要求未支持的认证或终端安全检查。")
                }
            }
            if (tokenOffset >= 0) return body.copyOfRange(tokenOffset, tokenOffset + 32)
            if (challenge) return null
            auth()
        } finally {
            body.fill(0)
        }
    }

    private fun reply(input: DataInputStream, command: Int): ByteArray {
        val frame = read(input, false)
        if (frame.command == command) return frame.payload
        frame.payload.fill(0)
        if (frame.command == 0x32) auth()
        invalid()
    }

    private inline fun tlvs(body: ByteArray, start: Int, entry: (Int, Int, Int) -> Unit) {
        var offset = start
        while (offset < body.size) {
            if (body.size - offset < 4) invalid()
            val type = body.word(offset)
            val length = body.word(offset + 2)
            offset += 4
            if (length > body.size - offset) invalid()
            entry(type, offset, length)
            offset += length
        }
    }

    private fun address(bytes: ByteArray, offset: Int): Inet4Address {
        val first = bytes[offset].toInt() and 255
        if (first == 0 || first == 127 || first >= 224) invalid()
        return InetAddress.getByAddress(bytes.copyOfRange(offset, offset + 4)) as Inet4Address
    }

    private fun prefix(mask: Int) {
        if (mask.inv() and (mask.inv() + 1) != 0) invalid()
    }

    private fun expectLegacy(header: ByteArray, command: Int) {
        if (legacyHeader(header, 0, 8)) auth()
        if (!legacyHeader(header, 0, command)) invalid()
    }

    private fun legacyHeader(bytes: ByteArray, offset: Int, command: Int): Boolean =
        bytes.int(offset) == legacyMagic && bytes.int(offset + 4) == magic && bytes.word(offset + 12) == command

    private fun isLease(bytes: ByteArray, offset: Int): Boolean =
        legacyHeader(bytes, offset, 3) && bytes.word(offset + 14) >= 188

    private fun mac(site: UniVpnSite, v1: Boolean): String {
        val input = ("${site.username}\u0000${site.host}").toByteArray()
        val hash = try {
            MessageDigest.getInstance("SHA-256").digest(input)
        } finally {
            input.fill(0)
        }
        return try {
            if (v1) hash[0] = ((hash[0].toInt() and 0xfc) or 2).toByte()
            val hex = (0 until 6).joinToString("") { "%02X".format(Locale.ROOT, hash[it]) }
            if (v1) hex.chunked(4).joinToString("-") else hex
        } finally {
            hash.fill(0)
        }
    }

    private fun escaped(bytes: ByteArray, legacy: Boolean): ByteArray {
        val hex = "0123456789ABCDEF"
        fun escape(byte: Int): Boolean = if (legacy) byte !in 65..90 && byte !in 97..122 && byte !in 48..57 &&
            byte !in listOf(45, 46, 95, 126) else byte in listOf(37, 38, 43)
        try {
            val result = ByteArray(bytes.size + 2 * bytes.count { escape(it.toInt() and 255) } + if (legacy) 0 else 1)
            var index = 0
            for (item in bytes) {
                val byte = item.toInt() and 255
                if (escape(byte)) {
                    result[index++] = 37
                    result[index++] = hex[byte ushr 4].code.toByte()
                    result[index++] = hex[byte and 15].code.toByte()
                } else result[index++] = item
            }
            return result
        } finally {
            bytes.fill(0)
        }
    }

    private fun CharArray.utf8(): ByteArray {
        require(isNotEmpty() && size <= 4096 && '\u0000' !in this) { "UniVPN 认证字段为空或过长。" }
        val encoder = Charsets.UTF_8.newEncoder()
        val buffer = java.nio.ByteBuffer.allocate(size * encoder.maxBytesPerChar().toInt())
        try {
            val encoded = encoder.encode(CharBuffer.wrap(this), buffer, true)
            if (encoded.isError) encoded.throwException()
            val finished = encoder.flush(buffer)
            if (finished.isError) finished.throwException()
            return buffer.array().copyOf(buffer.position())
        } finally {
            buffer.array().fill(0)
        }
    }

    private fun auth(): Nothing = throw UniVpnFailure("auth_failed", "UniVPN 网关拒绝认证、已撤销会话或要求额外步骤。")
    internal fun invalid(): Nothing = throw UniVpnFailure("protocol_invalid", "UniVPN 网关返回无效或不支持的协议数据。")
}

private fun DataInputStream.bytes(count: Int): ByteArray = ByteArray(count).also { readFully(it) }
internal fun ByteArray.int(offset: Int): Int = (word(offset) shl 16) or word(offset + 2)
internal fun ByteArray.setInt(offset: Int, value: Int) {
    setWord(offset, value ushr 16)
    setWord(offset + 2, value)
}
