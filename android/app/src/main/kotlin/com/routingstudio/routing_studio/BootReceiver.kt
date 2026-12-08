package com.routingstudio.routing_studio

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.VpnService
import android.os.Handler
import android.os.Looper
import android.os.ResultReceiver
import java.io.IOException

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED) return
        val preferences = context.getSharedPreferences("vpn_scope", Context.MODE_PRIVATE)
        if (!preferences.getBoolean("startOnBoot", false)) return
        val apps = preferences.getStringSet("applications", emptySet()).orEmpty()
        try {
            if (apps.isEmpty() || apps.size > 100 || !VpnProfileStore(context).exists() ||
                VpnService.prepare(context) != null || hasVpn(context)) return
            // 只恢复用户明确开启的既有配置；不申请新授权、不替换其他 VPN。
            context.startForegroundService(RoutingVpnService.startIntent(context, apps.toList(), ResultReceiver(Handler(Looper.getMainLooper()))))
        } catch (_: IOException) {
            // 无法读取保存的配置时不恢复；工作台会显示读取失败并保留原文件。
        } catch (_: IllegalStateException) {
            // 设备后台策略不允许时等待用户手动连接，不循环重试。
        } catch (_: SecurityException) {
            // 系统已撤销启动资格；下次打开工作台时显示当前授权状态。
        }
    }

    companion object {
        @Suppress("DEPRECATION")
        internal fun hasVpn(context: Context): Boolean {
            val network = context.getSystemService(ConnectivityManager::class.java) ?: return false
            return network.allNetworks.any { network.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true }
        }
    }
}
