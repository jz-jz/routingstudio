package com.routingstudio.routing_studio

import android.net.InetAddresses
import android.os.SystemClock
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import android.system.StructPollfd
import android.util.Log
import java.io.Closeable
import java.io.DataInputStream
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.ServerSocket
import java.net.Socket
import java.security.SecureRandom
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

internal class AndroidNativeVpnEngine(
    private val profile: AndroidRoutingProfile,
    private val reserveDnsSlot: () -> Int,
    private val onConnection: (AndroidDestination, String, String) -> Unit = { _, _, _ -> },
    private val onFailure: () -> Unit,
) : AndroidVpnEngine {
    override fun start(endpoint: AndroidTunEndpoint): Closeable {
        val session = Session(endpoint, profile, reserveDnsSlot(), onConnection, onFailure)
        try {
            session.start()
            return session
        } catch (failure: IOException) {
            session.close()
            throw failure
        } catch (failure: RuntimeException) {
            session.close()
            throw failure
        }
    }

    private data class FlowKey(
        val source: InetAddress,
        val sourcePort: Int,
        val destination: InetAddress,
        val destinationPort: Int,
    )

    private class Flow(
        val key: FlowKey,
        val alias: Int,
        val destination: AndroidDestination?,
        val outlet: String?,
        var expires: Long,
        var accepted: Boolean = false,
    )

    private class Family(val local: InetAddress, val peer: InetAddress, val listener: ServerSocket = ServerSocket())

    private class Session(
        private val endpoint: AndroidTunEndpoint,
        private val profile: AndroidRoutingProfile,
        dnsSlot: Int,
        private val onConnection: (AndroidDestination, String, String) -> Unit,
        private val onFailure: () -> Unit,
    ) : Closeable {
        private val running = AtomicBoolean(true)
        private val lock = Any()
        private val sockets = mutableSetOf<Socket>()
        private val workers = Executors.newCachedThreadPool()
        private val handshakeTimer = ScheduledThreadPoolExecutor(1).apply { removeOnCancelPolicy = true }
        private val flows = mutableMapOf<FlowKey, Flow>()
        private val aliases = mutableMapOf<Int, Flow>()
        private var alias = 32767
        // 与 TUN 地址在同一链路前缀内，作为内核 listener 的合成对端。
        private val v4 = Family(endpoint.ipv4.address, InetAddresses.parseNumericAddress("198.19.255.250"))
        private val v6 = Family(endpoint.ipv6.address, InetAddresses.parseNumericAddress("fd59:fa73:46fa::2"))
        private val probe = InetAddresses.parseNumericAddress("198.19.254.2")
        private val dns = AndroidTunDns(dnsSlot)
        private val egress = AndroidTcpEgress(endpoint.resolve, endpoint.prepareSocket, ::track, handshakeTimer)
        @Volatile private var probeSourcePort = 0

        fun start() {
            for (family in listOf(v4, v6)) {
                family.listener.bind(InetSocketAddress(family.local, 0), 32)
                workers.execute { accept(family) }
            }
            workers.execute(::readDevice)
            val random = SecureRandom()
            var failure: IOException? = null
            // Android 注册新 VPN 网络和按 UID 安装路由有短暂时差。
            repeat(3) {
                try {
                    checkPacketPath(ByteArray(24).also(random::nextBytes))
                    return
                } catch (error: IOException) {
                    failure = error
                }
            }
            Log.w("RoutingStudioVpn", "TUN TCP self-test did not complete")
            throw checkNotNull(failure)
        }

        private fun checkPacketPath(challenge: ByteArray) {
            Socket(Proxy.NO_PROXY).use { socket ->
                socket.bind(InetSocketAddress(v4.local, 0))
                probeSourcePort = socket.localPort
                socket.soTimeout = 650
                try {
                    socket.connect(InetSocketAddress(probe, 39127), 650)
                    socket.getOutputStream().write(challenge)
                    val reply = ByteArray(challenge.size)
                    DataInputStream(socket.getInputStream()).readFully(reply)
                    check(reply.contentEquals(challenge)) { "VPN 网卡挑战的回包无效。" }
                } finally {
                    probeSourcePort = 0
                }
            }
        }

        private fun readDevice() {
            val events = arrayOf(StructPollfd().apply {
                fd = endpoint.descriptor
                events = OsConstants.POLLIN.toShort()
            })
            val buffer = ByteArray(endpoint.mtu)
            try {
                while (running.get()) {
                    try {
                        if (Os.poll(events, 200) == 0) continue
                        val flags = events[0].revents.toInt()
                        if (flags and (OsConstants.POLLERR or OsConstants.POLLHUP or OsConstants.POLLNVAL) != 0) {
                            throw IOException("VPN 网卡已失效。")
                        }
                        val size = Os.read(endpoint.descriptor, buffer, 0, buffer.size)
                        if (size == 0) throw IOException("VPN 网卡已关闭。")
                        val packet = AndroidTunPacket.parse(buffer, size) ?: continue
                        if (packet.protocol == AndroidTunPacket.UDP) {
                            if (packet.source == v4.local && packet.destination == endpoint.dns &&
                                packet.destinationPort == 53) {
                                dns.answer(packet.udpPayload())?.let { writePacket(packet.udpResponse(it)) }
                            }
                        } else if (translate(packet)) {
                            writePacket(buffer, packet.length)
                        }
                    } catch (failure: ErrnoException) {
                        if (failure.errno !in listOf(OsConstants.EINTR, OsConstants.EAGAIN)) throw failure
                    }
                }
            } catch (failure: ErrnoException) {
                if (running.get()) {
                    Log.w("RoutingStudioVpn", "TUN I/O failed, errno=" + failure.errno)
                    onFailure()
                }
            } catch (_: IOException) {
                if (running.get()) {
                    Log.w("RoutingStudioVpn", "TUN packet stream failed")
                    onFailure()
                }
            }
        }

        private fun writePacket(bytes: ByteArray, length: Int = bytes.size) {
            if (Os.write(endpoint.descriptor, bytes, 0, length) != length) {
                throw IOException("VPN 网卡仅写入部分报文。")
            }
        }

        private fun translate(packet: AndroidTunPacket): Boolean {
            val source = packet.source
            val target = packet.destination
            val family = when (source) {
                v4.local -> v4
                v6.local -> v6
                else -> return false
            }
            if (target == family.peer) {
                if (packet.sourcePort != family.listener.localPort) return false
                val now = SystemClock.elapsedRealtime()
                val flow = synchronized(lock) {
                    aliases[packet.destinationPort]?.takeIf { it.expires > now && flows[it.key] === it }
                } ?: return false
                if (flow.key.source != source) return false
                packet.rewriteTcp(flow.key.destination, flow.key.destinationPort, flow.key.source, flow.key.sourcePort)
                return true
            }
            val key = FlowKey(source, packet.sourcePort, target, packet.destinationPort)
            val now = SystemClock.elapsedRealtime()
            val existing = synchronized(lock) {
                flows[key]?.takeIf { it.expires > now && (!packet.isNewTcp || !it.accepted || it.expires == Long.MAX_VALUE) }
            }
            val flow = existing ?: if (packet.isNewTcp) registerFlow(key, now) else null
            if (flow == null) return false

            // 把应用的连接送入内核 TCP listener；使用唯一别名端口区分不同原始四元组。
            packet.rewriteTcp(family.peer, flow.alias, family.local, family.listener.localPort)
            return true
        }

        private fun registerFlow(key: FlowKey, now: Long): Flow? {
            val selfTest = key.destination == probe && key.destinationPort == 39127 && key.sourcePort == probeSourcePort
            val destination = if (selfTest) null else {
                if (key.destination == probe || key.destination == endpoint.dns) return null
                val owner = endpoint.connectionOwner(
                    AndroidTunPacket.TCP,
                    InetSocketAddress(key.source, key.sourcePort),
                    InetSocketAddress(key.destination, key.destinationPort),
                ) ?: return null
                val domain = dns.name(key.destination)
                if (AndroidTunDns.isSynthetic(key.destination) && domain == null) return null
                AndroidDestination(key.destination, domain, key.destinationPort, owner)
            }
            val outlet = destination?.let(profile::route)
            if (destination != null) onConnection(destination, checkNotNull(outlet), if (outlet == "REJECT") "rejected" else "selected")
            if (outlet == "REJECT") return null
            return synchronized(lock) {
                val iterator = aliases.values.iterator()
                while (iterator.hasNext()) {
                    val old = iterator.next()
                    if (old.expires <= now) {
                        if (flows[old.key] === old) flows.remove(old.key)
                        iterator.remove()
                    }
                }
                if (aliases.size >= 512) return@synchronized null
                do {
                    alias = if (alias == 65535) 32768 else alias + 1
                } while (alias in aliases)
                Flow(key, alias, destination, outlet, now + 12_000).also {
                    flows[key] = it
                    aliases[alias] = it
                }
            }
        }

        private fun accept(family: Family) {
            try {
                while (running.get()) {
                    val socket = family.listener.accept()
                    val flow = synchronized(lock) {
                        val candidate = aliases[socket.port]
                        if (!running.get() || socket.inetAddress != family.peer || candidate == null ||
                            flows[candidate.key] !== candidate ||
                            candidate.key.source != family.local || candidate.accepted ||
                            candidate.expires <= SystemClock.elapsedRealtime() ||
                            aliases.values.count { it.accepted && it.expires == Long.MAX_VALUE } >= 96) {
                            null
                        } else {
                            candidate.accepted = true
                            candidate.expires = Long.MAX_VALUE
                            sockets.add(socket)
                            workers.execute { serve(socket, candidate) }
                            candidate
                        }
                    }
                    if (flow == null) socket.close()
                }
            } catch (_: IOException) {
                if (running.get()) onFailure()
            }
        }

        private fun serve(socket: Socket, flow: Flow) {
            try {
                socket.use {
                    val target = flow.destination
                    if (target == null) {
                        socket.soTimeout = 3_000
                        val bytes = ByteArray(24)
                        DataInputStream(socket.getInputStream()).readFully(bytes)
                        socket.getOutputStream().write(bytes)
                    } else {
                        val proxy = if (flow.outlet == "DIRECT") null else profile.proxies.getValue(checkNotNull(flow.outlet))
                        egress.relay(target, proxy) { upstream ->
                            onConnection(target, checkNotNull(flow.outlet), "connected")
                            val upload = synchronized(lock) {
                                check(running.get()) { "VPN 正在停止。" }
                                workers.submit { pump(socket, upstream) }
                            }
                            try {
                                pump(upstream, socket)
                            } finally {
                                // 上传结束后才能释放上游；下载失败由 pump 关闭两端并唤醒上传。
                                upload.get()
                            }
                        }
                    }
                }
            } catch (_: IOException) {
                flow.destination?.let { onConnection(it, checkNotNull(flow.outlet), "ended") }
                // 单条连接关闭或被上游拒绝，不切换规则或出口。
            } catch (_: IllegalStateException) {
                if (running.get()) onFailure()
            } finally {
                synchronized(lock) {
                    sockets.remove(socket)
                    flow.expires = SystemClock.elapsedRealtime() + 12_000
                }
            }
        }

        private fun pump(source: Socket, destination: Socket) {
            try {
                source.getInputStream().copyTo(destination.getOutputStream(), 16_384)
                destination.shutdownOutput()
            } catch (_: IOException) {
                try {
                    source.close()
                } finally {
                    destination.close()
                }
            }
        }

        private fun track(socket: Socket, add: Boolean) {
            synchronized(lock) {
                if (add) {
                    if (!running.get()) {
                        socket.close()
                        throw IOException("VPN 正在停止。")
                    }
                    sockets.add(socket)
                } else sockets.remove(socket)
            }
        }

        override fun close() {
            val open = synchronized(lock) {
                if (!running.getAndSet(false)) return
                workers.shutdown()
                sockets.toList()
            }
            var failure: IOException? = null
            for (resource in listOf(v4.listener, v6.listener) + open) {
                try {
                    resource.close()
                } catch (error: IOException) {
                    if (failure == null) failure = error else failure.addSuppressed(error)
                }
            }
            handshakeTimer.shutdownNow()
            if (!workers.awaitTermination(2, TimeUnit.SECONDS)) workers.shutdownNow()
            failure?.let { throw it }
        }
    }
}
