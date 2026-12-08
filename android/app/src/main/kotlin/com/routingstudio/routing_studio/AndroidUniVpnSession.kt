package com.routingstudio.routing_studio

import java.io.Closeable
import java.io.DataInputStream
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.Socket
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.Locale
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.X509TrustManager

internal class AndroidUniVpnHandshake(
    private val resolve: (String) -> Array<InetAddress>,
    private val prepare: (Socket) -> Unit,
) : Closeable {
    private val lock = Any()
    private var cancelled = false
    private val sockets = mutableSetOf<Socket>()

    data class Certificate(val sha256: String, val systemTrusted: Boolean)

    fun inspect(site: UniVpnSite, tlsName: String = site.host): Certificate {
        try {
            return open(site, null, null, tlsName = tlsName).use { Certificate(hash(it).hex(), true) }
        } catch (_: SSLException) {
            // 仅展示当前证书供用户与管理员核验。这个通道不发送任何认证信息。
            return open(site, null, null, inspect = true, tlsName = tlsName).use { Certificate(hash(it).hex(), false) }
        }
    }

    fun connect(
        site: UniVpnSite,
        pin: String?,
        password: CharArray,
        requestOtp: () -> CharArray,
        packet: (AndroidUniVpnSession, ByteArray) -> Unit,
        failed: (AndroidUniVpnSession, IOException) -> Unit,
        authDomain: String = site.host,
        tlsName: String = site.host,
    ): AndroidUniVpnSession {
        val timeout = Executors.newSingleThreadScheduledExecutor()
        val deadline = timeout.schedule({ close() }, 100, TimeUnit.SECONDS)
        var token: ByteArray? = null
        try {
            var control = open(site, pin, null, tlsName = tlsName)
            val identity = hash(control)
            val peer = control.inetAddress
            val legacy = AndroidUniVpnProtocol.hello(control.input(), control.outputStream, authDomain)
            val lease: AndroidUniVpnProtocol.Lease
            val sessionId: Int
            val data: SSLSocket
            if (legacy) {
                control.close()
                control = open(site, pin, peer, identity = identity, tlsName = tlsName)
                sessionId = try {
                    AndroidUniVpnProtocol.authenticateLegacy(control.input(), control.outputStream, site, password)
                } finally {
                    password.fill('\u0000')
                }
                control.close()
                control = open(site, pin, peer, identity = identity, tlsName = tlsName)
                lease = AndroidUniVpnProtocol.legacyLease(control.input(), control.outputStream, sessionId)
                data = control
            } else {
                sessionId = 0
                val authenticated = try {
                    AndroidUniVpnProtocol.authenticateV1(control.input(), control.outputStream, site, authDomain, password) {
                        password.fill('\u0000')
                        requestOtp()
                    }
                } finally {
                    password.fill('\u0000')
                }
                token = authenticated
                lease = AndroidUniVpnProtocol.leaseV1(control.input(), control.outputStream, authenticated)
                data = open(site, pin, peer, identity = identity, tlsName = tlsName)
                AndroidUniVpnProtocol.bindV1(data.input(), data.outputStream, authenticated)
            }
            control.soTimeout = 45_000
            data.soTimeout = 0
            synchronized(lock) {
                if (cancelled) throw UniVpnFailure("cancelled", "UniVPN 连接已取消。")
                val session = AndroidUniVpnSession(control, data, sessionId, token, lease, packet, failed)
                sockets.clear()
                token = null
                return session
            }
        } finally {
            password.fill('\u0000')
            token?.fill(0)
            deadline.cancel(false)
            timeout.shutdownNow()
            close()
        }
    }

    private fun open(
        site: UniVpnSite,
        pin: String?,
        peer: InetAddress?,
        inspect: Boolean = false,
        identity: ByteArray? = null,
        tlsName: String,
    ): SSLSocket {
        val addresses = if (peer == null) resolve(site.host).take(4) else listOf(peer)
        var previous: IOException? = null
        for (address in addresses) {
            val raw = Socket(Proxy.NO_PROXY)
            synchronized(lock) {
                if (cancelled) throw UniVpnFailure("cancelled", "UniVPN 连接已取消。")
                sockets.add(raw)
            }
            try {
                prepare(raw)
                raw.connect(InetSocketAddress(address, site.port), 4_000)
            } catch (error: IOException) {
                previous = error
                raw.close()
                synchronized(lock) { sockets.remove(raw) }
                continue
            }
            try {
                raw.soTimeout = 10_000
                raw.tcpNoDelay = true
                val factory = if (pin == null && !inspect) SSLSocketFactory.getDefault() as SSLSocketFactory else {
                    SSLContext.getInstance("TLS").apply {
                        init(null, arrayOf(object : X509TrustManager {
                            override fun getAcceptedIssuers() = emptyArray<X509Certificate>()
                            override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {
                                throw CertificateException("Client certificate is not supported.")
                            }
                            override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
                                val leaf = chain.firstOrNull() ?: throw CertificateException("Missing server certificate.")
                                if (!inspect) {
                                    leaf.checkValidity()
                                    if (pin == null || !MessageDigest.isEqual(digest(leaf), pinBytes(pin))) {
                                        throw CertificateException("UniVPN certificate fingerprint mismatch.")
                                    }
                                }
                            }
                        }), null)
                    }.socketFactory
                }
                val tls = factory.createSocket(raw, tlsName, site.port, true) as SSLSocket
                try {
                    tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
                    if (pin == null && !inspect) {
                        tls.sslParameters = tls.sslParameters.apply { endpointIdentificationAlgorithm = "HTTPS" }
                    }
                    tls.startHandshake()
                    if (identity != null && !MessageDigest.isEqual(identity, hash(tls))) {
                        throw UniVpnFailure("certificate_changed", "UniVPN 各通道的网关证书不一致。")
                    }
                    return tls
                } catch (failure: IOException) {
                    tls.close()
                    throw failure
                }
            } catch (failure: IOException) {
                raw.close()
                if (failure is SSLException && !inspect && pin != null)
                    throw UniVpnFailure("certificate_changed", "UniVPN 证书校验失败，请重新核对站点指纹。")
                throw failure
            }
        }
        throw previous ?: UniVpnFailure("gateway_dns", "无法解析 UniVPN 网关。")
    }

    override fun close() {
        val open = synchronized(lock) {
            cancelled = true
            sockets.toList().also { sockets.clear() }
        }
        for (socket in open) runCatching { socket.close() }
    }

    private fun hash(socket: SSLSocket) = digest(socket.session.peerCertificates.first() as X509Certificate)
    private fun digest(certificate: X509Certificate) = MessageDigest.getInstance("SHA-256").digest(certificate.encoded)
    private fun ByteArray.hex() = joinToString("") { "%02X".format(Locale.ROOT, it) }

    companion object {
        private val pinFormat = Regex("[0-9a-fA-F]{64}")
        fun normalizePin(value: String): String? =
            value.replace(":", "").trim().takeIf(pinFormat::matches)?.uppercase(Locale.ROOT)

        private fun pinBytes(pin: String): ByteArray =
            pin.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
    }
}

internal class AndroidUniVpnSession(
    private val control: SSLSocket,
    private val data: SSLSocket,
    private val sessionId: Int,
    private val token: ByteArray?,
    val lease: AndroidUniVpnProtocol.Lease,
    private val packet: (AndroidUniVpnSession, ByteArray) -> Unit,
    private val failed: (AndroidUniVpnSession, IOException) -> Unit,
) : Closeable {
    private val running = AtomicBoolean(true)
    private val tasks = Executors.newScheduledThreadPool(4)
    private val dataLock = Any()
    private val legacy = sessionId != 0
    private val started = System.nanoTime()
    val isOpen: Boolean get() = running.get()

    fun start() {
        tasks.execute { runChannel { readData() } }
        if (!legacy) {
            tasks.execute { runChannel { readControl() } }
            tasks.scheduleAtFixedRate({ runChannel { controlKeepalive() } }, 10, 10, TimeUnit.SECONDS)
        }
        val interval = if (legacy) 10L else 15L
        tasks.scheduleAtFixedRate({
            runChannel { writeData(if (legacy) AndroidUniVpnProtocol.LEGACY_KEEPALIVE else AndroidUniVpnProtocol.V1_DATA_KEEPALIVE, ByteArray(0)) }
        }, interval, interval, TimeUnit.SECONDS)
    }

    fun send(packet: ByteArray) {
        val padded = padUniVpnIpv4(packet)
        val body = if (legacy) padded else ByteArray(8 + padded.size).also { padded.copyInto(it, 8) }
        try {
            writeData(if (legacy) AndroidUniVpnProtocol.LEGACY_DATA else AndroidUniVpnProtocol.V1_DATA, body)
        } catch (error: IOException) {
            fail(error)
            throw error
        } finally {
            if (body !== packet) body.fill(0)
            if (padded !== packet) padded.fill(0)
        }
    }

    private fun writeData(command: Int, payload: ByteArray) = synchronized(dataLock) {
        if (!isOpen) throw UniVpnFailure("disconnected", "UniVPN 数据会话已关闭。")
        AndroidUniVpnProtocol.write(data.outputStream, command, payload, sessionId)
    }

    private fun controlKeepalive() {
        val body = checkNotNull(token).copyOf(36)
        try {
            body.setInt(32, TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started).toInt())
            AndroidUniVpnProtocol.write(control.outputStream, AndroidUniVpnProtocol.V1_CONTROL_KEEPALIVE, body)
        } finally {
            body.fill(0)
        }
    }

    private fun readControl() {
        val input = control.input()
        while (isOpen) {
            val frame = AndroidUniVpnProtocol.read(input, false)
            frame.payload.fill(0)
            when (frame.command) {
                AndroidUniVpnProtocol.V1_CONTROL_KEEPALIVE -> Unit
                0x32, 2 -> throw UniVpnFailure("revoked", "UniVPN 网关撤销会话或要求重新认证。")
                else -> AndroidUniVpnProtocol.invalid()
            }
        }
    }

    private fun readData() {
        val input = data.input()
        val dataCommand = if (legacy) AndroidUniVpnProtocol.LEGACY_DATA else AndroidUniVpnProtocol.V1_DATA
        val keepalive = if (legacy) AndroidUniVpnProtocol.LEGACY_KEEPALIVE else AndroidUniVpnProtocol.V1_DATA_KEEPALIVE
        while (isOpen) {
            val frame = AndroidUniVpnProtocol.read(input, legacy)
            try {
                when (frame.command) {
                    dataCommand -> {
                        val bytes = AndroidUniVpnProtocol.ipv4Payload(frame.payload, legacy)
                        try { packet(this, bytes) } finally { bytes.fill(0) }
                    }
                    keepalive -> if (!legacy && frame.payload.isNotEmpty()) AndroidUniVpnProtocol.invalid()
                    8 -> if (legacy) throw UniVpnFailure("revoked", "UniVPN 网关撤销会话。") else AndroidUniVpnProtocol.invalid()
                    else -> AndroidUniVpnProtocol.invalid()
                }
            } finally {
                frame.payload.fill(0)
            }
        }
    }

    private inline fun runChannel(action: () -> Unit) {
        try { action() } catch (error: IOException) { fail(error) }
    }

    private fun fail(error: IOException) {
        if (stop()) failed(this, error)
    }

    override fun close() { stop() }

    private fun stop(): Boolean {
        if (!running.getAndSet(false)) return false
        runCatching { data.close() }
        if (control !== data) runCatching { control.close() }
        tasks.shutdownNow()
        token?.fill(0)
        return true
    }
}

private fun SSLSocket.input() = DataInputStream(inputStream)

// 一些旧网关丢弃不超过 40 字节的包。使用 NOP 保持 TCP 内容及序列号不变。
internal fun padUniVpnIpv4(packet: ByteArray): ByteArray {
    if (packet.size > 40) return packet
    val header = (packet[0].toInt() and 15) * 4
    val padding = ((41 - packet.size + 3) / 4) * 4
    val result = ByteArray(packet.size + padding)
    val bareTcp = packet.size == 40 && header == 20 && packet[9] == 6.toByte() && packet[32].toInt() ushr 4 == 5
    val ipHeader = if (bareTcp) header else header + padding
    if (bareTcp) {
        packet.copyInto(result)
        result.fill(1, 40)
        result[32] = ((result[32].toInt() and 15) or 0x60).toByte()
        result.setWord(36, 0)
        result.setWord(36, uniVpnChecksum(result, 20, 44, 30 + (12 until 20 step 2).sumOf(result::word)))
    } else {
        packet.copyInto(result, endIndex = header)
        result.fill(1, header, ipHeader)
        packet.copyInto(result, ipHeader, header)
        result[0] = (0x40 or (ipHeader / 4)).toByte()
    }
    result.setWord(2, result.size)
    result.setWord(10, 0)
    result.setWord(10, uniVpnChecksum(result, 0, ipHeader))
    return result
}

internal fun uniVpnChecksum(bytes: ByteArray, from: Int, end: Int, initial: Int = 0): Int {
    var sum = initial + (from until end - 1 step 2).sumOf(bytes::word)
    if ((end - from) % 2 != 0) sum += (bytes[end - 1].toInt() and 255) shl 8
    while (sum ushr 16 != 0) sum = (sum and 65535) + (sum ushr 16)
    return sum.inv() and 65535
}
