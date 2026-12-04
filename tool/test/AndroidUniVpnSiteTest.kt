package com.routingstudio.routing_studio

import java.nio.charset.CharacterCodingException

internal fun testUniVpnSite() {
    val gateway = "[GLOBAL]\r\nGatewayAddress=VPN.Example.COM\r\nGatewayPort=443\r\n"
    val exported = gateway + "UserName=EXAMPLE\\tester\r\nProfileUser=local-user\r\n" +
        "Password=fixture-secret\r\nProfileInfo=fixture-private-value\r\nToken=fixture-token\r\n"
    fun read(text: String) = UniVpnSite.read(text.byteInputStream())

    val site = UniVpnSite("vpn.example.com", 443, "EXAMPLE\\tester")
    check(read(exported) == site)
    check(read(exported)?.fields() == mapOf("host" to site.host, "port" to 443, "username" to site.username))
    check(UniVpnSite.read(exported.toByteArray(Charsets.UTF_16).inputStream()) == site)
    check(read("\uFEFF$exported") == site)
    val utf16LE = byteArrayOf(0xff.toByte(), 0xfe.toByte()) + exported.toByteArray(Charsets.UTF_16LE)
    check(UniVpnSite.read(utf16LE.inputStream()) == site)

    val withoutUsername = site.copy(username = null)
    check(read(gateway + "ProfileUser=local-user") == site.copy(username = "local-user"))
    check(read(gateway + "ProfileUser=first\nPROFILEUSER=second") == withoutUsername)
    check(read(gateway + "ProfileUser=valid\nUserName=") == withoutUsername)
    check(read(gateway + "[OTHER]\nUserName=not-the-site-user") == withoutUsername)
    check(read(exported + "username=other") == withoutUsername)
    check(read(gateway + "UserName=un\u202Etrusted") == withoutUsername)
    check(read(gateway + "UserName=${"z".repeat(129)}") == withoutUsername)
    check(UniVpnSite.create(site.host, site.port, "  账号@example.com  ")?.username == "账号@example.com")
    check(UniVpnSite.create(site.host, site.port, "  ") == withoutUsername)
    check(UniVpnSite.create(site.host, site.port, "broken\u0000username") == null)

    check(read(gateway + "GatewayPort=9443") == null)
    check(read(gateway.replace("443", "65536")) == null)
    for (invalid in listOf("https://vpn.example.com", "user:pass@vpn.example.com", "256.1.1.1", "fe80::1%wlan0", ":")) {
        check(read(gateway.replace("VPN.Example.COM", invalid)) == null)
    }
    for (valid in listOf("192.0.2.12", "2001:db8::12")) {
        check(read(gateway.replace("VPN.Example.COM", valid))?.host == valid)
    }
    check(read(gateway + "x".repeat(64 * 1024)) == null)
    check(runCatching {
        UniVpnSite.read((gateway.toByteArray() + 0xff.toByte()).inputStream())
    }.exceptionOrNull() is CharacterCodingException)
}
