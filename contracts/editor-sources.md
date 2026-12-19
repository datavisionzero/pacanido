# Metadata sources in the editor

Use a pacanido administrator session. All paths below are relative to `/admin/libraries/{library}/references` unless they start with `/admin`. The [native editor contract](editor.md) includes connection discovery and source links. The web editor also supports [reviewing and importing fields](#review-source-metadata). The external service implements the [Metadata Source API](metadata-source-v1.md).

For a [bound Metashare library](editor-metashare.md), new links on that connection are verified against published records with Contribution API batch reads. Other connections continue to use the metadata source checks below. Existing linked records and local edits in Metashare libraries are protected from ordinary replacement imports. Use whole-record review for differences.

## Automatic match observations

Use this optional setting only for a Metashare connection identified by the administrator. The editor manages consent. Pacanido does the work without a running editor.

1. Check `GET /admin/editor/libraries` for `matchObservations` in `features`. With older servers omit this control.
2. Read `GET /admin/libraries/{library}/references`. Select the connection by its `id` and complete `endpoint`. Display both the library and destination before enabling. Never copy a personal contribution key into this interface.
3. Read `GET /admin/libraries/{library}/references/{id}/match-observations`. This is a local read. `eligible` requires a running, compatible Bearer source with Remote lookup by OSHash and a metadata base ending in `/api/`. Eligibility does not establish that the service is Metashare. No capability probe follows discovery, reading settings, browsing, importing or linking records.
4. Explain that existing and future local files, including probable matches, can contribute to the share’s trust threshold without personal review. After explicit consent for this library and connection, send `PUT` to the same settings URL with the exact returned endpoint. Pacanido uses the stored source key and a fixed relative route. The endpoint in the body only guards against a mistaken destination.

```json
{"enabled":true,"endpoint":"https://meta.example/shares/north/api/"}
```

The share must report Contribution API `1.0.0-draft.3`, `1.0.0` or a later `1.x` release. The server checks the contract, effective Read and Confirm permissions and the allowed `observe_matches` action during activation and again before delivery. A downgrade to an unsupported contract stops observations and clears the queue. After the operator updates the share, enable observations again.

To stop, send `PUT` with `{"enabled":false}`. This discards pending items and cancels active delivery. A request already received by Metashare may have taken effect. Turning off Remote lookup or disabling the source clears consent. Repeating an enabled setting leaves the current queue intact.

Both methods return HTTP 200 with the local status. Always check `enabled` and `permission` after requesting activation. For example, after a batch the status might be

```json
{
  "eligible": true, "enabled": true, "permission": "allowed",
  "checkedAt": 1797517857, "pending": 0, "lastAt": 1797517857,
  "results": {"counted": 1, "disputed": 1}, "error": null, "retryAt": null
}
```

- Times are nullable Unix seconds. `pending` counts local files. `results` counts distinct associations in the last completed batch, plus `skipped` for unusable files or mappings. A locally remembered success appears as `already_counted`. These counts describe delivery history. They cannot establish the current trust level.
- `permission` describes the last check and can be `unchecked`, `checking`, `allowed`, `unsupported`, `denied`, `identity_changed`, `unreachable` or `invalid_response`. Missing capability or rights and identity changes prevent delivery. Check the service and its dedicated Read + Confirm key before opting in again. There is no automatic fallback to manual confirmations.
- `error` is null or a safe code, including `rate_limited` and `incomplete_lookup`. When `retryAt` is set, leave recovery to the server. An unsuccessful activation stays off. A changed share or account requires a fresh opt-in. The server never returns keys or raw upstream errors.
- Use the normal administrator session. A bad body or extra field returns 400, an invalid session 401, missing admin access 403, a missing library or grant 404 and a stale or incompatible connection 409. Refresh discovery after a conflict. See the [OpenAPI document](editor-v1.json).

### How the server reports a file

A background worker processes at most 50 files per pass, also respecting the lookup limit. The initial pass checks available hashed files through the read API without importing them. Later single and batch lookup matches feed the same queue. Before writing, the worker verifies the local file, OSHash, assignment, source, permission and account. It checks `GET contributions/v1/capabilities` for stable `shareId` and `memberId` and the allowed `observe_matches` action. It resolves the version via `POST contributions/v1/records/batch` with `{"items":["exvideo000000001"]}`. Only one exact OSHash in that same published video qualifies. A merge, ambiguous match or changed pending version is skipped.

With the source Bearer key and an `Idempotency-Key`, the worker posts to `contributions/v1/match-observations` under the metadata base. The following pair matches Metashare Contribution v1 example 11.

```json
{"items":[{"videoId":"exvideo000000001","versionId":"exver00001","oshash":"0123456789abcdef"}]}
```

```json
{"items":[{"status":"counted"}]}
```

HTTP 200 has one ordered result per item. All five outcomes end delivery for that association. They are `counted`, `already_counted`, `own_match`, `disputed` and `unavailable`. Local receipts store a digest over the share, member and complete association with its status. Metashare enforces uniqueness across clients. Reassignment carries no evidence forward. Keep deliberate correction reports with a reason and optional correct video in Metashare.

The queue and batch identity survive restarts. Retries reuse the operation key for an unchanged payload. A shortened or malformed response cannot acknowledge individual positions safely. The worker revalidates the batch and backs off on errors, respecting Retry-After up to one day. Repeated malformed responses stop delivery. Normal metadata lookup, import and plugin failure counts are independent.

## Link a published contribution

Use this optional flow when the Mac editor has already published metadata directly to Metashare. The personal contribution key stays with the editor. Only final published IDs qualify, including those returned after moderation. Keep a pending contribution and its reviewed local targets on the Mac until approval. A submission ID, draft ID or name alone cannot establish identity.

1. Check `GET /admin/editor/libraries` for `sourceLinks` in `features`. Read `limits.sourceLinks` (50 per group) and `limits.sourceLinkPage` (500 per page). Without the feature, keep the pending mappings for later reconciliation. A video replacement would risk overwriting local edits.
2. Call `GET /admin/libraries/{library}/references`. Match the **metadata API base** for the contributing share, including scheme, host, effective port and complete path prefix with trailing slash. For example, `https://meta.example/shares/north/api/` and `https://meta.example/shares/south/api/` are separate. Compare against the returned `endpoint`. The service name, host alone, list order and a coincidentally matching ID are insufficient. Metadata Source v1 exposes no stable `shareId`. If the contribution API uses another base, an alias is involved or several connections match, require an administrator to confirm the exact pairing. With no verified pairing, stop.
3. Persist the confirmed connection `id` and endpoint per pacanido `serverId`, library ID and contributing share. Check the pairing again before sending IDs. A recreated connection has a fresh ID even at the same endpoint. Require confirmation after a change. A server cannot detect a different share silently put behind an unchanged URL.
4. Read the local video and records using [Editor API](editor.md#read-edit-and-save). Review their current revisions and existing links. Preserve a matching binding. Resolve discrepancies with the administrator. For delayed approval, compare the current state with the submitted draft before using new revisions.
5. Persist a fresh `Idempotency-Key` and the complete JSON request before sending. Use the same key and body for recovery. A group is atomic within one library and connection. Keep dependent mappings together. Separate requests commit independently.

### Write

`POST /admin/libraries/{library}/references/{id}/links` takes the connection ID from step 2. Send `Authorization: Bearer PACANIDO_SESSION`, `Content-Type: application/json` and e.g. `Idempotency-Key: 2bd9ab2c-4c93-4078-a595-66610c416efa`. Supply only the following fields. No URL, credential, metadata patch, new record, lock change, takeover or file assignment is accepted.

```json
{
  "links": [
    {"kind":"videos", "remoteId":"v", "target":"local-video", "revision":7},
    {"kind":"studios", "remoteId":"s", "target":"local-studio", "revision":3},
    {"kind":"people", "remoteId":"p", "target":"local-person", "revision":4}
  ]
}
```

HTTP 200 returns the mappings in request order with their resulting revisions.

```json
{
  "plugin":"org.pacanido.remote.0123456789abcdef0123456789abcdef",
  "links":[
    {"kind":"videos","remoteId":"v","target":"local-video","revision":8,"created":true},
    {"kind":"studios","remoteId":"s","target":"local-studio","revision":4,"created":true},
    {"kind":"people","remoteId":"p","target":"local-person","revision":5,"created":true}
  ]
}
```

- Supply 1–50 entries. Kinds are `videos`, `people`, `studios`, `tags`, `genres`, `categories` and `sources`. The last kind means a video source record. IDs are case-sensitive, nonblank, 1–200 characters without control characters. Each kind may list each remote ID and each local target once. List a person once across all credit roles. A positive local revision is required per target.
- One remote ID maps to one target per library, connection and kind. This operation never moves or deletes a binding. It also refuses a second video identity from the same connection on a video. Shared records can have several remote identities, and merges can retain multiple links. An identical existing link with a current revision returns `created:false`. A group consisting only of existing links needs no live request.
- The connection must be granted, running, enabled and compatible with the library profile. Reference-only mode (`off`) is supported. A new video link requires an unlocked video and the existing [matching ownership rules](README.md#video-ownership-and-locks), including plugin priority and explicit handovers. This operation leaves the owner, lock, handover, fields, artwork, associations and files intact. Each new link increments its target revision once and produces a normal journal entry. Read provenance separately.
- A later source import consults the explicit bindings before name or external-ID matching. A new file matched by hash to this remote video joins the linked video under the usual matching rules. This separate import can update video metadata. A locked video can wait as a suggestion. The link request itself schedules no import. Reference-only connections need a matching mode enabled to recognize versions.

### Verification with the current source protocol

Pacanido uses the configured service credential or the connection's public access. It only contacts fixed paths under that endpoint. It checks exact IDs in the requested collections. It verifies videos first and can verify related IDs in their typed embedded arrays in the same response. The administrator remains responsible for confirming the local correspondence. The source protocol cannot attest to the author or group membership of a contribution.

- If `videoFetch` is true, the server uses `POST v1/video` with `{"id":"v"}`. Otherwise it uses live catalog pages. For a group containing new links, supplied videos are checked even if already linked, so they can establish identities for new related records.
- For other required lookups check `remote`, `search` and `browse` on the connection. The server reads one page of 20 per lookup. Search defaults to the remote ID when supported. Some services only search by name or title. Supply the published text as optional `query` (up to 200 characters), for example `{"kind":"tags","remoteId":"t","target":"local-tag","revision":1,"query":"Night"}`. Only the exact returned ID counts. Empty query chooses catalog browsing, also the default without search. Optional `cursor` (1–1024 characters) selects a page found through the [live review route](#review-source-metadata) with the same query and limit. Use public search terms only. The server never sends local IDs or revisions.
- A lookup-only or sync-only service without a suitable live operation cannot verify a new mapping. Cached pages can be stale. Each live request has a 20-second timeout, with 30 seconds for the group. Verification occurs outside the database write transaction. The server rechecks authorization, connection, bindings, revisions and video permissions at commit.

### Read and reconcile

`GET /admin/libraries/{library}/references/links/{kind}/{target}` keeps its existing array response. For example, `GET …/references/links/people/local-person` returns the following.

```json
[{"plugin":"org.pacanido.remote.0123456789abcdef0123456789abcdef","sourceName":"North","remoteId":"p","connected":1}]
```

For a library pass, request each needed kind with `GET /admin/libraries/{library}/references/links?plugin=org.pacanido.remote.0123456789abcdef0123456789abcdef&kind=people&limit=1`. Both filters are required. The limit defaults to 100 and accepts 1–500.

```json
{
  "items":[{"plugin":"org.pacanido.remote.0123456789abcdef0123456789abcdef","sourceName":"North","kind":"people","remoteId":"p","target":"local-person","revision":5,"connected":1}],
  "nextAfter":"p"
}
```

Repeat with the URL-encoded `after` value from `nextAfter` until null. Pages use exclusive, binary remote ID order. Reads are local and each page sees current data. To reconcile concurrent edits, save a [snapshot cursor](editor.md#inventory-and-selections) before paging, process changes since that cursor and refresh links for affected targets. Repeat the pass after grant changes or to catch links added through older workflows that may leave revisions unchanged. Both reads can return empty results. `connected` is the current library grant (1 or 0), independent of enablement and reachability. Retain the last known plugin ID to query disconnected history.

For example, with the authenticated Python session and library `root` from the [editor example](editor.md#read-edit-and-save), stream a complete collection for a confirmed connection. The HTTP client encodes opaque IDs in query parameters.

```python
def source_links(session, root, plugin, kind):
    params = {"plugin": plugin, "kind": kind, "limit": 500}
    while True:
        response = session.get(root + "/references/links", params=params)
        response.raise_for_status()
        page = response.json()
        yield from page["items"]
        if page["nextAfter"] is None:
            return
        params["after"] = page["nextAfter"]
```

### Recovery

A rejected group writes no links or revisions. The [integration test](../tests/metadata-sources.py) exercises a protected source, concurrent edits, retries and later version matching.

| Result | Editor action |
| --- | --- |
| Lost response, timeout or restart | Retry the same route, administrator, key (1–128 characters) and JSON including member order. Pacanido retains a committed response for 24 hours, including across restart. A replay returns the original receipt even after later changes or source removal. For current state use the reads above. After expiry reconcile before starting a new group. |
| 400 `invalid_key`, `invalid_selection`, `invalid_field`, `invalid_request` | Correct the key, request shape, bounds, duplicate mappings or type. |
| 401 / 403 | Sign in again on 401. Stop on 403. Only a server administrator can use these operations. `not_owner` requires review of ownership or handover. |
| 404 `unknown_library`, 409 `reference_changed` | Refresh the library and granted connections. Disabled, removed or changed connections require review. Removing a grant or connection retains link history. |
| 409 `remote_unverified`, 400 `unsupported_collection` | Check publication, exact ID, kind, page and supported operations. An archived, unpublished or merged-away remote ID that disappears or resolves to another ID cannot establish a link. Request the reviewed final ID. Existing links remain. The protocol has no archive flag for records still served under their original IDs. |
| 409 `link_conflict`, `video_locked`, `idempotency_conflict` | Inspect the binding or lock. Never automatically rebind or unlock. A key already used for a different body requires investigation. |
| 412 `stale_revision` | Refresh the entire group. Missing, wrong-kind, foreign-library and merged-away targets also fail this check. Local merges move links to the retained target. Local deletion removes its links. No separate local archive state exists. |
| 400 `source_authentication`, 502 `invalid_source` | Have the administrator check the server connection or malformed service response. Keep contribution credentials on the Mac. |
| 503 `source_unavailable` or `database_busy` | Back off and retry the same group, respecting Retry-After when present. Keep the published IDs. There is no need to submit the contribution again. |

## Review source metadata

The built-in web editor adds the following optional review workflow. Older clients can continue using their existing checked writes. Review tokens and draft imports remain separate from the native link operation.

- `GET` lists granted connections with their ID, name, local and remote collection names, and live search and browse capabilities. Local results are available even if a service is disabled. From rc.29 each connection also has `filters` with the members `local`, `search` and `browse`. Each maps a collection to the filters that mode accepts, for example `{"local":{"videos":["publishedOn"]},"search":{"videos":["publishedOn"]},"browse":{}}`. `local` always offers `publishedOn` for videos. A server without `filters` does not support them.
- `POST /{plugin}?live=false` searches the completed local collection by name, supplied alternatives, exact ID or video hash. The body contains `collection`, optional `query`, optional `cursor`, `limit` from 1 to 20 (default 20) and optional `filters`. Pass the returned `nextCursor` for the next page and repeat the query and filters. Use `live=true` only after a deliberate choice to contact the service. An empty query uses browsing and a nonempty one uses search.
- For `videos`, `filters` can hold `publishedFrom` and `publishedTo`, each a date `yyyy-MM-dd`. Both ends are inclusive and either can be omitted, so the same date twice selects one day. Videos without a valid release date never match. The query may be empty with a filter, which lists every video released in the range, sorted by title. A malformed date, `publishedFrom` after `publishedTo`, an unknown filter member or a filter for another collection returns `400 invalid_field` with `field: "filters"`. A JSON value of the wrong type returns `400 invalid_request`. With `live=true`, a filter for a mode that `GET` does not list returns `400 unsupported_filter` without contacting the service, and a service that returns a video outside the range fails with `502 invalid_source`. An empty `filters` object is the same as none.
- Each result includes a review token, source and remote identity, fields, a linked local ID if known, and up to ten local candidates with their fields and revisions. A video includes versions and parts with entries for its source, classifications and credits. `versions` is an empty array for a source video without a file version: it can be reviewed and saved like any other, and no file matches it by hash. An entry can include a dependency for a category parent or studio owner. Display the proposed changes before using them. Names alone do not identify people.
- `GET /images/{token}` previews available artwork. A local review only uses cached images. Live reviews can fetch protected artwork. Previews do not replace library images.
- `GET /links/{kind}/{target}` lists the original connection names, source IDs, remote IDs and current grant status for a library record or video. Link history remains available after removal of a connection.

## Save a reviewed draft

Use the existing checked video create or replace operation, with its normal revision, lock and assignment rules. Copy only the video fields the administrator selected into the draft. Include `videoReference` with the video token to retain its provenance. For each chosen association include its `kind`, normal credit fields where applicable, and a `reference` object. Use `sourceReference` at the top level for a video source. A new video using references needs a current `fileRevision` for each assigned file.

- To create a shared record, supply `{"token":"…","create":true}`. For a subcategory or a studio with an owner, include the reviewed parent or owner choice under `dependency`.
- To reuse one, supply `{"token":"…","target":"local-id","revision":4,"update":[]}`. Include only explicitly approved field names in `update`. These edits affect every use of that shared record. An existing binding must reuse the linked ID.
- Use the same choice for both roles of a person. Preview the complete operation with `validateOnly=true` if needed. Metadata, links and file assignments commit together. Changing the upstream catalog never automatically overwrites local edits.

Review tokens are opaque, library-scoped and held in a bounded in-memory cache for up to one hour. Re-query after a restart, eviction, changed binding or replaced cached result. A stale selection returns HTTP 409. File and video preconditions still return HTTP 412. A merge moves links to the retained record. Removing a local record removes its own links.

A video link also steers later matching. When a file matches a version of a linked source video by hash, it becomes a version of the linked library video instead of a new video. The usual ownership and lock rules apply, so a match for a locked video waits as a suggestion. The server writes the same link when it imports a match, so every later version of that source video joins the same library video. In personal libraries a match also links newly created people and studios by stable source ID when the source advertises their catalog, search or sync collection. Matching names alone cannot create a link to an existing record. A video that then shows another source video loses its former link from that connection.

A video needs no file. Create it without `files` to keep the reviewed metadata of a source video before a file exists. The built-in console creates videos for unassigned files only.

`GET /admin/libraries/{library}/metadata-sources/{plugin}/cache/{collection}` lists cached records. Each item carries `versions`, the number of file versions with a hash, which is `0` for a video without a file version.
