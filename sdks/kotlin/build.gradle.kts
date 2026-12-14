plugins {
    id("com.android.library")
    id("org.jetbrains.kotlin.plugin.serialization")
}

android {
    namespace = "ai.korat.publisher"
    compileSdk = 36

    defaultConfig {
        minSdk = 26
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    api("io.modelcontextprotocol:kotlin-sdk-server:0.14.0")
    api("io.modelcontextprotocol:kotlin-sdk-client:0.14.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.11.0")
    api("org.jetbrains.kotlinx:kotlinx-serialization-json:1.11.0")
    testImplementation("junit:junit:4.13.2")
}

tasks.withType<Test>().configureEach {
    val fixture = layout.projectDirectory.file("../conformance/runbooks-v1.json")
    inputs.file(fixture)
    systemProperty("runbooksFixture", fixture.asFile.absolutePath)
}
