plugins {
    id("com.android.library") version "8.6.1"
    id("org.jetbrains.kotlin.android") version "2.1.21"
}

val godotLibAarProp = providers.gradleProperty("godotLibAar").orNull
    ?: System.getenv("GODOT_ANDROID_LIB_AAR")
val godotLibAarFile = godotLibAarProp?.let { file(it) }
    ?: file("libs/godot-lib.template_release.aar")

android {
    namespace = "com.lwsmf.remake.importer"
    compileSdk = 36
    buildToolsVersion = "36.1.0"

    defaultConfig {
        minSdk = 24
        consumerProguardFiles("consumer-rules.pro")
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    buildFeatures {
        buildConfig = false
    }

    lint {
        abortOnError = false
    }
}

dependencies {
    if (!godotLibAarFile.isFile) {
        throw GradleException(
            "Missing Godot Android AAR (${godotLibAarFile.path}). Pass -PgodotLibAar=/path/to/godot-lib.template_release.aar."
        )
    }
    compileOnly(files(godotLibAarFile))
    compileOnly("androidx.core:core-ktx:1.15.0")

    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
}
