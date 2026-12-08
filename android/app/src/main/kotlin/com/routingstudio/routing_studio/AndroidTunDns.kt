package com.routingstudio.routing_studio

import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress

internal class AndroidTunDns(slot: Int = 0) {
    private val addressBase = slot * addressesPerSlot
    private val names = mutableListOf<String>()
    private val numbers = mutableMapOf<String, Int>()

    fun name(address: InetAddress): String? {
        if (!isSynthetic(address)) return null
        val bytes = address.address
        return names.getOrNull(bytes.word(if (address is Inet4Address) 2 else 14) - addressBase - 1)
    }

    fun answer(query: ByteArray, enableIpv6: Boolean = true): ByteArray? {
        if (query.size !in 17..1232 || query.word(2) and 0xf800 != 0 ||
            query.word(4) != 1 || query.word(6) != 0 || query.word(8) != 0) return null
        val labels = mutableListOf<String>()
        var index = 12
        while (index < query.size && query[index] != 0.toByte()) {
            val size = query[index++].toInt() and 255
            if (size !in 1..63 || index + size > query.size || index + size - 12 > 253) return null
            labels += String(query, index, size, Charsets.US_ASCII).lowercase()
            index += size
        }
        if (index + 5 > query.size) return null
        val type = query.word(index + 1)
        val queryClass = query.word(index + 3)
        val questionEnd = index + 5
        val domain = labels.joinToString(".")
        val valid = try {
            AndroidRoutingProfile.requireDomain(domain)
            true
        } catch (_: IllegalArgumentException) {
            false
        }
        val addressQuestion = type == 1 || type == 28 && enableIpv6
        val number = if (queryClass == 1 && addressQuestion && valid) {
            numbers[domain] ?: if (names.size < addressesPerSlot - 1) {
                names.add(domain)
                names.size.also { numbers[domain] = it }
            } else null
        } else null
        val code = when {
            !valid -> 3
            queryClass != 1 || type !in listOf(1, 28, 64, 65) -> 5
            addressQuestion && number == null -> 2
            else -> 0
        }
        val addressSize = if (type == 28) 16 else 4
        val reply = ByteArray(questionEnd + if (number == null) 0 else 12 + addressSize)
        query.copyInto(reply, endIndex = questionEnd)
        reply.setWord(2, 0x8080 or (query.word(2) and 0x0100) or code)
        reply.setWord(6, if (number == null) 0 else 1)
        reply.setWord(10, 0)
        if (number != null) {
            reply.setWord(questionEnd, 0xc00c)
            reply.setWord(questionEnd + 2, type)
            reply.setWord(questionEnd + 4, 1)
            reply.setWord(questionEnd + 8, 20)
            reply.setWord(questionEnd + 10, addressSize)
            if (type == 28) {
                ipv6Prefix.copyInto(reply, questionEnd + 12)
                reply.setWord(questionEnd + 26, addressBase + number)
            } else {
                reply.setWord(questionEnd + 12, 0xc612)
                reply.setWord(questionEnd + 14, addressBase + number)
            }
        }
        return reply
    }

    companion object {
        const val slotCount = 16
        private const val addressesPerSlot = 65_536 / slotCount
        // 与 TUN 和 listener 地址分离；两种地址族共用域名编号，重启后的旧槽均不可复用。
        private val ipv6Prefix = byteArrayOf(0xfd.toByte(), 0x59, 0xfa.toByte(), 0x73, 0x46, 0xfb.toByte()) + ByteArray(8)

        fun isSynthetic(address: InetAddress): Boolean {
            val bytes = address.address
            return address is Inet4Address && bytes.word(0) == 0xc612 ||
                address is Inet6Address && ipv6Prefix.indices.all { bytes[it] == ipv6Prefix[it] }
        }
    }
}
