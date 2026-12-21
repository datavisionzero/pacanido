# Release acceptance

## 0.5.1

Use a fresh server data volume, the committed samples and the actual image under test. Run the server checks from the repository root with .NET 10, FFmpeg, FFprobe, Docker, Python 3, `jsonschema` and `openapi-spec-validator` available.

```sh
dotnet test tests/Pacanido.Tests
python3 tests/migration.py
python3 tests/catalog-extensions.py
python3 tests/discovery-advertiser.py
python3 tests/metadata-sources.py
python3 -m openapi_spec_validator contracts/metadata-source-v1.json
python3 -m openapi_spec_validator contracts/openapi-v1.json
python3 tests/metadata-source-contract.py
python3 tests/release-pipeline.py
docker build -t pacanido:metashare-first .
sh tests/openapi.sh pacanido:metashare-first /tmp/pacanido-openapi.json
sh tests/acceptance.sh pacanido:metashare-first
```

The last command runs catalog, file, browser and SDK tests with normal scan timing. Run individual groups by appending `catalog`, `files`, `browser` or `sdk`. The [Android consumer](sdk/README.md#android-and-android-tv) runs separately on a device or emulator. Keep real credentials and media out of these fixtures.

| Area | Acceptance criteria |
| --- | --- |
| Local playback | A new library creates a placeholder per file, including small files. Nested folders, search, byte ranges, playback progress, viewer isolation, backup and restore work. |
| Source matching | Only enabled sources can apply results. Test priority, distinct people and studios with equal names, version joins, protected artwork and offline reads. Only a completed publication can move or release a file. |
| Bound library | Published records, their references, artwork and profile revisions arrive automatically. A changed identity pauses the binding. Check opt-in observations and backoff. For an index binding verify one read per 50 matched IDs, including adoption after a restart. Local misses must cause no remote lookup. |
| HTTP clients | Version 3.0.0 matches the served OpenAPI document. Clients see generated and probable markers, including on journal updates. Provider grants allow reads and optional generated sprites. Retired editing routes are absent. |
| Retention | A video without a file stays out of playback lists. The admin preview and a matching confirmation are required for cleanup. A stale preview cannot remove a returning video. |
| SDKs | Swift, Kotlin, TypeScript and .NET can inspect a matched file, navigate a library, start playback and report progress. |

## Contribution API compatibility

On a draft 3 or draft 4 share, verify that a binding can install the published profile and obtain records with read proofs. Change the profile and a title on the share. The library must pick up both changes and keep the playback ID. A comparison of an unchanged record should require no new document. Test automatic match observations separately with Read and Confirm. Repeat the version checks for stable 1.x and reject unreviewed drafts before sending observations.

The [binding tests](tests/Pacanido.Tests/MetashareTests.cs) and [observation tests](tests/Pacanido.Tests/ObservationTests.cs) cover each accepted version and check refusal of draft 5. The [Metadata Source integration](tests/metadata-sources.py) exercises draft 4. Draft 4 removes the Editor's library comparison operation. The server does not call it.

## Two-product verification

The [two-product test](tests/joint/README.md) passed on the 0.5.1 build from `fcf3d92` with the server version updated. Both runs verified two matches, opt-in observations, the web player and a correction on a disposable share.

| Metashare image | Contribution API | Matching mode |
| --- | --- | --- |
| `metashare:0.1.0-rc.3` | draft 3 | Remote lookup |
| Local 0.1.0-rc.4 build from [`0205326`](https://github.com/datavisionzero/pacanido-metashare/commit/020532689a83dcdeb8bb1e1cfe3d3c061c365ada) | draft 4 | Local hash index |

The rc.4 run advanced the next index update to 20 seconds in the disposable server database. Withdrawal restored the placeholder with its favorite and rating. The [earlier run on server `61fe62a`](https://github.com/datavisionzero/pacanido-metashare/blob/020532689a83dcdeb8bb1e1cfe3d3c061c365ada/docs/verification/Metashare-First.md#transition-from-draft-3-to-draft-4) used both full 15-minute intervals.

For releases, also check the Test and Package release workflows for the chosen revision, both image architectures, the developer kit and checksums. Earlier [release reports](https://github.com/datavisionzero/pacanido/releases) and the [0.4.4 acceptance record](https://github.com/datavisionzero/pacanido/blob/9584cf3/ACCEPTANCE.md) document previous interfaces.
