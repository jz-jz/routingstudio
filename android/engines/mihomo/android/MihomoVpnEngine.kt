package com.routingstudio.routing_studio

import com.routingstudio.engine.mihomo.AndroidCallbacks
import com.routingstudio.engine.mihomo.Mihomo
import java.io.Closeable
import java.io.File
import java.net.InetAddress
import java.net.InetSocketAddress
import org.json.JSONArray

internal class MihomoVpnEngine(
    private val profile: ByteArray,
    private val workspace: File,
) : AndroidVpnEngine {
    override fun start(endpoint: AndroidTunEndpoint): Closeable {
        val session = Mihomo.start(
            profile,
            endpoint.borrowedFd.toLong(),
            endpoint.ipv4.cidr,
            endpoint.ipv6.cidr,
            endpoint.dns.hostAddress,
            workspace.absolutePath,
            endpoint.mtu.toLong(),
            object : AndroidCallbacks {
                override fun protect(fd: Long): Boolean = try {
                    endpoint.protectSocket(fd.toInt())
                    true
                } catch (_: IllegalStateException) {
                    false
                }

                override fun owner(
                    protocol: Long,
                    source: ByteArray,
                    sourcePort: Long,
                    target: ByteArray,
                    targetPort: Long,
                ): String = endpoint.connectionOwner(
                    protocol.toInt(),
                    InetSocketAddress(InetAddress.getByAddress(source), sourcePort.toInt()),
                    InetSocketAddress(InetAddress.getByAddress(target), targetPort.toInt()),
                ).orEmpty()
            },
        )
        return Closeable { session.close() }
    }

    companion object {
        fun acceptsProfile(profile: ByteArray): Boolean = Mihomo.validateProfile(profile)

        fun quickRuleOutlets(profile: ByteArray): List<String> {
            val json = JSONArray(ruleCall { Mihomo.quickRuleOutlets(profile) })
            return List(json.length()) { index -> json.getString(index) }
        }

        fun prependQuickRule(profile: ByteArray, app: String, domain: String, outlet: String): ByteArray =
            ruleCall { Mihomo.prependQuickRule(profile, app, domain, outlet) }

        private fun <Value> ruleCall(call: () -> Value): Value = try {
            call()
        } catch (failure: Exception) {
            throw QuickRuleRejected(failure)
        }
    }
}

internal class QuickRuleRejected(cause: Exception) : Exception(cause)
