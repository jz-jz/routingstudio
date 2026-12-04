package com.routingstudio.routing_studio

import java.io.Closeable

internal class TunnelSession<Device : Closeable>(
    private val authorized: () -> Boolean,
) : Closeable {
    private var active: Binding<Device>? = null

    @Synchronized
    fun start(openDevice: () -> Device, startEngine: (Device) -> Closeable) {
        check(active == null) { "VPN 会话正在运行。" }
        check(authorized()) { "尚未获得 Android VPN 授权。" }
        openDevice().closeOnFailure { device ->
            startEngine(device).closeOnFailure { engine ->
                check(authorized()) { "启动时 Android VPN 授权已被撤回。" }
                active = Binding(device, engine)
            }
        }
    }

    @Synchronized
    override fun close() {
        val running = active ?: return
        active = null
        running.device.use { running.engine.close() }
    }

    private data class Binding<Device>(val device: Device, val engine: Closeable)
}

private inline fun <Resource : Closeable> Resource.closeOnFailure(block: (Resource) -> Unit) {
    try {
        block(this)
    } catch (failure: Throwable) {
        try {
            close()
        } catch (closeFailure: Throwable) {
            if (closeFailure !== failure) failure.addSuppressed(closeFailure)
        }
        throw failure
    }
}
