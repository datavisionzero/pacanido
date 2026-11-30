plugins {
    kotlin("jvm") version "2.2.21"
    application
}
version = "0.1.0-rc.1"
repositories { mavenCentral() }
dependencies { implementation("org.jetbrains.kotlinx:kotlinx-serialization-json:1.9.0") }
kotlin { jvmToolchain(21) }
application { mainClass.set("pacanido.ExamplesKt") }
