package com.routingstudio.routing_studio

import java.net.InetAddress

internal class AndroidTunPacket private constructor(
    private val bytes: ByteArray,
    val length: Int,
    private val header: Int,
    private val addressSize: Int,
    val protocol: Int,
) {
    private val sourceOffset = if (addressSize == 4) 12 else 8
    private val destinationOffset = sourceOffset + addressSize
    val source: InetAddress get() = address(sourceOffset)
    val destination: InetAddress get() = address(destinationOffset)
    val sourcePort: Int get() = bytes.word(header)
    val destinationPort: Int get() = bytes.word(header + 2)
    val isNewTcp: Boolean get() = bytes[header + 13].toInt() and 0x17 == 0x02

    fun rewriteTcp(source: InetAddress, sourcePort: Int, target: InetAddress, targetPort: Int) {
        source.address.copyInto(bytes, sourceOffset)
        target.address.copyInto(bytes, destinationOffset)
        bytes.setWord(header, sourcePort)
        bytes.setWord(header + 2, targetPort)
        setChecksums(header + 16)
    }

    fun copyUdpHeader(): AndroidTunPacket =
        AndroidTunPacket(bytes.copyOf(header + 8), header + 8, header, addressSize, UDP)

    fun udpPayload(): ByteArray = bytes.copyOfRange(header + 8, length)

    fun udpResponse(payload: ByteArray): ByteArray {
        val responseLength = header + 8 + payload.size
        val reply = bytes.copyOf(responseLength)
        val source = source.address
        destination.address.copyInto(reply, sourceOffset)
        source.copyInto(reply, destinationOffset)
        reply.setWord(header, destinationPort)
        reply.setWord(header + 2, sourcePort)
        reply.setWord(header + 4, 8 + payload.size)
        if (addressSize == 4) reply.setWord(2, responseLength) else reply.setWord(4, responseLength - 40)
        payload.copyInto(reply, header + 8)
        AndroidTunPacket(reply, responseLength, header, addressSize, protocol).setChecksums(header + 6)
        return reply
    }

    private fun address(offset: Int): InetAddress = InetAddress.getByAddress(bytes.copyOfRange(offset, offset + addressSize))

    private fun setChecksums(transportOffset: Int) {
        if (addressSize == 4) {
            bytes.setWord(10, 0)
            bytes.setWord(10, checksum(sum(0, header)))
        }
        bytes.setWord(transportOffset, 0)
        // 含源、目的地址及协议号、长度的 TCP/UDP 伪首部；IPv6 此处不处理扩展头。
        val transportLength = length - header
        val pseudo = sum(sourceOffset, addressSize * 2) + protocol + transportLength
        val result = checksum(pseudo + sum(header, transportLength))
        bytes.setWord(transportOffset, if (result == 0 && protocol == UDP) 65535 else result)
    }

    private fun sum(start: Int, size: Int): Int {
        var result = 0
        for (index in start until start + size - 1 step 2) result += bytes.word(index)
        if (size % 2 != 0) result += (bytes[start + size - 1].toInt() and 255) shl 8
        return result
    }

    companion object {
        const val TCP = 6
        const val UDP = 17

        fun parse(bytes: ByteArray, size: Int): AndroidTunPacket? {
            if (size < 20) return null
            val version = (bytes[0].toInt() and 255) shr 4
            val header: Int
            val addressSize: Int
            val protocol: Int
            when (version) {
                4 -> {
                    header = (bytes[0].toInt() and 15) * 4
                    if (header < 20 || header > size || size != bytes.word(2) ||
                        bytes.word(6) and 0xbfff != 0) return null
                    protocol = bytes[9].toInt() and 255
                    addressSize = 4
                }
                6 -> {
                    if (size < 40 || size - 40 != bytes.word(4)) return null
                    header = 40
                    protocol = bytes[6].toInt() and 255
                    addressSize = 16
                }
                else -> return null
            }
            val transportSize = size - header
            when (protocol) {
                TCP -> {
                    if (transportSize < 20) return null
                    val tcpHeader = ((bytes[header + 12].toInt() and 255) shr 4) * 4
                    if (tcpHeader !in 20..transportSize) return null
                }
                UDP -> if (transportSize < 8 || bytes.word(header + 4) != transportSize) return null
                else -> return null
            }
            return AndroidTunPacket(bytes, size, header, addressSize, protocol)
        }

        private fun checksum(sum: Int): Int =
            ((sum and 65535) + (sum ushr 16)).let { ((it and 65535) + (it ushr 16)).inv() and 65535 }
    }
}

internal fun ByteArray.word(offset: Int): Int =
    ((this[offset].toInt() and 255) shl 8) or (this[offset + 1].toInt() and 255)

internal fun ByteArray.setWord(offset: Int, value: Int) {
    this[offset] = (value shr 8).toByte()
    this[offset + 1] = value.toByte()
}
