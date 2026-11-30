plugins {
    id("com.android.application") version "8.11.1"
    kotlin("android") version "2.2.21"
}
android {
    namespace = "pacanido.test"
    compileSdk = 35
    defaultConfig {
        minSdk = 21
        targetSdk = 35
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }
}
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_1_8) }
dependencies {
    implementation("io.github.datavisionzero:pacanido-client:0.1.0-rc.3")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.10.2")
    androidTestImplementation("junit:junit:4.13.2")
}
