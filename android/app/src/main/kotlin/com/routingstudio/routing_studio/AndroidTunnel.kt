package com.routingstudio.routing_studio

import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.VpnService
import android.os.ParcelFileDescriptor
import android.os.Process
import android.system.OsConstants
import java.io.Closeable
import java.io.FileDescriptor
import java.io.IOException
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket

internal data class AndroidTunAddress(val address: InetAddress, val prefixLength: Int)

internal data class AndroidTunEndpoint(
    val descriptor: FileDescriptor,
    val ipv4: AndroidTunAddress,
    val ipv6: AndroidTunAddress,
    val dns: InetAddress,
    val mtu: Int,
    val prepareSocket: (Socket) -> Unit,
    val prepareDatagram: (java.net.DatagramSocket) -> Unit,
    val resolve: (String) -> Array<InetAddress>,
    val connectionOwner: (Int, InetSocketAddress, InetSocketAddress) -> String?,
    val localAddresses: List<String>,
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
        val network = checkNotNull(connectivity.activeNetwork) { "没有可用的底层网络。" }
        val capabilities = checkNotNull(connectivity.getNetworkCapabilities(network))
        check(!capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) { "不能使用另一个 VPN 作为出口。" }
        val link = checkNotNull(connectivity.getLinkProperties(network)) { "无法读取底层网络配置。" }
        check(link.privateDnsServerName == null) { "Android 严格私人 DNS 与内建域名分流不兼容。" }
        session.start(
            openDevice = { establish(apps, ipv4, ipv6, dns, mtu, network) },
            startEngine = { device ->
                engine.start(
                    AndroidTunEndpoint(
                        descriptor = device.fileDescriptor,
                        ipv4 = ipv4,
                        ipv6 = ipv6,
                        dns = dns,
                        mtu = mtu,
                        prepareSocket = { socket ->
                            socket.bind(InetSocketAddress(0))
                            network.bindSocket(socket)
                            // 绑定底层网络会改写 fwmark；protect 放在最后，且必须先于 connect。
                            if (!service.protect(socket)) throw IOException("Android 拒绝保护出口套接字。")
                        },
                        prepareDatagram = { socket ->
                            socket.bind(InetSocketAddress(0))
                            network.bindSocket(socket)
                            if (!service.protect(socket)) throw IOException("Android 拒绝保护 UDP 出口套接字。")
                        },
                        resolve = network::getAllByName,
                        localAddresses = link.linkAddresses.mapNotNull { it.address.hostAddress },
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
        network: Network,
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
            .setUnderlyingNetworks(arrayOf(network))

        apps.packageNames.forEach(builder::addAllowedApplication)
        // TCP listener 的回包也要回到 TUN；仅对真实出口套接字调用 protect。
        builder.addAllowedApplication(service.packageName)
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
