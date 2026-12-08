package com.routingstudio.routing_studio

import java.net.InetAddress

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
    check(dns.answer(request)?.word(6) == 0)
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
