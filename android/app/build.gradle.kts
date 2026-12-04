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
val releaseCorePath = providers.gradleProperty("routingstudio-release-core")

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

    sourceSets.getByName("main").java.srcDir(rootProject.file("engines/mihomo/android"))

    packaging {
        jniLibs.useLegacyPackaging = true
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

fun routingCore(variant: String) = files(providers.provider {
    val path = if (variant == "release") releaseCorePath.orNull else null
    rootProject.file(path ?: "../build/routingstudio-mihomo-$variant.aar").also { artifact ->
        check(artifact.isFile) {
            "Missing ${artifact.name}. Build the matching Android core first (see README)."
        }
    }
})

dependencies {
    debugImplementation(routingCore("dev"))
    add("profileImplementation", routingCore("dev"))
    releaseImplementation(routingCore("release"))
}

flutter {
    source = "../.."
}
