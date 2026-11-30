# Using the public interfaces

The v1 OpenAPI document lists HTTP operations and security schemes. A provider key and a signed-in user session are separate Bearer credentials. The libraries supplied in these paths are stable UUIDs. Server-side paths and the provider keys of other applications are administration data.

## Provider workflow

1. Register a profile using `PUT /api/provider/libraries/{library}/profiles/{id}`. A definition can contain `labels`, `externalIds` and `codes` objects. For example, `"codes":{"people.orientationId":{"2":{"meaning":"Production","deprecated":false}}}` assigns an integer code. The registering provider owns subsequent revisions.
2. Select the profile through `PUT /api/provider/libraries/{library}/profile` with `{"providerProfileId":"org.example.library"}`. Use that same field for metadata writes. A populated library retains its selection.
3. List files using `GET /api/provider/libraries/{library}/files`. Select candidates with `assigned=false`, `readyHash=oshash`, `oshash=VALUE` or `sha256=VALUE`. `availability` distinguishes available, missing and folderUnavailable. The optional `missingSince` filter accepts Unix seconds. Use each file's revision when associating it with a video.
4. Create videos with `POST /api/provider/libraries/{library}/videos`. The object accepts shared descriptive fields, the profile ID, and an optional `files` array of objects containing `id`, `revision` and `versionLabel`. An `Idempotency-Key` header identifies a single intended creation for 24 hours.
5. Use the `records/{kind}` endpoints for people, studios, sources, genres, tags and categories. Required names are trimmed. The custom field families are numbered from one, for example `customString1`, `customBoolean5` and `customInteger15` on a person. PATCH replaces supplied fields and clears optional fields explicitly set to null. GET returns an ETag. Pass it through unchanged as `If-Match` for conditional edits and deletion.
6. The video associations route links records by ID. Person credits require `role=Actor` or `role=Director`. A video preview or portrait upload takes the raw JPEG, PNG or static WebP bytes with Content-Length. Use staged uploads when artwork must be committed with an entire import.

## Browsing and playback

User video lists support `search`, `studioId`, `sourceId`, `genreId`, `categoryId`, `tagId`, `personId` and `role`. Repeat a relationship filter for alternative values. A person filter and role filter must match the same credit. Set `includeSubcategories=true` to include child categories. Use `playable=true` to require an available version. Select shared custom fields by name, such as `customInteger1=0`, `customBoolean1=false` or `customInteger1=null`. Personal filters include `watched`, `favorite`, `reaction` and `rating`.

The `sort` parameter accepts title, recordedOn, publishedOn, createdAt, lastPlayback or playCount. Use `direction=desc` for descending order. Ordinary list pages use `offset` and `limit`. Snapshot and change responses have their own continuation fields.

Start a particular version with `POST /api/media/libraries/{library}/files/{id}/play`. Use the returned URL for a range-enabled GET. External subtitle URLs grant access to their individual tracks. An SRT URL accepts `webvtt=true` for browser players. Renew the original playback session after expiry. Progress reports contain a resume position in milliseconds. To record actual viewing, send a unique `reportId`, ISO 8601 `actionAt` and played intervals with `startMs` and `endMs`. Retrying the same report does not add another play.

For playlist edits, send the current `revision` and one of append, remove, move, deduplicate, rename or delete. Each occurrence has its own entry ID. Append accepts an idempotency key. Personal feedback PATCH accepts favorite, reaction, rating and, for videos, watched. Null clears a value. Zero is a valid rating.

## Synchronization and portability

Fetch `snapshot` pages using the returned cursor and next offset. After the last snapshot page, request `changes?cursor=...`. Apply stable-ID upserts and deletions before saving the next cursor. The provider can use the same assignment and ready-hash predicates throughout a sync (`assigned=false&hash=oshash`). A record leaving a filtered result is delivered as a removal.

A portable sidecar contains shared catalog data and file references. It excludes credentials, private feedback, playlists and playback positions. The schema and sample sidecar can be used for local validation. A provider can download each exported artwork file using the asset ID in its filename.

An import plan contains `document`, `bindings` keyed by document-local record ID, `versions` keyed by document version index, and `assets` keyed by relative artwork path. A binding identifies a destination ID, its observed revision, and the action reuse or update. Unbound records are created. Each version binding requires the destination MediaFile ID and revision. Assets refer to staged uploads owned by the importing provider in this library. Pass `validateOnly=true` for preflight. The command-line tools expose unresolved files and assets and support explicit `--accept-missing`.

The examples directory includes single-video import, export and resumable collection import. Keep the collection state outside read-only media. Preserve a cached plan to retry an interrupted commit with the original idempotency key. Supply explicit bindings for people with matching names.
