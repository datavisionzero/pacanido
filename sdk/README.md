# Pilot API compatibility

| Server candidate | HTTP contract | Sidecar schema | SDK | SDK version | Example runtime |
| --- | --- | --- | --- | --- | --- |
| 0.1.0-rc.11 | 1.2.0 | 1 | Swift | 0.1.0-rc.2 | Swift 6.2 |
| 0.1.0-rc.11 | 1.2.0 | 1 | Kotlin | 0.1.0-rc.4 | JVM 21, Android API 30 |
| 0.1.0-rc.11 | 1.2.0 | 1 | TypeScript | 0.1.0-rc.2 | Node 24 |
| 0.1.0-rc.11 | 1.2.0 | 1 | .NET | 0.1.0-rc.2 | .NET 10 |

The acceptance runner provisions a separate library for each SDK and grants a shared test provider and viewer explicit access. Both examples run against the selected Docker image over HTTP. The provider finds an unassigned file by OSHash and creates a video with an optimistic revision check. The viewer signs in, finds the new video, requests its version, reads a byte range and reports progress.

Run all eight examples with `sh tests/sdk-build.sh pacanido:0.1.0-rc.11` from the repository root. The generated release kit includes the per-SDK test results. Each client exposes server errors with their original machine-readable code.

For a configured local test server, set `PACANIDO_BASE_URL`, `PACANIDO_LIBRARY`, `PACANIDO_PROFILE`, `PACANIDO_OSHASH`, `PACANIDO_PROVIDER_KEY`, `PACANIDO_USERNAME` and `PACANIDO_PASSWORD`. Choose an unassigned file and a library whose selected profile is already registered. Run the provider first and the user example second.

| SDK | Provider example | User example |
| --- | --- | --- |
| Swift | `swift run --package-path sdk/swift examples provider` | `swift run --package-path sdk/swift examples user` |
| Kotlin | `gradle -p sdk/kotlin run --args=provider` | `gradle -p sdk/kotlin run --args=user` |
| TypeScript | `node sdk/typescript/examples.ts provider` | `node sdk/typescript/examples.ts user` |
| .NET | `dotnet run --project sdk/dotnet/examples -- provider` | `dotnet run --project sdk/dotnet/examples -- user` |

## Android and Android TV

Download [kotlin-maven.zip from the Kotlin SDK release](https://github.com/datavisionzero/pacanido/releases/download/kotlin-v0.1.0-rc.4/kotlin-maven.zip) and extract its contents into `vendor/pacanido-maven/` at the root of your Android project. Add the local Maven repository alongside your existing repositories in `settings.gradle.kts`:

```kotlin
dependencyResolutionManagement {
    repositories {
        google()
        mavenCentral()
        exclusiveContent {
            forRepository { maven { url = uri("vendor/pacanido-maven") } }
            filter { includeGroup("io.github.datavisionzero") }
        }
    }
}
```

In the app module's `build.gradle.kts`, add `implementation("io.github.datavisionzero:pacanido-client:0.1.0-rc.4")` under `dependencies`. The repository includes the JAR, sources and Gradle/Maven dependency metadata. Gradle resolves OkHttp and Kotlin serialization transitively. The test consumer uses Kotlin 2.2.21.

Declare `android.permission.INTERNET` in the app manifest. Pass the paired device's `access_token` to the client. Use `requestSuspending` and `loginSuspending` from a coroutine. Cancelling its Job cancels the OkHttp call, including an in-progress response read. The synchronous `request` and `login` methods remain available for worker threads. The following calls can run directly inside a screen's coroutine scope:

```kotlin
val client = pacanido.Client(java.net.URI(serverUrl), deviceAccessToken)
val libraries = client.requestSuspending("GET", "/api/media/libraries")
val playback = client.requestSuspending("POST", "/api/media/libraries/$libraryId/files/$fileId/play")
```

The instrumented consumer in `sdk/kotlin/android-test` resolves the Maven publication, lists the viewer's granted library, reads a range from the returned playback URL and checks the server's authentication error code. To reproduce with Docker, Gradle 8.13, JDK 21, Android SDK 35 and a connected API 30 emulator, run:

```sh
gradle -p sdk/kotlin publish
PACANIDO_TEST_SCRIPT=tests/android-sdk.py sh tests/docker-playback.sh ghcr.io/datavisionzero/pacanido:0.1.0-rc.11
```
