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
