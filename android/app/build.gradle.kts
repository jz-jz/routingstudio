plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("dev.flutter.flutter-gradle-plugin")
}

val splitPerAbi = providers.gradleProperty("split-per-abi").orNull.toBoolean()
val appVersion = Regex("""(?m)^version:[ \t]*(\d+\.\d+\.\d+)\+(\d+)[ \t]*\r?$""")
    .find(providers.fileContents(rootProject.layout.projectDirectory.file("../pubspec.yaml")).asText.get())
    ?: error("Expected a version and build number in pubspec.yaml.")
val releaseNoticeAssets = providers.gradleProperty("routingstudio-release-notice-assets")
val debugTlsFixture = providers.gradleProperty("routingstudio-ci-tls-fixture")

android {
    namespace = "com.routingstudio.routing_studio"
    compileSdk = 36
    ndkVersion = "28.2.13676358"

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    defaultConfig {
        applicationId = "com.routingstudio.routing_studio"
        minSdk = 29
        targetSdk = 36
        versionCode = appVersion.groupValues[2].toInt()
        versionName = appVersion.groupValues[1]
        ndk {
            if (!splitPerAbi) abiFilters.addAll(listOf("arm64-v8a", "x86_64"))
        }
    }

    packaging {
        jniLibs.useLegacyPackaging = true
    }

    debugTlsFixture.orNull?.let { location ->
        sourceSets.getByName("debug").apply {
            manifest.srcFile(rootProject.file("$location/AndroidManifest.xml"))
            res.srcDir(rootProject.file("$location/res"))
        }
    }
}

androidComponents {
    onVariants(selector().withBuildType("release")) { variant ->
        releaseNoticeAssets.orNull?.let { path ->
            variant.sources.assets?.addStaticSourceDirectory(rootProject.file(path).absolutePath)
        }
    }
}

kotlin {
    compilerOptions {
        jvmTarget = org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17
    }
}

flutter {
    source = "../.."
}
