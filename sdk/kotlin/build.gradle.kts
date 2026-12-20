plugins {
    kotlin("jvm") version "2.2.21"
    kotlin("plugin.serialization") version "2.2.21"
    `java-library`
    `maven-publish`
}
group = "io.github.datavisionzero"
version = "0.1.0-rc.5"
repositories { mavenCentral() }
dependencies {
    api("org.jetbrains.kotlinx:kotlinx-serialization-json:1.9.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.10.2")
    testImplementation(kotlin("test-junit"))
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
}
java {
    sourceCompatibility = JavaVersion.VERSION_1_8
    targetCompatibility = JavaVersion.VERSION_1_8
    withSourcesJar()
}
kotlin {
    jvmToolchain(21)
    compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_1_8)
}
publishing {
    publications.create<MavenPublication>("sdk") { from(components["java"]) }
    repositories.maven { url = layout.buildDirectory.dir("repository").get().asFile.toURI() }
}
