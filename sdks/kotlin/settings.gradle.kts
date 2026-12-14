pluginManagement {
    plugins {
        id("com.android.library") version "9.2.0"
        id("org.jetbrains.kotlin.plugin.serialization") version "2.3.21"
    }
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositories {
        google()
        mavenCentral()
    }
}

rootProject.name = "korat-publisher-kotlin"
