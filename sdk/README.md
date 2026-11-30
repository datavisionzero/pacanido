# Pilot API compatibility

| Server candidate | HTTP contract | Sidecar schema | SDK | SDK version | Example runtime |
| --- | --- | --- | --- | --- | --- |
| 0.1.0-rc.1 | 1.0.0 | 1 | Swift | 0.1.0-rc.1 | Swift 6.2 |
| 0.1.0-rc.1 | 1.0.0 | 1 | Kotlin | 0.1.0-rc.1 | JVM 21 |
| 0.1.0-rc.1 | 1.0.0 | 1 | TypeScript | 0.1.0-rc.1 | Node 24 |
| 0.1.0-rc.1 | 1.0.0 | 1 | .NET | 0.1.0-rc.1 | .NET 10 |

The acceptance runner provisions a separate library for each SDK and grants a shared test provider and viewer explicit access. Both examples run against the selected Docker image over HTTP. The provider finds an unassigned file by OSHash and creates a video with an optimistic revision check. The viewer signs in, finds the new video, requests its version, reads a byte range and reports progress.

Run all eight examples with `sh tests/sdk-build.sh pacanido:0.1.0-rc.1` from the repository root. The generated release kit includes the per-SDK test results. Each client exposes server errors with their original machine-readable code.

For a configured local test server, set `PACANIDO_BASE_URL`, `PACANIDO_LIBRARY`, `PACANIDO_PROFILE`, `PACANIDO_OSHASH`, `PACANIDO_PROVIDER_KEY`, `PACANIDO_USERNAME` and `PACANIDO_PASSWORD`. Choose an unassigned file and a library whose selected profile is already registered. Run the provider first and the user example second.

| SDK | Provider example | User example |
| --- | --- | --- |
| Swift | `swift run --package-path sdk/swift examples provider` | `swift run --package-path sdk/swift examples user` |
| Kotlin | `gradle -p sdk/kotlin run --args=provider` | `gradle -p sdk/kotlin run --args=user` |
| TypeScript | `node sdk/typescript/examples.ts provider` | `node sdk/typescript/examples.ts user` |
| .NET | `dotnet run --project sdk/dotnet/examples -- provider` | `dotnet run --project sdk/dotnet/examples -- user` |
