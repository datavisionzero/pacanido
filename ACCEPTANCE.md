# Pilot acceptance record

Candidate **0.1.0-rc.1**, Linux x86-64, 30 November 2026. Acceptance uses a fresh SQLite database, read-only media and the public HTTP interfaces. The sample contains H.264/AAC in MP4 and VP9/Opus in WebM so a browser can choose a version it decodes.

| Area | Evidence and reproduction |
| --- | --- |
| Installation and administration | The Compose image creates its first administrator at the local console. The installation test provisions separate provider and viewer grants and signs into the React console in Chromium. A second browser test creates a library, viewer and provider through the console, reads the newly issued key and applies both grants (`sh tests/admin-browser.sh`). Run `PACANIDO_BROWSER_TEST=1 sh tests/restore-proxy.sh` after building the browser test image. |
| Independent provider | The Python provider waits for file stability, matches both OSHashes, creates one video with two versions and submits a JPEG preview. The test retrieves the uploaded bytes through the authorized media interface. |
| Direct Play and history | Two Chromium contexts sign in independently, play the WebM version and resume the same version after a seek and pause. The HTTP tests verify byte ranges, session revocation and replay of a progress report without double counting. |
| Demo | The visitor can stream a clip and create a playlist. Admin access is denied. A scheduled reset revokes the old session, clears demo progress and playlists, and preserves a regular user's playlist. Disabling demo rejects both the existing session and another sign-in. |
| Private playlists and shared metadata | A separate lifecycle test merges videos, preserves a zero-star rating and favorite, transfers playlist entries without changing their order, removes duplicate occurrences and verifies revoked library access. Run `PACANIDO_TEST_SCRIPT=tests/catalog-lifecycle.py sh tests/docker-playback.sh`. |
| Provider conflicts and sync | Integration tests exercise idempotent creation, stale ETag rejection, explicit zero/false/null, same-role credit data, frozen snapshot pages and incremental changes. |
| Portable data and media assets | The provider tests validate an import, commit staged artwork atomically, replay the original intent and export the catalog. The CLI test checks the export against the JSON Schema and compares the portrait and preview byte for byte. Run `PACANIDO_TEST_SCRIPT=tests/portable-tools.py sh tests/docker-playback.sh`. |
| Media processing | Tests read a generated sprite and an external subtitle, renew the stream, and check that both superseded URLs are denied. A separate `sh tests/file-identity.sh` verifies unique SHA-256 move detection and separation of replacement content from the missing version. |
| Account lifecycle | The device test confirms pairing, revokes one device and uses an administrator-issued recovery code. `sh tests/https.sh` checks TLS termination, secure session cookie attributes and CSRF enforcement. |
| Recovery | The restore test stops the server, archives its volume, restores a different volume, signs in again and checks the installation ID, catalog, playlist and resume position. An Nginx byte-range request completes the run. `python3 tests/migration.py` verifies a consistent pre-migration backup and refusal to write against a newer schema. |
| Developer compatibility | The release runner provisions four independent libraries and runs provider and playback examples for Swift, Kotlin, TypeScript and .NET against the same Docker image. The SDK table and standalone OpenAPI document identify the tested interface versions. |
| Release files | The release runner validates the sample hashes and schema, compares the running OpenAPI document with the checked-in contract, and exports the x86-64 image, developer kit and SHA-256 checksums. The ARM64 image is packaged separately. |

The acceptance artifacts and logs live in `dist/pilot`. Run `sh scripts/package-pilot.sh` for the x86-64 release and `sh scripts/package-arm64.sh` for the ARM64 archive. The ARM64 smoke check used BuildKit's emulator for FFprobe startup, .NET runtime discovery and first administrator creation. Physical ARM64 hardware and public registry publication are outside the pilot run.

## Release candidate 0.1.0-rc.2 — 2 December 2026

This candidate includes the administration and player UI updates, Bildfenster branding, Android-compatible Kotlin integration, and home HTTPS deployment instructions added since rc.1. SDK packages retain their independently published versions.

Fresh Linux x86-64 release validation passed Chromium administration (including mobile navigation), Direct Play and cross-device resume, demo reset and isolation, subtitles and sprites, device pairing and recovery, and backup/restore with reverse-proxy range playback. The separate HTTPS test passed secure cookies, CSRF enforcement and logout. ARM64 .NET runtime discovery and FFprobe startup passed under QEMU; physical ARM64 hardware was not tested.

Reproduce with `sh scripts/package-pilot.sh`, `sh tests/admin-browser.sh`, `sh tests/https.sh` and `sh scripts/package-arm64.sh`. The release attaches offline images for both architectures, the developer kit, the OpenAPI contract and SHA-256 manifests. Back up the entire stopped data volume before upgrading.
Provider and playback examples for .NET, TypeScript, Swift and Kotlin passed against the rc.2 image. The exported OpenAPI contract now includes the existing demoAdminPreview discovery field.

## Release candidate 0.1.0-rc.3 — 2 December 2026

Adds an administrator file browser with search, folder/status filters, pagination, hashes and direct previews of unassigned files. Cleanup previews confirmed-missing, unassigned entries, protects linked records and playback data, requires explicit confirmation, and rechecks the signed snapshot and filesystem before database-only deletion. The sync journal lookup index is now created automatically for large-library startup.

The isolated `sh tests/library-files.sh` checks authorization and CSRF, literal and hash search, pagination, byte-range previews, changed file content, cross-library isolation, protected references, stale previews, returning files, unavailable folders, FK integrity, tombstones and unchanged media. The fixture never mounts production data. `sh tests/library-files-browser.sh` exercises the end-to-end file browser and cleanup after a folder-root change; set `PACANIDO_BROWSER_ARTIFACTS` to retain desktop/mobile screenshots.

Validation passed on Linux x86-64: the new inventory/cleanup API suite and desktop/mobile browser flow (WebM playback, cancellation and confirmed cleanup), existing administration, HTTPS, playback/restore and all four SDK provider/player examples. ARM64 runtime discovery and FFprobe startup passed under emulation; physical ARM64 hardware was not tested. Cleanup is not run automatically during deployment.

## Release candidate 0.1.0-rc.4 — 2 December 2026

Adds provider library discovery with explicit writable grants and independent key validation, aggregate per-library scan/processing status, separate file-missing and folder-reachability flags, compact file-only snapshot/change responses, and exact external-ID record filters. Existing availability precedence and default sync responses remain compatible. Current file journal entries gain the independent flags once at startup; historical entries remain immutable. Start a fresh snapshot when adopting `view=hashes` after upgrading.

The release runner includes `sh tests/provider-status.sh`, `sh tests/provider-sync.sh` and `PACANIDO_TEST_SCRIPT=tests/record-external-ids.py sh tests/docker-playback.sh`. These cover invalid/revoked/rotated keys, valid keys without grants, read-only and cross-library access, scan failures and recovery, conservative timestamps, paused/pending/idle processing, missing files in offline folders, compact-response privacy, upgrade replay and restart idempotence, frozen snapshot pagination, filtered removals, cursor advancement, exact identity after renames, duplicate names and external-ID filter validation. All fixtures use disposable databases and media.

Linux x86-64 validation passed the new provider suites, existing file inventory/cleanup API and desktop/mobile browser flow, administration, HTTPS, playback and restore, and all eight provider/player examples across .NET, TypeScript, Swift and Kotlin. ARM64 .NET runtime discovery and FFprobe startup passed using the BuildKit QEMU emulator; physical ARM64 hardware was not tested. Back up the entire stopped data volume before deployment.

## Release candidate 0.1.0-rc.5 — 2 December 2026

A robustness and operations release. Behind a reverse proxy the server reads the client address from `X-Forwarded-For` when `PACANIDO_TRUSTED_PROXIES` names the proxy, so sign-in throttling applies per client instead of locking out everyone together. A file that cannot be analyzed is recorded as failed instead of stalling the processing queue; FFprobe output without `codec_name` or `codec_type` is accepted. Sprite sheets seek once per tile and no longer time out on long videos. The browser player keeps its session across reloads until sign-out.

The schema moves to version 11 (backup before upgrade; an older server refuses the database afterwards). It adds lookup indexes, a 90-day idle limit for sessions and compaction of sync journal entries older than 30 days: a provider cursor older than that returns `409 snapshot_required`. Snapshot paging and the watched filter are evaluated in SQLite, folder scans commit in batches, and an idle scanner polls every five seconds. Responses carry a content security policy and related headers; device-code requests are limited to 30 per minute and address. The server reports its version from the project file; `sh scripts/set-version.sh` updates the remaining references.

New in the release runner: `dotnet test tests/Pacanido.Tests` (analysis of unusual FFprobe output, OSHash, schema upgrade and refusal, journal compaction and cursor validity, session expiry, watched rule) and `sh tests/player-session.sh` (session kept across reload, return to sign-in after server-side revocation, sign-out, no content policy violations). `.github/workflows/test.yml` runs the unit, migration, API and Chromium suites on every push.

Linux x86-64 validation passed the release runner: unit tests, provider status, sync and external-ID suites, file inventory and cleanup with the desktop/mobile browser flow, player session, playback, demo, restore behind the reverse proxy, the unchanged OpenAPI contract, and all eight provider/player examples across .NET, TypeScript, Swift and Kotlin. Per-client throttling through Nginx was checked separately. Sprite generation was exercised with the 24-second sample only; a feature-length file was not tested. The ARM64 image is cross-built and was not run. Set `PACANIDO_TRUSTED_PROXIES` on existing proxy deployments and back up the entire stopped data volume before deployment.

## Release candidate 0.1.0-rc.6 — 6 December 2026

The optional discovery container publishes the LAN listener as `_pacanido._tcp` on a selected IPv4 interface. The release runner includes `sh tests/lan-discovery.sh`. On an isolated Docker network, a second container found the advertised name, resolved its address, port and TXT records, and retrieved the installation ID from the running backend at the discovered address. This test exercises the network contract used by Android TV.

## Release candidate 0.1.0-rc.7 — 6 December 2026

The playback acceptance fixture exercises studio browsing through the public HTTP API. With one recorded play, a studio named “Z played” appears first on a one-item page. A second viewer with no history sees the largest catalog first. The fixture checks the next page, both count fields, an empty studio, alphabetical order, and setting and clearing a viewer's favorite. It also checks that a second viewer sees no saved studios and an invalid feedback edit rolls back. Run `sh tests/docker-playback.sh pacanido:0.1.0-rc.7` on a fresh fixture. The database schema remains at version 11.
