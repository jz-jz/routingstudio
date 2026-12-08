package com.routingstudio.routing_studio

internal data class AndroidConnectionRecord(
    val sequence: Long,
    val time: Long,
    val app: String,
    val domain: String?,
    val host: String,
    val port: Int,
    val outlet: String,
    val outcome: String,
    val transport: String,
)

internal class AndroidConnectionEvents {
    private val records = ArrayDeque<AndroidConnectionRecord>()
    private var sequence = 0L
    private val uploaded = java.util.concurrent.atomic.AtomicLong()
    private val downloaded = java.util.concurrent.atomic.AtomicLong()

    fun count(bytes: Int, upload: Boolean) {
        (if (upload) uploaded else downloaded).addAndGet(bytes.toLong())
    }

    fun traffic(): Pair<Long, Long> = uploaded.get() to downloaded.get()

    @Synchronized
    fun record(destination: AndroidDestination, outlet: String, outcome: String) {
        // 只保留路由身份与结果，不保存报文、认证或配置内容；重试不会挤满记录。
        val transport = if (destination.protocol == AndroidTunPacket.UDP) "udp" else "tcp"
        val host = checkNotNull(destination.domain ?: destination.address.hostAddress)
        val prior = records.firstOrNull { it.app == destination.owner && it.host == host &&
            it.port == destination.port && it.transport == transport }
        if (prior != null && prior.outlet == outlet && prior.outcome == outcome &&
            System.currentTimeMillis() - prior.time < 15_000) return
        if (prior != null) records.remove(prior)
        records.addFirst(AndroidConnectionRecord(++sequence, System.currentTimeMillis(), destination.owner,
            destination.domain, host, destination.port, outlet, outcome, transport))
        while (records.size > 100) records.removeLast()
    }

    @Synchronized
    fun snapshot(): List<AndroidConnectionRecord> = records.toList()
}
