# Clients for server API 3.0.0

For server 0.5.1, use the SDK sources in the developer kit or this checkout for the [new HTTP contract](../contracts/README.md). Previously published clients target an earlier contract. The [sidecar schema](../contracts/sidecar-v1.schema.json) stays at version 1.

| SDK | Source package | Example runtime |
| --- | --- | --- |
| Swift | Current checkout | Swift 6.2 |
| Kotlin | 0.1.0-rc.5 | JVM 21, Android API 30 or later for the device test |
| TypeScript | 0.1.0-rc.4 | Node 24 |
| .NET | 0.1.0-rc.3 | .NET 10 |

All four clients expose `hasShare` on libraries and `generated` and `matchConfidence` on videos and versions. Show a placeholder for a generated video, mark probable matches until they become exact, and allow null confidence. Default to folders when `hasShare` is false. Use the directory listing to navigate and filter videos by `directory` and `includeSubdirectories`. Keep the empty path for the root distinct from an omitted filter. See [browsing and playback](../contracts/README.md#browsing-and-playback).

Run `sh tests/sdk-build.sh pacanido:metashare-first` after building the [server image](../README.md#install-pacanido). The acceptance runner creates a separate library for each SDK and matches the sample through a Metadata Source. The provider example reads the file by OSHash and verifies the video. The viewer signs in, checks folders and match markers, requests a playback range and reports progress. All clients preserve machine-readable error codes.

For an existing server, use a library containing the sample *Signal study* with an exact match, a read-only provider key and an authorized viewer. Set `PACANIDO_BASE_URL`, `PACANIDO_LIBRARY`, `PACANIDO_OSHASH`, `PACANIDO_PROVIDER_KEY`, `PACANIDO_USERNAME` and `PACANIDO_PASSWORD`.

| SDK | Provider example | User example |
| --- | --- | --- |
| Swift | `swift run --package-path sdk/swift examples provider` | `swift run --package-path sdk/swift examples user` |
| Kotlin | `gradle -p sdk/kotlin :examples:run --args=provider` | `gradle -p sdk/kotlin :examples:run --args=user` |
| TypeScript | `node sdk/typescript/examples.ts provider` | `node sdk/typescript/examples.ts user` |
| .NET | `dotnet run --project sdk/dotnet/examples -- provider` | `dotnet run --project sdk/dotnet/examples -- user` |

## Android and Android TV

Run `gradle -p sdk/kotlin publish` with JDK 21. Copy the contents of `sdk/kotlin/build/repository/` into `vendor/pacanido-maven/` at the root of your Android project. Add the local Maven repository alongside your existing repositories in `settings.gradle.kts`:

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

In the app module's `build.gradle.kts`, add `implementation("io.github.datavisionzero:pacanido-client:0.1.0-rc.5")` under `dependencies`. The repository includes the JAR, sources and Gradle/Maven dependency metadata. Gradle resolves OkHttp and Kotlin serialization transitively. The test consumer uses Kotlin 2.2.21.

Declare `android.permission.INTERNET` in the app manifest. Pass the paired device's `access_token` to the client. Use `requestSuspending` and `loginSuspending` from a coroutine. Cancelling its Job cancels the OkHttp call, including an in-progress response read. The synchronous `request` and `login` methods remain available for worker threads. Call `close()` after the final request. Use the following functions inside a coroutine scope.

```kotlin
val client = pacanido.Client(java.net.URI(serverUrl), deviceAccessToken)
val libraries = client.libraries()
val root = client.directories(libraryId)
val videos = client.videos(libraryId, directory = root.path, includeSubdirectories = true)
val playback = client.requestSuspending("POST", "/api/media/libraries/$libraryId/files/$fileId/play")
```

The instrumented consumer in `sdk/kotlin/android-test` resolves the Maven publication, lists the viewer's granted library, reads a range from the returned playback URL and checks the server's authentication error code. To reproduce with Docker, Gradle 8.13, JDK 21, Android SDK 35 and a connected API 30 emulator, run:

```sh
gradle -p sdk/kotlin publish
PACANIDO_TEST_SCRIPT=tests/android-sdk.py sh tests/docker-playback.sh pacanido:metashare-first
```
