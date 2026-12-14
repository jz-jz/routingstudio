package com.routingstudio.routing_studio

import java.net.InetAddress

internal fun checkAndroidDirectUdp() {
    fun packet(source: InetAddress, target: InetAddress, sourcePort: Int, port: Int, content: ByteArray): AndroidTunPacket {
        val addressSize = source.address.size
        val header = if (addressSize == 4) 20 else 40
        val bytes = ByteArray(header + 8 + content.size)
        val ip = if (addressSize == 4) 12 else 8
        if (addressSize == 4) {
            bytes[0] = 0x45
            bytes[8] = 64
            bytes[9] = 17
            bytes.setWord(2, bytes.size)
        } else {
            bytes[0] = 0x60
            bytes[6] = 17
            bytes[7] = 64
            bytes.setWord(4, bytes.size - header)
        }
        source.address.copyInto(bytes, ip)
        target.address.copyInto(bytes, ip + addressSize)
        bytes.setWord(header, sourcePort)
        bytes.setWord(header + 2, port)
        bytes.setWord(header + 4, content.size + 8)
        content.copyInto(bytes, header + 8)
        return checkNotNull(AndroidTunPacket.parse(bytes, bytes.size))
    }

    val policy = AndroidRoutingProfile.parse("""
        proxies: []
        rules:
          - AND,((NETWORK,udp),(DST-PORT,9)),REJECT
          - NETWORK,udp,DIRECT
          - MATCH,UniVPN
    """.trimIndent().toByteArray())
    val events = AndroidConnectionEvents()
    val injected = java.util.concurrent.ArrayBlockingQueue<ByteArray>(4)
    val workers = java.util.concurrent.Executors.newSingleThreadExecutor()
    val socketCount = java.util.concurrent.atomic.AtomicInteger()
    try {
        AndroidDirectUdp(
            1500, { error("Literal addresses never require DNS.") },
            { socket -> socketCount.incrementAndGet(); socket.bind(java.net.InetSocketAddress(0)) },
            { injected.add(it) }, events::record, events::count,
        ).use { direct ->
            val payload = byteArrayOf(0x51, 0x60, 0x71)
            val reply = byteArrayOf(0x72, 0x61)
            val v4 = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
            val v6 = InetAddress.getByAddress(ByteArray(16).apply { this[15] = 1 })
            val forbidden = AndroidDestination(v4, null, 9, "net.example.udp", protocol = AndroidTunPacket.UDP)
            direct.forward(AndroidDirectUdp.Tuple(v4, 55555, forbidden), packet(v4, v4, 55555, 9, payload),
                policy.route(forbidden), true)
            check(events.snapshot().single().outcome == "rejected" && socketCount.get() == 0)
            val prohibited = AndroidDestination(v6, null, 443, "net.example.udp", protocol = AndroidTunPacket.UDP)
            direct.forward(AndroidDirectUdp.Tuple(v6, 55555, prohibited),
                packet(v6, v6, 55555, 443, payload), "UniVPN", true)
            check(events.snapshot().first().outcome == "quic_unsupported" && socketCount.get() == 0)
            direct.forward(AndroidDirectUdp.Tuple(v6, 55555, prohibited),
                packet(v6, v6, 55555, 443, payload), "DIRECT", false)
            check(events.snapshot().first().outcome == "ipv6_disabled" && socketCount.get() == 0)
            for (address in listOf(v4, v6)) {
                java.net.DatagramSocket(java.net.InetSocketAddress(address, 0)).use { server ->
                    server.soTimeout = 5000
                    val exchange = workers.submit {
                        val received = java.net.DatagramPacket(ByteArray(64), 64)
                        server.receive(received)
                        check(received.address.address.size == address.address.size)
                        check(received.data.copyOf(received.length).contentEquals(payload))
                        server.send(java.net.DatagramPacket(reply, reply.size, received.socketAddress))
                    }
                    val target = AndroidDestination(address, null, server.localPort, "net.example.udp", protocol = AndroidTunPacket.UDP)
                    val request = packet(address, address, 55555, target.port, payload)
                    direct.forward(AndroidDirectUdp.Tuple(address, 55555, target), request, policy.route(target), true)
                    val bytes = checkNotNull(injected.poll(5, java.util.concurrent.TimeUnit.SECONDS))
                    val parsed = checkNotNull(AndroidTunPacket.parse(bytes, bytes.size))
                    check(parsed.protocol == AndroidTunPacket.UDP && parsed.source == address && parsed.destination == address)
                    check(parsed.sourcePort == target.port && parsed.destinationPort == 55555)
                    check(parsed.udpPayload().contentEquals(reply))
                    exchange.get(5, java.util.concurrent.TimeUnit.SECONDS)
                }
            }
            check(socketCount.get() == 2)
            direct.reset()
            check(events.snapshot().count { it.outcome == "udp_replied" && it.transport == "udp" } == 2)
            check(events.traffic() == (6L to 4L))
        }
    } finally {
        workers.shutdownNow()
    }
    println("Real IPv4/IPv6 UDP DIRECT payload and reply, REJECT, IPv6 disabled and traffic accounting passed.")
}

fun checkAndroidTunPacketsAndDns() {
    val app = address(198, 19, 255, 249)
    val peer = address(198, 19, 254, 1)
    val origin = address(10, 0, 2, 2)
    val bytes = ByteArray(43)
    bytes[0] = 0x45
    bytes[8] = 64
    bytes[9] = 6
    bytes.setWord(2, bytes.size)
    app.address.copyInto(bytes, 12)
    origin.address.copyInto(bytes, 16)
    bytes.setWord(20, 49152)
    bytes.setWord(22, 443)
    bytes[32] = 0x50
    bytes[33] = 0x02
    byteArrayOf(1, 2, 3).copyInto(bytes, 40)
    val packet = checkNotNull(AndroidTunPacket.parse(bytes, bytes.size))
    check(packet.isNewTcp)
    packet.rewriteTcp(peer, 33812, app, 14629)
    check(packet.source == peer && packet.destination == app && packet.sourcePort == 33812 && packet.destinationPort == 14629)
    check(bytes.word(10) == 0xf0aa && bytes.word(36) == 0x6481)
    check(bytes.copyOfRange(40, 43).contentEquals(byteArrayOf(1, 2, 3)))
    bytes.setWord(6, 0x2000)
    check(AndroidTunPacket.parse(bytes, bytes.size) == null)

    val ipv6 = ByteArray(61)
    ipv6[0] = 0x60
    ipv6.setWord(4, 21)
    ipv6[6] = 6
    ipv6[7] = 64
    ipv6[52] = 0x50
    ipv6[53] = 0x12
    ipv6[60] = 1
    val v6Packet = checkNotNull(AndroidTunPacket.parse(ipv6, ipv6.size))
    val local6 = InetAddress.getByName("fd59:fa73:46fa::1")
    val remote6 = InetAddress.getByName("2001:db8::1")
    v6Packet.rewriteTcp(remote6, 443, local6, 49152)
    check(v6Packet.source == remote6 && v6Packet.destination == local6 && !v6Packet.isNewTcp)
    check(ipv6.word(56) == 0x8093)

    val dns = AndroidTunDns()
    val request = byteArrayOf(0x21, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0) +
        byteArrayOf(7) + "routing".toByteArray() + byteArrayOf(4) + "test".toByteArray() +
        byteArrayOf(0, 0, 1, 0, 1)
    val response = checkNotNull(dns.answer(request))
    check(response.word(0) == 0x2134 && response.word(6) == 1)
    val assigned = InetAddress.getByAddress(response.takeLast(4).toByteArray())
    check(assigned == address(198, 18, 0, 1) && dns.name(assigned) == "routing.test")
    check(dns.answer(request)?.contentEquals(response) == true)
    val nextDns = AndroidTunDns(1)
    val nextAnswer = checkNotNull(nextDns.answer(request))
    val nextAddress = InetAddress.getByAddress(nextAnswer.takeLast(4).toByteArray())
    check(nextDns.name(assigned) == null && dns.name(nextAddress) == null)
    check(nextDns.name(nextAddress) == "routing.test")
    request.setWord(request.size - 4, 28)
    val response6 = checkNotNull(dns.answer(request))
    val assigned6 = InetAddress.getByAddress(response6.takeLast(16).toByteArray())
    check(assigned6 is java.net.Inet6Address && response6.word(6) == 1 && response6.word(response6.size - 18) == 16)
    check(AndroidTunDns.isSynthetic(assigned6) && dns.name(assigned6) == "routing.test")
    val nextAssigned6 = InetAddress.getByAddress(checkNotNull(nextDns.answer(request)).takeLast(16).toByteArray())
    check(nextDns.name(assigned6) == null && dns.name(nextAssigned6) == null && nextDns.name(nextAssigned6) == "routing.test")
    val disabled6 = checkNotNull(dns.answer(request, enableIpv6 = false))
    check(disabled6.word(6) == 0 && disabled6.word(2) and 15 == 0)
    check(dns.answer(request)?.contentEquals(response6) == true)
    val withEdns = request.copyOf(request.size + 11).apply {
        setWord(10, 1)
        setWord(request.size + 1, 41)
        setWord(request.size + 3, 1232)
        setWord(request.size + 7, 0x8000)
    }
    val ednsResponse = checkNotNull(dns.answer(withEdns))
    check(ednsResponse.size == response6.size && ednsResponse.word(10) == 0)
    check(ednsResponse.word(request.size + 6) == 0 && ednsResponse.word(request.size + 8) == 20)
    println("Android A/AAAA mappings, IPv6 toggle, stale-slot isolation and EDNS-independent TTL passed.")
    check(dns.name(address(198, 18, 0, 2)) == null)
    request[12] = 0xc0.toByte()
    check(dns.answer(request) == null)

    val profile = AndroidRoutingProfile.parse(
        """
        proxies:
          - name: Local HTTP
            type: http
            tls: true
            server: proxy.example
            port: 443
        rules:
          - 'AND,((PROCESS-NAME,com.example.selected),(DOMAIN-SUFFIX,example.test)),Local HTTP'
          - MATCH,REJECT
        """.trimIndent().toByteArray(),
    )
    val destination = AndroidDestination(assigned, "sub.example.test", 443, "com.example.selected")
    check(profile.ipv6)
    val spaced = AndroidRoutingProfile.parse("ipv6: false  \r\nrules:\r\n  - MATCH ,DIRECT\r\n".toByteArray())
    check(!spaced.ipv6 && spaced.defaultOutlet == "DIRECT" && spaced.route(destination) == spaced.defaultOutlet)
    check(!AndroidRoutingProfile.parse(spaced.prepend("", "example.test", "REJECT")).ipv6)
    check(profile.proxies.getValue("Local HTTP").kind == AndroidProxyKind.HTTPS)
    check(profile.route(destination) == "Local HTTP")
    check(profile.route(destination.copy(owner = "com.example.other")) == "REJECT")
    check(profile.route(destination.copy(domain = "evil-example.test")) == "REJECT")
    val updated = profile.prepend("com.example.selected", "example.test", "DIRECT")
    check(AndroidRoutingProfile.parse(updated).route(destination) == "DIRECT")
    check(runCatching {
        AndroidRoutingProfile.parse(String(updated).replace("type: http", "type: openconnect").toByteArray())
    }.exceptionOrNull() is IllegalArgumentException)
    check(runCatching {
        AndroidRoutingProfile.parse(String(updated).replace("MATCH,REJECT", "IP-CIDR,10.0.0.0/8,REJECT").toByteArray())
    }.exceptionOrNull()?.message?.contains("no-resolve") == true)
    check(runCatching {
        AndroidRoutingProfile.parse(String(updated).replace("tls: true", "tls: true\n    skip-cert-verify: true").toByteArray())
    }.exceptionOrNull() is IllegalArgumentException)
    val replaced = AndroidRoutingProfile.parse(updated).prepend("com.example.selected", "example.test", "REJECT")
    check(AndroidRoutingProfile.parse(replaced).route(destination) == "REJECT")
    check(String(replaced).lineSequence().count { it.contains("AND,((PROCESS-NAME,com.example.selected),(DOMAIN-SUFFIX,example.test))") } == 1)
    check(AndroidRoutingProfile.parse(replaced).prepend("com.example.selected", "example.test", "REJECT").contentEquals(replaced))
    val events = AndroidConnectionEvents()
    repeat(120) { index -> events.record(destination.copy(domain = "target-$index.example.test"), "DIRECT", "selected") }
    check(events.snapshot().size == 100 && events.snapshot().first().host == "target-119.example.test")
    events.record(destination.copy(domain = "target-119.example.test"), "REJECT", "rejected")
    check(events.snapshot().size == 100 && events.snapshot().first().outcome == "rejected")
    check(events.snapshot().count { it.host == "target-119.example.test" } == 1)
    check(events.snapshot().first().app == destination.owner && events.snapshot().first().domain == "target-119.example.test")
    println("Android IPv4/IPv6 packet, DNS, quick rule replacement and bounded connection event checks passed.")
}

private fun address(vararg bytes: Int): InetAddress =
    InetAddress.getByAddress(bytes.map { it.toByte() }.toByteArray())
