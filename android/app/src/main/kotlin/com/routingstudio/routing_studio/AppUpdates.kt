package com.routingstudio.routing_studio

import android.content.Context
import android.content.Intent
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import org.json.JSONObject
import java.io.Closeable
import java.io.File
import java.io.IOException
import java.net.URL
import java.security.MessageDigest
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.HttpsURLConnection

internal class AppUpdates(
    context: Context,
    private val changed: (Map<String, Any?>) -> Unit,
    private val canInstall: () -> Boolean,
) : Closeable {
    private val app = context.applicationContext
    private val preferences = app.getSharedPreferences("app_updates", Context.MODE_PRIVATE)
    private val main = Handler(Looper.getMainLooper())
    private val executor = Executors.newSingleThreadExecutor()
    private val stateLock = Any()
    private val busy = AtomicBoolean()
    private val cancelled = AtomicBoolean()
    @Volatile private var closed = false
    @Volatile private var connection: HttpsURLConnection? = null
    @Volatile private var snapshot: Map<String, Any?> = emptyMap()
    @Volatile private var release: Release? = null
    private var deadline = 0L
    private val current = packageInfo()
    private val currentVersion = requireNotNull(current.versionName)
    private val packageFile = File(app.cacheDir, "routingstudio-update.apk")
    private val partial = File(app.cacheDir, "routingstudio-update.part")

    init { publish("idle") }

    fun state(): Map<String, Any?> = snapshot

    fun setAutomatic(enabled: Boolean) {
        if (!preferences.edit().putBoolean("automatic", enabled).commit()) throw IOException("无法保存更新设置。")
        refresh()
        if (enabled && !busy.get() && snapshot["ready"] != true) check()
    }

    fun check() = run("checking") {
        val data = JSONObject(read(URL("https://api.github.com/repos/jz-jz/routingstudio/releases/latest"), 1_048_576).toString(Charsets.UTF_8))
        val tag = data.getString("tag_name")
        if (!tag.startsWith('v') || data.getBoolean("draft") || data.getBoolean("prerelease") ||
            data.getString("html_url") != "https://github.com/jz-jz/routingstudio/releases/tag/$tag")
            throw IOException("版本信息不是官方正式发布。")
        val latest = UpdateReleasePolicy.version(tag.substring(1))
        if (latest <= UpdateReleasePolicy.version(currentVersion)) {
            release = null
            packageFile.delete()
            publish("current")
            return@run
        }
        val abi = Build.SUPPORTED_ABIS.firstOrNull { it == "arm64-v8a" || it == "x86_64" }
            ?: throw IOException("当前设备架构没有正式更新包。")
        val name = "RoutingStudio-" + tag.substring(1) + "-Android-$abi.apk"
        val assets = data.getJSONArray("assets")
        fun asset(expected: String): Pair<URL, Long> {
            val found = (0 until assets.length()).map { assets.getJSONObject(it) }.filter { it.getString("name") == expected }
            if (found.size != 1 || found.single().getString("state") != "uploaded")
                throw IOException("正式发布缺少唯一的完整安装包或校验文件。")
            val entry = found.single()
            val url = UpdateReleasePolicy.assetUrl(tag, expected)
            if (entry.getString("browser_download_url") != url.toString()) throw IOException("更新地址不属于官方发布。")
            return url to entry.getLong("size")
        }
        val binary = asset(name)
        val checksum = asset("$name.sha256")
        if (binary.second !in 1..536_870_912 || checksum.second !in 1..512) throw IOException("更新包大小不符合限制。")
        requireActive()
        release = Release(tag.substring(1), abi, name, binary.first, binary.second, checksum.first)
        publish("available")
        if (preferences.getBoolean("automatic", false)) prepare()
    }

    fun download() = run("downloading") { prepare() }

    private fun prepare() {
        val selected = release ?: throw IOException("请先检查最新版本。")
        val expectedHash = UpdateReleasePolicy.checksum(read(selected.checksum, 512).toString(Charsets.UTF_8), selected.name)
        val digest = MessageDigest.getInstance("SHA-256")
        publish("downloading", bytes = 0, total = selected.size)
        try {
            open(selected.url).useResponse { response ->
                if (response.contentLengthLong > 0 && response.contentLengthLong != selected.size) throw IOException("更新包长度不一致。")
                partial.outputStream().use { output ->
                    response.inputStream.use { input ->
                        val buffer = ByteArray(65536)
                        var count = 0L
                        var lastReport = 0L
                        while (true) {
                            requireActive()
                            val read = input.read(buffer)
                            if (read < 0) break
                            count += read
                            if (count > selected.size) throw IOException("更新包超过发布大小。")
                            output.write(buffer, 0, read)
                            digest.update(buffer, 0, read)
                            if (count - lastReport >= 1_048_576) {
                                publish("downloading", bytes = count, total = selected.size)
                                lastReport = count
                            }
                        }
                        if (count != selected.size) throw IOException("更新下载不完整。")
                    }
                    output.fd.sync()
                }
            }
            if (digest.digest().hex() != expectedHash) throw IOException("更新包 SHA-256 不匹配，已拒绝安装。")
            verifyPackage(partial, selected)
            requireActive()
            if (packageFile.exists() && !packageFile.delete()) throw IOException("无法替换旧更新缓存。")
            if (!partial.renameTo(packageFile)) throw IOException("无法保存已校验更新。")
            publish("ready", bytes = selected.size, total = selected.size)
        } finally {
            // 仅清理本应用未完成的下载；已提交系统安装器的只读文件保留到下次检查。
            partial.delete()
        }
    }

    fun install(context: Context, requestPermission: Boolean = true): String {
        if (closed || busy.get() || snapshot["ready"] != true) return "请先完成更新下载。"
        if (!canInstall()) return "请保持工作台在前台，并停止 VPN 后安装更新。"
        val selected = release ?: return "请重新检查最新版本。"
        if (!app.packageManager.canRequestPackageInstalls()) {
            if (!requestPermission) return "首次安装需点击安装更新，并允许此应用安装。"
            context.startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + app.packageName)))
            return "请允许 RoutingStudio 安装更新，然后返回点击安装更新。"
        }
        run("preparing", completed = completed@ {
            if (release !== selected || busy.get() || snapshot["ready"] != true) return@completed
            if (!canInstall()) {
                publish("ready", message = "更新已就绪，请回到前台并停止 VPN 后安装。")
            } else {
                try {
                    context.startActivity(Intent(Intent.ACTION_VIEW).apply {
                        setDataAndType(Uri.parse("content://" + app.packageName + ".updates/update.apk"), "application/vnd.android.package-archive")
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    })
                    publish("ready", message = "请在 Android 系统界面确认安装。")
                } catch (_: android.content.ActivityNotFoundException) {
                    publish("ready", error = "设备没有可用的系统安装器。")
                } catch (_: SecurityException) {
                    publish("ready", error = "系统拒绝安装更新，请重新核对安装权限。")
                }
            }
        }) {
            // APK 签名与文件检查可能耗时，不能阻塞 Activity 主线程。
            verifyPackage(packageFile, selected)
            requireActive()
            publish("ready", message = "更新包已重新校验。")
        }
        return "正在重新校验更新包…"
    }

    fun cancel() {
        if (!busy.get()) return
        cancelled.set(true)
        connection?.disconnect()
    }

    override fun close() {
        closed = true
        cancel()
        executor.shutdownNow()
    }

    private fun run(status: String, completed: (() -> Unit)? = null, action: () -> Unit) {
        if (closed || !busy.compareAndSet(false, true)) return
        cancelled.set(false)
        deadline = System.nanoTime() + 15L * 60 * 1_000_000_000
        publish(status)
        try {
            executor.execute {
                var succeeded = false
                try { action(); succeeded = true }
                catch (_: UpdateCancelled) { cancelled() }
                catch (_: IOException) {
                    if (cancelled.get() || closed) cancelled()
                    else publish("error", error = "无法获取或校验官方更新，请检查网络和存储后重试。")
                }
                catch (_: org.json.JSONException) { publish("error", error = "官方版本信息格式有误，已拒绝更新。") }
                catch (_: SecurityException) { publish("error", error = "更新没有所需的存储或系统权限。") }
                catch (_: IllegalArgumentException) { publish("error", error = "更新版本或安装包不符合要求。") }
                finally {
                    busy.set(false)
                    if (cancelled.get() || closed) cancelled() else refresh()
                }
                if (succeeded && completed != null && !cancelled.get() && !closed)
                    main.post { if (!closed && !cancelled.get()) completed() }
            }
        } catch (_: RejectedExecutionException) {
            // Activity 关闭与任务提交交错时不能留下永久忙碌状态。
            busy.set(false)
            refresh()
        }
    }

    private fun cancelled(): Unit = publish(if (release == null) "idle" else "available", message = "更新已取消。")

    private fun refresh(): Unit = synchronized(stateLock) {
        val value = snapshot
        publish(value["status"] as String, value["error"] as String?, value["message"] as String?,
            value["bytes"] as Long, value["total"] as Long)
    }

    private fun publish(status: String, error: String? = null, message: String? = null, bytes: Long = 0, total: Long = 0): Unit = synchronized(stateLock) {
        snapshot = mapOf("status" to status, "currentVersion" to currentVersion, "latestVersion" to release?.version,
            "automatic" to preferences.getBoolean("automatic", false), "busy" to busy.get(), "ready" to (status == "ready"),
            "error" to error, "message" to message, "bytes" to bytes, "total" to total)
        val value = snapshot
        if (!closed) main.post { if (!closed) changed(value) }
    }

    private fun read(url: URL, limit: Int): ByteArray = open(url).useResponse { response ->
        if (response.contentLengthLong > limit) throw IOException("更新响应超过限制。")
        response.inputStream.use { input ->
            val output = java.io.ByteArrayOutputStream()
            val buffer = ByteArray(8192)
            while (true) {
                requireActive()
                val count = input.read(buffer)
                if (count < 0) break
                if (output.size() + count > limit) throw IOException("更新响应超过限制。")
                output.write(buffer, 0, count)
            }
            output.toByteArray()
        }
    }

    private fun open(url: URL): HttpsURLConnection {
        var target = url
        repeat(6) {
            requireActive()
            UpdateReleasePolicy.checkUrl(target)
            val response = target.openConnection() as HttpsURLConnection
            connection = response
            var retained = false
            try {
                requireActive()
                response.instanceFollowRedirects = false
                response.connectTimeout = 15_000
                response.readTimeout = 20_000
                response.setRequestProperty("User-Agent", "RoutingStudio/$currentVersion")
                response.setRequestProperty("Accept", if (target.host == "api.github.com") "application/vnd.github+json" else "application/octet-stream")
                val status = response.responseCode
                if (status == 200) {
                    retained = true
                    return response
                }
                if (status !in setOf(301, 302, 303, 307, 308)) throw IOException("官方更新服务暂不可用。")
                val location = response.getHeaderField("Location") ?: throw IOException("重定向缺少地址。")
                target = URL(target, location)
            } finally {
                // 获取响应、读取重定向和取消抛错时同样释放连接。
                if (!retained) { response.disconnect(); if (connection === response) connection = null }
            }
        }
        throw IOException("更新重定向次数过多。")
    }

    private fun <T> HttpsURLConnection.useResponse(action: (HttpsURLConnection) -> T): T =
        try { action(this) } finally { disconnect(); if (connection === this) connection = null }

    @Suppress("DEPRECATION")
    private fun packageInfo() = app.packageManager.getPackageInfo(app.packageName, PackageManager.GET_SIGNING_CERTIFICATES)

    @Suppress("DEPRECATION")
    private fun verifyPackage(file: File, expected: Release) {
        if (file.length() != expected.size) throw IOException("更新 APK 大小已改变。")
        val candidate = app.packageManager.getPackageArchiveInfo(file.path, PackageManager.GET_SIGNING_CERTIFICATES)
            ?: throw IOException("无法读取更新 APK。")
        fun signers(info: PackageInfo): Set<String> = info.signingInfo?.apkContentsSigners
            ?.mapTo(mutableSetOf()) { MessageDigest.getInstance("SHA-256").digest(it.toByteArray()).hex() }.orEmpty()
        if (candidate.packageName != app.packageName || candidate.versionName != expected.version ||
            candidate.longVersionCode <= current.longVersionCode || signers(current).isEmpty() || signers(candidate) != signers(current))
            throw IOException("更新 APK 的包名、版本或签名与当前安装不一致。")
        UpdateReleasePolicy.verifyNativeAbi(file, expected.abi)
    }

    private fun requireActive() {
        if (cancelled.get() || closed || Thread.currentThread().isInterrupted) throw UpdateCancelled()
        if (System.nanoTime() > deadline) throw IOException("更新下载超时。")
    }
    private fun ByteArray.hex() = joinToString("") { "%02x".format(it) }
    private data class Release(val version: String, val abi: String, val name: String, val url: URL, val size: Long, val checksum: URL)
    private class UpdateCancelled : IOException()
}
