package com.routingstudio.routing_studio

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.net.Inet4Address
import java.net.InetAddress
import java.net.URI
import java.security.SecureRandom
import java.util.Locale
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

internal object AndroidProfileNetwork {
    fun subscription(url: String, network: android.net.Network): HttpsURLConnection {
        require(url.length in 1..4096 && url.none(Char::isISOControl))
        val uri = try { URI(url) } catch (invalid: java.net.URISyntaxException) {
            throw IllegalArgumentException("订阅需要有效的 HTTPS 链接。", invalid)
        }
        require(uri.scheme.equals("https", true) && uri.host != null && uri.userInfo == null && uri.fragment == null) {
            "订阅需要有效的 HTTPS 链接。"
        }
        return (network.openConnection(uri.toURL(), java.net.Proxy.NO_PROXY) as HttpsURLConnection).apply {
            connectTimeout = 6000
            readTimeout = 6000
            instanceFollowRedirects = false
            useCaches = false
        }
    }

    const val probeHost = "api.ipify.org"

    fun publicIp(upstream: java.net.Socket): String {
        val factory = SSLSocketFactory.getDefault() as SSLSocketFactory
        (factory.createSocket(upstream, probeHost, 443, true) as SSLSocket).use { tls ->
            tls.soTimeout = 5_000
            tls.sslParameters = tls.sslParameters.apply { endpointIdentificationAlgorithm = "HTTPS" }
            tls.startHandshake()
            tls.outputStream.write("GET / HTTP/1.1\r\nHost: $probeHost\r\nConnection: close\r\n\r\n".toByteArray())
            val input = DataInputStream(tls.inputStream.buffered())
            val status = input.shortLine(2048)
            if (!Regex("HTTP/1\\.[01] 200(?: .*)?").matches(status)) throw IOException("出口服务返回非成功状态。")
            var length: Int? = null
            var chunked = false
            var headers = 0
            while (true) {
                val line = input.shortLine(2048)
                headers += line.length + 2
                if (headers > 8192) throw IOException("出口服务响应过长。")
                if (line.isEmpty()) break
                when (line.substringBefore(':').lowercase(Locale.ROOT)) {
                    "content-length" -> length = line.substringAfter(':').trim().toIntOrNull()
                        ?: throw IOException("出口服务响应长度无效。")
                    "transfer-encoding" -> {
                        if (!line.substringAfter(':').trim().equals("chunked", true))
                            throw IOException("出口服务使用不支持的编码。")
                        chunked = true
                    }
                }
            }
            val data = ByteArrayOutputStream()
            fun readBytes(size: Int) {
                if (size !in 0..128 - data.size()) throw IOException("出口服务 IP 响应过长。")
                data.write(ByteArray(size).also(input::readFully))
            }
            when {
                chunked -> while (true) {
                    val size = input.shortLine(80).substringBefore(';').toIntOrNull(16)
                        ?: throw IOException("出口服务分段响应无效。")
                    if (size == 0) break
                    readBytes(size)
                    if (input.shortLine(2).isNotEmpty()) throw IOException("出口服务分段响应无效。")
                }
                length != null -> readBytes(length)
                else -> while (true) {
                    val byte = input.read()
                    if (byte < 0) break
                    if (data.size() == 128) throw IOException("出口服务 IP 响应过长。")
                    data.write(byte)
                }
            }
            val ip = data.toString(Charsets.US_ASCII.name()).trim()
            return try {
                android.net.InetAddresses.parseNumericAddress(ip).hostAddress ?: throw IOException("出口服务未返回 IP。")
            } catch (invalid: IllegalArgumentException) {
                throw IOException("出口服务未返回 IP。", invalid)
            }
        }
    }

    private fun DataInputStream.shortLine(maximum: Int): String {
        val bytes = ByteArrayOutputStream()
        repeat(maximum) {
            val next = read()
            if (next < 0) throw IOException("响应提前结束。")
            if (next == 13) {
                if (read() != 10) throw IOException("响应行结尾无效。")
                return bytes.toString(Charsets.US_ASCII.name())
            }
            if (next !in 32..126 && next != 9) throw IOException("响应行包含无效字符。")
            bytes.write(next)
        }
        throw IOException("响应行超出长度限制。")
    }
}

internal class AndroidUniVpnDnsQuery(private val domain: String) {
    private val id = random.nextInt(65536)
    private val question = ByteArrayOutputStream().apply {
        domain.split('.').forEach {
            val label = it.toByteArray(Charsets.US_ASCII)
            write(label.size)
            write(label)
        }
        write(byteArrayOf(0, 0, 1, 0, 1))
    }.toByteArray()
    val request: ByteArray = ByteArray(12).apply {
        setWord(0, id)
        setWord(2, 0x0100)
        setWord(4, 1)
    } + question

    fun datagram(source: Inet4Address, sourcePort: Int, destination: Inet4Address): ByteArray {
        val packet = ByteArray(28 + request.size)
        packet[0] = 0x45
        packet[8] = 64
        packet[9] = AndroidTunPacket.UDP.toByte()
        packet.setWord(2, packet.size)
        source.address.copyInto(packet, 12)
        destination.address.copyInto(packet, 16)
        packet.setWord(20, sourcePort)
        packet.setWord(22, 53)
        packet.setWord(24, packet.size - 20)
        request.copyInto(packet, 28)
        packet.setWord(10, uniVpnChecksum(packet, 0, 20))
        val pseudo = AndroidTunPacket.UDP + packet.size - 20 + (12 until 20 step 2).sumOf(packet::word)
        val checksum = uniVpnChecksum(packet, 20, packet.size, pseudo)
        packet.setWord(26, if (checksum == 0) 65535 else checksum)
        return packet
    }

    fun parse(reply: ByteArray): List<Inet4Address> {
        if (reply.size < 12 + question.size || reply.word(0) != id || reply.word(2) and 0xfa00 != 0x8000 ||
            reply.word(4) != 1 || !reply.copyOfRange(12, 12 + question.size).contentEquals(question)) invalid()
        val code = reply.word(2) and 15
        if (code == 3) return emptyList()
        if (code != 0) invalid()
        var offset = 12 + question.size
        val addresses = mutableMapOf<String, MutableList<Inet4Address>>()
        val aliases = mutableMapOf<String, String>()
        repeat(reply.word(6)) {
            val (owner, end) = name(reply, offset)
            offset = end
            if (offset > reply.size - 10) invalid()
            val type = reply.word(offset)
            val recordClass = reply.word(offset + 2)
            val length = reply.word(offset + 8)
            offset += 10
            if (length > reply.size - offset) invalid()
            if (recordClass == 1 && type == 1 && length == 4) {
                addresses.getOrPut(owner) { mutableListOf() }.add(
                    InetAddress.getByAddress(reply.copyOfRange(offset, offset + 4)) as Inet4Address,
                )
            } else if (recordClass == 1 && type == 5) {
                val (canonical, next) = name(reply, offset)
                if (next != offset + length || aliases.put(owner, canonical) != null) invalid()
            }
            offset += length
        }
        var owner = domain
        repeat(16) {
            addresses[owner]?.let { return it.distinct().take(4) }
            owner = aliases[owner] ?: return emptyList()
        }
        invalid()
    }

    private fun name(bytes: ByteArray, start: Int): Pair<String, Int> {
        val labels = mutableListOf<String>()
        var index = start
        var next = -1
        var length = 0
        var jumps = 0
        while (index < bytes.size) {
            val size = bytes[index].toInt() and 255
            if (size == 0) return labels.joinToString(".") to if (next < 0) index + 1 else next
            if (size and 0xc0 == 0xc0) {
                if (index >= bytes.size - 1 || ++jumps > 16) invalid()
                if (next < 0) next = index + 2
                val pointer = bytes.word(index) and 0x3fff
                if (pointer >= index) invalid()
                index = pointer
            } else {
                if (size !in 1..63 || size > bytes.size - index - 1) invalid()
                index++
                length += size + 1
                if (length > 254) invalid()
                labels += String(bytes, index, size, Charsets.US_ASCII).lowercase(Locale.ROOT)
                index += size
            }
        }
        invalid()
    }

    private fun invalid(): Nothing = throw UniVpnFailure("univpn_dns", "UniVPN 私有 DNS 返回无效响应。")

    private companion object {
        val random = SecureRandom()
    }
}

internal class AndroidDirectUdp(
    private val mtu: Int,
    private val resolve: (String) -> Array<InetAddress>,
    private val prepare: (java.net.DatagramSocket) -> Unit,
    private val inject: (ByteArray) -> Unit,
    private val record: (AndroidDestination, String, String) -> Unit,
    private val count: (Int, Boolean) -> Unit,
) : java.io.Closeable {
    data class Tuple(val source: InetAddress, val sourcePort: Int, val destination: AndroidDestination)

    private class Session(val key: Tuple, val template: AndroidTunPacket) {
        val pending = ArrayDeque<ByteArray>()
        var socket: java.net.DatagramSocket? = null
        var writing = false
        var sent = false
        var replied = false
        var lastActivity = System.nanoTime()
    }

    private val lock = Any()
    private val sessions = mutableMapOf<Tuple, Session>()
    private val readers = java.util.concurrent.Executors.newCachedThreadPool()
    private val writers = java.util.concurrent.Executors.newFixedThreadPool(4)
    private var closed = false

    fun forward(key: Tuple, packet: AndroidTunPacket, outlet: String, allowIpv6: Boolean) {
        val target = key.destination
        val denied = when {
            !allowIpv6 && target.address.address.size == 16 -> "ipv6_disabled"
            outlet == "REJECT" -> "rejected"
            outlet != "DIRECT" && target.port == 443 -> "quic_unsupported"
            outlet != "DIRECT" -> "udp_unsupported"
            else -> null
        }
        if (denied != null) {
            synchronized(lock) { sessions[key]?.let(::finish) }
            record(target, if (denied == "ipv6_disabled") "REJECT" else outlet, denied)
            return
        }
        synchronized(lock) {
            if (closed) return
            val current = sessions[key]
            if (current != null) {
                if (current.pending.size < 16) current.pending.addLast(packet.udpPayload())
                scheduleWrite(current)
            } else if (sessions.size < 64) {
                val entry = Session(key, packet.copyUdpHeader())
                entry.pending.addLast(packet.udpPayload())
                sessions[key] = entry
                readers.execute { read(entry, allowIpv6) }
            } else {
                record(target, "DIRECT", "udp_capacity")
            }
        }
    }

    fun reset() = synchronized(lock) { sessions.values.toList().forEach(::finish) }

    private fun read(session: Session, allowIpv6: Boolean) {
        val target = session.key.destination
        try {
            val addresses = if (target.domain == null) arrayOf(target.address) else resolve(target.domain)
            val address = addresses.firstOrNull { allowIpv6 || it.address.size == 4 }
                ?: throw IOException("No allowed UDP destination address.")
            java.net.DatagramSocket(null).use { socket ->
                prepare(socket)
                socket.connect(address, target.port)
                socket.soTimeout = 1000
                synchronized(lock) {
                    if (sessions[session.key] !== session) return
                    session.socket = socket
                    scheduleWrite(session)
                }
                val reply = java.net.DatagramPacket(ByteArray(mtu + 1), mtu + 1)
                while (true) {
                    synchronized(lock) {
                        if (sessions[session.key] !== session || elapsedMillis(session.lastActivity) >= 30_000) return
                    }
                    reply.length = reply.data.size
                    try {
                        socket.receive(reply)
                    } catch (_: java.net.SocketTimeoutException) {
                        continue
                    }
                    synchronized(lock) {
                        if (sessions[session.key] !== session) return
                        session.lastActivity = System.nanoTime()
                        val response = session.template.udpResponse(reply.data.copyOf(reply.length))
                        if (response.size <= mtu) {
                            inject(response)
                            count(reply.length, false)
                            if (!session.replied) {
                                record(target, "DIRECT", "udp_replied")
                                session.replied = true
                            }
                        } else {
                            record(target, "DIRECT", "udp_too_large")
                        }
                    }
                }
            }
        } catch (_: IOException) {
            synchronized(lock) {
                if (sessions[session.key] === session) record(target, "DIRECT", "udp_unreachable")
            }
        } finally {
            synchronized(lock) { finish(session) }
        }
    }

    private fun scheduleWrite(session: Session) {
        val socket = session.socket ?: return
        if (session.writing || session.pending.isEmpty()) return
        session.writing = true
        writers.execute {
            try {
                while (true) {
                    val next = synchronized(lock) {
                        if (sessions[session.key] !== session) return@execute
                        session.pending.removeFirstOrNull() ?: return@execute
                    }
                    try {
                        socket.send(java.net.DatagramPacket(next, next.size))
                        count(next.size, true)
                        synchronized(lock) {
                            if (sessions[session.key] !== session) return@execute
                            session.lastActivity = System.nanoTime()
                            if (!session.sent && !session.replied) record(session.key.destination, "DIRECT", "udp_sent")
                            session.sent = true
                        }
                    } finally {
                        next.fill(0)
                    }
                }
            } catch (_: IOException) {
                synchronized(lock) {
                    if (sessions[session.key] === session) {
                        record(session.key.destination, "DIRECT", "udp_unreachable")
                        finish(session)
                    }
                }
            } finally {
                synchronized(lock) {
                    session.writing = false
                    if (sessions[session.key] === session) scheduleWrite(session)
                }
            }
        }
    }

    private fun finish(session: Session) {
        if (!sessions.remove(session.key, session)) return
        session.socket?.close()
        session.pending.forEach { it.fill(0) }
        session.pending.clear()
    }

    override fun close() {
        synchronized(lock) {
            closed = true
            reset()
            writers.shutdownNow()
            readers.shutdownNow()
        }
    }

    private fun elapsedMillis(start: Long): Long = java.util.concurrent.TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - start)
}
