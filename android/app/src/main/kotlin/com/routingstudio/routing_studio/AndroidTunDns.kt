package com.routingstudio.routing_studio

import java.net.Inet4Address
import java.net.InetAddress

internal class AndroidTunDns(slot: Int = 0) {
    private val addressBase = slot * addressesPerSlot
    private val names = mutableListOf<String>()
    private val numbers = mutableMapOf<String, Int>()

    fun name(address: InetAddress): String? {
        if (!isSynthetic(address)) return null
        val bytes = address.address
        return names.getOrNull(bytes.word(2) - addressBase - 1)
    }

    fun answer(query: ByteArray): ByteArray? {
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
        val number = if (queryClass == 1 && type == 1 && valid) {
            numbers[domain] ?: if (names.size < addressesPerSlot - 1) {
                names.add(domain)
                names.size.also { numbers[domain] = it }
            } else null
        } else null
        val code = when {
            !valid -> 3
            queryClass != 1 || type !in listOf(1, 28, 64, 65) -> 5
            type == 1 && number == null -> 2
            else -> 0
        }
        val reply = query.copyOf(questionEnd + if (number == null) 0 else 16)
        reply.setWord(2, 0x8080 or (query.word(2) and 0x0100) or code)
        reply.setWord(6, if (number == null) 0 else 1)
        reply.setWord(10, 0)
        if (number != null) {
            reply.setWord(questionEnd, 0xc00c)
            reply.setWord(questionEnd + 2, 1)
            reply.setWord(questionEnd + 4, 1)
            reply.setWord(questionEnd + 8, 20)
            reply.setWord(questionEnd + 10, 4)
            reply[questionEnd + 12] = 198.toByte()
            reply[questionEnd + 13] = 18
            reply.setWord(questionEnd + 14, addressBase + number)
        }
        return reply
    }

    companion object {
        const val slotCount = 16
        private const val addressesPerSlot = 65_536 / slotCount

        fun isSynthetic(address: InetAddress): Boolean =
            address is Inet4Address && address.address.word(0) == 0xc612
    }
}
