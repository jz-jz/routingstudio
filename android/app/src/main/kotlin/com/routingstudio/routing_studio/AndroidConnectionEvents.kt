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
)

internal class AndroidConnectionEvents {
    private val records = ArrayDeque<AndroidConnectionRecord>()
    private var sequence = 0L

    @Synchronized
    fun record(destination: AndroidDestination, outlet: String, outcome: String) {
        // 只保留路由身份与结果，不保存报文、认证或配置内容；重试不会挤满记录。
        records.removeAll { it.app == destination.owner && it.host == (destination.domain ?: destination.address.hostAddress) && it.port == destination.port }
        records.addFirst(AndroidConnectionRecord(++sequence, System.currentTimeMillis(), destination.owner,
            destination.domain, checkNotNull(destination.domain ?: destination.address.hostAddress), destination.port, outlet, outcome))
        while (records.size > 100) records.removeLast()
    }

    @Synchronized
    fun snapshot(): List<AndroidConnectionRecord> = records.toList()
}
