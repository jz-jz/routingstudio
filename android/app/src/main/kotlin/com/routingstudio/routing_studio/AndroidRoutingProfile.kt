package com.routingstudio.routing_studio

import android.net.InetAddresses
import java.net.InetAddress

internal enum class AndroidProxyKind { HTTP, HTTPS, SOCKS5 }

internal data class AndroidProxy(
    val kind: AndroidProxyKind,
    val server: String,
    val port: Int,
    val username: String?,
    val password: String?,
)

internal data class AndroidDestination(
    val address: InetAddress,
    val domain: String?,
    val port: Int,
    val owner: String,
)

internal class AndroidRoutingProfile private constructor(
    val proxies: Map<String, AndroidProxy>,
    private val rules: List<Rule>,
    private val firstRule: Int,
    private val lines: List<String>,
) {
    private class Rule(val outlet: String, val matches: (AndroidDestination) -> Boolean)

    val outlets: List<String> get() = listOf("DIRECT", "REJECT") + proxies.keys

    fun route(destination: AndroidDestination): String =
        rules.firstOrNull { it.matches(destination) }?.outlet ?: "REJECT"

    fun prepend(app: String, domain: String, outlet: String): ByteArray {
        require(outlet in outlets) { "未知规则出口。" }
        require(app.isEmpty() || packageName.matches(app)) { "无效应用包名。" }
        val suffix = domain.trim().lowercase().removeSuffix(".")
        require(app.isNotEmpty() || suffix.isNotEmpty()) { "需要应用或域名。" }
        if (suffix.isNotEmpty()) requireDomain(suffix)
        val rule = when {
            suffix.isEmpty() -> "PROCESS-NAME,$app,$outlet"
            app.isEmpty() -> "DOMAIN-SUFFIX,$suffix,$outlet"
            else -> "AND,((PROCESS-NAME,$app),(DOMAIN-SUFFIX,$suffix)),$outlet"
        }
        val condition = rule.substringBeforeLast(',')
        val updated = lines.filterIndexed { index, line ->
            index < firstRule || !line.trim().startsWith("- ") ||
                scalar(line.trim().removePrefix("- ")).substringBeforeLast(',') != condition
        }.toMutableList()
        // 相同条件更新出口并置顶，避免重复点击不断堆叠规则。
        updated.add(firstRule, lines[firstRule].takeWhile { it == ' ' } + "- '$rule'")
        return updated.joinToString("\n").toByteArray().also { parse(it) }
    }

    companion object {
        private val packageName = Regex("[A-Za-z][A-Za-z0-9_]*(\\.[A-Za-z][A-Za-z0-9_]*)+")
        private val label = Regex("[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?")
        private val outletName = Regex("[\\p{L}\\p{N}_. -]{1,80}")
        private val ipv4Literal = Regex("[0-9.]+")
        private val dnsSettings = setOf("enable", "enhanced-mode", "fake-ip-range")

        fun requireDomain(domain: String): String {
            require(domain.length in 1..253 && domain.split('.').all(label::matches) &&
                !ipv4Literal.matches(domain)
            ) { "无效域名。" }
            return domain
        }

        fun parse(bytes: ByteArray): AndroidRoutingProfile {
            require(bytes.size in 1..1_048_576)
            val content = bytes.decodeToString().removePrefix("\uFEFF")
            require('\uFFFD' !in content) { "配置必须使用有效的 UTF-8。" }
            val lines = content.replace("\r\n", "\n").split('\n')
            val proxies = linkedMapOf<String, AndroidProxy>()
            val rules = mutableListOf<Rule>()
            val sections = mutableSetOf<String>()
            val dnsKeys = mutableSetOf<String>()
            var firstRule = -1
            var section = ""
            var entryIndent = -1
            var propertyIndent = -1
            var proxy: MutableMap<String, String>? = null

            fun finishProxy() {
                val fields = proxy ?: return
                val name = requireNotNull(fields["name"])
                require(name == name.trim() && outletName.matches(name) && name !in listOf("DIRECT", "REJECT") &&
                    name !in proxies) { "出口名称无效或重复。" }
                val kind = when (fields["type"]) {
                    "http" -> when (fields["tls"]) {
                        null, "false" -> AndroidProxyKind.HTTP
                        "true" -> AndroidProxyKind.HTTPS
                        else -> throw IllegalArgumentException("无效 TLS 设置。")
                    }
                    "https" -> {
                        require(fields["tls"] != "false" && fields["tls"] in listOf(null, "true"))
                        AndroidProxyKind.HTTPS
                    }
                    "socks5" -> {
                        require("tls" !in fields) { "SOCKS5 不支持 TLS 设置。" }
                        AndroidProxyKind.SOCKS5
                    }
                    else -> throw IllegalArgumentException("Android 不支持此出口协议。")
                }
                val server = requireNotNull(fields["server"]) { "缺少出口地址。" }
                if (ipv4Literal.matches(server) || ':' in server) InetAddresses.parseNumericAddress(server)
                else requireDomain(server.lowercase())
                val port = port(requireNotNull(fields["port"]))
                val username = fields["username"]
                val password = fields["password"]
                require((username == null) == (password == null)) { "出口账号和密码须同时提供。" }
                if (username != null && password != null) {
                    require(username.isNotEmpty() && password.isNotEmpty())
                    require(username.toByteArray().size <= 255 && password.toByteArray().size <= 255)
                    if (kind != AndroidProxyKind.SOCKS5) require(':' !in username)
                }
                proxies[name] = AndroidProxy(kind, server, port, username, password)
                proxy = null
            }

            lines.forEachIndexed { index, raw ->
                val line = raw.trim()
                if (line.isEmpty() || line.startsWith('#')) return@forEachIndexed
                require('\t' !in raw)
                val indent = raw.indexOfFirst { it != ' ' }
                if (indent == 0) {
                    finishProxy()
                    require(line in listOf("proxies:", "proxies: []", "rules:", "dns:", "dns: {enable: true}")) {
                        "Android 配置仅支持出口、规则及内建 DNS。"
                    }
                    section = line.substringBefore(':')
                    require(sections.add(section)) { "Android 配置包含重复区段。" }
                    entryIndent = -1
                    propertyIndent = -1
                    if (line == "dns: {enable: true}") dnsKeys.add("enable")
                    if (line.contains(": ")) section = ""
                } else when (section) {
                    "proxies" -> {
                        if (line.startsWith("- name:")) {
                            if (entryIndent == -1) entryIndent = indent
                            require(indent == entryIndent)
                            finishProxy()
                            proxy = linkedMapOf("name" to scalar(line.substringAfter(':').trim()))
                            propertyIndent = -1
                        } else {
                            val fields = requireNotNull(proxy)
                            if (propertyIndent == -1) propertyIndent = indent
                            require(indent == propertyIndent && indent > entryIndent)
                            val key = line.substringBefore(':')
                            require(':' in line && key in listOf("type", "server", "port", "username", "password", "tls"))
                            require(fields.put(key, scalar(line.substringAfter(':').trim())) == null)
                        }
                    }
                    "rules" -> {
                        if (entryIndent == -1) entryIndent = indent
                        require(indent == entryIndent && line.startsWith("- "))
                        if (firstRule < 0) firstRule = index
                        rules += parseRule(scalar(line.substring(2)))
                    }
                    "dns" -> {
                        if (entryIndent == -1) entryIndent = indent
                        val key = line.substringBefore(':')
                        require(indent == entryIndent && key in dnsSettings && dnsKeys.add(key))
                        val value = scalar(line.substringAfter(':').trim())
                        require(when (key) {
                            "enable" -> value == "true"
                            "enhanced-mode" -> value == "fake-ip"
                            else -> value in listOf("198.18.0.1/16", "198.18.0.0/16")
                        }) { "Android 仅支持内建的应用域名 DNS。" }
                    }
                    else -> throw IllegalArgumentException("配置缩进无效。")
                }
            }
            finishProxy()
            require(rules.isNotEmpty()) { "至少需要一条规则。" }
            require(rules.all { it.outlet in proxies || it.outlet in listOf("DIRECT", "REJECT") }) { "未知规则出口。" }
            return AndroidRoutingProfile(proxies, rules, firstRule, lines)
        }

        private fun scalar(source: String): String {
            val value = when {
                source.startsWith('\'') -> {
                    require(source.endsWith('\'') && source.length >= 2)
                    val inner = source.substring(1, source.lastIndex)
                    require('\'' !in inner.replace("''", ""))
                    inner.replace("''", "'")
                }
                source.startsWith('"') -> {
                    require(source.endsWith('"') && source.length >= 2)
                    source.substring(1, source.lastIndex).also { require('"' !in it && '\\' !in it) }
                }
                else -> source.substringBefore(" #").trimEnd().also {
                    require(it.firstOrNull() !in listOf('&', '*', '!', '{', '[', '>', '|'))
                }
            }
            require(value.isNotEmpty() && value.none(Char::isISOControl))
            return value
        }

        private fun parseRule(rule: String): Rule {
            val outlet = rule.substringAfterLast(',').trim()
            val match = rule.substringBeforeLast(',').trim()
            require(match != rule)
            if (match == "MATCH") return Rule(outlet) { true }
            if (match.startsWith("AND,((") && match.endsWith("))")) {
                val parts = match.removePrefix("AND,((").removeSuffix("))").split("),(")
                require(parts.size in 2..5)
                val conditions = parts.map(::condition)
                return Rule(outlet) { destination -> conditions.all { it(destination) } }
            }
            return Rule(outlet, condition(match))
        }

        private fun condition(expression: String): (AndroidDestination) -> Boolean {
            val fields = expression.split(',').map(String::trim)
            require(fields.size >= 2) { "规则缺少参数。" }
            if (fields[0] in listOf("IP-CIDR", "IP-CIDR6")) {
                require(fields.size == 3 && fields[2] == "no-resolve") {
                    "Android 的网段规则只匹配原始 IP，必须显式使用 no-resolve。"
                }
            } else require(fields.size == 2) { "Android 不支持此规则参数。" }
            val (kind, argument) = fields
            return when (kind) {
                "DOMAIN", "DOMAIN-SUFFIX" -> {
                    val domain = requireDomain(argument.lowercase().removeSuffix("."))
                    val matches: (AndroidDestination) -> Boolean = { target -> target.domain == domain || kind == "DOMAIN-SUFFIX" &&
                        target.domain?.endsWith(".$domain") == true }
                    matches
                }
                "PROCESS-NAME" -> {
                    require(packageName.matches(argument))
                    val matches: (AndroidDestination) -> Boolean = { target -> target.owner == argument }
                    matches
                }
                "DST-PORT" -> {
                    val destinationPort = port(argument)
                    val matches: (AndroidDestination) -> Boolean = { target -> target.port == destinationPort }
                    matches
                }
                "IP-CIDR", "IP-CIDR6" -> {
                    val subnet = InetAddresses.parseNumericAddress(argument.substringBefore('/')).address
                    val prefix = argument.substringAfter('/', "").toInt()
                    require(subnet.size == (if (kind == "IP-CIDR") 4 else 16) && prefix in 0..subnet.size * 8)
                    val matches: (AndroidDestination) -> Boolean = { target ->
                        // 域名合成地址不是目标真实 IP；IP 规则只检查原始 IP 连接。
                        val address = target.address.address
                        target.domain == null && address.size == subnet.size && (0 until prefix).all { bit ->
                            ((address[bit / 8].toInt() xor subnet[bit / 8].toInt()) and (128 ushr (bit % 8))) == 0
                        }
                    }
                    matches
                }
                else -> throw IllegalArgumentException("Android 不支持此规则类型。")
            }
        }

        private fun port(value: String): Int = value.toInt().also { require(it in 1..65535) }
    }
}
