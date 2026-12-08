package com.routingstudio.routing_studio

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.OutputStream

internal fun checkAndroidUniVpnProtocol() {
    val site = checkNotNull(UniVpnSite.create("gateway.example", 443, "tester"))
    fun input(bytes: ByteArray) = DataInputStream(ByteArrayInputStream(bytes))
    fun frame(command: Int, payload: ByteArray, session: Int = 0) =
        ByteArrayOutputStream().also { AndroidUniVpnProtocol.write(it, command, payload, session) }.toByteArray()

    class RecordWrites : OutputStream() {
        val writes = mutableListOf<ByteArray>()
        var backing: ByteArray? = null
        override fun write(value: Int) = error("Control frame must be passed in one write.")
        override fun write(bytes: ByteArray, offset: Int, size: Int) {
            backing = bytes
            writes += bytes.copyOfRange(offset, offset + size)
        }
    }

    val legacy = 0x01020304
    val hello = RecordWrites()
    check(AndroidUniVpnProtocol.hello(input(frame(0x1d, ByteArray(4), legacy)), hello, "default"))
    check(hello.writes.single().let { it.size == 340 && it.word(12) == 0x1d && it[337] == 1.toByte() })
    check(!AndroidUniVpnProtocol.hello(input(frame(0, ByteArray(4))), RecordWrites(), "default"))

    val response = ByteArray(56).apply {
        setInt(0, 0xf0f0f0f0.toInt())
        setInt(44, legacy)
    }
    val login = RecordWrites()
    val loginInput = input(response)
    check(AndroidUniVpnProtocol.authenticateLegacy(loginInput, login, site, charArrayOf('%', '&', '+')) == legacy)
    check(loginInput.read() == -1)
    check(login.writes.single().decodeToString().contains("UserName=tester&Password=%25%26%2B&MacAddress="))
    check(checkNotNull(login.backing).all { it == 0.toByte() })
    var interrupted: ByteArray? = null
    val brokenWriter = object : OutputStream() {
        override fun write(value: Int): Unit = error("Expected one bulk write.")
        override fun write(bytes: ByteArray, offset: Int, size: Int) {
            interrupted = bytes
            throw IOException("Test write was interrupted.")
        }
    }
    check(runCatching {
        AndroidUniVpnProtocol.authenticateLegacy(input(response), brokenWriter, site, charArrayOf('测', '%'))
    }.exceptionOrNull() is IOException)
    check(checkNotNull(interrupted).all { it == 0.toByte() })

    val lease = ByteArray(188).apply {
        setInt(0, 0x0a000009)
        setInt(4, 0xffffff00.toInt())
        setInt(160, 0x0a000035)
    }
    for (littleEndian in listOf(false, true)) {
        val acl = frame(6, ByteArray(4) { 0x7f }, legacy)
        if (littleEndian) acl.setWord(14, 4 shl 8)
        val requests = RecordWrites()
        val assigned = AndroidUniVpnProtocol.legacyLease(input(acl + frame(3, lease, legacy)), requests, legacy)
        check(assigned.address.hostAddress == "10.0.0.9" && assigned.dns.single().hostAddress == "10.0.0.53")
        check(requests.writes.map { it.size } == listOf(20, 16))
        check(requests.writes.map { it.word(12) } == listOf(6, 3))
    }

    val token = ByteArray(32) { 0x5a }
    val ok = ByteArray(12).apply { setWord(8, 3); setWord(10, token.size) } + token
    val challenge = ByteArray(13).apply { setInt(0, 1); setWord(8, 2); setWord(10, 1); this[12] = 1 }
    val auth = RecordWrites()
    val enteredOtp = charArrayOf('1', '2', '3')
    val actualToken = AndroidUniVpnProtocol.authenticateV1(
        input(frame(1, challenge) + frame(1, ok)), auth, site, "default", charArrayOf('+'),
    ) { enteredOtp }
    check(actualToken.contentEquals(token) && enteredOtp.all { it == '\u0000' })
    check(auth.writes.map { it[5].toInt() } == listOf(1, 2))
    check(auth.writes.first().let {
        it.word(268) == 1 && it.word(270) == 7 &&
            it.word(279) == 2 && it.word(281) == 4 && it.copyOfRange(283, 287).decodeToString() == "%2B\u0000"
    })
    val v1Lease = byteArrayOf(0, 0, 0, 0, 0, 1, 0, 5, 10, 0, 0, 9, 24)
    val assigned = AndroidUniVpnProtocol.leaseV1(input(frame(3, v1Lease)), RecordWrites(), actualToken)
    check(assigned.address.hostAddress == "10.0.0.9")
    AndroidUniVpnProtocol.bindV1(input(frame(0x64, byteArrayOf(0))), RecordWrites(), actualToken)
    check(runCatching {
        AndroidUniVpnProtocol.bindV1(input(frame(0x64, byteArrayOf(1))), RecordWrites(), actualToken)
    }.exceptionOrNull() is UniVpnFailure)
    check(runCatching {
        AndroidUniVpnProtocol.leaseV1(input(frame(3, v1Lease.copyOf(12))), RecordWrites(), actualToken)
    }.exceptionOrNull() is UniVpnFailure)

    val ack = ByteArray(40).apply {
        this[0] = 0x45
        this[9] = 6
        this[32] = 0x50
        this[33] = 0x10
        setWord(2, size)
        setInt(12, 0x0a000009)
        setInt(16, 0x0a00000a)
    }
    val padded = padUniVpnIpv4(ack)
    check(padded.size == 44 && padded.word(2) == 44 && padded[32] == 0x60.toByte())
    check(uniVpnChecksum(padded, 0, 20) == 0)
    check(uniVpnChecksum(padded, 20, 44, 30 + (12 until 20 step 2).sumOf(padded::word)) == 0)
    check(AndroidUniVpnProtocol.ipv4Payload(ByteArray(8) + padded, false).contentEquals(padded))
    check(AndroidUniVpnProtocol.ipv4Payload(ByteArray(2) + padded, true).contentEquals(padded))
    check(runCatching { AndroidUniVpnProtocol.ipv4Payload(ByteArray(20), true) }.exceptionOrNull() is UniVpnFailure)
    println("Android UniVPN Legacy and v1 authentication wire format, lease, TLS write boundaries and data frame checks passed.")
}

internal fun checkAndroidUniVpnTlsLoopback() {
    val native = java.nio.file.Path.of(System.getProperty("java.home"), "bin")
    val keytool = native.resolve(if (System.getProperty("os.name").orEmpty().startsWith("Windows")) "keytool.exe" else "keytool")
    val store = java.nio.file.Path.of(System.getProperty("java.io.tmpdir"), "loopback-" + java.util.UUID.randomUUID() + ".p12")
    val fixturePassword = "test-fixture"
    val process = ProcessBuilder(
        keytool.toString(), "-genkeypair", "-alias", "loopback", "-keyalg", "EC", "-groupname", "secp256r1",
        "-storetype", "PKCS12", "-keystore", store.toString(), "-storepass", fixturePassword,
        "-dname", "CN=RoutingStudio Test Fixture", "-validity", "2", "-ext", "SAN=ip:127.0.0.1",
    ).redirectErrorStream(true).start()
    val output = process.inputStream.use { it.bufferedReader().readText() }
    check(process.waitFor() == 0) { output }
    val keys = java.security.KeyStore.getInstance("PKCS12")
    java.nio.file.Files.newInputStream(store).use { keys.load(it, fixturePassword.toCharArray()) }
    val manager = javax.net.ssl.KeyManagerFactory.getInstance(javax.net.ssl.KeyManagerFactory.getDefaultAlgorithm()).apply {
        init(keys, fixturePassword.toCharArray())
    }
    val tls = javax.net.ssl.SSLContext.getInstance("TLS").apply { init(manager.keyManagers, null, null) }
    val digest = java.security.MessageDigest.getInstance("SHA-256").digest(keys.getCertificate("loopback").encoded)
    val pin = digest.joinToString("") { "%02X".format(java.util.Locale.ROOT, it) }
    val address = java.net.InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
    val tasks = java.util.concurrent.Executors.newSingleThreadExecutor()
    try {
        tls.serverSocketFactory.createServerSocket(0, 5, address).use { server ->
            server.soTimeout = 5000
            val site = checkNotNull(UniVpnSite.create("127.0.0.1", server.localPort, "test-fixture"))
            val uid = 0x11223344
            val handler = tasks.submit {
                server.accept().use { socket ->
                    socket.soTimeout = 5000
                    val received = runCatching { socket.getInputStream().read() }
                    check(received.isFailure || received.getOrThrow() == -1)
                }
                server.accept().use { socket ->
                    socket.soTimeout = 5000
                    val first = ByteArray(340).also(DataInputStream(socket.getInputStream())::readFully)
                    check(first.word(12) == 0x1d)
                    check(first.copyOfRange(80, 80 + site.host.length).decodeToString() == site.host)
                    AndroidUniVpnProtocol.write(socket.getOutputStream(), 0x1d, ByteArray(4), uid)
                }
                server.accept().use { socket ->
                    socket.soTimeout = 5000
                    val input = DataInputStream(socket.getInputStream())
                    val request = StringBuilder()
                    while (!request.endsWith("\r\n\r\n") && request.length < 4096) {
                        request.append(input.readUnsignedByte().toChar())
                    }
                    check(request.startsWith("GET /netextension/netextensionlogin.html?"))
                    socket.getOutputStream().write(ByteArray(60).apply {
                        setInt(0, 0xf0f0f0f0.toInt())
                        setInt(44, uid)
                    })
                }
                server.accept().use { socket ->
                    socket.soTimeout = 5000
                    val input = DataInputStream(socket.getInputStream())
                    check(AndroidUniVpnProtocol.read(input, true).command == 6)
                    check(AndroidUniVpnProtocol.read(input, true).command == 3)
                    val out = socket.getOutputStream()
                    AndroidUniVpnProtocol.write(out, 6, ByteArray(4), uid)
                    AndroidUniVpnProtocol.write(out, 3, ByteArray(188).apply {
                        setInt(0, 0x0a000009)
                        setInt(4, 0xffffff00.toInt())
                        setInt(160, 0x0a000035)
                    }, uid)
                    val received = AndroidUniVpnProtocol.read(input, true)
                    check(received.command == AndroidUniVpnProtocol.LEGACY_DATA)
                    AndroidUniVpnProtocol.write(out, AndroidUniVpnProtocol.LEGACY_DATA, received.payload, uid)
                }
            }
            fun connect(fingerprint: String, password: CharArray, onPacket: (ByteArray) -> Unit) =
                AndroidUniVpnHandshake({ arrayOf(address) }, {}).connect(
                    site, fingerprint, password, { error("Unexpected OTP") }, { _, bytes -> onPacket(bytes) }, { _, _ -> },
                )
            val wrongSecret = "test-fixture".toCharArray()
            val wrong = runCatching { connect("00".repeat(32), wrongSecret) { error("The wrong pin was accepted.") } }.exceptionOrNull()
            check(wrong is UniVpnFailure && wrong.code == "certificate_changed")
            check(wrongSecret.all { it == '\u0000' })
            val secret = "test-fixture".toCharArray()
            val received = java.util.concurrent.ArrayBlockingQueue<ByteArray>(1)
            connect(pin, secret) { received.offer(it.copyOf()) }.use { session ->
                check(secret.all { it == '\u0000' })
                val query = AndroidUniVpnDnsQuery("office.example")
                val packet = query.datagram(session.lease.address, 53530, session.lease.dns.single())
                session.start()
                session.send(packet)
                check(received.poll(5, java.util.concurrent.TimeUnit.SECONDS)?.contentEquals(packet) == true)
                val response = query.request.copyOf().apply { setWord(2, 0x8180); setWord(6, 1) } +
                    byteArrayOf(0xc0.toByte(), 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 10, 0, 0, 42)
                check(query.parse(response).single().hostAddress == "10.0.0.42")
            }
            handler.get(7, java.util.concurrent.TimeUnit.SECONDS)
        }
        checkTunnelDnsLoopback(tls, pin, address, tasks)
    } finally {
        tasks.shutdownNow()
    }
    println("Android UniVPN Legacy genuine TLS loopback, exact pin rejection, authenticated lease and packet round trip passed.")
}

private fun checkTunnelDnsLoopback(
    tls: javax.net.ssl.SSLContext,
    pin: String,
    loopback: java.net.InetAddress,
    workers: java.util.concurrent.ExecutorService,
) {
    val gatewayHost = "gateway.example"
    val target = AndroidDestination(loopback, "office.example", 443, "net.example.client")
    val local = java.net.InetAddress.getByAddress(byteArrayOf(10, 0, 0, 10))
    val password = "local-fixture".toCharArray()
    val assigned = byteArrayOf(10, 0, 0, 9)
    val dnsAddress = java.net.InetAddress.getByAddress(byteArrayOf(10, 0, 0, 53)) as java.net.Inet4Address
    val token = ByteArray(32) { 0x5a }
    for (configured in listOf(emptyList(), listOf(dnsAddress))) {
        tls.serverSocketFactory.createServerSocket(0, 2, loopback).use { server ->
            server.soTimeout = 5000
            val verified = workers.submit {
                server.accept().use { control ->
                    control.soTimeout = 5000
                    val input = DataInputStream(control.getInputStream())
                    val output = control.getOutputStream()
                    val hello = ByteArray(340).also(input::readFully)
                    check(hello.word(12) == 0x1d)
                    AndroidUniVpnProtocol.write(output, 0, ByteArray(4))
                    check(AndroidUniVpnProtocol.read(input, false).command == 1)
                    val auth = ByteArray(12 + token.size)
                    auth.setWord(8, 3)
                    auth.setWord(10, token.size)
                    token.copyInto(auth, 12)
                    AndroidUniVpnProtocol.write(output, 1, auth)
                    val lease = AndroidUniVpnProtocol.read(input, false)
                    check(lease.command == 3 && lease.payload.contentEquals(token))
                    val response = ByteArray(13)
                    response.setWord(4, 1)
                    response.setWord(6, 5)
                    assigned.copyInto(response, 8)
                    response[12] = 24
                    AndroidUniVpnProtocol.write(output, 3, response)
                    server.accept().use { data ->
                        data.soTimeout = 5000
                        val reader = DataInputStream(data.getInputStream())
                        val bind = AndroidUniVpnProtocol.read(reader, false)
                        check(bind.command == 0x64 && bind.payload.contentEquals(token))
                        AndroidUniVpnProtocol.write(data.getOutputStream(), 0x64, byteArrayOf(0))
                        if (configured.isNotEmpty()) {
                            val frame = AndroidUniVpnProtocol.read(reader, false)
                            check(frame.command == AndroidUniVpnProtocol.V1_DATA)
                            val bytes = AndroidUniVpnProtocol.ipv4Payload(frame.payload, false)
                            val packet = checkNotNull(AndroidTunPacket.parse(bytes, bytes.size))
                            check(packet.protocol == AndroidTunPacket.UDP && packet.destinationPort == 53)
                            check(packet.destination == dnsAddress && packet.source.address.contentEquals(assigned))
                            val query = packet.udpPayload()
                            val expectedName = byteArrayOf(6) + "office".toByteArray() +
                                byteArrayOf(7) + "example".toByteArray() + byteArrayOf(0)
                            check(query.copyOfRange(12, query.size - 4).contentEquals(expectedName))
                            query.setWord(2, 0x8183)
                            val reply = packet.udpResponse(query)
                            AndroidUniVpnProtocol.write(data.getOutputStream(), AndroidUniVpnProtocol.V1_DATA, ByteArray(8) + reply)
                        }
                        check(reader.read() == -1)
                    }
                }
            }
            val site = checkNotNull(UniVpnSite.create(gatewayHost, server.localPort, "test-fixture"))
            AndroidUniVpnOutlet(local, { host ->
                check(host == gatewayHost) { "Tunnel destination queried the physical resolver." }
                arrayOf(loopback)
            }, {}, { error("A failed DNS lookup cannot create a TCP flow.") }).use { outlet ->
                outlet.set(site, pin, password.copyOf(), true, site.host, site.host, tunnelDns = configured)
                check(outlet.status().first == "armed")
                val failure = runCatching {
                    outlet.relay(target) { error("Missing IPv4 address must prevent opening the TCP flow.") }
                }.exceptionOrNull()
                val expected = if (configured.isEmpty()) "univpn_dns_missing" else "univpn_no_ipv4"
                check(failure is UniVpnFailure && failure.code == expected)
            }
            verified.get(7, java.util.concurrent.TimeUnit.SECONDS)
        }
    }
    password.fill('\u0000')
    println("Android UniVPN v1 DNS follows the authenticated tunnel and never uses the physical resolver for targets.")
}
