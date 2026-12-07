package com.routingstudio.routing_studio

import android.app.Activity
import android.app.ActivityManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.VpnService
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.Message
import android.os.Messenger
import android.os.RemoteException
import android.os.ResultReceiver
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import java.io.FileNotFoundException
import java.io.IOException
import java.text.Collator
import java.util.concurrent.Executors

class MainActivity : FlutterActivity() {
    private val main = Handler(Looper.getMainLooper())
    private val fileExecutor = Executors.newSingleThreadExecutor()
    private var channel: MethodChannel? = null
    private val profile by lazy { VpnProfileStore(applicationContext) }
    private val preferences by lazy { getSharedPreferences("vpn_scope", Context.MODE_PRIVATE) }
    private val uniVpnPreferences by lazy { getSharedPreferences("univpn_site", Context.MODE_PRIVATE) }
    private var maintenanceChannel: MethodChannel? = null
    private var appUpdates: AppUpdates? = null
    private var resumed = false
    private var automaticInstallVersion: String? = null
    private var maintenanceNotice: String? = null
    private var state = VpnStatus.STOPPED.wire
    private var visible = false
    private var observation: StatusConnection? = null
    private var startup: StartupReply? = null
    private var pendingImport: MethodChannel.Result? = null
    private var clashPreview: VpnProfileStore.ImportPreview? = null
    private var pendingRule: MethodChannel.Result? = null
    private var pendingConsent: ConnectRequest? = null
    private var connectionRecords: List<Map<String, Any?>> = emptyList()

    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        channel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, channelName).also {
            it.setMethodCallHandler(::handleCall)
        }
        appUpdates = AppUpdates(applicationContext, {
            maintenanceNotice = null
            notifyMaintenance()
            maybeInstallAutomaticUpdate()
        }, ::canInstallUpdate)
        maintenanceChannel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, maintenanceChannelName).also {
            it.setMethodCallHandler(::handleMaintenance)
        }
    }

    override fun cleanUpFlutterEngine(flutterEngine: FlutterEngine) {
        maintenanceChannel?.setMethodCallHandler(null)
        maintenanceChannel = null
        appUpdates?.close()
        appUpdates = null
        channel?.setMethodCallHandler(null)
        channel = null
        super.cleanUpFlutterEngine(flutterEngine)
    }

    override fun onStart() {
        super.onStart()
        visible = true
        synchronizeState()
        appUpdates?.let { updates ->
            if (updates.state()["automatic"] == true && updates.state()["busy"] != true && updates.state()["ready"] != true)
                updates.check()
        }
    }

    override fun onResume() {
        super.onResume()
        resumed = true
        notifyMaintenance()
        maybeInstallAutomaticUpdate()
    }

    override fun onPause() {
        resumed = false
        super.onPause()
    }

    override fun onStop() {
        visible = false
        detach()
        super.onStop()
    }

    override fun onDestroy() {
        pendingImport?.error("interrupted", null, null)
        pendingRule?.error("interrupted", null, null)
        pendingConsent?.result?.error("interrupted", null, null)
        pendingImport = null
        clashPreview = null
        pendingRule = null
        pendingConsent = null
        startup = null
        appUpdates?.close()
        fileExecutor.shutdown()
        super.onDestroy()
    }

    private fun handleCall(call: MethodCall, result: MethodChannel.Result) {
        try {
            when (call.method) {
                "snapshot" -> {
                    if (state == statusUnavailable) synchronizeState()
                    result.success(mapOf(
                        "state" to state,
                        "hasProfile" to profile.exists(),
                        "selected" to preferences.getStringSet("applications", emptySet()).orEmpty().toList(),
                    ))
                }
                "connectionRecords" -> {
                    val connection = observation
                    if (connection != null) connection.readConnections(result)
                    else if (isActive() || state == checking || state == statusUnavailable) result.error("status_unavailable", null, null)
                    else result.success(connectionRecords)
                }
                "applications" -> result.success(applications())
                "readBundledNotices" -> readBundledNotices(result)
                "chooseProfile" -> chooseProfile(result)
                "confirmClashImport" -> confirmClashImport(result)
                "discardClashImport" -> {
                    clashPreview = null
                    result.success(null)
                }
                "chooseUniVpnSite" -> chooseProfile(result, uniVpnDocumentRequest)
                "loadUniVpnSite" -> {
                    val host = uniVpnPreferences.getString("host", null)
                    val site = host?.let {
                        UniVpnSite.create(it, uniVpnPreferences.getInt("port", 0), uniVpnPreferences.getString("username", null))
                    }
                    result.success(site?.fields())
                }
                "saveUniVpnSite" -> saveUniVpnSite(call, result)
                "quickRuleOutlets" -> readOrWriteRule(result, profile::quickRuleOutlets)
                "prependQuickRule" -> {
                    val arguments = call.arguments as? Map<*, *>
                    val app = arguments?.get("app") as? String
                    val domain = arguments?.get("domain") as? String
                    val outlet = arguments?.get("outlet") as? String
                    val selected = preferences.getStringSet("applications", emptySet()).orEmpty()
                    if (app == null || domain == null || outlet == null) {
                        result.error("rule_invalid", null, null)
                    } else if (selected.isEmpty() || (app.isNotEmpty() && app !in selected)) {
                        result.error("invalid_app_scope", null, null)
                    } else {
                        readOrWriteRule(result) {
                            profile.prependQuickRule(app, domain, outlet)
                            null
                        }
                    }
                }
                "saveScope" -> {
                    val selected = call.arguments as? List<*>
                    if (!canConfigure() || selected == null || selected.size > 100 ||
                        selected.any { it !is String || it.isBlank() || it == packageName }) {
                        result.error("invalid_app_scope", null, null)
                    } else {
                        preferences.edit().putStringSet("applications", selected.filterIsInstance<String>().toSet()).apply()
                        result.success(null)
                    }
                }
                "connect" -> requestConsent(result)
                "disconnect" -> {
                    if (!isActive() || state == VpnStatus.STOPPING.wire) {
                        result.error("busy", null, null)
                        return
                    }
                    try {
                        startService(RoutingVpnService.stopIntent(this))
                        result.success(null)
                    } catch (_: IllegalStateException) {
                        result.error("foreground_denied", null, null)
                    }
                }
                else -> result.notImplemented()
            }
        } catch (_: IOException) {
            result.error("profile_unavailable", "暂时无法读取已保存配置，请检查应用存储后重试。", null)
        }
    }

    private fun canInstallUpdate(): Boolean =
        resumed && visible && state == VpnStatus.STOPPED.wire && startup == null &&
            pendingConsent == null && pendingImport == null && pendingRule == null

    private fun startupIssue(): String? {
        try {
            if (!profile.exists()) return "请先导入并保存配置。"
        } catch (_: IOException) {
            return "暂时无法读取已保存配置，原配置未更改。请检查应用存储后重试。"
        }
        val apps = preferences.getStringSet("applications", emptySet()).orEmpty()
        if (apps.isEmpty() || apps.size > 100) return "请先选择进入 VPN 的应用。"
        if (VpnService.prepare(this) != null) return "请先手动启动一次 VPN 并完成 Android 系统授权。"
        if (!isActive() && BootReceiver.hasVpn(this)) return "当前有其他 VPN，开机时将跳过恢复。"
        return null
    }

    private fun maintenanceSnapshot(): Map<String, Any?> {
        val update = appUpdates?.state().orEmpty().toMutableMap()
        update["installAllowed"] = canInstallUpdate()
        if (maintenanceNotice != null) update["message"] = maintenanceNotice
        else if (update["ready"] == true && !packageManager.canRequestPackageInstalls())
            update["message"] = "更新已校验。首次安装需点击安装更新，在系统设置中允许此应用安装。"
        return mapOf("update" to update, "startup" to mapOf(
            "enabled" to preferences.getBoolean("startOnBoot", false),
            "error" to if (preferences.getBoolean("startOnBoot", false)) startupIssue() else null,
        ))
    }

    private fun notifyMaintenance() {
        maintenanceChannel?.invokeMethod("maintenanceState", maintenanceSnapshot())
    }

    private fun maybeInstallAutomaticUpdate() {
        val updates = appUpdates ?: return
        val snapshot = updates.state()
        val version = snapshot["latestVersion"] as String? ?: return
        if (snapshot["automatic"] != true || snapshot["ready"] != true || snapshot["busy"] == true ||
            version == automaticInstallVersion || !canInstallUpdate() || !packageManager.canRequestPackageInstalls()) return
        // 每次打开工作台对同一版本只展示一次系统确认，取消后由用户手动重试。
        automaticInstallVersion = version
        maintenanceNotice = updates.install(this, requestPermission = false)
        notifyMaintenance()
    }

    private fun handleMaintenance(call: MethodCall, result: MethodChannel.Result) {
        val updates = appUpdates
        if (updates == null) { result.error("updates_unavailable", "更新组件不可用。", null); return }
        try {
            when (call.method) {
                "snapshot" -> Unit
                "checkUpdate" -> { maintenanceNotice = null; updates.check() }
                "downloadUpdate" -> { maintenanceNotice = null; updates.download() }
                "cancelUpdate" -> updates.cancel()
                "setAutomaticUpdate" -> {
                    updates.setAutomatic(call.argument<Boolean>("enabled") ?: throw IllegalArgumentException())
                    maybeInstallAutomaticUpdate()
                }
                "installUpdate" -> {
                    if (!canInstallUpdate()) {
                        result.error("update_vpn_active", "请保持工作台在前台，并停止 VPN 后安装更新。", null)
                        return
                    }
                    automaticInstallVersion = updates.state()["latestVersion"] as String?
                    maintenanceNotice = updates.install(this)
                }
                "setStartup" -> {
                    val enabled = call.argument<Boolean>("enabled") ?: throw IllegalArgumentException()
                    if (enabled) startupIssue()?.let { result.error("startup_unavailable", it, null); return }
                    if (!preferences.edit().putBoolean("startOnBoot", enabled).commit()) throw IOException("无法保存开机设置。")
                }
                else -> { result.notImplemented(); return }
            }
            result.success(maintenanceSnapshot())
        } catch (_: IOException) {
            result.error("maintenance_storage", "无法读取或保存维护设置，请检查网络和应用存储。", null)
        } catch (_: android.content.ActivityNotFoundException) {
            result.error("installer_unavailable", "此设备没有所需的系统设置或安装界面。", null)
        } catch (_: SecurityException) {
            result.error("maintenance_permission", "系统拒绝此次操作，请检查应用权限。", null)
        } catch (_: IllegalArgumentException) {
            result.error("maintenance_invalid", "维护操作参数不符合要求。", null)
        }
    }

    private fun saveUniVpnSite(call: MethodCall, result: MethodChannel.Result) {
        val host = call.argument<String>("host")
        val port = call.argument<Int>("port")
        val username = call.argument<String>("username")
        val site = if (host != null && port != null) UniVpnSite.create(host, port, username) else null
        if (site == null) {
            result.error("univpn_invalid", null, null)
            return
        }
        fileExecutor.execute {
            val saved = uniVpnPreferences.edit()
                .putString("host", site.host)
                .putInt("port", site.port)
                .putString("username", site.username)
                .commit()
            main.post {
                if (saved) result.success(site.fields()) else result.error("univpn_save_failed", null, null)
            }
        }
    }

    private fun readOrWriteRule(result: MethodChannel.Result, action: () -> Any?) {
        if (pendingRule != null || pendingConsent != null || pendingImport != null ||
            state in listOf(checking, statusUnavailable, VpnStatus.STARTING.wire, VpnStatus.STOPPING.wire)) {
            result.error("busy", null, null)
            return
        }
        if (!profile.exists()) {
            result.error("profile_required", null, null)
            return
        }
        pendingRule = result
        fileExecutor.execute {
            val response = try {
                action() to null
            } catch (_: QuickRuleRejected) {
                null to "rule_invalid"
            } catch (_: IOException) {
                null to "rule_storage_failed"
            } catch (_: IllegalArgumentException) {
                null to "profile_invalid"
            }
            main.post {
                if (pendingRule === result) {
                    pendingRule = null
                    val (value, error) = response
                    if (error == null) result.success(value) else result.error(error, null, null)
                }
            }
        }
    }

    private fun readBundledNotices(result: MethodChannel.Result) {
        fileExecutor.execute {
            try {
                val text = assets.open("routingstudio-licenses/THIRD-PARTY-NOTICES.txt")
                    .bufferedReader(Charsets.UTF_8).use { it.readText() }
                result.success(text)
            } catch (_: FileNotFoundException) {
                result.success(null)
            } catch (_: IOException) {
                result.error("notices_unavailable", null, null)
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun applications(): List<Map<String, String>> {
        val launchers = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        val sorter = Collator.getInstance()
        return packageManager.queryIntentActivities(launchers, 0)
            .mapNotNull { activity ->
                val id = activity.activityInfo.packageName
                if (id == packageName || !activity.activityInfo.applicationInfo.enabled) null
                else mapOf("id" to id, "label" to activity.loadLabel(packageManager).toString())
            }
            .distinctBy { it.getValue("id") }
            .sortedWith { first, second -> sorter.compare(first.getValue("label"), second.getValue("label")) }
    }

    @Suppress("DEPRECATION")
    private fun chooseProfile(result: MethodChannel.Result, request: Int = documentRequest) {
        if (pendingImport != null || (request == documentRequest && (!canConfigure() || pendingConsent != null))) {
            result.error("busy", null, null)
            return
        }
        if (request == documentRequest) clashPreview = null
        pendingImport = result
        try {
            startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                addCategory(Intent.CATEGORY_OPENABLE)
                type = "*/*"
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }, request)
        } catch (_: android.content.ActivityNotFoundException) {
            pendingImport = null
            result.error("picker_unavailable", null, null)
        }
    }

    private fun confirmClashImport(result: MethodChannel.Result) {
        if (!canConfigure() || pendingConsent != null || pendingImport != null) {
            result.error("busy", null, null)
            return
        }
        val preview = clashPreview
        clashPreview = null
        if (preview == null) {
            result.error("profile_preview_missing", null, null)
            return
        }
        pendingImport = result
        fileExecutor.execute {
            val saved = try {
                profile.confirmImport(preview)
                true
            } catch (_: IOException) {
                false
            }
            main.post {
                if (pendingImport === result) {
                    pendingImport = null
                    if (saved) result.success(true) else result.error("profile_storage_failed", null, null)
                }
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun requestConsent(result: MethodChannel.Result) {
        if (!canConfigure() || pendingConsent != null || pendingImport != null) {
            result.error("busy", null, null)
            return
        }
        if (!profile.exists()) {
            result.error("profile_required", null, null)
            return
        }
        val selected = preferences.getStringSet("applications", emptySet()).orEmpty()
        val installed = applications().mapTo(mutableSetOf()) { it.getValue("id") }
        if (selected.isEmpty() || !installed.containsAll(selected)) {
            result.error("invalid_app_scope", null, null)
            return
        }
        val connectivity = getSystemService(ConnectivityManager::class.java)
        val active = connectivity?.getNetworkCapabilities(connectivity.activeNetwork)
        if (active?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true) {
            result.error("another_vpn", null, null)
            return
        }
        val consent = VpnService.prepare(this)
        val request = ConnectRequest(selected.toList(), result)
        if (consent == null) {
            startVpn(request)
        } else {
            pendingConsent = request
            try {
                startActivityForResult(consent, vpnRequest)
            } catch (_: android.content.ActivityNotFoundException) {
                pendingConsent = null
                result.error("permission_required", null, null)
            }
        }
    }

    @Deprecated("Uses the Android activity result callback for the system VPN and document screens.")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        when (requestCode) {
            vpnRequest -> {
                val request = pendingConsent ?: return
                pendingConsent = null
                if (resultCode == Activity.RESULT_OK) startVpn(request) else request.result.success(false)
            }
            documentRequest, uniVpnDocumentRequest -> {
                val result = pendingImport ?: return
                val uri = data?.data
                val uniVpn = requestCode == uniVpnDocumentRequest
                if (resultCode != Activity.RESULT_OK || uri == null) {
                    pendingImport = null
                    result.success(null)
                    return
                }
                fileExecutor.execute {
                    val invalid = if (uniVpn) "univpn_invalid" else "profile_invalid"
                    val (value, failure) = try {
                        val input = contentResolver.openInputStream(uri) ?: throw IOException("No document stream")
                        if (uniVpn) {
                            val site = input.use(UniVpnSite::read)
                            site?.fields() to if (site == null) invalid else null
                        } else {
                            input.use(profile::previewImport) to null
                        }
                    } catch (_: QuickRuleRejected) {
                        null to "profile_unsupported"
                    } catch (_: IOException) {
                        null to invalid
                    } catch (_: IllegalArgumentException) {
                        null to invalid
                    } catch (_: SecurityException) {
                        null to invalid
                    }
                    main.post {
                        if (pendingImport === result) {
                            pendingImport = null
                            when {
                                failure != null -> result.error(failure, null, null)
                                value is VpnProfileStore.ImportPreview -> {
                                    clashPreview = value
                                    result.success(mapOf("outlets" to value.outlets))
                                }
                                else -> result.success(value)
                            }
                        }
                    }
                }
            }
        }
    }

    private fun startVpn(request: ConnectRequest) {
        val reply = StartupReply()
        try {
            startForegroundService(RoutingVpnService.startIntent(this, request.apps, reply))
        } catch (_: IllegalStateException) {
            request.result.error("foreground_denied", null, null)
            return
        } catch (_: SecurityException) {
            request.result.error("permission_required", null, null)
            return
        }
        startup = reply
        updateState(VpnStatus.STARTING.wire)
        main.postDelayed({
            if (startup === reply && !reply.acknowledged) {
                startup = null
                updateState(statusUnavailable)
            }
        }, statusDeadlineMillis)
        request.result.success(true)
    }

    private fun synchronizeState() {
        if (!visible || observation != null) return
        if (observe()) {
            if (startup == null) updateState(checking)
        } else if (startup?.acknowledged != false) {
            startup = null
            if (isActive() || state == checking || state == statusUnavailable) {
                updateState(VpnStatus.STOPPED.wire)
            }
        }
    }

    private fun observe(): Boolean {
        if (observation != null) return true
        if (!hasStartedVpnService()) return false
        val connection = StatusConnection()
        if (!bindService(RoutingVpnService.observeIntent(this), connection, 0)) {
            unbindService(connection)
            return false
        }
        observation = connection
        main.postDelayed({
            if (observation === connection && !connection.acknowledged) {
                detach()
                startup = null
                updateState(if (hasStartedVpnService()) statusUnavailable else VpnStatus.STOPPED.wire)
            }
        }, statusDeadlineMillis)
        return true
    }

    @Suppress("DEPRECATION")
    private fun hasStartedVpnService(): Boolean {
        val component = ComponentName(this, RoutingVpnService::class.java)
        val manager = requireNotNull(getSystemService(ActivityManager::class.java))
        return manager.getRunningServices(Int.MAX_VALUE).any { it.started && it.service == component }
    }

    private fun detach() {
        val connection = observation ?: return
        observation = null
        connection.cancelRead()
        unbindService(connection)
    }

    private inner class StartupReply : ResultReceiver(main) {
        var acknowledged = false
            private set

        override fun onReceiveResult(resultCode: Int, resultData: Bundle?) {
            if (startup !== this) return
            val status = resultData?.getString(RoutingVpnService.stateKey) ?: return
            acknowledged = true
            updateState(status)
            if (!isActive()) startup = null
            if (visible && (isActive() || status == VpnStatus.BUSY.wire) && !observe()) {
                startup = null
                updateState(statusUnavailable)
            }
        }
    }

    private inner class StatusConnection : ServiceConnection {
        private var service: Messenger? = null
        private var pendingRecords: MethodChannel.Result? = null
        var acknowledged = false
            private set
        private val observer = Messenger(Handler(Looper.getMainLooper()) { message ->
            if (observation !== this || message.sendingUid != android.os.Process.myUid()) {
                false
            } else when (message.what) {
                RoutingVpnService.observeMessage -> {
                    val status = message.data.getString(RoutingVpnService.stateKey)
                    if (status != null && (status != VpnStatus.STOPPED.wire || startup?.acknowledged != false)) {
                        acknowledged = true
                        startup = null
                        updateState(status)
                    }
                    true
                }
                RoutingVpnService.connectionsMessage -> {
                    receiveConnections(message.data)
                    true
                }
                else -> false
            }
        })

        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            if (observation !== this) return
            try {
                val remote = Messenger(binder)
                service = remote
                remote.send(Message.obtain(null, RoutingVpnService.observeMessage).apply { replyTo = observer })
            } catch (_: RemoteException) {
                disconnected()
            }
        }

        fun readConnections(result: MethodChannel.Result) {
            val remote = service
            if (remote == null || pendingRecords != null) {
                result.error("busy", null, null)
                return
            }
            pendingRecords = result
            try {
                remote.send(Message.obtain(null, RoutingVpnService.connectionsMessage).apply { replyTo = observer })
            } catch (_: RemoteException) {
                cancelRead()
                return
            }
            main.postDelayed({
                if (pendingRecords === result) cancelRead()
            }, 3_000)
        }

        @Suppress("DEPRECATION")
        private fun receiveConnections(data: Bundle) {
            val records = data.getParcelableArrayList<Bundle>("connections") ?: return
            connectionRecords = records.map { record -> mapOf(
                "sequence" to record.getLong("sequence"), "time" to record.getLong("time"),
                "app" to record.getString("app"), "domain" to record.getString("domain"),
                "host" to record.getString("host"), "port" to record.getInt("port"),
                "outlet" to record.getString("outlet"), "outcome" to record.getString("outcome"),
            ) }
            val reply = pendingRecords
            pendingRecords = null
            reply?.success(connectionRecords)
        }

        fun cancelRead() {
            val reply = pendingRecords
            pendingRecords = null
            reply?.error("status_unavailable", null, null)
        }

        override fun onServiceDisconnected(name: ComponentName) = disconnected()
        override fun onBindingDied(name: ComponentName) = disconnected()
        override fun onNullBinding(name: ComponentName) = disconnected()

        private fun disconnected() {
            if (observation !== this) return
            detach()
            startup = null
            if (isActive() || state == checking) updateState("service_lost")
        }
    }

    private fun isActive(): Boolean =
        state == VpnStatus.STARTING.wire || state == VpnStatus.CONNECTED.wire || state == VpnStatus.STOPPING.wire

    private fun canConfigure(): Boolean =
        pendingRule == null && observation == null && !isActive() && state != checking && state != statusUnavailable

    private fun updateState(value: String) {
        if (state == value) return
        state = value
        channel?.invokeMethod("vpnState", value)
        notifyMaintenance()
        maybeInstallAutomaticUpdate()
    }

    private data class ConnectRequest(val apps: List<String>, val result: MethodChannel.Result)

    private companion object {
        const val maintenanceChannelName = "routingstudio/app_maintenance"
        const val channelName = "routingstudio/android_vpn"
        const val checking = "checking"
        const val statusUnavailable = "status_unavailable"
        const val statusDeadlineMillis = 5_000L
        const val vpnRequest = 1702
        const val documentRequest = 1703
        const val uniVpnDocumentRequest = 1704
    }
}
