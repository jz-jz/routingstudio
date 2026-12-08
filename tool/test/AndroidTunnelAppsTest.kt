package com.routingstudio.routing_studio

fun main() {
    testTunnelScope()
    testTunnelSession()
    testVpnServiceLifecycle()
    testUniVpnSite()
    checkAndroidUniVpnProtocol()
    checkAndroidUniVpnTlsLoopback()
    checkAndroidTunPacketsAndDns()
    checkAndroidDirectUdp()
    checkAndroidProxyRejection()
    checkAndroidIpv6Egress()
    checkAndroidAppUpdatePolicy()
}

private fun testTunnelScope() {
    val mail = "org.example.mail"
    val browser = "org.example.browser"
    val service = "org.example.service"
    val shared = "org.example.shared"
    val installed = mutableMapOf(
        mail to TunnelApp(mail, 10001, false, 1000),
        browser to TunnelApp(browser, 10002, false, 1000),
        service to TunnelApp(service, 10003, false, 1000),
        shared to TunnelApp(shared, 10004, true, 1000),
    )
    fun scope(vararg names: String) = TunnelApps(names.toList(), 10003, installed::get)
    fun rejects(vararg names: String) {
        check(runCatching { scope(*names) }.exceptionOrNull() is IllegalArgumentException)
    }

    rejects()
    rejects(mail, "org.example.uninstalled")
    rejects(mail, service)
    rejects(mail, shared)
    val apps = scope(mail, browser, mail)
    check(apps.packageNames == setOf(mail, browser))
    check(apps.owner(10001, listOf(mail)) == mail)
    check(apps.owner(10002, listOf(browser)) == browser)
    check(apps.owner(10003, listOf(service)) == null)
    check(apps.owner(-1, listOf(mail)) == null)
    check(apps.owner(10001, emptyList()) == null)
    check(apps.owner(10001, listOf(mail, shared)) == null)
    installed[mail] = TunnelApp(mail, 10005, false, 2000)
    check(apps.owner(10001, listOf(mail)) == null)
    check(apps.owner(10005, listOf(mail)) == null)
    installed[mail] = TunnelApp(mail, 10001, true, 1000)
    check(apps.owner(10001, listOf(mail)) == null)
    installed[mail] = TunnelApp(mail, 10001, false, 2000)
    check(apps.owner(10001, listOf(mail)) == null)
    installed.remove(mail)
    check(apps.owner(10001, listOf(mail)) == null)
    println("Android tunnel app scope: 16 checks passed.")
}
