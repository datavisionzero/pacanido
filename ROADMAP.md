# Metadata sources

The [vision](VISION.md#metadata-sources) describes the target experience. This roadmap covers consuming external metadata services. How people might share their own collections remains an open product decision.

## 1. Connect a service and match a file

- [x] Specify discovery, version checks, public and Bearer access, profile support, hash lookup, errors and example documents in a [v1 draft](contracts/metadata-source-v1.md).
- [x] Connect multiple endpoints without installing a package or restarting. Give each connection a stable owner, separate secret, library grants, priority, match history and failure handling. Restore them at startup.
- [x] Add source setup and removal to the console. Preserve plugin management, the HTTP lookup plugin, existing bookmarks and the file name fallback.
- [x] Send only supported hashes. Check the returned hash, confidence and profile before using the existing suggestion and import flow. Protect locks and keep local metadata on removal.
- [x] Test two sources, credential isolation, unsupported responses, review, automatic import, removal and restart.

Exit check: the same library can use two independent connections and a plugin. A failed or removed connection leaves the other sources usable.

## 2. Make the protocol easy to implement

- [x] Describe discovery and single-file lookup in [OpenAPI 3.1](contracts/metadata-source-v1.json). Validate examples against its JSON Schemas and the shared sidecar definitions.
- [x] Include [fixtures](examples/metadata-source/fixture.json), an [independent example service](examples/metadata-source/service.py) and a [conformance suite](tests/metadata-source-contract.py). Define compatibility, deprecation and release rules.
- [x] Add connection diagnostics, capability refresh, credential verification and profile revision checks. Accept services that offer only catalogs or search.
- [x] Keep the publisher's profile revision when a profile file is imported, so that minimum revisions mean the same on every server. Refuse rollbacks and conflicting definitions under one revision.
- [x] Add batch lookup with per-item results, request limits, cancellation, backoff and rate-limit handling. Define artwork downloads, size limits and credential boundaries.
- [x] Offer an explicit migration path for compatible HTTP lookup configurations. Keep custom templates working and preserve ownership and priorities.
- [x] Add a read-only, paginated catalog and search preview for people, studios and taxonomies.

The [integration test](tests/metadata-sources.py) exercises a 55-file scan with a 20-item limit, HTTP 429 and a single retryable item. It also checks protected artwork downloads from the example service.

## 3. Synchronize a local reference catalog

- [x] Define paginated snapshots and incremental changes with stable IDs, deletions, cursor expiry and recovery. Start with people and studios, then add taxonomies, videos, versions, hashes and optional images.
- [x] Store records separately from library entries. Scope access by source and library, track provenance and index names, external IDs and hashes.
- [x] Let administrators select collections, schedule updates, see progress and storage use, pause, resume and clear cached data. Test interrupted and repeated syncs, backups and removal.

The [integration test](tests/metadata-sources.py) checks a people-only source, pause and restart, scheduled changes, invalid pages, deletions, expired cursors, backup contents and removal. With the example service stopped it searches the local copy by name and hash and reads cached artwork. Unused records stay out of the library and playback.

## 4. Use sources in the editor

- [x] Search local and remote catalogs from the editor. Show provenance, portraits, matches and differences before selection.
- [x] Link or create a person, studio or category on use. Apply a video to an unmatched file, including credits and associations. Resolve duplicate names using source identity and external ID.
- [x] Preview updates and conflicts. Keep local corrections, locks and references through merges, upstream deletion and source removal. Test library isolation and concurrent edits.
- [x] Browse, search and synchronize [videos without a file version](contracts/metadata-source-v1.md#videos-without-a-file-version) together with matched ones. Use their metadata by hand. When the source adds the first version, keep the link and let a matching file join the linked library video.
- [x] Filter video searches by release date, live through an opt-in [service filter](contracts/metadata-source-v1.md#filter-videos-by-release-date) and in the synchronized local copy through an indexed date, for the native editor's search by a date from the file name.
- [x] Link every imported match to its source video, so later versions join the same library video, also when the file name plugin already gave the file a video. Let a source ask again about files without a match every week or month in remote lookup.

The [editor scenario](tests/metadata-sources.py) checks live review, offline video selection, atomic saves, duplicate names, reuse on a second video, explicit updates, stale revisions, library isolation, merges and removal. The built-in web editor uses an [optional administration extension](contracts/editor-sources.md). The published native editor contract remains compatible.

## 5. Match locally and offline

- [x] Offer local hash index matching, selective record fetch and complete offline copies per library. Explain exactly which requests leave the server for each mode.
- [x] Handle conflicting hashes, duplicate versions, missing algorithms and stale indexes. Recheck eligible files after sync without bypassing priority or locks.
- [x] Test on a disconnected server and verify that local comparison sends no hashes and offline matching makes no network requests.

The [integration test](tests/metadata-sources.py) matches the same file in separate libraries, records each outgoing request and repeats the offline import after restarting with the service unreachable. It verifies cached artwork, stale suggestions, conflicting versions, priority and locks. A further scenario links a library video to a catalog video without versions, then syncs its first version and accepts the hash match into the linked, locked video. The [protocol guide](contracts/metadata-source-v1.md#local-matching-and-selective-fetch) describes the optional index and video fetch. See [matching modes](README.md#metadata-sources) for setup and privacy.
