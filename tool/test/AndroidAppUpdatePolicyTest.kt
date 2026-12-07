package com.routingstudio.routing_studio

import java.io.File
import java.net.URL
import java.nio.file.Files
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream

internal fun checkAndroidAppUpdatePolicy() {
    var checked = 0
    fun rejects(action: () -> Unit) { check(runCatching(action).isFailure); checked++ }
    check(UpdateReleasePolicy.version("3.10.0") > UpdateReleasePolicy.version("3.9.9")); checked++
    check(UpdateReleasePolicy.version("9999.9999.9999") > UpdateReleasePolicy.version("9999.9999.9998")); checked++
    for (value in listOf("03.6.0", "3.06.0", "3.6", "3.6.0-beta", "v3.6.0", "3.6.0+18", "10000.0.0", "3.6.0\n"))
        rejects { UpdateReleasePolicy.version(value) }
    for (url in listOf("https://api.github.com/repos/jz-jz/routingstudio/releases/latest",
        "https://github.com/jz-jz/routingstudio/releases/download/v3.7.0/a.apk",
        "https://release-assets.githubusercontent.com/a?token=opaque")) {
        UpdateReleasePolicy.checkUrl(URL(url)); checked++
    }
    for (url in listOf("http://github.com/a", "https://github.com.evil.test/a", "https://user@github.com/a",
        "https://github.com:444/a", "https://objects.githubusercontent.com/a#fragment", "file:///tmp/update.apk"))
        rejects { UpdateReleasePolicy.checkUrl(URL(url)) }
    val name = "RoutingStudio-3.7.0-Android-arm64-v8a.apk"
    val asset = UpdateReleasePolicy.assetUrl("v3.7.0", name)
    check(asset.toString() == "https://github.com/jz-jz/routingstudio/releases/download/v3.7.0/$name"); checked++
    rejects { UpdateReleasePolicy.assetUrl("v3.7.0-beta", name) }
    rejects { UpdateReleasePolicy.assetUrl("v3.7.0", "../../update.apk") }
    rejects { UpdateReleasePolicy.assetUrl("v3.7.0", "RoutingStudio-3.7.1-Android-arm64-v8a.apk") }
    val hash = "A1".repeat(32)
    check(UpdateReleasePolicy.checksum("$hash  $name\n", name) == hash.lowercase()); checked++
    check(UpdateReleasePolicy.checksum("$hash *$name\r\n", name) == hash.lowercase()); checked++
    for (text in listOf("$hash  other.apk", "$hash  $name\n$hash  $name", "a1  $name", "$hash  ../$name"))
        rejects { UpdateReleasePolicy.checksum(text, name) }
    fun apk(abi: String, machine: Int, missingFlutter: Boolean = false): File {
        val file = Files.createTempFile("routingstudio-update-policy-", ".apk").toFile()
        ZipOutputStream(file.outputStream()).use { zip ->
            for (library in if (missingFlutter) listOf("libapp.so") else listOf("libapp.so", "libflutter.so")) {
                val header = ByteArray(20)
                header[0] = 0x7f; header[1] = 'E'.code.toByte(); header[2] = 'L'.code.toByte(); header[3] = 'F'.code.toByte()
                header[4] = 2; header[5] = 1; header[16] = 3; header[18] = machine.toByte()
                zip.putNextEntry(ZipEntry("lib/$abi/$library")); zip.write(header); zip.closeEntry()
            }
        }
        return file
    }
    UpdateReleasePolicy.verifyNativeAbi(apk("arm64-v8a", 183), "arm64-v8a"); checked++
    UpdateReleasePolicy.verifyNativeAbi(apk("x86_64", 62), "x86_64"); checked++
    rejects { UpdateReleasePolicy.verifyNativeAbi(apk("arm64-v8a", 62), "arm64-v8a") }
    rejects { UpdateReleasePolicy.verifyNativeAbi(apk("x86_64", 62), "arm64-v8a") }
    rejects { UpdateReleasePolicy.verifyNativeAbi(apk("arm64-v8a", 183, missingFlutter = true), "arm64-v8a") }
    rejects { UpdateReleasePolicy.verifyNativeAbi(apk("arm64-v8a", 183), "armeabi-v7a") }
    println("Android update release policy: $checked checks passed.")
}
