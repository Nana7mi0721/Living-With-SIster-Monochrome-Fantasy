plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.lwsmf.remake"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.lwsmf.remake"
        minSdk = 26
        targetSdk = 36
        versionCode = providers.gradleProperty("lwsmfVersionCode").orElse("1").get().toInt()
        ndk.abiFilters += listOf("arm64-v8a")
    }

    androidResources.noCompress += listOf("pak", "lwsbin", "br")
    sourceSets.getByName("main") {
        assets.srcDir("build/injected/assets")
        jniLibs.srcDir("build/injected/jniLibs")
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

kotlin { jvmToolchain(17) }

dependencies {
    implementation("androidx.games:games-activity:3.0.5")
    implementation("androidx.appcompat:appcompat:1.7.1")
    implementation("androidx.activity:activity-ktx:1.10.1")
    implementation("androidx.core:core-ktx:1.16.0")
}
