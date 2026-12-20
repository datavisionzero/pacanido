# Using the public interfaces

## Choose a metadata interface

- **Offer your catalog to pacanido.** Implement the [Metadata Source API v1 draft](metadata-source-v1.md). pacanido calls your service and uses a key you issue if you require authentication. Start with the [Python example](../examples/metadata-source/README.md) or the [source OpenAPI document](metadata-source-v1.json).
- **Read a pacanido library.** Follow the [provider workflow](#provider-workflow). The administrator grants a named API key access to individual libraries. For personal feedback and playback, use a viewer session.
- **Run code inside pacanido.** Use the [.NET plugin API](../PLUGINS.md#writing-a-plugin) for custom matching, hash algorithms or scheduled tasks.

The [pacanido server OpenAPI document](openapi-v1.json) lists HTTP operations and security schemes for the provider and media clients below. A provider key and a signed-in user session are separate Bearer credentials. The libraries supplied in these paths are stable UUIDs. Server-side paths and the provider keys of other applications are administration data.

## LAN server discovery

Browse the DNS-SD service type `_pacanido._tcp` in the `local.` domain. Show the instance name as the server label. On Android use `NsdManager` with `PROTOCOL_DNS_SD` and resolve the selected service to get its addresses, TCP port and TXT attributes.

| TXT key | Value |
| --- | --- |
| `scheme` | `http` or `https` |
| `path` | `/api/discovery` |
| `tlsHost` | For HTTPS, the DNS hostname covered by the certificate |

For HTTP use the resolved LAN address and SRV port. For HTTPS use the validated DNS hostname in `tlsHost` as the URL host, the SRV port and normal certificate verification. Accept only the supported schemes and discovery path. Fetch `GET /api/discovery` and use the returned `serverId` to identify the installation across address or display-name changes. Start the existing device authorization flow at that origin when the user selects the server. Keep manual address entry available for external servers and networks that filter multicast.

## Device pairing

TVs and other devices without a keyboard sign in with the RFC 8628 device authorization grant. `POST /api/device/authorize` accepts either an OAuth form (`client_id`, optional `device_name`) or JSON `{"name":"…"}` and returns `device_code`, `user_code`, `verification_uri`, `verification_uri_complete`, `expires_in` (600) and `interval` (5).

Show `user_code` as six digits, preserving leading zeros (for example `012 345`), alongside `verification_uri`. Render `verification_uri_complete` locally as a QR code when present. Never display or encode `device_code`. Scanning opens the review page with the digits filled in. With a console session on the same origin, the user can confirm immediately or choose another account. Otherwise they sign in first. Compare the device and digits before approving.

Bearer clients can call `POST /api/device/inspect` with `{"userCode":"…"}` and pass the returned `reviewId` along with `userCode` to `POST /api/device/confirm` to bind approval to the reviewed device and session. Direct confirmation remains supported. Both operations share a rate limit and may return 429.

Meanwhile the device polls `POST /api/device/token`, either as an OAuth form (`grant_type=urn:ietf:params:oauth:grant-type:device_code`, the same `client_id`, `device_code`) or as JSON `{"deviceCode":"…"}`, no faster than `interval`. Polling returns `400` with `authorization_pending`, `slow_down` or `expired_token` until the code is confirmed, then `{"access_token":"…","token_type":"Bearer","username":"…"}`. A request without a JSON or form content type returns `415 unsupported_media_type`.

The OAuth endpoints keep the snake_case field names of RFC 8628. Every other endpoint, including `/api/device/phone-code`, uses camelCase.

## Phone pairing by QR code

A signed-in browser can sign a phone in to the same account without typing a password. The player calls `POST /api/device/phone-code` with its user session; the administration console uses `POST /admin/device/phone-code` with its cookie and the `X-Pacanido-Request: admin` header. The response is `{"deviceCode":"…","expiresIn":120,"baseUrl":"…"}` with `Cache-Control: no-store`. Each signed-in session has at most one phone code: issuing a new one replaces that session's previous code, and `DELETE` on the same path revokes it, which the web UI does when the code is hidden or the page is left. While `PACANIDO_BASE_URL` is a loopback address the server answers `409 base_url_not_reachable`, because playback links are built from that address.

The QR code contains the JSON text `{"pacanido":"pair-v1","server":"…","code":"…"}`. `server` is `PACANIDO_BASE_URL` without a trailing slash, including any path, or the page origin when no base URL is set. The phone redeems the code once with `POST {server}/api/device/token` and the JSON body `{"deviceCode":"…"}`, or with the OAuth form grant and any `client_id`. The response is `{"access_token":"…","token_type":"Bearer","username":"…"}`. The new session appears in the account's device list as "Phone paired from …", named after the session that issued the code. An expired, replaced, revoked or already redeemed code returns `400 expired_token`.

## Provider workflow

Use an administrator-issued key as a Bearer credential. `GET /api/provider/libraries` returns the granted libraries as objects such as `{"id":"LIBRARY_UUID","name":"Signals","writable":false}`. A valid key without grants receives `200 []`. A missing, revoked or invalid key receives `401`. A user session cannot authenticate as a provider.

1. Read `/api/provider/libraries/{library}/profile` for the installed profile, field labels, external ID definitions and codes. `revision` is local to this installation. `publisherRevision` is the publisher's number when available.
2. Read `files` with filters such as `assigned=false`, `readyHash=oshash`, `oshash=VALUE` or `sha256=VALUE`. Placeholders count as assigned. Use `scan-status` to track the scanner. Files below 131,072 bytes have no OSHash.
3. Use `snapshot` for the inventory. Read `videos/{id}` and `records/{kind}` to inspect metadata. Download a [portable sidecar](#synchronization-and-portability) and its artwork when needed.
4. An optional `writable:true` grant allows **generated sprite uploads only**. POST each image to `sprite-pages` and the sheet to `files/{id}/sprites`. The provider API has no metadata creation, editing, import, merge, file assignment or deletion routes.

### Ownership and identity

An owner identifies the metadata source or plugin whose match supplied a video. A source may replace the file name placeholder, take an unowned video or replace a lower-priority source. An outranked result is eligible again when the order changes. Titles and names are display fields. People and studios require a source link or a unique external ID for reuse. Report a wrong match to its source. A completed index update can move a file to another video or return it to a placeholder.
### Scan status and file state

`GET /api/provider/libraries/{library}/scan-status` returns aggregate status without file names, folder names or server paths:

```json
{
  "libraryId": "LIBRARY_UUID",
  "lastScan": 1796200000,
  "lastSuccessfulScan": 1796200000,
  "scanning": false,
  "processing": {"state":"paused","paused":true,"activeFiles":0,"pendingFiles":0},
  "folders": {"total":1,"reachable":1,"unreachable":0},
  "files": {"total":14339,"available":155,"missing":14184,"folderUnavailable":0,
            "readyOsHash":155,"withoutOsHash":14184,"availableWithOsHash":155}
}
```

Timestamps are Unix seconds. `lastScan` is the latest attempt across active folders. `lastSuccessfulScan` is the oldest successful scan across active folders, and is null if any active folder has never completed a scan (also null for no active folders). A failed attempt does not advance this timestamp. `scanning` describes folder discovery independently of processing. Processing state is `running` while a job is active, otherwise `paused`, `pending` or `idle`; pausing takes effect between worker batches; a batch already in progress can finish. `pendingFiles` counts eligible unfinished analysis, hashing and image work, including files still waiting for stability; jobs with errors await an explicit retry. Counts can overlap with `activeFiles`.

`available`, `missing` and `folderUnavailable` partition the file inventory: missing files count as missing even when their folder is offline. `readyOsHash` and `withoutOsHash` partition all files, including missing and offline entries. `availableWithOsHash` counts currently available files with a completed OSHash. Folder counts exclude removed folder roots; file counts include retained inventory entries.

Provider file lists and file entries in synchronization responses expose independent `fileMissing` and `folderReachable` flags. An offline folder yields `availability: "folderUnavailable"` even for a missing file. The flags describe the latest known scan. The administrator can preview and clean up missing files and videos without a file from the console.

### Exact external IDs

Both provider and media `records/{kind}` lists accept `externalId1=VALUE` and `externalId2=VALUE` for people, studios and categories. For example, when the selected profile maps `people.externalId1` to PRDB, query `records/people?externalId1=001234` to find the same person after a name change. Matching is exact and case-sensitive, preserves leading zeros and whitespace, and treats `null` as a literal string. URL-encode values. Repeated values within a slot are alternatives; different slots and other filters are combined with AND. IDs are at most 36 characters. Unsupported slots or record types return `400`. External IDs are not unique constraints; the paginated response can contain multiple matches.

## Alternative titles and names

Video documents can include `"alternativeTitles":["Port","Hafen"]`. People and studios can include `"alternativeNames":["Daybreak","Aube"]`. The lists contain up to 50 nonempty strings in display order. They are available in sidecars, snapshots and changes. Search matches both the primary value and alternatives.

## Browsing and playback

A signed-in viewer can list granted libraries with `GET /api/media/libraries`. Each library includes `hasShare`. Clients can open the folder view by default when this is false and offer both folders and catalog for every library.

`GET /api/media/libraries/{library}/directories?parent=Films` returns `path` and the direct child `items`. Each has `path`, `name`, `videoCount` for its whole subtree, `directVideoCount` for that directory alone and `hasSubdirectories`. Omit `parent` for the root. Paths use forward slashes relative to a library folder. Equal relative paths share one group. Each count includes a video once, even when it has multiple file versions. Directories have no record IDs. Filter `videos` with `directory=Films` or `directory=Films&includeSubdirectories=true`. Use `directory=` for videos directly in the root. URL-encode path values.

Video lists, detail documents, file versions and full synchronization entries carry `generated` and `matchConfidence`. A generated placeholder has `generated: true` and null confidence. A match can be `exact` or `probable`. A video remains probable while any version matched by its owner is probable. Null means no confidence was supplied by a current match. A match can change confidence without changing the title. Preserve that update when applying the journal. Keep the video ID and version IDs separate.

Use `GET /api/media/libraries/{library}/videos?search=Hafen` for primary and alternative titles. Use `records/people?search=Aube` or `records/studios?search=Aube` under the same prefix for names. Each matching ID occurs once before pagination. Lists and detail documents retain the primary value and include stored alternatives. Absent arrays mean empty.

Studio list and detail documents can include `logoId`. A studio reference in a video list can also include this ID. Fetch the local image via `GET /api/media/libraries/{library}/previews/{logoId}?size=320` with the viewer session. Use 1280 for a larger preview or omit size for original bytes. Refresh the studio after an image change. A provider with a grant can retrieve original bytes from its library assets route. Local IDs are distinct from source artwork use IDs.

`GET /api/media/libraries?include=libraryStats` adds `videoCount` and `lastPlayback` to each accessible library. The count includes all catalog videos, counting multiple versions once. The timestamp is the viewer’s latest playback progress in Unix milliseconds, or `null` if none exists.

Each item from `GET /api/media/libraries/{library}/videos` includes `studios`, `genres`, `categories` and `tags` as arrays of records such as `[{"id":"s1","name":"North Studio"}]`. All four arrays follow association order (ascending `sortOrder`, unnumbered last, ties by ID) and default to `[]`. The integer `releaseYear` comes from `publishedOn` and is `null` when only `recordedOn` or neither date is available.

The list also includes `publishedOn` and `recordedOn` (YYYY-MM-DD), plus `customString1` through `customString5`, `customInteger1` through `customInteger5` and `customBoolean1` through `customBoolean5`. Missing scalar values are `null`. Values such as `false`, `0` and `""` retain their JSON types. Library members can read labels from `GET /api/media/libraries/{library}/profile`, for example `definition.labels["videos.customString1"]`.

Use `GET` and `PUT /api/media/libraries/{library}/preferences` to share a personal selection across devices. The body is `{"videoCardSecondaryField":"studios"}`. Any of the metadata keys above is valid. The default is `studios`. Send `{"videoCardSecondaryField":null}` to disable the secondary line. PUT returns 204 on success or 400 for an unsupported field. Selection and formatting are applied by the client and do not change the video list.

User video lists support `search`, `studioId`, `sourceId`, `genreId`, `categoryId`, `tagId`, `personId` and `role`. Repeat a relationship filter for alternative values. A person filter and role filter must match the same credit. Set `includeSubcategories=true` to include child categories. Use `playable=true` to require an available version. Select shared custom fields by name, such as `customInteger1=0`, `customBoolean1=false` or `customInteger1=null`. Personal filters include `watched`, `favorite`, `reaction` and `rating`.

The `sort` parameter accepts title, recordedOn, publishedOn, createdAt, lastPlayback or playCount. Use `direction=desc` for descending order. Ordinary list pages use `offset` and `limit`. Snapshot and change responses have their own continuation fields.

The viewer's `records/studios` list defaults to `sort=playCount`. Studios with the most plays by the signed-in viewer come first, with ties ordered by descending video count. Use `sort=videoCount` for the largest catalogs first or `sort=name` for alphabetical order. Remaining ties use name and then ID. Sorting applies after filtering and before `limit` and `offset`.

Request `include=studioStats` with any studio sort to include `videoCount` and `playCount` in the response. The first counts distinct associated videos, including titles without an available file. The second sums those videos' play counts for the signed-in viewer. Both counts are zero for an empty studio. A video credited to two studios contributes to each.

Start a particular version with `POST /api/media/libraries/{library}/files/{id}/play`. Use the returned URL for a range-enabled GET. External subtitle URLs grant access to their individual tracks. An SRT URL accepts `webvtt=true` for browser players. The stream and subtitle URLs are valid until `expiresAt` (30 minutes). Each progress report for the playback session extends that to 30 minutes after the report, so a player reporting while it plays keeps its URLs valid; after a longer pause, renew the original playback session. Progress reports contain a resume position in milliseconds. To record actual viewing, send a unique `reportId`, ISO 8601 `actionAt` and up to 64 played intervals with `startMs` and `endMs`. Retrying the same report does not add another play.

For playlist edits, send the current `revision` and one of append, remove, move, deduplicate, rename or delete. Each occurrence has its own entry ID. Append accepts an idempotency key. Personal feedback PATCH for people and videos accepts favorite, reaction, rating and, for videos, watched. Null clears a value. Zero is a valid rating.

Use `PATCH /api/media/libraries/{library}/studios/{id}/feedback` with `{"favorite":true}` to save a studio for the signed-in viewer. Send `false` or `null` to clear it. GET on the same path returns the current state. List saved studios with `records/studios?favorite=true`.

## Synchronization and portability

Fetch `snapshot` pages using the returned `cursor` and `after=<nextAfter>` until `nextAfter` is null. `nextAfter` continues from the last item, so every page costs the same however long the history is; the older `offset=<nextOffset>` continuation still works but gets slower on large libraries. Do not combine `after` and `offset`. After the last snapshot page, request `changes?cursor=...`. Apply stable-ID upserts and deletions before saving the next cursor. The provider can use the same assignment and ready-hash predicates throughout a sync (`assigned=false&hash=oshash`). A record leaving a filtered result is delivered as a removal.

For a compact provider inventory, use `snapshot?view=hashes` and continue with `changes?view=hashes&cursor=...`. These retain the existing envelopes and cursor semantics, but return only file items whose `data` contains `id`, `oshash`, `sizeBytes`, `revision`, `availability`, `fileMissing`, `folderReachable` and `videoId`. There are no names, paths, media analysis or unrelated records. Unfinished OSHash and unassigned video IDs are null. Missing and offline files remain in the inventory so their state and known hashes can be reconciled. Add `hash=oshash` only when intentionally excluding unfinished hashes. Keep `view`, `hash` and `assigned` unchanged across all snapshot pages and subsequent changes. A changes page can have no matching items and still have `hasMore:true`; continue with `nextCursor` until false.

The server compacts the change journal: of entries older than 30 days it keeps only the latest state of each item that still exists. A cursor older than that returns `409 snapshot_required`; start again from a snapshot. Once compaction has run, this also applies to `changes?cursor=0`: begin with a snapshot instead of replaying the journal from the start. Clients that synchronize at least once within 30 days are not affected.

Start with a fresh snapshot when adopting server API 3.0.0. Compact hash inventories keep only the fields listed above. Use full synchronization for match markers.

The [sidecar schema](sidecar-v1.schema.json) covers shared metadata and file references. Exports exclude credentials, private feedback, playlists and playback positions. A provider can download each artwork file using the asset ID in its filename. See [export-sidecar.py](../examples/export-sidecar.py). To supply metadata, implement a [Metadata Source service](metadata-source-v1.md) or an [in-process matcher](../PLUGINS.md#writing-a-plugin).
