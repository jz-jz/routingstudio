package com.routingstudio.routing_studio

import java.io.Closeable
import java.io.IOException
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

internal class AndroidUniVpnOutlet(
    private val local: InetAddress,
    private val resolve: (String) -> Array<InetAddress>,
    private val prepareSocket: (Socket) -> Unit,
    private val inject: (ByteArray) -> Unit,
    private val idleMillis: Long = 300_000L,
) : Closeable {
    private val lock = Any()
    private val management = Executors.newCachedThreadPool()
    private val clock = Executors.newSingleThreadScheduledExecutor()
    private val sender = ThreadPoolExecutor(1, 1, 0, TimeUnit.MILLISECONDS, ArrayBlockingQueue(128))
    private val routes = mutableMapOf<Int, Route>()
    private val queries = mutableMapOf<Int, DnsRoute>()
    private var dnsPort = 49151
    private var choice: Choice? = null
    private var state = "disconnected"
    private var detail: String? = null
    private var closed = false

    private class Choice(
        val site: UniVpnSite,
        val pin: String?,
        val password: CharArray,
        val onDemand: Boolean,
        val authDomain: String,
        val tlsName: String,
        var tunnelDns: List<Inet4Address>,
    ) {
        var handshake: AndroidUniVpnHandshake? = null
        var ready = CountDownLatch(1)
        var otp = ArrayBlockingQueue<CharArray>(1)
        var session: AndroidUniVpnSession? = null
        var lastTraffic = 0L
    }

    private data class Route(
        val session: AndroidUniVpnSession,
        val remote: Inet4Address,
        val port: Int,
        val socket: Socket,
    )

    private class DnsRoute(val session: AndroidUniVpnSession, val server: Inet4Address) {
        val reply = ArrayBlockingQueue<ByteArray>(1)
    }

    init {
        clock.scheduleWithFixedDelay(::checkIdle, 1, 1, TimeUnit.SECONDS)
    }

    fun status(): Pair<String, String?> = synchronized(lock) { state to detail }

    fun set(
        site: UniVpnSite, pin: String?, password: CharArray, onDemand: Boolean, authDomain: String, tlsName: String,
        tunnelDns: List<Inet4Address> = emptyList(),
    ) {
        if (site.username == null || password.size !in 1..4096 || '\u0000' in password) {
            password.fill('\u0000')
            throw UniVpnFailure("credentials_invalid", "请填写有效的 UniVPN 用户名和密码。")
        }
        synchronized(lock) {
            if (closed) {
                password.fill('\u0000')
                unavailable()
            }
            clearChoice()
            val selected = Choice(site, pin, password, onDemand, authDomain, tlsName, tunnelDns.toList())
            choice = selected
            change(if (onDemand) "armed" else "connecting")
            if (!onDemand) begin(selected)
        }
    }

    fun otp(value: CharArray) {
        synchronized(lock) {
            val current = choice
            if (current == null || state != "otp_required" || !current.otp.offer(value)) {
                value.fill('\u0000')
                throw UniVpnFailure("otp_not_requested", "当前没有等待验证码的 UniVPN 会话。")
            }
            change("connecting")
        }
    }

    fun disconnect() = synchronized(lock) {
        clearChoice()
        change("disconnected")
    }

    fun inspect(site: UniVpnSite, tlsName: String): AndroidUniVpnHandshake.Certificate =
        AndroidUniVpnHandshake(resolve, prepareSocket).use { it.inspect(site, tlsName) }

    fun relay(target: AndroidDestination, exchange: (Socket) -> Unit) {
        if (target.domain == null && target.address !is Inet4Address)
            throw UniVpnFailure("univpn_ipv6_only", "UniVPN 仅支持 IPv4，原始 IPv6 目标没有可信域名。")
        val current = acquire()
        val addresses = if (target.domain == null) listOf(target.address as Inet4Address)
            else resolveIpv4(current, target.domain)
        if (addresses.isEmpty())
            throw UniVpnFailure("univpn_no_ipv4", "域名没有可用 IPv4 地址，UniVPN 无法连接。")
        relayIpv4(current, addresses, target.port, exchange)
    }

    private fun resolveIpv4(current: AndroidUniVpnSession, domain: String): List<Inet4Address> {
        val dns = synchronized(lock) {
            val selected = requireActive(current)
            current.lease.dns.ifEmpty { selected.tunnelDns }
        }
        if (dns.isEmpty()) {
            throw UniVpnFailure("univpn_dns_missing", "UniVPN 网关未提供 DNS，请先填写隧道 DNS 的 IPv4 地址。")
        }
        for (server in dns) {
            val query = AndroidUniVpnDnsQuery(domain)
            val route = DnsRoute(current, server)
            val port = synchronized(lock) {
                requireActive(current)
                if (queries.size >= 96) unavailable()
                do {
                    dnsPort = if (dnsPort == 65535) 49152 else dnsPort + 1
                } while (dnsPort in queries)
                queries[dnsPort] = route
                dnsPort
            }
            val payload = query.datagram(current.lease.address, port, server)
            try {
                current.send(payload)
                val reply = route.reply.poll(3, TimeUnit.SECONDS) ?: continue
                try {
                    if (reply.isEmpty()) unavailable()
                    return query.parse(reply)
                } finally {
                    reply.fill(0)
                }
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
                unavailable()
            } finally {
                payload.fill(0)
                synchronized(lock) {
                    queries.remove(port, route)
                    route.reply.poll()?.fill(0)
                }
            }
        }
        throw UniVpnFailure("univpn_dns", "UniVPN 私有 DNS 未在限定时间内响应。")
    }

    private fun relayIpv4(
        current: AndroidUniVpnSession, addresses: List<Inet4Address>, destinationPort: Int, exchange: (Socket) -> Unit,
    ) {
        var failure: IOException? = null
        for (address in addresses) {
            if (address.isLoopbackAddress || address.isAnyLocalAddress || address.isMulticastAddress || address == local) continue
            val socket = Socket(Proxy.NO_PROXY)
            socket.use {
                socket.bind(InetSocketAddress(local, 0))
                val route = Route(current, address, destinationPort, socket)
                val port = socket.localPort
                synchronized(lock) {
                    requireActive(current)
                    // 此 socket 故意留在本应用的 VPN 网络中，由 TUN 预注册元组发送到 UniVPN。
                    routes[port] = route
                }
                try {
                    try {
                        socket.connect(InetSocketAddress(address, destinationPort), 5_000)
                    } catch (error: IOException) {
                        failure = error
                        return@use
                    }
                    exchange(socket)
                    return
                } finally {
                    synchronized(lock) { routes.remove(port, route) }
                }
            }
        }
        throw failure ?: UniVpnFailure("univpn_unreachable", "UniVPN 出口连接失败。")
    }

    fun forward(packet: AndroidTunPacket, bytes: ByteArray): Boolean {
        if (packet.source != local || packet.protocol != AndroidTunPacket.TCP) return false
        val route = synchronized(lock) {
            val found = routes[packet.sourcePort] ?: return false
            if (packet.destination != found.remote || packet.destinationPort != found.port ||
                choice?.session !== found.session || !found.session.isOpen) return true
            touch(found.session)
            found
        }
        val payload = bytes.copyOf(packet.length)
        val copy = checkNotNull(AndroidTunPacket.parse(payload, payload.size))
        copy.rewriteTcp(route.session.lease.address, packet.sourcePort, route.remote, route.port)
        try {
            sender.execute {
                try {
                    route.session.send(payload)
                } catch (_: IOException) {
                    // 会话层负责记录数据通道异常并关闭所有相关出站连接。
                } finally {
                    payload.fill(0)
                }
            }
        } catch (_: RejectedExecutionException) {
            // 队列有界。握手和数据重传仍由系统 TCP 栈处理。
            payload.fill(0)
        }
        return true
    }

    private fun receive(session: AndroidUniVpnSession, bytes: ByteArray) {
        val packet = AndroidTunPacket.parse(bytes, bytes.size) ?: return
        if (packet.destination != session.lease.address) return
        if (packet.protocol == AndroidTunPacket.UDP) {
            synchronized(lock) {
                val route = queries[packet.destinationPort] ?: return
                if (route.session !== session || packet.source != route.server || packet.sourcePort != 53) return
                touch(session)
                val payload = packet.udpPayload()
                if (!route.reply.offer(payload)) payload.fill(0)
            }
            return
        }
        synchronized(lock) {
            val route = routes[packet.destinationPort] ?: return
            if (route.session !== session || packet.source != route.remote || packet.sourcePort != route.port) return
            touch(session)
            packet.rewriteTcp(route.remote, route.port, local, packet.destinationPort)
            inject(bytes)
        }
    }

    private fun acquire(): AndroidUniVpnSession {
        val selected = synchronized(lock) {
            val current = choice ?: unavailable()
            current.session?.takeIf { it.isOpen }?.let {
                touch(it)
                return it
            }
            if (state == "armed") begin(current)
            if (state != "connecting" && state != "otp_required") unavailable()
            current to current.ready
        }
        try {
            if (!selected.second.await(105, TimeUnit.SECONDS))
                throw UniVpnFailure("univpn_timeout", "等待 UniVPN 连接超时。")
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            unavailable()
        }
        return synchronized(lock) {
            if (choice !== selected.first || selected.first.ready !== selected.second) unavailable()
            val session = selected.first.session ?: unavailable()
            requireActive(session)
            session
        }
    }

    // 会话身份、打开状态与空闲时间在同一把锁内确认。
    private fun requireActive(session: AndroidUniVpnSession): Choice {
        val selected = choice ?: unavailable()
        if (selected.session !== session || !session.isOpen) unavailable()
        selected.lastTraffic = elapsed()
        return selected
    }

    private fun begin(selected: Choice) {
        val gateway = AndroidUniVpnHandshake(resolve, prepareSocket)
        val password = if (selected.onDemand) selected.password.copyOf() else selected.password
        selected.ready = CountDownLatch(1)
        val gate = selected.ready
        selected.handshake = gateway
        change("connecting")
        management.execute {
            try {
                val session = gateway.connect(
                    selected.site, selected.pin, password, { requestOtp(selected) }, ::receive, ::failed,
                    selected.authDomain, selected.tlsName,
                )
                synchronized(lock) {
                    if (choice !== selected || closed) {
                        session.close()
                    } else {
                        selected.handshake = null
                        selected.session = session
                        touch(session)
                        session.start()
                        change("connected")
                    }
                }
            } catch (failure: IOException) {
                synchronized(lock) {
                    if (choice === selected) {
                        clearChoice()
                        change("failed", describe(failure))
                    }
                }
            } finally {
                password.fill('\u0000')
                gate.countDown()
            }
        }
    }

    private fun requestOtp(selected: Choice): CharArray {
        synchronized(lock) {
            if (choice !== selected) unavailable()
            change("otp_required")
        }
        return try {
            selected.otp.poll(60, TimeUnit.SECONDS)?.takeIf { it.isNotEmpty() }
                ?: throw UniVpnFailure("otp_timeout", "等待 UniVPN 验证码超时或连接已取消。")
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            unavailable()
        }
    }

    private fun failed(session: AndroidUniVpnSession, error: IOException) {
        synchronized(lock) {
            if (choice?.session !== session) return
            clearChoice()
            change("failed", describe(error))
        }
    }

    private fun checkIdle() = synchronized(lock) {
        val selected = choice ?: return@synchronized
        val session = selected.session ?: return@synchronized
        if (!selected.onDemand || elapsed() - selected.lastTraffic < idleMillis) return@synchronized
        selected.session = null
        // 按需待命仍属于本次连接授权，重连需要继续使用用户指定的隧道 DNS。
        closeRoutes(session)
        session.close()
        change("armed")
    }

    private fun touch(session: AndroidUniVpnSession) {
        val selected = choice ?: return
        if (selected.session === session) selected.lastTraffic = elapsed()
    }

    private fun clearChoice() {
        val selected = choice ?: return
        choice = null
        selected.password.fill('\u0000')
        selected.tunnelDns = emptyList()
        selected.otp.poll()?.fill('\u0000')
        selected.otp.offer(CharArray(0))
        selected.handshake?.close()
        selected.session?.let {
            closeRoutes(it)
            it.close()
        }
        selected.ready.countDown()
    }

    private fun closeRoutes(session: AndroidUniVpnSession) {
        val pending = queries.values.iterator()
        while (pending.hasNext()) {
            val query = pending.next()
            if (query.session === session) {
                pending.remove()
                query.reply.poll()?.fill(0)
                query.reply.offer(ByteArray(0))
            }
        }
        val iterator = routes.values.iterator()
        while (iterator.hasNext()) {
            val route = iterator.next()
            if (route.session === session) {
                iterator.remove()
                runCatching { route.socket.close() }
            }
        }
    }

    private fun change(value: String, message: String? = null) {
        state = value
        detail = message
    }

    private fun unavailable(): Nothing = throw UniVpnFailure(
        "univpn_unavailable", detail ?: "请在 UniVPN 账号中手动连接或开启按需连接。",
    )

    override fun close() {
        synchronized(lock) {
            closed = true
            clearChoice()
        }
        clock.shutdownNow()
        sender.shutdown()
        management.shutdownNow()
    }

    companion object {
        private fun elapsed(): Long = TimeUnit.NANOSECONDS.toMillis(System.nanoTime())
        private fun describe(error: IOException): String = when (error) {
            is UniVpnFailure -> checkNotNull(error.message)
            is SocketTimeoutException -> "UniVPN 网关响应超时。"
            is javax.net.ssl.SSLException -> "UniVPN 网关证书或 TLS 校验失败，请检查证书。"
            else -> "UniVPN 网关网络连接中断或不可达。"
        }
    }
}
