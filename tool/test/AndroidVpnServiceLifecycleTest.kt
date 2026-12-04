package com.routingstudio.routing_studio

import com.routingstudio.routing_studio.VpnServiceLifecycle.StopAction

internal fun testVpnServiceLifecycle() {
    VpnServiceLifecycle().apply {
        check(canStart && !isStarting)
        check(requestStop(VpnStatus.PERMISSION_REQUIRED) == StopAction.FINISH)
        check(finish() && !canStart && !finish())
    }
    VpnServiceLifecycle().apply {
        begin()
        check(!canStart && isStarting)
        check(runCatching { begin() }.exceptionOrNull() is IllegalStateException)
        connected()
        check(!isStarting && !canStart)
        check(requestStop(VpnStatus.STOPPED) == StopAction.CLEANUP)
        check(cleanupResult(succeeded = true) == VpnStatus.STOPPED)
        check(finish())
    }
    VpnServiceLifecycle().apply {
        begin()
        check(requestStop(VpnStatus.STOPPED) == StopAction.CLEANUP)
        check(!isStarting)
        check(runCatching { connected() }.exceptionOrNull() is IllegalStateException)
        check(requestStop(VpnStatus.STOPPED) == StopAction.IGNORE)
        check(requestStop(VpnStatus.PERMISSION_REVOKED) == StopAction.IGNORE)
        check(requestStop(VpnStatus.STOPPED) == StopAction.IGNORE)
        check(cleanupResult(succeeded = true) == VpnStatus.PERMISSION_REVOKED)
        check(cleanupResult(succeeded = false) == VpnStatus.CLEANUP_FAILED)
        check(finish() && !finish())
        check(requestStop(VpnStatus.PERMISSION_REVOKED) == StopAction.IGNORE)
    }
    VpnServiceLifecycle().apply {
        begin()
        check(requestStop(VpnStatus.STARTUP_FAILED) == StopAction.CLEANUP)
        check(cleanupResult(succeeded = true) == VpnStatus.STARTUP_FAILED)
        check(finish())
        check(!finish() && !canStart)
    }
    println("Android VPN service lifecycle: 4 scenarios passed.")
}
