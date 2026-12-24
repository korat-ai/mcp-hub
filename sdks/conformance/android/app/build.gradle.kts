plugins {
    id("com.android.application") version "9.2.0"
    id("org.jetbrains.kotlin.plugin.serialization") version "2.3.21"
}

android {
    namespace = "ai.korat.conformance.android"
    compileSdk = 36
    buildToolsVersion = "36.0.0"

    defaultConfig {
        applicationId = "ai.korat.conformance.android"
        minSdk = 26
        targetSdk = 36
    }

    buildTypes {
        getByName("release") {
            isMinifyEnabled = false
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    // The control app can be built without the SDK to verify the APK inspection.
    if (!providers.gradleProperty("conformanceWithoutSdk").isPresent) {
        implementation(files("libs/publisher.aar"))
    }
    implementation("io.modelcontextprotocol:kotlin-sdk-server:0.14.0")
    implementation("io.modelcontextprotocol:kotlin-sdk-client:0.14.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.11.0")
    implementation("org.jetbrains.kotlinx:kotlinx-serialization-json:1.11.0")
}
