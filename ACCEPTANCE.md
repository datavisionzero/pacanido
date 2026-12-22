# Release acceptance

## 0.6.0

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

The last command runs catalog, file, browser and SDK tests with normal scan timing. The file suite starts with `python3 tests/source-upgrade.py pacanido:metashare-first`, which uses the 0.5.1 image pinned by digest. Run individual groups by appending `catalog`, `files`, `browser` or `sdk`. The [Android consumer](sdk/README.md#android-and-android-tv) runs separately on a device or emulator. Keep real credentials and media out of these fixtures.

| Area | Acceptance criteria |
| --- | --- |
| Upgrade | Schema 27 upgrades on a disposable volume, with one pre-upgrade backup. Verify credentials, library priority, profile revisions, bindings, consent, cache, source links, match confidence, viewer data and the refreshed journal after two starts. Retired packages have no privileges or runtime. |
| Local playback | A new library creates a placeholder per file, including small files. Nested folders, search, byte ranges, playback progress, viewer isolation, backup and restore work. |
| Source matching | Only enabled sources can apply results. Test priority, distinct people and studios with equal names, version joins, protected artwork and offline reads. Only a completed publication can move or release a file. |
| Bound library | Published records, their references, artwork and profile revisions arrive automatically. A changed identity pauses the binding. Check opt-in observations and backoff. For an index binding verify one read per 50 matched IDs, including adoption after a restart. Local misses must cause no remote lookup. |
| HTTP clients | Version 3.0.0 matches the served OpenAPI document. Clients see generated and probable markers, including on journal updates. Provider grants allow reads and optional generated sprites. Retired editing routes are absent. |
| Retention | A video without a file stays out of playback lists. The admin preview and a matching confirmation are required for cleanup. A stale preview cannot remove a returning video. |
| SDKs | Swift, Kotlin, TypeScript and .NET can inspect a matched file, navigate a library, start playback and report progress. |

## Contribution API compatibility

On a draft 3 or draft 4 share, verify that a binding can install the published profile and obtain records with read proofs. Change the profile and a title on the share. The library must pick up both changes and keep the playback ID. A comparison of an unchanged record should require no new document. Test automatic match observations separately with Read and Confirm. Repeat the version checks for stable 1.x and reject unreviewed drafts before sending observations.

The [binding tests](tests/Pacanido.Tests/MetashareTests.cs) and [observation tests](tests/Pacanido.Tests/ObservationTests.cs) cover each accepted version and check refusal of draft 5. The [Metadata Source integration](tests/metadata-sources.py) exercises draft 4. Draft 4 removes the Editor's library comparison operation. The server does not call it.

## Local verification for 0.6.0

On 2026-12-22, all 363 .NET tests, the server integration checks above, both OpenAPI validators, the release pipeline tests and all four Docker acceptance groups passed. The file suite verified the schema 27 migration across two starts. A separate library created through the 0.5.1 HTTP API retained its provider key, source ID, video ID, both version IDs, favorite and rating after the upgrade. Refreshing the source with its stored credentials succeeded.

## Two-product verification

The [two-product test](tests/joint/README.md) passed against both disposable shares. Each run verified two matches, opt-in observations, the web player and a correction on the share.

| Metashare image | Contribution API | Matching mode |
| --- | --- | --- |
| `metashare:0.1.0-rc.3` | draft 3 | Remote lookup |
| 0.1.0-rc.4 at `42441cf551d324ee3b6c4833e91298fd12666bb1` | draft 4 | Local hash index |

A 0.6.0 development build passed both full 15-minute intervals against rc.4. The independent `python3 tests/metadata-sources.py --scheduled` check also passed with normal timing. After the fix for concurrent preview generation, both share runs passed again with the index interval shortened to 20 seconds in the disposable database. Withdrawal restored the placeholder with its favorite and rating.

For releases, also check the Test and Package release workflows for the chosen revision, both image architectures, the developer kit and checksums. Earlier [release reports](https://github.com/datavisionzero/pacanido/releases) and the [0.4.4 acceptance record](https://github.com/datavisionzero/pacanido/blob/9584cf3/ACCEPTANCE.md) document previous interfaces.
