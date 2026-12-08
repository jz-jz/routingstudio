package com.routingstudio.routing_studio

import android.app.Application
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.InetAddresses
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.Message
import android.os.Messenger
import android.os.Process
import android.os.RemoteException
import android.os.ResultReceiver
import android.os.SystemClock
import android.provider.Settings
import java.io.IOException
import java.util.concurrent.Executors

class RoutingVpnService : VpnService() {
    private val main = Handler(Looper.getMainLooper())
    private val worker = Executors.newSingleThreadExecutor()
    private val networkWorker = Executors.newSingleThreadExecutor()
    private val networkCommandActive = java.util.concurrent.atomic.AtomicBoolean()
    private val shutdownDeadline = Runnable { finish(VpnStatus.CLEANUP_TIMEOUT) }
    private val lifecycle = VpnServiceLifecycle()
    private var statusReceiver: ResultReceiver? = null
    private var statusObserver: Messenger? = null
    private var currentStatus = VpnStatus.STOPPED
    private val connections = AndroidConnectionEvents()
    @Volatile private var controls: AndroidNativeVpnEngine.Controls? = null
    private val statusBinder = Messenger(Handler(Looper.getMainLooper()) { incoming ->
        if (incoming.sendingUid != Process.myUid()) {
            false
        } else when (incoming.what) {
            observeMessage -> {
                statusObserver = incoming.replyTo
                notifyObserver(currentStatus)
                true
            }
            connectionsMessage -> {
                sendConnections(incoming.replyTo)
                true
            }
            commandMessage -> {
                handleCommand(incoming.data, incoming.replyTo)
                true
            }
            else -> false
        }
    })
    private var tunnel: AndroidTunnel? = null

    override fun onBind(intent: Intent): IBinder? =
        if (intent.action == actionObserve) statusBinder.binder else super.onBind(intent)

    override fun onUnbind(intent: Intent): Boolean {
        if (intent.action == actionObserve) statusObserver = null
        return super.onUnbind(intent)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (Application.getProcessName() != "$packageName:vpn") {
            stopSelf(startId)
            return START_NOT_STICKY
        }
        when (intent?.action) {
            actionStart -> start(intent)
            actionStop -> requestStop(VpnStatus.STOPPED)
            else -> if (lifecycle.canStart) requestStop(VpnStatus.STOPPED)
        }
        return START_NOT_STICKY
    }

    private fun start(intent: Intent) {
        val receiver = readReceiver(intent)
        if (!lifecycle.canStart) {
            publish(receiver, VpnStatus.BUSY)
            return
        }
        statusReceiver = receiver
        val apps = intent.getStringArrayListExtra(extraPackages)?.distinct().orEmpty()
        if (apps.size !in 1..100 || apps.any { it.isBlank() }) {
            requestStop(VpnStatus.INVALID_SCOPE)
            return
        }
        if (prepare(this) != null) {
            requestStop(VpnStatus.PERMISSION_REQUIRED)
            return
        }
        try {
            showForeground("正在建立 VPN")
        } catch (_: RuntimeException) {
            requestStop(VpnStatus.FOREGROUND_DENIED)
            return
        }
        lifecycle.begin()
        updateStatus(VpnStatus.STARTING)
        worker.execute {
            val failure = try {
                val profile = VpnProfileStore(this).load()
                val session = AndroidTunnel(this)
                tunnel = session
                session.start(
                    packageNames = apps,
                    ipv4 = AndroidTunAddress(InetAddresses.parseNumericAddress("198.19.255.249"), 30),
                    ipv6 = AndroidTunAddress(InetAddresses.parseNumericAddress("fd59:fa73:46fa::1"), 126),
                    dns = InetAddresses.parseNumericAddress("198.19.254.53"),
                    mtu = 1500,
                    engine = AndroidNativeVpnEngine(
                        profile, ::reserveDnsSlot, connections::record,
                        onFailure = { main.post { requestStop(VpnStatus.STARTUP_FAILED) } },
                        onSession = { controls = it },
                        onBytes = connections::count,
                    ),
                )
                null
            } catch (_: Exception) {
                VpnStatus.STARTUP_FAILED
            }
            main.post {
                if (lifecycle.isStarting) {
                    if (failure != null) {
                        requestStop(failure)
                    } else {
                        lifecycle.connected()
                        getSystemService(NotificationManager::class.java)?.notify(notificationId, notification("VPN 已连接"))
                        updateStatus(VpnStatus.CONNECTED)
                    }
                }
            }
        }
    }

    override fun onRevoke() {
        main.post { requestStop(VpnStatus.PERMISSION_REVOKED) }
    }

    private fun reserveDnsSlot(): Int {
        val state = getSharedPreferences("routing-vpn-dns-slot", MODE_PRIVATE)
        val boot = Settings.Global.getInt(contentResolver, Settings.Global.BOOT_COUNT, -1)
        val sameBoot = state.getInt("boot", Int.MIN_VALUE) == boot
        val previous = if (sameBoot) state.getInt("active", -1) else -1
        val next = (previous + 1) % AndroidTunDns.slotCount
        val now = SystemClock.elapsedRealtime()
        // 缓存中的旧合成 IP 不能在快速重连后指向另一域名；只保存地址槽编号与冷却时间。
        if (sameBoot) check(now >= state.getLong("reuse-$next", 0)) { "域名地址槽仍处于冷却期。" }
        val change = state.edit()
        if (!sameBoot) change.clear()
        if (previous >= 0) change.putLong("reuse-$previous", now + 120_000)
        check(change.putInt("boot", boot).putInt("active", next).commit()) { "无法保留域名地址槽。" }
        return next
    }

    override fun onDestroy() {
        if (Application.getProcessName() == "$packageName:vpn") requestStop(VpnStatus.STOPPED)
        super.onDestroy()
    }

    private fun requestStop(reason: VpnStatus) {
        when (lifecycle.requestStop(reason)) {
            VpnServiceLifecycle.StopAction.IGNORE -> return
            VpnServiceLifecycle.StopAction.FINISH -> {
                finish(reason)
                return
            }
            VpnServiceLifecycle.StopAction.CLEANUP -> Unit
        }
        updateStatus(VpnStatus.STOPPING)
        main.postDelayed(shutdownDeadline, 5_000)
        worker.execute {
            val closed = try {
                controls = null
                tunnel?.close()
                true
            } catch (_: Exception) {
                false
            }
            main.post { finish(lifecycle.cleanupResult(closed)) }
        }
    }

    private fun finish(state: VpnStatus) {
        if (!lifecycle.finish()) return
        main.removeCallbacks(shutdownDeadline)
        worker.shutdown()
        networkWorker.shutdownNow()
        updateStatus(state)
        statusReceiver = null
        statusObserver = null
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
        if (Application.getProcessName() == "$packageName:vpn") {
            Process.killProcess(Process.myPid())
        }
    }

    private fun showForeground(text: String) {
        val manager = requireNotNull(getSystemService(NotificationManager::class.java))
        manager.createNotificationChannel(NotificationChannel(channelId, "RoutingStudio VPN", NotificationManager.IMPORTANCE_LOW))
        val status = notification(text)
        if (Build.VERSION.SDK_INT >= 34) {
            startForeground(notificationId, status, ServiceInfo.FOREGROUND_SERVICE_TYPE_SYSTEM_EXEMPTED)
        } else {
            startForeground(notificationId, status)
        }
    }

    private fun notification(text: String): Notification {
        val stop = PendingIntent.getService(
            this,
            notificationId,
            stopIntent(this),
            PendingIntent.FLAG_IMMUTABLE,
        )
        return Notification.Builder(this, channelId)
            .setSmallIcon(android.R.drawable.ic_lock_lock)
            .setContentTitle("RoutingStudio")
            .setContentText(text)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .addAction(Notification.Action.Builder(null, "断开", stop).build())
            .build()
    }

    @Suppress("DEPRECATION")
    private fun readReceiver(intent: Intent): ResultReceiver? = if (Build.VERSION.SDK_INT >= 33) {
        intent.getParcelableExtra(extraStatus, ResultReceiver::class.java)
    } else {
        intent.getParcelableExtra(extraStatus)
    }

    private fun publish(receiver: ResultReceiver?, state: VpnStatus) {
        receiver?.send(0, Bundle().apply { putString(stateKey, state.wire) })
    }

    private fun updateStatus(state: VpnStatus) {
        currentStatus = state
        publish(statusReceiver, state)
        notifyObserver(state)
    }

    private fun handleCommand(data: Bundle, recipient: Messenger?) {
        val command = data.getString("command")
        val secret = data.getCharArray("secret")
        fun reply(values: Bundle) {
            try {
                values.putInt("requestId", data.getInt("requestId"))
                recipient?.send(Message.obtain(null, commandMessage).apply { this.data = values })
            } catch (_: RemoteException) {
                // 界面退出后连接仍由前台 VPN 服务管理。
            }
        }
        val active = controls
        if (currentStatus != VpnStatus.CONNECTED || active == null) {
            secret?.fill('\u0000')
            reply(Bundle().apply { putString("error", "请先启动 Android 分流。") })
            return
        }
        val slow = command == "probeIp" || command == "uniInspect"
        if (slow && !networkCommandActive.compareAndSet(false, true)) {
            secret?.fill('\u0000')
            reply(Bundle().apply { putString("error", "另一项网络检测仍在进行，可继续提交验证码或关闭 UniVPN。") })
            return
        }
        // 检测可能等待 UniVPN 认证，不能占用验证码、断开与停止所需的控制线程。
        (if (slow) networkWorker else worker).execute {
            val response = Bundle()
            var transferred = false
            try {
                when (command) {
                    "uniStatus" -> Unit
                    "traffic" -> {
                        val (uploaded, downloaded) = connections.traffic()
                        response.putLong("uploaded", uploaded)
                        response.putLong("downloaded", downloaded)
                        response.putStringArrayList("local", ArrayList(active.localAddresses))
                    }
                    "probeIp" -> {
                        val (outlet, ip) = active.probeIp(data.getString("app"))
                        response.putString("outlet", outlet)
                        response.putString("ip", ip)
                        response.putStringArrayList("local", ArrayList(active.localAddresses))
                    }
                    "reloadProfile" -> active.reload(VpnProfileStore(this).load())
                    "uniDisconnect" -> active.uniVpn.disconnect()
                    "uniOtp" -> active.uniVpn.otp(requireNotNull(secret))
                    "uniStart", "uniInspect" -> {
                        val site = UniVpnSite.create(data.getString("host").orEmpty(), data.getInt("port"), data.getString("username"))
                            ?: throw UniVpnFailure("site_invalid", "无效的 UniVPN 站点。")
                        val tls = data.getString("tlsName").orEmpty().ifEmpty { site.host }
                        if (UniVpnSite.create(tls, site.port, null) == null)
                            throw UniVpnFailure("site_invalid", "TLS 服务名无效。")
                        if (command == "uniInspect") {
                            val certificate = active.uniVpn.inspect(site, tls)
                            response.putString("sha256", certificate.sha256)
                            response.putBoolean("systemTrusted", certificate.systemTrusted)
                        } else {
                            val pin = data.getString("pin")?.let {
                                AndroidUniVpnHandshake.normalizePin(it)
                                    ?: throw UniVpnFailure("certificate_invalid", "无效的 UniVPN 证书指纹。")
                            }
                            val domain = data.getString("domain").orEmpty().ifEmpty { site.host }
                            if (domain.toByteArray().size > 256 || domain.any(Char::isISOControl))
                                throw UniVpnFailure("site_invalid", "认证域须为有效的文字且不超过 256 个 UTF-8 字节。")
                            val dnsText = data.getString("tunnelDns").orEmpty()
                            val dns = if (dnsText.isEmpty()) emptyList() else dnsText.split(',').map { entry ->
                                val address = InetAddresses.parseNumericAddress(entry.trim())
                                if (address !is java.net.Inet4Address || address.isAnyLocalAddress ||
                                    address.isMulticastAddress || address.isLoopbackAddress)
                                    throw UniVpnFailure("site_invalid", "隧道 DNS 须为管理员提供的 IPv4 单播地址。")
                                address
                            }.distinct()
                            if (dns.size > 3) throw UniVpnFailure("site_invalid", "隧道 DNS 最多填写三个。")
                            active.uniVpn.set(site, pin, requireNotNull(secret), data.getBoolean("onDemand"), domain, tls, dns)
                            transferred = true
                        }
                    }
                    else -> throw IllegalArgumentException("Unknown VPN command.")
                }
                if (command == "uniOtp") transferred = true
                val (vpnState, issue) = active.uniVpn.status()
                response.putString("state", vpnState)
                response.putString("issue", issue)
            } catch (error: UniVpnFailure) {
                response.putString("error", error.message)
            } catch (_: IOException) {
                response.putString("error", when (command) {
                    "reloadProfile" -> "无法读取或应用分流配置。"
                    "probeIp" -> "无法通过选定出口完成 HTTPS 检测。"
                    else -> "无法与 UniVPN 网关通信。"
                })
            } catch (_: IllegalArgumentException) {
                response.putString("error", "分流配置或操作参数无效。")
            } finally {
                if (!transferred) secret?.fill('\u0000')
                if (slow) networkCommandActive.set(false)
            }
            reply(response)
        }
    }

    private fun sendConnections(recipient: Messenger?) {
        if (recipient == null) return
        val snapshot = ArrayList(connections.snapshot().map { record ->
            Bundle().apply {
                putLong("sequence", record.sequence)
                putLong("time", record.time)
                putString("app", record.app)
                putString("domain", record.domain)
                putString("host", record.host)
                putInt("port", record.port)
                putString("outlet", record.outlet)
                putString("transport", record.transport)
                putString("outcome", record.outcome)
            }
        })
        try {
            recipient.send(Message.obtain(null, connectionsMessage).apply {
                data = Bundle().apply { putParcelableArrayList("connections", snapshot) }
            })
        } catch (_: RemoteException) {
            // 界面已离开时保留有限内存记录，等待下次主动读取。
        }
    }

    private fun notifyObserver(state: VpnStatus) {
        val recipient = statusObserver ?: return
        try {
            recipient.send(Message.obtain(null, observeMessage).apply {
                data = Bundle().apply { putString(stateKey, state.wire) }
            })
        } catch (_: RemoteException) {
            statusObserver = null
        }
    }

    internal companion object {
        private const val actionStart = "com.routingstudio.routing_studio.vpn.START"
        private const val actionStop = "com.routingstudio.routing_studio.vpn.STOP"
        private const val actionObserve = "com.routingstudio.routing_studio.vpn.OBSERVE"
        private const val extraPackages = "packages"
        private const val extraStatus = "status"
        private const val channelId = "routing_vpn"
        private const val notificationId = 1701
        const val stateKey = "state"
        const val observeMessage = 1
        const val connectionsMessage = 2
        const val commandMessage = 3

        fun startIntent(context: Context, apps: List<String>, receiver: ResultReceiver): Intent =
            Intent(context, RoutingVpnService::class.java)
                .setAction(actionStart)
                .putStringArrayListExtra(extraPackages, ArrayList(apps))
                .putExtra(extraStatus, receiver)

        fun stopIntent(context: Context): Intent =
            Intent(context, RoutingVpnService::class.java).setAction(actionStop)

        fun observeIntent(context: Context): Intent =
            Intent(context, RoutingVpnService::class.java).setAction(actionObserve)
    }
}
