pluginManagement { repositories { google(); mavenCentral(); gradlePluginPortal() } }
dependencyResolutionManagement {
    repositories {
        exclusiveContent {
            forRepository { maven { url = uri("../build/repository") } }
            filter { includeGroup("io.github.datavisionzero") }
        }
        google()
        mavenCentral()
    }
}
rootProject.name = "android-sdk-consumer"
