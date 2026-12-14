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

    val pending = PendingVpnCommands<String>()
    val inspect = checkNotNull(pending.register("uniInspect", "inspect"))
    val read = checkNotNull(pending.register(connectionRecordsCommand, "first"))
    check(pending.register(connectionRecordsCommand, "duplicate") == null)
    // 第一次查询超时；旧回复不能拿走新请求，也不能取消并行的普通命令。
    check(pending.take(read) == "first")
    val next = checkNotNull(pending.register(connectionRecordsCommand, "second"))
    check(pending.take(read) == null)
    check(pending.take(next) == "second" && pending.take(next) == null)
    check(pending.take(inspect) == "inspect")

    repeat(8) { checkNotNull(pending.register("command$it", "value$it")) }
    check(pending.register("overflow", "overflow") == null)
    val detached = checkNotNull(pending.register(connectionRecordsCommand, "snapshot"))
    check(pending.drain().size == 9)
    check(pending.take(detached) == null && pending.drain().isEmpty())
    println("Android VPN command timeout, late reply, capacity and detach checks passed.")
}
