package com.routingstudio.routing_studio

import java.io.Closeable
import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

internal fun testTunnelSession() {
    val events = mutableListOf<String>()
    var authorized = true
    val session = TunnelSession<Closeable> { authorized }
    val openDevice: () -> Closeable = {
        events += "open-device"
        Closeable { events += "close-device" }
    }
    val startEngine: (Closeable) -> Closeable = {
        events += "start-engine"
        Closeable { events += "close-engine" }
    }
    val startAndStop = listOf("open-device", "start-engine", "close-engine", "close-device")
    val noPermission = runCatching {
        authorized = false
        session.start(openDevice, startEngine)
    }.exceptionOrNull()
    check(noPermission is IllegalStateException && events.isEmpty())

    authorized = true
    val unavailableDevice = IOException("device unavailable")
    check(runCatching {
        session.start({ throw unavailableDevice }, startEngine)
    }.exceptionOrNull() === unavailableDevice && events.isEmpty())

    val unableToStart = IOException("engine failed to start")
    check(runCatching {
        session.start(openDevice) { throw unableToStart }
    }.exceptionOrNull() === unableToStart)
    check(events == listOf("open-device", "close-device"))
    events.clear()

    val deviceCloseFailure = IOException("device close failed")
    val engineCloseFailure = IOException("engine close failed")
    val revoked = runCatching {
        session.start(
            { Closeable { throw deviceCloseFailure } },
            {
                authorized = false
                Closeable { throw engineCloseFailure }
            },
        )
    }.exceptionOrNull()
    check(revoked is IllegalStateException && revoked.suppressed.toList() == listOf(engineCloseFailure, deviceCloseFailure))

    authorized = true
    session.start(openDevice, startEngine)
    check(runCatching { session.start(openDevice, startEngine) }.exceptionOrNull() is IllegalStateException)
    session.close()
    session.close()
    check(events == startAndStop)
    events.clear()

    session.start(
        { Closeable { throw deviceCloseFailure } },
        { Closeable { throw engineCloseFailure } },
    )
    val stopFailure = runCatching { session.close() }.exceptionOrNull()
    check(stopFailure === engineCloseFailure && stopFailure.suppressed.single() === deviceCloseFailure)
    session.start(openDevice, startEngine)
    session.close()
    check(events == startAndStop)
    events.clear()

    val engineStarting = CountDownLatch(1)
    val stopCalled = CountDownLatch(1)
    val allowEngineReady = CountDownLatch(1)
    val executor = Executors.newFixedThreadPool(2)
    try {
        val start = executor.submit {
            session.start(openDevice) { device ->
                engineStarting.countDown()
                check(allowEngineReady.await(5, TimeUnit.SECONDS))
                startEngine(device)
            }
        }
        check(engineStarting.await(5, TimeUnit.SECONDS))
        val stop = executor.submit {
            stopCalled.countDown()
            session.close()
        }
        check(stopCalled.await(5, TimeUnit.SECONDS))
        allowEngineReady.countDown()
        start.get(5, TimeUnit.SECONDS)
        stop.get(5, TimeUnit.SECONDS)
        check(events == startAndStop)
    } finally {
        executor.shutdownNow()
    }
    println("Android tunnel session: 8 scenarios passed.")
}
