# Metadata Source API v1 draft

Run a metadata service that pacanido can query over HTTPS. Implement discovery and at least one of hash lookup, catalog browsing, search or synchronization. To manage an existing pacanido library from your application, see the [Provider API](README.md#provider-workflow).

The [OpenAPI 3.1 document](metadata-source-v1.json) references the shared [sidecar definitions](sidecar-v1.schema.json). Keep both JSON files in the same directory. See [protocol release notes](#protocol-release-notes) for the draft supported by each server release.

## Getting started in 5 minutes

[Run the Python example](../examples/metadata-source/README.md) to try all modules, or implement these two endpoints in your own service. For a base URL of `https://metadata.example/api/`, the first request goes to `https://metadata.example/api/v1/capabilities`.

**1. Advertise a public OSHash lookup.** Return HTTP 200 and this JSON from `GET v1/capabilities`.

```json
{
  "apiVersion": "1",
  "name": "Signal lookup",
  "authentication": "none",
  "profiles": ["*"],
  "capabilities": ["hashLookup"],
  "hashAlgorithms": ["oshash"]
}
```

**2. Identify one file.** Accept `POST v1/lookup` with a JSON body. This request contains the [OSHash](#calculate-oshash) of the [sample MP4](../samples/library/signal-320.mp4).

```json
{"hashes":{"oshash":"e1cd9aff5da0dca5"}}
```

Return HTTP 404 for an unknown hash. For the sample return HTTP 200 with a title, a stable video ID and one version that echoes the matching hash.

```json
{
  "confidence": "exact",
  "document": {
    "schemaVersion": "1",
    "video": {"id": "signal", "title": "Signal study"},
    "versions": [{"hashes": {"oshash": "e1cd9aff5da0dca5"}}]
  }
}
```

**3. Try it in pacanido.** Add the sample MP4 to a test library, then open **Metadata sources → Add source → Connect an API source**. Enter your base URL, select the library and choose **Remote lookup**. After scanning, look for *Signal study* in **Catalog → Videos**. See the [example walkthrough](../examples/metadata-source/README.md#connect-pacanido) for Docker and local setup.

**For a protected service**, set `authentication` to `bearer` and give the administrator a service key to enter in **API key**. Require the Authorization header even on the first request. Set `METADATA_SOURCE_KEY` in your shell and substitute your own discovery URL in this command.

```sh
curl -fsS -H "Authorization: Bearer $METADATA_SOURCE_KEY" https://metadata.example/api/v1/capabilities
```

### Choose additional capabilities

| What users can do | What your service advertises |
| --- | --- |
| Preview a single collection in the administration console | [`catalog` or `search`](#browse-and-search) with `collections`, for example `["people"]`. Either can stand alone. |
| Identify multiple files per request | [`batchLookup`](#look-up-a-batch) alongside `hashLookup` |
| Search a local reference catalog | [`sync`](#synchronize-a-collection) with the desired `syncCollections` |
| Match locally and fetch only the selected video by ID | [`sync` with `hashIndex` and `videoFetch`](#local-matching-and-selective-fetch) |
| Match and import offline | [`sync` with `videos`](#local-matching-and-selective-fetch), including versions and associations |
| Display covers or portraits | [`artwork`](#artwork) with image IDs in the records |
| Find a video before anyone has a file of it | [`catalog`, `search` or `sync`](#videos-without-a-file-version) with `videos` and an empty `versions` array |
| Find videos released on a day or in a date range | [`filters`](#filter-videos-by-release-date) with `{"videos":["publishedOn"]}` alongside `catalog` or `search` |

Both local matching modes work independently of `hashLookup`. [Check your implementation](#implement-and-test-a-service) against the sample data before sharing your base URL.

## Transport and access

The administrator supplies a base URL, for example `https://metadata.example/api/`. Append paths under this base, retaining any path prefix. A trailing slash on the base is optional. Use HTTPS. For local development pacanido also allows loopback HTTP. Credentials, query strings and fragments are excluded from the base URL. Clients do not follow redirects or share cookies between sources.

Use UTF-8 JSON with case-sensitive member names. A public service accepts anonymous requests. A protected service requires `Authorization: Bearer <key>` on every operation, including discovery, and returns HTTP 401 or 403 for invalid credentials. Keys contain 1–4000 printable ASCII characters without spaces. Keep keys out of response bodies, URLs and logs.

## Discover a service

`GET v1/capabilities` returns HTTP 200 with a response of up to 64 KiB.

```json
{
  "apiVersion": "1",
  "name": "Signal archive",
  "authentication": "none",
  "capabilities": ["hashLookup", "batchLookup", "catalog", "search", "artwork", "sync", "videoFetch"],
  "maxBatchSize": 50,
  "syncCollections": ["people", "studios", "videos", "hashIndex"],
  "collections": ["people", "studios"],
  "hashAlgorithms": ["oshash", "sha256"],
  "profiles": ["*"]
}
```

Required fields are `apiVersion` (the string `"1"`), `name` (1–100 characters), `authentication` (`none` or `bearer`), `capabilities` and `profiles`. Unknown capabilities are ignored. A service can offer a single collection without any lookup support.

| Capability | Additional fields | Operation |
| --- | --- | --- |
| `hashLookup` | `hashAlgorithms` including `oshash` or `sha256` | `POST v1/lookup` |
| `batchLookup` | Requires `hashLookup` and `maxBatchSize` from 2 through 100 | `POST v1/lookup/batch` |
| `catalog` | `collections` | `POST v1/catalog` |
| `search` | `collections` | `POST v1/search` |
| `sync` | `syncCollections` | `POST v1/sync` |
| `videoFetch` | Requires `sync` with `hashIndex` | `POST v1/video` |
| `artwork` | Opaque image IDs in records | `GET v1/artwork/{id}` |

The optional `filters` object lists, per collection, the filters that `catalog` and `search` accept, for example `{"videos":["publishedOn"]}`. Unknown collections and filter names are ignored. See [filter videos by release date](#filter-videos-by-release-date).

List 1–100 supported profile IDs of up to 100 characters each. Use `["*"]` for standard fields that work with every profile. For profile-dependent fields list the actual profile ID. The optional `profileRevisions` object maps advertised IDs to minimum positive integer revisions, for example `{"org.example.film":2}`. The client checks the local profile when enabling a library, switching profiles and refreshing a service. A document can also require a minimum `profileRevision` with its `profileId`. Both requirements must be met. Imports use the current compatible local revision. A service never changes an installed profile through these values.

### Profile revisions

A revision requirement refers to the profile file that the administrator installed. Publish the file with a `publisherRevision`, a positive whole number up to 2^53−1 that you raise with each published change of the profile ID, for example `{"id":"org.example.archive","name":"Archive","publisherRevision":3,"definition":{"labels":{"videos.title":"Title"}}}`.

For this file, discovery can require `"profileRevisions": {"org.example.archive": 3}` and a document can carry `"profileId": "org.example.archive", "profileRevision": 3`. A new pacanido installation that imports the file can connect and import at once, although its own revision counter for the profile starts at 1.

- The client compares requirements with the installed `publisherRevision`. For a profile installed without one, it compares its local revision, which counts the changes made on that server and so cannot be relied on across servers.
- Keep one publisher and one history per profile ID. Anyone who redistributes the file keeps its number unchanged. An independent, incompatible variant needs a new ID.
- The same publisher revision always names the same definition. The client refuses a file whose revision is lower than the installed one, a different definition under the installed revision, and a file without a revision that would change a profile installed with one. Skipped numbers are fine. Name and description are not part of the revision.
- A failed check names the profile, the required and the installed revision. The administrator updates the profile under **System → Profiles** and then verifies and refreshes the service. The active configuration stays as it was until then.
- pacanido supports `publisherRevision` from 0.1.0-rc.27. Older servers ignore the field and compare their local counter, so raise requirements above 1 only once your users run 0.1.0-rc.27 or later.

Discovery is cached so the server can start offline. **Verify and refresh** checks access and refreshes the cache. A replacement key is verified before it is saved. Incompatible changes leave the last configuration intact. If the service drops a matching capability, switch affected libraries to reference only before refreshing.

## Calculate OSHash

Start with the file size in bytes. Read the first and last 65,536 bytes as unsigned 64-bit little-endian integers and add them to the size, wrapping modulo 2⁶⁴. Format the result as 16 lowercase hexadecimal digits, including leading zeros. pacanido skips OSHash for files smaller than 131,072 bytes.

| Test file | Bytes | OSHash |
| --- | ---: | --- |
| [signal-320.mp4](../samples/library/signal-320.mp4) | 672100 | `e1cd9aff5da0dca5` |
| [signal-480.webm](../samples/library/signal-480.webm) | 1267803 | `875f31b11a0ff60a` |

The [sample manifest](../samples/manifest.json) also includes the SHA-256 digests. The [example service](../examples/metadata-source/service.py) recognizes only the MP4.

## Look up one file

`POST v1/lookup` takes a JSON object with the intersection of available and supported hashes. OSHash is 16 lowercase hexadecimal digits and SHA-256 is 64. If the intersection is empty the client skips the request. The client sends no paths, file names, media bytes, library IDs or user details.

```json
{"hashes":{"oshash":"e1cd9aff5da0dca5"}}
```

Return HTTP 404 for an unknown file. For a match return HTTP 200 with a response of up to 2 MiB.

```json
{
  "confidence": "exact",
  "note": "Known version of the sample clip",
  "document": {
    "schemaVersion": "1",
    "video": {"id": "v1", "title": "Signal study"},
    "people": [{"id": "p1", "name": "Signal operator"}],
    "credits": [{"videoId": "v1", "personId": "p1", "role": "Director"}],
    "studios": [{"id": "s1", "name": "Signal works"}],
    "associatedIds": ["s1"],
    "versions": [{"hashes": {"oshash": "e1cd9aff5da0dca5"}, "versionLabel": "320 px"}]
  }
}
```

- `confidence` is required. Use `exact` for an established identification and `probable` for a likely one. The server applies either and marks the latter for viewers. An optional `note` can explain the match. The library's source order controls replacement. A match can take over a generated placeholder, an unowned video or a video owned by a lower-priority source. The server retries outranked matches when the order changes. People and studios are identified by their source link or a unique external ID. A name alone never establishes their identity.
- The document uses the video, record and association fields of [sidecar v1](sidecar-v1.schema.json) with a lookup-specific envelope. Supply a title and exactly one version. Its nonempty `hashes` must be a subset of the submitted hashes with identical values. Omit file paths. The client discards any returned paths and binds the result to the file it queried.
- Standard fields can omit profile ID and revision. Custom fields, codes and external IDs require an advertised `profileId` matching the library. The server validates imports against the library's current profile revision. The client ignores arbitrary asset URLs.

## Look up a batch

When both lookup modes are available the client uses `POST v1/lookup/batch`, even for a final batch of one. Send 1 through `maxBatchSize` items from one library, with a unique integer `id` from 0 to 99 for each item. IDs are local to the request. Limit request bodies to 64 KiB.

```json
{"items":[{"id":0,"hashes":{"oshash":"e1cd9aff5da0dca5"}},{"id":1,"hashes":{"oshash":"0000000000000000"}}]}
```

Return HTTP 200 with up to 8 MiB. Include one result per submitted ID in any order. A `match` carries a complete single-file response. Use `missing` for unknown hashes, `retry` for a temporary failure and `error` for a permanent item failure. The client treats duplicate and missing IDs as errors for the affected items.

```json
{"results":[{"id":1,"status":"missing"},{"id":0,"status":"match","match":{"confidence":"exact","document":{"schemaVersion":"1","video":{"id":"signal","title":"Signal study"},"versions":[{"hashes":{"oshash":"e1cd9aff5da0dca5"}}]}}}]}
```

### Failure handling

JSON requests have a 20-second deadline. For lookup transport failures, HTTP 429, 502, 503 or 504 and item status `retry`, pacanido defers that connection without blocking other sources. It waits at least two seconds and then four seconds before the third and final attempt. A longer `Retry-After` delay or HTTP date takes precedence up to 24 hours. Successful items, including misses, leave the queue immediately. Other HTTP statuses, malformed JSON and incompatible responses fail without automatic retries. HTTP error bodies are discarded. Five consecutive fully failed lookup requests after retries stop that connection. Retry timing is held in memory. Completed results survive restarts.

## Browse and search

Collections currently supported are `people`, `studios`, `categories`, `genres`, `tags`, `sources` and `videos`. For `POST v1/catalog` supply `collection` and a `limit` from 1 to 100. For `POST v1/search` also supply a nonempty `query` of up to 200 characters. Both operations accept an optional opaque `cursor` of up to 1024 characters. Repeat the original selection and query with the returned cursor to get the next page.

```json
{"collection":"people","limit":20,"query":"Signal"}
```

Return HTTP 200 with up to 2 MiB. Named records follow the matching sidecar definition. Video items use the same video document as synchronization, including stable version IDs. Give each record a stable ID within its collection and source. IDs contain 1–200 characters. Return at most the requested number of records and omit `nextCursor` on the last page.

```json
{"items":[{"id":"p1","name":"Signal operator","portrait":"operator"}]}
```

The administration preview reads live pages. It never writes these records to the library.

### Filter videos by release date

Advertise `"filters": {"videos": ["publishedOn"]}` in discovery to accept a release date range for `videos` in both `catalog` and `search`. The client sends a filter only to a service that advertises it, so a service without the entry never receives one. Send `filters` with `publishedFrom`, `publishedTo` or both, each a date in the form `yyyy-MM-dd`. Both ends are inclusive and an omitted end is open. For one day send the same date twice. A filter in `catalog` without a query returns every video released in the range.

```json
{"collection":"videos","limit":20,"filters":{"publishedFrom":"2026-02-28","publishedTo":"2026-02-28"}}
```

- Compare `video.publishedOn` as a calendar day. Return only videos whose release date lies in the range. A video without `publishedOn` never matches a filter.
- Apply the filter before paging. Repeat the same `filters` with each `cursor`. A filtered page may be empty on the last page only, as with any other selection.
- Reject a malformed date, `publishedFrom` after `publishedTo`, an unknown filter member and a filter for another collection with HTTP 400.
- pacanido treats a video outside the requested range as an invalid response and discards the whole page. It applies the same filter to the synchronized local copy of `videos` without contacting the service.
- pacanido supports release date filters from 0.1.0-rc.29. Older servers never send them.

### Videos without a file version

A catalog can publish a video with its title, studio, credits and images before anyone has a file of it. Return it in `catalog`, `search` and `sync` like any other video, with an empty `versions` array. Videos with and without versions can share a page.

```json
{"items":[{"schemaVersion":"1","video":{"id":"relay","title":"Relay notes"},"versions":[]}]}
```

- Administrators can find the video in a service preview or a local reference copy. A reference entry alone creates no library video.
- Without a hash the video matches no file. `POST v1/lookup` is unchanged: a match always carries one version with a submitted hash, so return HTTP 404 until you know one.
- When the first version arrives, keep the video ID and return the video as a change with the new version and its hashes. Add it to `hashIndex` if you offer one. Files can then match by hash. Later versions join the library video through its source link.
- pacanido notices the first version with the next synchronization of `videos` or `hashIndex`. With remote lookup alone it asks for a file once, and again only when the administrator requests it or has set a weekly or monthly recheck. Recommend the local hash index or the offline copy to users of a catalog that often lists videos before their files.
- pacanido supports empty `versions` from 0.1.0-rc.28. Older servers reject the whole page, so publish such videos only once your users run 0.1.0-rc.28 or later.

## Synchronize a collection

Advertise `sync` and the supported `syncCollections`. This list is independent of live browsing. It accepts any of the collections above and the sync-only collection `hashIndex`. A service may offer sync alone. Send `POST v1/sync` with one collection, an optional opaque cursor and a limit of 1–100. The first request omits the cursor.

```json
{"collection":"people","limit":1}
```

Return HTTP 200 with up to 8 MiB. A snapshot represents one consistent revision. Pin it until its final page, even if the collection changes in the meantime. Subsequent requests echo the returned `nextCursor`. Use a new cursor on each nonempty intermediate page. On the final page return only a `checkpoint` in place of the cursor. Both kinds of token are nonempty strings of at most 1024 characters, scoped to the collection and authorized dataset. Replaying a request must be safe.

```json
{"mode":"snapshot","items":[{"id":"p1","name":"Signal operator","portrait":"operator"}],"deleted":[],"nextCursor":"people-rev1-1"}
```

```json
{"mode":"snapshot","items":[{"id":"p2","name":"Archive curator"}],"deleted":[],"checkpoint":"people-rev1"}
```

Start the next update with the previous checkpoint as `cursor`. Return `changes` covering all changes since that revision up to a new consistent checkpoint. Supply complete replacements and deleted record IDs. The last page may be empty and its checkpoint may be unchanged. The following example illustrates a later revision.

```json
{"mode":"changes","items":[{"id":"p1","name":"Operator"}],"deleted":["p2"],"checkpoint":"people-rev2"}
```

- Always include both arrays. Together they contain at most `limit` entries per page. Snapshots have no deletions. Each ID appears at most once across the entire snapshot or change set, including deletions. IDs are case-sensitive, stable, nonblank, at most 200 characters and free of control characters. Never reuse an ID for a different entity.
- Named records use the same sidecar definitions as live browsing. Each video item uses the lookup `document` shape with 0–100 versions, each carrying a stable `id` unique within the video and nonempty `hashes`. A video [without a file version](#videos-without-a-file-version) has an empty `versions` array. Use lowercase OSHash or SHA-256 values. Omit local paths. A video replacement includes all remaining versions. A deleted video removes all its versions and hashes. Return a change when an associated image changes.
- For an expired or unknown cursor return HTTP 410. The client discards unfinished pages and retries once from an empty cursor. A second expiry in that run reports an error.
- While preparing a snapshot, return HTTP 503 with `Retry-After` if a page is not ready. For transport failures and HTTP 429, 502, 503 or 504, pacanido retries the same page up to eight times, waiting 2, 4, 8, 16, 32, 64, 120 and 120 seconds. A longer `Retry-After` delay or HTTP date takes precedence up to 24 hours. The cursor, retry count and next attempt persist per collection across restarts. Other collections can run during the wait. Committing a page resets the retry count. After exhaustion a scheduled or manual retry continues from the last committed page. Request a fresh snapshot to discard unfinished work explicitly.
- pacanido publishes pages together at the final checkpoint. The last complete local copy remains searchable while a new one is pending or paused. A sync request contains no library identifiers, file hashes or search terms. Optional local artwork uses the person portrait or the primary video preview (first preview if unspecified), up to 4 MiB each and eight records per page. Missing images do not block updates.

## Local matching and selective fetch

A service can support local comparison independently of `hashLookup`. Offer `sync` with `hashIndex` in `syncCollections` and advertise `videoFetch` for selective downloads. Each index item contains only the stable video ID and the complete set of versions. Use the same IDs and hashes as in the video document. A version may state its `confidence`, `exact` or `probable`, with the same meaning as in a lookup match. Without it the version is exact. A changed confidence is a change of the item. The sync rules for replacement, deletion and cursors also apply to this collection. A video without versions needs no index item. Add it as a change when its first version arrives. An item with an empty `versions` array is accepted and matches nothing.

```json
{"id":"signal","versions":[{"id":"320","hashes":{"oshash":"e1cd9aff5da0dca5"},"confidence":"exact"}]}
```

For a single selective fetch after a unique local match, the client sends `POST v1/video` with the video ID alone.

```json
{"id":"signal"}
```

Return HTTP 200 and a single complete `SyncVideo` document up to 8 MiB, or HTTP 404 for an unknown ID. Reject extra request fields with HTTP 400. A changed video ID, version set or hash set invalidates the result until the index is updated. The client never retries a local miss as remote lookup.

A library explicitly bound to Metashare can instead read up to 50 distinct matched video IDs through the separate Contribution API's `records/batch` operation. The server verifies the published version IDs and OSHashes against the index before applying a match. It keeps the snapshot for the worker that follows related records and artwork. A Metadata Source alone needs only the operation above.

For offline use, advertise `sync` with `videos` in `syncCollections`. Include the people, credits and other associations needed for import in each video document. Matching and import use the last published copy without contacting the source. Optional covers and portraits must be synchronized separately with their respective collections. No artwork is fetched during an index match or offline import.

Local comparison requires at least one common algorithm. All shared hashes must agree and identify exactly one video version across the collection. A collision, conflicting hashes or a stale fetch produces a file-level error. A missing algorithm or empty catalog yields no match. Only the matching version is bound to the local file. Every match is applied, and a probable one is marked as such until the index states it as exact.

Each completed publication is compared with the matches applied from this source. A file whose hash still names its video stays and takes the published confidence. A file whose hash names another video moves to that video. A file whose hash is gone is released and shows as a placeholder made from its file name. Unanswered files are queued again. An interrupted update, a rejected key or a cleared local copy changes nothing. The usual priority and ownership checks still apply.

## Artwork

When advertising `artwork`, put an opaque ID matching `[A-Za-z0-9_-]{1,128}` in each person's `portrait` or each preview image's `path`. The client requests only the configured base URL plus `v1/artwork/{id}` using the connection's credential. It ignores remote path components, redirects and third-party URLs. Return HTTP 200 with JPEG, PNG or static WebP and the corresponding image content type, or HTTP 404.

Include the full gallery and one available portrait per person. Set `video.primaryPreviewImageId` to the `id` of the preferred preview. When applying a remote match, pacanido requests the cover first, then missing portraits and the remaining previews in document order. It fetches each distinct artwork ID once, up to 128 IDs and 256 MiB per match. Each request has a ten-second timeout and a 16 MiB file limit. Missing or invalid images do not block the rest of the import. These client limits do not change the [offline cache](#synchronize-a-collection).

## Implement and test a service

Use this checklist before connecting a library.

- [ ] Discovery lists only supported operations, profiles and algorithms. Test the configured base path, including any prefix.
- [ ] A protected service rejects missing or invalid keys on every endpoint, including discovery and artwork.
- [ ] Lookup returns one matching version for a known hash and HTTP 404 for an unknown hash. Use `probable` for uncertain matches.
- [ ] For sync, verify that a snapshot ends with a checkpoint, changes include deletions and expired cursors return HTTP 410.
- [ ] For selective fetch, verify that IDs, versions and hashes agree between the index and the fetched document.
- [ ] A video without a file version has an empty `versions` array and keeps its ID when the first version arrives.
- [ ] With `publishedOn` advertised, `catalog` and `search` return only videos released in the requested range and reject invalid ranges with HTTP 400.

Run the [conformance suite](../tests/metadata-source-contract.py) from the repository root in a Python environment with `jsonschema`, `referencing` and `openapi-spec-validator` installed. The first two commands check the specification, guide and bundled example. The last checks a running implementation serving the [Signal fixture](../examples/metadata-source/fixture.json). [Start the example](../examples/metadata-source/README.md) or replace the URL with your own test service.

```sh
python3 -m openapi_spec_validator contracts/metadata-source-v1.json
python3 tests/metadata-source-contract.py
python3 tests/metadata-source-contract.py --url http://127.0.0.1:8787/
```

The default suite starts the example in public and protected modes. With `--url` it selects tests by advertised capability. Set `METADATA_SOURCE_KEY` in the environment for protected services. The tests expect all-zero hashes to be unknown, both fixture people available when offered, the fixture video without versions listed after the Signal video when videos are offered, the Signal preview to be retrievable when artwork is offered and the fixture release dates to select each video when the `publishedOn` filter is advertised. Run `dotnet build src/Pacanido` and `python3 tests/metadata-sources.py` to exercise the client, including retries, restart and credential isolation.

## Compatibility and releases

The protocol is versioned independently of the server. Draft revisions carry a prerelease suffix. Publish the guide, OpenAPI file, referenced sidecar schema, fixtures, example and passing conformance tests together. Add optional fields and opt-in capabilities in minor releases. Reserve patch releases for compatible clarifications and fixes. Clients ignore unknown optional fields. Announce deprecations in the guide and release notes, maintain the old operation through its major version and introduce incompatible changes under a new major path. Keep the existing single-file operation available to v1 clients.

### Protocol release notes

All drafts use `"apiVersion": "1"` in discovery.

- **1.0.0-draft.9 · pacanido 0.5.0** adds an optional `confidence` to each version of a [`hashIndex` item](#local-matching-and-selective-fetch). pacanido applies every match, marks a probable one and compares applied matches with each completed publication. Services that publish only exact versions need no changes. Older servers reject an index item that carries the member.
- **1.0.0-draft.8 · pacanido 0.1.0-rc.29** adds an opt-in [release date filter](#filter-videos-by-release-date) for `videos` in `catalog` and `search`. A service advertises it with `"filters": {"videos": ["publishedOn"]}` and then accepts `filters` with `publishedFrom` and `publishedTo`. Services without the entry receive unchanged requests and need no changes.
- **1.0.0-draft.7 · pacanido 0.1.0-rc.28** lets `catalog`, `search` and `sync` return [videos without a file version](#videos-without-a-file-version), with an empty `versions` array. Hash lookup and local matching are unchanged. Services that publish only videos with versions need no changes. Older servers reject a page that contains such a video.
- **1.0.0-draft.6 · pacanido 0.1.0-rc.27** relates `profileRevisions` and a document's `profileRevision` to the [publisher revision](#profile-revisions) of the installed profile file. Profiles without one are compared by their local revision as before. Services that require no minimum revisions need no changes.
- **1.0.0-draft.5 · pacanido 0.1.0-rc.22** adds [local matching](#local-matching-and-selective-fetch). To support selective fetch, add the `hashIndex` sync collection and `videoFetch`. Services already syncing complete `videos` can support offline matching without a new endpoint. Existing lookup services need no changes.
- **1.0.0-draft.4 · pacanido 0.1.0-rc.21** introduces discovery, single and batch lookup, catalog browsing, search, artwork and synchronization.

See the [roadmap](../ROADMAP.md) for implementation and test coverage.
