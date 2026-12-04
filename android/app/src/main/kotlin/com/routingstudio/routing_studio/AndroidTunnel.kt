package com.routingstudio.routing_studio

import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.VpnService
import android.os.ParcelFileDescriptor
import android.os.Process
import android.system.OsConstants
import java.io.Closeable
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.net.InetSocketAddress

internal data class AndroidTunAddress(val address: InetAddress, val prefixLength: Int) {
    val cidr: String
        get() = "${address.hostAddress}/$prefixLength"
}

internal data class AndroidTunEndpoint(
    val borrowedFd: Int,
    val ipv4: AndroidTunAddress,
    val ipv6: AndroidTunAddress,
    val dns: InetAddress,
    val mtu: Int,
    val protectSocket: (Int) -> Unit,
    val connectionOwner: (Int, InetSocketAddress, InetSocketAddress) -> String?,
)

internal fun interface AndroidVpnEngine {
    fun start(endpoint: AndroidTunEndpoint): Closeable
}

internal class AndroidTunnel(private val service: VpnService) : Closeable {
    private val packageManager = service.packageManager
    private val connectivity = requireNotNull(service.getSystemService(ConnectivityManager::class.java))
    private val session = TunnelSession<ParcelFileDescriptor> { VpnService.prepare(service) == null }

    fun start(
        packageNames: Collection<String>,
        ipv4: AndroidTunAddress,
        ipv6: AndroidTunAddress,
        dns: InetAddress,
        mtu: Int,
        engine: AndroidVpnEngine,
    ) {
        val apps = TunnelApps(packageNames, Process.myUid(), ::installedApp)
        session.start(
            openDevice = { establish(apps, ipv4, ipv6, dns, mtu) },
            startEngine = { device ->
                engine.start(
                    AndroidTunEndpoint(
                        borrowedFd = device.fd,
                        ipv4 = ipv4,
                        ipv6 = ipv6,
                        dns = dns,
                        mtu = mtu,
                        protectSocket = { fd ->
                            check(service.protect(fd)) { "Android 拒绝将核心套接字排除出 VPN。" }
                        },
                        connectionOwner = { protocol, source, target ->
                            connectionOwner(apps, protocol, source, target)
                        },
                    ),
                )
            },
        )
    }

    override fun close() = session.close()

    private fun establish(
        apps: TunnelApps,
        ipv4: AndroidTunAddress,
        ipv6: AndroidTunAddress,
        dns: InetAddress,
        mtu: Int,
    ): ParcelFileDescriptor {
        require(ipv4.address is Inet4Address && ipv6.address is Inet6Address)
        require(mtu >= 1280) { "IPv6 VPN 的 MTU 不得低于 1280。" }

        val builder = service.Builder()
            .setSession("RoutingStudio")
            .setMtu(mtu)
            .addAddress(ipv4.address, ipv4.prefixLength)
            .addAddress(ipv6.address, ipv6.prefixLength)
            .addRoute("0.0.0.0", 0)
            .addRoute("::", 0)
            .addDnsServer(dns)

        apps.packageNames.forEach(builder::addAllowedApplication)
        return checkNotNull(builder.establish()) { "Android 未建立 VPN，授权可能已撤回。" }
    }

    private fun connectionOwner(
        apps: TunnelApps,
        protocol: Int,
        source: InetSocketAddress,
        target: InetSocketAddress,
    ): String? {
        if (protocol != OsConstants.IPPROTO_TCP && protocol != OsConstants.IPPROTO_UDP) return null
        val uid = try {
            connectivity.getConnectionOwnerUid(protocol, source, target)
        } catch (_: SecurityException) {
            return null
        }
        if (uid == Process.INVALID_UID) return null
        return apps.owner(uid, packageManager.getPackagesForUid(uid)?.toList().orEmpty())
    }

    @Suppress("DEPRECATION")
    private fun installedApp(name: String): TunnelApp? {
        val info = try {
            packageManager.getPackageInfo(name, 0)
        } catch (_: PackageManager.NameNotFoundException) {
            return null
        }
        val application = checkNotNull(info.applicationInfo)
        return TunnelApp(name, application.uid, info.sharedUserId != null, info.firstInstallTime)
    }
}
