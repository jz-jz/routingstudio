package com.routingstudio.routing_studio

import java.io.DataInputStream
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

fun checkAndroidProxyRejection() {
    proxyRejection(AndroidProxyKind.HTTP, authenticate = false) { socket ->
        val input = socket.getInputStream().bufferedReader(Charsets.US_ASCII)
        check(input.readLine() == "CONNECT routing.test:443 HTTP/1.1")
        var header = input.readLine()
        while (!header.isNullOrEmpty()) header = input.readLine()
        check(header == "")
        socket.getOutputStream().write("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n".toByteArray())
    }
    proxyRejection(AndroidProxyKind.SOCKS5, authenticate = true) { socket ->
        val input = DataInputStream(socket.getInputStream())
        val greeting = ByteArray(3)
        input.readFully(greeting)
        check(greeting.contentEquals(byteArrayOf(5, 1, 2)))
        socket.getOutputStream().write(byteArrayOf(5, 0))
        check(input.read() == -1)
    }
    val elapsed = proxyRejection(AndroidProxyKind.HTTP, authenticate = false) { socket ->
        val output = socket.getOutputStream()
        try {
            repeat(240) {
                output.write('H'.code)
                Thread.sleep(100)
            }
            error("代理持续发送数据时，握手仍应超时。")
        } catch (_: IOException) {
            // 应用端到达总时限后关闭 socket。
        }
    }
    check(elapsed in 7_000..13_000) { "HTTP 握手总时限未生效：${elapsed}ms" }
    println("Android HTTP refusal, SOCKS5 method and proxy handshake deadline checks passed.")
}

internal fun checkAndroidIpv6Egress() {
    val ipv6 = InetAddress.getByAddress(ByteArray(16).apply { this[15] = 1 })
    val ipv4 = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
    val workers = Executors.newCachedThreadPool()
    val timer = Executors.newSingleThreadScheduledExecutor()
    val egress = AndroidTcpEgress({ name ->
        check(name == "proxy.test")
        arrayOf(ipv4)
    }, {}, { _, _ -> }, timer)
    try {
        for (kind in listOf(null, AndroidProxyKind.HTTP, AndroidProxyKind.SOCKS5)) {
            ServerSocket(0, 1, ipv6).use { destination ->
                destination.soTimeout = 5_000
                val server = workers.submit {
                    destination.accept().use {
                        check(it.inetAddress.address.size == 16)
                        check(it.getInputStream().read() == 0x61)
                        it.getOutputStream().write(0x62)
                    }
                }
                val target = AndroidDestination(ipv6, null, destination.localPort, "net.example.selected")
                val exchange: (Socket) -> Unit = {
                    it.soTimeout = 5000
                    it.getOutputStream().write(0x61)
                    check(it.getInputStream().read() == 0x62)
                }
                if (kind == null) {
                    check(runCatching {
                        egress.relay(target, null, allowIpv6 = false) { error("IPv6 should be disabled") }
                    }.exceptionOrNull() is IOException)
                    egress.relay(target, null, exchange = exchange)
                } else {
                    ServerSocket(0, 1, ipv4).use { proxy ->
                        proxy.soTimeout = 5000
                        val relay = workers.submit {
                            proxy.accept().use { client ->
                                client.soTimeout = 5000
                                val input = DataInputStream(client.getInputStream())
                                val output = client.getOutputStream()
                                val requested = if (kind == AndroidProxyKind.HTTP) {
                                    val headers = StringBuilder()
                                    while (!headers.endsWith("\r\n\r\n") && headers.length < 4096) {
                                        headers.append(input.readUnsignedByte().toChar())
                                    }
                                    val authority = headers.lineSequence().first().split(' ')[1]
                                    check(authority.startsWith('[') && authority.endsWith(":${destination.localPort}"))
                                    InetAddress.getByName(authority.substringAfter('[').substringBefore(']'))
                                } else {
                                    val greeting = ByteArray(3).also(input::readFully)
                                    check(greeting.contentEquals(byteArrayOf(5, 1, 0)))
                                    output.write(byteArrayOf(5, 0))
                                    check(input.readInt() == 0x05010004)
                                    val address = InetAddress.getByAddress(ByteArray(16).also(input::readFully))
                                    check(input.readUnsignedShort() == destination.localPort)
                                    address
                                }
                                check(requested == ipv6 && requested.address.size == 16)
                                Socket(requested, destination.localPort).use { upstream ->
                                    upstream.soTimeout = 5000
                                    if (kind == AndroidProxyKind.HTTP) {
                                        output.write("HTTP/1.1 200 Connection Established\r\n\r\n".toByteArray())
                                    } else {
                                        output.write(byteArrayOf(5, 0, 0, 4) + ipv6.address + byteArrayOf(0, 0))
                                    }
                                    upstream.getOutputStream().write(input.readUnsignedByte())
                                    output.write(upstream.getInputStream().read())
                                }
                            }
                        }
                        egress.relay(target, AndroidProxy(kind, "proxy.test", proxy.localPort, null, null), exchange = exchange)
                        relay.get(7, TimeUnit.SECONDS)
                    }
                }
                server.get(7, TimeUnit.SECONDS)
            }
        }
    } finally {
        workers.shutdownNow()
        timer.shutdownNow()
    }
    println("Real IPv6 TCP payload relayed through DIRECT, HTTP CONNECT and SOCKS5 over loopback.")
}

private fun proxyRejection(
    kind: AndroidProxyKind,
    authenticate: Boolean,
    peer: (Socket) -> Unit,
): Long {
    val loopback = InetAddress.getLoopbackAddress()
    val workers = Executors.newSingleThreadExecutor()
    val timer = Executors.newSingleThreadScheduledExecutor()
    try {
        ServerSocket(0, 1, loopback).use { server ->
            val handler = workers.submit {
                server.accept().use(peer)
            }
            val egress = AndroidTcpEgress({ arrayOf(loopback) }, {}, { _, _ -> }, timer)
            val target = AndroidDestination(loopback, "routing.test", 443, "com.example.target")
            val proxy = AndroidProxy(
                kind, checkNotNull(loopback.hostAddress), server.localPort,
                if (authenticate) "local-fixture" else null, if (authenticate) "local-only" else null,
            )
            val started = System.nanoTime()
            val failure = runCatching {
                egress.relay(target, proxy) { error("被代理拒绝的连接不得转发。") }
            }.exceptionOrNull()
            val elapsed = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started)
            check(failure is IOException)
            handler.get(5, TimeUnit.SECONDS)
            return elapsed
        }
    } finally {
        timer.shutdownNow()
        workers.shutdownNow()
    }
}
