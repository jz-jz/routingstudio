package com.routingstudio.routing_studio

internal enum class VpnStatus(val wire: String) {
    STARTING("starting"),
    CONNECTED("connected"),
    STOPPING("stopping"),
    STOPPED("stopped"),
    BUSY("busy"),
    INVALID_SCOPE("invalid_app_scope"),
    PERMISSION_REQUIRED("permission_required"),
    PERMISSION_REVOKED("permission_revoked"),
    FOREGROUND_DENIED("foreground_denied"),
    STARTUP_FAILED("startup_failed"),
    CLEANUP_FAILED("cleanup_failed"),
    CLEANUP_TIMEOUT("cleanup_timeout"),
}

internal const val connectionRecordsCommand = "connectionRecords"

// 每次服务绑定独享一张请求表，回复和超时在主线程按编号竞争同一次完成。
internal class PendingVpnCommands<T : Any> {
    private val requests = mutableMapOf<Int, Pair<String, T>>()
    private var sequence = 0

    fun register(name: String, value: T): Int? {
        if (requests.values.any { it.first == name }) return null
        // 连接快照保留独立名额，不占用普通命令的八个名额。
        if (name != connectionRecordsCommand && requests.values.count { it.first != connectionRecordsCommand } >= 8) return null
        val id = ++sequence
        requests[id] = name to value
        return id
    }

    fun take(id: Int): T? = requests.remove(id)?.second

    fun drain(): List<T> = requests.values.map { it.second }.also { requests.clear() }
}

internal class VpnServiceLifecycle {
    private enum class Phase { READY, STARTING, RUNNING, STOPPING, FINISHED }

    enum class StopAction { FINISH, CLEANUP, IGNORE }

    private var phase = Phase.READY
    private var stopStatus = VpnStatus.STOPPED
    val canStart: Boolean get() = phase == Phase.READY
    val isStarting: Boolean get() = phase == Phase.STARTING

    fun begin() {
        check(canStart)
        phase = Phase.STARTING
    }

    fun connected() {
        check(isStarting)
        phase = Phase.RUNNING
    }

    fun requestStop(reason: VpnStatus): StopAction = when (phase) {
        Phase.READY -> StopAction.FINISH
        Phase.FINISHED -> StopAction.IGNORE
        Phase.STOPPING -> {
            if (reason == VpnStatus.PERMISSION_REVOKED) stopStatus = reason
            StopAction.IGNORE
        }
        Phase.STARTING, Phase.RUNNING -> {
            phase = Phase.STOPPING
            stopStatus = reason
            StopAction.CLEANUP
        }
    }

    fun cleanupResult(succeeded: Boolean): VpnStatus =
        if (succeeded) stopStatus else VpnStatus.CLEANUP_FAILED

    fun finish(): Boolean {
        if (phase == Phase.FINISHED) return false
        phase = Phase.FINISHED
        return true
    }
}
