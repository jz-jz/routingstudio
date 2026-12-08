package com.routingstudio.routing_studio

import java.io.File
import java.io.IOException
import java.net.URL
import java.util.zip.ZipFile

internal object UpdateReleasePolicy {
    private val versions = Regex("(0|[1-9][0-9]{0,3})\\.(0|[1-9][0-9]{0,3})\\.(0|[1-9][0-9]{0,3})")
    private val checksumLine = Regex("^([a-fA-F0-9]{64})[ \\t]+(?:\\*)?([^\\r\\n]+)$")
    private val downloadHosts = setOf("api.github.com", "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com")

    fun version(value: String): Long {
        require(versions.matches(value)) { "更新版本不是正式语义版本。" }
        val fields = value.split('.').map(String::toLong)
        return fields[0] * 100_000_000 + fields[1] * 10_000 + fields[2]
    }

    fun assetUrl(tag: String, name: String): URL {
        require(tag.startsWith('v'))
        version(tag.substring(1))
        require(name == "RoutingStudio-" + tag.substring(1) + "-Android-arm64-v8a.apk" ||
            name == "RoutingStudio-" + tag.substring(1) + "-Android-x86_64.apk" ||
            name == "RoutingStudio-" + tag.substring(1) + "-Android-arm64-v8a.apk.sha256" ||
            name == "RoutingStudio-" + tag.substring(1) + "-Android-x86_64.apk.sha256")
        return URL("https://github.com/jz-jz/routingstudio/releases/download/$tag/$name")
    }

    fun checkUrl(url: URL) {
        require(url.protocol == "https" && url.port in listOf(-1, 443) && url.userInfo == null &&
            url.ref == null && url.host in downloadHosts) { "更新地址不属于可信 HTTPS 发布服务。" }
    }

    fun checksum(text: String, name: String): String {
        val match = checksumLine.matchEntire(text.trim()) ?: throw IOException("更新校验文件格式有误。")
        if (match.groupValues[2] != name) throw IOException("校验文件与安装包不一致。")
        return match.groupValues[1].lowercase()
    }

    fun verifyNativeAbi(file: File, abi: String) {
        val machine = when (abi) {
            "arm64-v8a" -> 183
            "x86_64" -> 62
            else -> throw IOException("没有受支持的更新包架构。")
        }
        ZipFile(file).use { zip ->
            val native = zip.entries().asSequence().filter { it.name.startsWith("lib/") && it.name.endsWith(".so") }.toList()
            if (native.any { it.name.split('/').getOrNull(1) != abi }) throw IOException("APK 包含非目标架构的库。")
            for (name in listOf("libapp.so", "libflutter.so")) {
                val entry = native.singleOrNull { it.name == "lib/$abi/$name" }
                    ?: throw IOException("APK 缺少唯一的运行库。")
                val header = ByteArray(20)
                zip.getInputStream(entry).use { input ->
                    var offset = 0
                    while (offset < header.size) {
                        val count = input.read(header, offset, header.size - offset)
                        if (count < 0) throw IOException("APK 运行库被截断。")
                        offset += count
                    }
                }
                if (header[0] != 0x7f.toByte() || header[1] != 'E'.code.toByte() ||
                    header[2] != 'L'.code.toByte() || header[3] != 'F'.code.toByte() ||
                    header[4] != 2.toByte() || header[5] != 1.toByte() ||
                    header[16] != 3.toByte() || header[17] != 0.toByte() ||
                    header[18].toInt().and(0xff) != machine || header[19] != 0.toByte())
                    throw IOException("APK 运行库架构与发布资产不一致。")
            }
        }
    }
}
