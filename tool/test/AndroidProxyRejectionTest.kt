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
