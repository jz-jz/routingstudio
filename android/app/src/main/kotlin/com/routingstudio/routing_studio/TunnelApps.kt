package com.routingstudio.routing_studio

internal data class TunnelApp(
    val packageName: String,
    val uid: Int,
    val sharedUid: Boolean,
    val firstInstallTime: Long,
)

internal class TunnelApps(
    packageNames: Collection<String>,
    serviceUid: Int,
    private val installedApp: (String) -> TunnelApp?,
) {
    private val selected: Map<String, TunnelApp>
    val packageNames: Set<String>
        get() = selected.keys

    init {
        require(packageNames.isNotEmpty()) { "请选择至少一个要通过 VPN 的应用。" }
        val uids = mutableSetOf<Int>()
        selected = packageNames.distinct().associateWith { name ->
            val app = installedApp(name)
                ?: throw IllegalArgumentException("应用未安装或当前不可见：$name")
            require(app.uid != serviceUid) { "RoutingStudio 不能将自身加入 VPN。" }
            require(!app.sharedUid && uids.add(app.uid)) { "不能按应用分流共享 UID 的应用：$name" }
            app
        }
    }

    fun owner(uid: Int, visiblePackages: List<String>): String? {
        if (uid < 0) return null
        val name = visiblePackages.singleOrNull() ?: return null
        val app = selected[name] ?: return null
        return name.takeIf { app.uid == uid && app == installedApp(name) }
    }
}
