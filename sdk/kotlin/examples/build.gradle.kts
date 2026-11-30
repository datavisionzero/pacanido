plugins {
    kotlin("jvm")
    application
}
repositories { mavenCentral() }
dependencies { implementation(project(":")) }
kotlin { jvmToolchain(21) }
application { mainClass.set("pacanido.ExamplesKt") }
