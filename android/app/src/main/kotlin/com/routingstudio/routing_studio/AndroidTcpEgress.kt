package com.routingstudio.routing_studio

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.Socket
import java.util.Base64
import java.util.concurrent.ScheduledExecutorService
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

internal class AndroidTcpEgress(
    private val resolve: (String) -> Array<InetAddress>,
    private val prepareSocket: (Socket) -> Unit,
    private val track: (Socket, Boolean) -> Unit,
    private val handshakeTimer: ScheduledExecutorService,
) {
    fun relay(target: AndroidDestination, proxy: AndroidProxy?, allowIpv6: Boolean = true, exchange: (Socket) -> Unit) {
        val host = proxy?.server ?: target.domain
        val port = proxy?.port ?: target.port
        val addresses = (if (host == null) arrayOf(target.address) else resolve(host)).filter {
            proxy != null || allowIpv6 || it is java.net.Inet4Address
        }
        var connectFailure: IOException? = null
        for (address in addresses.take(4)) {
            val raw = Socket(Proxy.NO_PROXY)
            track(raw, true)
            try {
                raw.use {
                    try {
                        prepareSocket(raw)
                        raw.connect(InetSocketAddress(address, port), 4_000)
                    } catch (failure: IOException) {
                        connectFailure = failure
                        return@use
                    }
                    if (proxy?.kind == AndroidProxyKind.HTTPS) {
                        val factory = SSLSocketFactory.getDefault() as SSLSocketFactory
                        (factory.createSocket(raw, proxy.server, port, true) as SSLSocket).use { tls ->
                            tls.sslParameters = tls.sslParameters.apply { endpointIdentificationAlgorithm = "HTTPS" }
                            negotiate(raw) {
                                tls.startHandshake()
                                connectHttp(tls, target, proxy)
                            }
                            exchange(tls)
                        }
                    } else {
                        if (proxy != null) negotiate(raw) {
                            when (proxy.kind) {
                                AndroidProxyKind.HTTP -> connectHttp(raw, target, proxy)
                                AndroidProxyKind.SOCKS5 -> connectSocks(raw, target, proxy)
                                AndroidProxyKind.HTTPS -> error("HTTPS 需要 TLS。")
                            }
                        }
                        exchange(raw)
                    }
                    return
                }
            } finally {
                track(raw, false)
            }
        }
        throw connectFailure ?: IOException("无法解析出口地址。")
    }

    private inline fun negotiate(raw: Socket, handshake: () -> Unit) {
        // socket 读超时会在收到数据后重新计时，关闭底层连接才能限制整个握手。
        val deadline = handshakeTimer.schedule({ raw.close() }, 8, TimeUnit.SECONDS)
        try {
            handshake()
        } finally {
            deadline.cancel(false)
        }
    }

    private fun connectHttp(socket: Socket, target: AndroidDestination, proxy: AndroidProxy) {
        val host = target.domain ?: checkNotNull(target.address.hostAddress).substringBefore('%')
        val authority = if (':' in host) "[$host]:${target.port}" else "$host:${target.port}"
        val request = buildString {
            append("CONNECT $authority HTTP/1.1\r\nHost: $authority\r\n")
            proxy.username?.let {
                val encoded = Base64.getEncoder().encodeToString("$it:${proxy.password}".toByteArray(Charsets.UTF_8))
                append("Proxy-Authorization: Basic $encoded\r\n")
            }
            append("\r\n")
        }
        socket.getOutputStream().write(request.toByteArray(Charsets.US_ASCII))
        // 单字节读取保证不会把 CONNECT 后的首段隧道数据留在临时缓冲区。
        val input = socket.getInputStream()
        val response = ByteArrayOutputStream()
        var tail = 0
        repeat(16_384) {
            val byte = input.read()
            if (byte < 0) throw EOFException("HTTP 代理关闭了握手。")
            response.write(byte)
            tail = (tail shl 8) or byte
            if (tail == 0x0d0a0d0a) {
                val status = response.toString(Charsets.US_ASCII.name()).substringBefore("\r\n")
                if (!Regex("HTTP/1\\.[01] 2[0-9]{2}( .*)?").matches(status)) {
                    throw IOException("HTTP 代理拒绝 CONNECT。")
                }
                return
            }
        }
        throw IOException("HTTP 代理响应头过长。")
    }

    private fun connectSocks(socket: Socket, target: AndroidDestination, proxy: AndroidProxy) {
        val input = DataInputStream(socket.getInputStream())
        val output = socket.getOutputStream()
        val method = if (proxy.username == null) 0 else 2
        output.write(byteArrayOf(5, 1, method.toByte()))
        if (input.readUnsignedByte() != 5 || input.readUnsignedByte() != method) {
            throw IOException("SOCKS5 代理拒绝认证方式。")
        }
        if (proxy.username != null) {
            val name = proxy.username.toByteArray()
            val password = checkNotNull(proxy.password).toByteArray()
            output.write(byteArrayOf(1, name.size.toByte()) + name + byteArrayOf(password.size.toByte()) + password)
            if (input.readUnsignedByte() != 1 || input.readUnsignedByte() != 0) {
                throw IOException("SOCKS5 代理认证失败。")
            }
        }
        val request = ByteArrayOutputStream()
        request.write(byteArrayOf(5, 1, 0))
        if (target.domain != null) {
            val name = target.domain.toByteArray(Charsets.US_ASCII)
            request.write(byteArrayOf(3, name.size.toByte()))
            request.write(name)
        } else {
            val address = target.address.address
            request.write(if (address.size == 4) 1 else 4)
            request.write(address)
        }
        request.write(target.port shr 8)
        request.write(target.port and 255)
        output.write(request.toByteArray())
        if (input.readUnsignedByte() != 5 || input.readUnsignedByte() != 0 || input.readUnsignedByte() != 0) {
            throw IOException("SOCKS5 代理拒绝 CONNECT。")
        }
        val length = when (input.readUnsignedByte()) {
            1 -> 4
            3 -> input.readUnsignedByte().also { if (it == 0) throw IOException("SOCKS5 返回空域名。") }
            4 -> 16
            else -> throw IOException("SOCKS5 返回无效地址类型。")
        }
        input.readFully(ByteArray(length + 2))
    }
}
