# Pacanido editor API 1.0.0

See [catalog additions](editor-catalog.md) for aliases, studio logos and availability. Omitted alias arrays survive replacement writes.

Released with 0.1.0-rc.20. The [OpenAPI 3.1 contract](editor-v1.json) is also served at `/openapi/editor-v1.json`. [The integration test](../tests/editor.py) exercises the API with one administrator session across a restart. It runs with `sh tests/editor.sh IMAGE` on Linux with Docker, Python 3 and jsonschema.

## Connect

Use [LAN discovery](README.md#lan-server-discovery) or a configured HTTPS origin. Confirm the origin and server identity before sending credentials. Keep secrets in the platform keychain. Use `GET /api/discovery` to identify a server by `serverId`. Sign in with `POST /api/login` and a JSON object containing `username`, `password` and optionally `deviceName`. Send the returned token as `Authorization: Bearer TOKEN`. A session expires after 90 idle days, can be revoked, and ends on `POST /api/logout` (204). Browser protections remain in effect. The editor uses no cookies.

This requires a server-wide administrator. No provider takeover, viewer grant or additional credential is needed. A viewer or demo visitor gets 403, including on a server with a read-only demo console. A provider key cannot authenticate as a user. On 401 discard the invalid session and sign in again. Stop on 403.

Read `GET /admin/editor/libraries`. Check the server ID and contract major version. Use the advertised features and limits. Each library includes its profile, scan state and active folders with ID, server display path, generation, exclusions, reachability, scan state and last successful scan (nullable Unix seconds). Store Mac mount mappings locally by server, library and folder ID. Review changed generations before using the mount again. All paths below are relative to `/admin/libraries/{library}`.

## Library mode and published changes

Check `libraryMode`, `metashareProfile` and `metashareSync` before enabling contributions. Follow the [Metashare library contract](editor-metashare.md) for mode and profile preview, server synchronization, decisions and conflict resolution. Personal libraries keep ordinary editing and source tools.

## Match observation settings

If `features` includes `matchObservations`, use [GET and PUT /references/{id}/match-observations](editor-sources.md#automatic-match-observations) with the selected library and connection. The server owns the key, file checks and delivery.

## Published source IDs

When `features` includes `sourceLinks`, use the [published contribution workflow](editor-sources.md#link-a-published-contribution) to associate existing library targets with verified remote IDs. Discover the connection with `GET /references`, read history with `GET /references/links/{kind}/{target}`, page `GET /references/links?plugin=…&kind=…` and commit one group with `POST /references/{id}/links` and an `Idempotency-Key`. This operation preserves local metadata and media.

## Read, edit and save

Set PACANIDO_URL, PACANIDO_USER, LIBRARY and VIDEO to the intended origin, account and IDs. This example replaces a video's title while preserving the other fields, associations, cover and lock. It leaves version labels unchanged.

```python
import getpass, os, requests

url = os.environ["PACANIDO_URL"].rstrip("/")
root = f'{url}/admin/libraries/{os.environ["LIBRARY"]}'
path = root + "/videos/" + os.environ["VIDEO"]
with requests.Session() as session:
    login = session.post(url + "/api/login", json=dict(
        username=os.environ["PACANIDO_USER"], password=getpass.getpass(), deviceName="Editor"))
    login.raise_for_status()
    session.headers["Authorization"] = "Bearer " + login.json()["token"]
    try:
        response = session.get(path)
        response.raise_for_status()
        video = response.json()
        body = {key: video[key] for key in ("fields", "locked", "primaryPreviewImageId")}
        body["associations"] = [
            {key: link[key] for key in ("recordId", "role", "sortOrder")}
            for link in video["associations"]]
        body["fields"]["title"] = "Harbor at dawn"
        headers = {"If-Match": response.headers["ETag"]}
        session.put(path, params={"validateOnly": "true"}, headers=headers, json=body).raise_for_status()
        saved = session.put(path, headers=headers, json=body)
        saved.raise_for_status()
        print(saved.json())
    finally:
        session.post(url + "/api/logout").raise_for_status()
```

A successful video write returns e.g. `{"id":"v","revision":13}` and `ETag: "13"`. A single PUT replaces the field set. Omitted fields and links are cleared except for alternative titles. Always supply the title and final boolean lock. Preserve the existing lock unless the user changes it. Manual edits preserve ownership. A supplied null primary preview clears the cover. Omitting that property keeps it. Use a record ID or an inline kind and name. People require Actor or Director and may share names. Use a distinct `ref` per new person and reuse it across their roles. Supply a source through `fields.sourceId` or `newSource`.

For records, use `people`, `studios`, `sources`, `genres`, `tags` or `categories`. PUT the complete editable fields of the record itself, excluding IDs, counts, portrait, logo and revision. Omitting alternativeNames preserves the existing list. Use the current profile definition for labels, custom slots and coded values. People support up to 15 integer slots, studios and videos five. Preserve existing deprecated codes during unrelated edits. Dates use YYYY-MM-DD. Omitted optional fields can be absent on read. Null clears an optional field. Single writes support `?validateOnly=true` on POST and PUT. Revalidate at commit using the quoted ETag. Handle 428 `revision_required` and 412 `stale_revision` by reading the current object and reviewing differences.

## Inventory and selections

* Page `/catalog`, `/files` and `/records/{kind}` with offset and limit (50 by default, maximum 200). Catalog filters include videos, unassigned, locked, unowned, unavailable and unplayable. Use `missing=studios` for suggestions. `ids=true` is capped at 10,000.
* For consistent large selections, start with `/snapshot?limit=500`. Hold the first cursor fixed and pass the URL-encoded `nextAfter` as `after` until null. Do not mix with offset. Apply `/changes?cursor=...` in order, persisting `nextCursor` even on empty pages until `hasMore` is false. Both default to 100 and cap at 500. Keep optional file filters (assigned and hash) constant. Remove deleted entries, whose data is null. A 409 `snapshot_required` requires a new snapshot. Superseded journal entries compact after 30 days.
* Inspect `/files/{id}` for assignment, revision, size, observed `modifiedUtcTicks` (100 ns from 0001-01-01 UTC, use a 64-bit integer), analysis state and subtitle paths. Pending or failed analysis means compatibility is unknown. Use `/files/{id}/content` with a single HTTP byte Range for preview (206, or 416 for an invalid range). Full reads return 200. No viewer history is recorded. Read existing previews at `/previews/{id}?size=320`.
* Create a video with `checked:true` and `files:[{"id":"f","fileRevision":2,"versionLabel":"HD"}]`. These files must be unassigned. PUT uses `versions` with the same shape for labels on existing versions. For PUT or DELETE of `/files/{id}/video` send the quoted **file** revision in If-Match and `?expectedVideoId=...` (explicit empty value for unassigned). PUT takes a target videoId and optional versionLabel. Release can trigger plugin rematching.
* POST to `/videos/bulk` with e.g. `{"videoIds":["a","b"],"expectedRevisions":{"a":3,"b":7},"dryRun":true,"add":[{"kind":"studios","name":"Northlight"}]}`. For `/records/tags/bulk` use e.g. `{"action":"merge","ids":["x","y"],"targetId":"y","expectedRevisions":{"x":1,"y":2},"dryRun":true}`. Re-submit with dryRun false after review. Each request is atomic. The dry run executes the validation and rolls back. Conflicts return 412 with `conflicts:[{"id":"b","revision":8}]` (null revision if missing). Discard changed IDs or review them again. Use the exact reviewed IDs and revisions in each chunk (10,000 videos or 1,000 records). Re-read a merge target before the next chunk. Use add to retain existing links. Replace clears all links of each listed kind before additions. Omitted locks stay unchanged.
* Use a unique `Idempotency-Key` (up to 128 characters) per create or committed bulk request. Reuse the same key and JSON body, including field order, after a lost response. Success is retained for 24 hours per administrator, library and route. A different body returns 409. Validation consumes no key. After retention inspect the catalog before submitting new work. Legacy console requests without checked parameters retain their original semantics.

## Local media changes

The Mac performs all file writes and handles companion files. Keep server mounts read-only. Convert outside discovery and prepare just before publishing. The server verifies the reported result and never moves, converts or deletes media. Use one fresh operation ID for each batch and distinct item IDs (1–128 ASCII letters, digits, hyphens or underscores). Up to 100 items share one deadline, one hour after preparation. Example POST to `/file-operations` for an assigned file:

```json
{
  "operationId": "edit-42",
  "items": [{
    "itemId": "a", "kind": "move", "fileId": "f", "fileRevision": 2,
    "videoId": "v", "videoRevision": 13,
    "from": {"folderId": "one", "generation": 0, "relativePath": "Incoming.mp4"},
    "to": {"folderId": "two", "generation": 3, "relativePath": "Harbor.mp4"}
  }]
}
```

Poll `GET /file-operations/edit-42` while preparing. A ready item looks like this:

```json
{
  "operationId": "edit-42", "expiresAt": 1800000000,
  "items": [{
    "itemId": "a", "state": "ready", "error": null, "outcome": null,
    "fileId": "f", "fileRevision": 2, "videoId": "v", "videoRevision": 13,
    "impact": {"affectedLibraries": [], "lastAvailableVersion": true, "verification": "sha256"},
    "retry": "checkLocalState"
  }]
}
```

Only publish a **ready** item before expiry after rechecking the mapped paths and local state. A ready receipt never proves a local action has not already happened. Persist local outcomes before sending reports. Wait for verification without repeating disk changes.

* `rename` is optional. Use it only when the server advertises the `rename` feature. Send the same fields as for `move` and change only the filename stem. The folder ID, parent directory and extension must match. The client must rename the existing file in place. The server reports `impact.verification` as `metadata`, checks that the original path disappeared and compares the destination size and last write time with the original catalog values. It retains any existing SHA-256 without reading the media. A replacement with identical size and modification time cannot be detected by these checks. Use `move` when content verification is needed.
* `move` needs the current file ID, file revision and exact source and destination. For an unassigned file use null videoId and omit videoRevision. SHA-256 is computed on demand before moving and must match the new file after the source disappears. File ID, history, links, label and assets survive. External subtitles are rediscovered.
* `addVersion` takes videoId, videoRevision, to and optional versionLabel. Leave the original alone. Report the new file's full SHA-256. The server checks the digest and video stream and attaches one new file. Use the same reviewed video revision for siblings in one operation. Only this batch's successful changes are credited.
* `deleteFile` takes the same source information as move and no destination. Show the last available version warning before deletion. Absence must be verified on a readable share. Missing files keep their association and history.
* Paths are relative to active server folders. Links, traversal, exclusions, stale mappings, existing destinations, other reservations and overlaps with active roots in other libraries block the item. Inspect `affectedLibraries` on `shared_root`. In-place replacement and cross-library transfers are unsupported.

POST `{"items":[{"itemId":"a","outcome":"succeeded"}]}` to `/file-operations/edit-42/complete`. For successful addVersion include `sha256` in the item. Send a subset at a time. Other outcomes are failed, skipped and cancelled (untouched items). Poll pending verification, including share delays. Completed items include committed IDs and revisions. Recover by GET or replay the identical preparation or report. Conflicting reuse returns 409. The server rechecks uncertain state before releasing reservations and schedules rediscovery. For conflict, failure, expiry or an unknown operation, inspect the share and refresh inventory before planning any new action. Never automatically repeat a local move, deletion or conversion. Receipts are kept for 30 days after expiry.

## Merge and removal

Preview `GET /videos/{source}/impact?targetId={target}`. Omitting targetId previews catalog deletion. Show versions, remaining playable count, discarded source fields, aggregate viewer impact and the plugin warning. Confirm a merge using POST to `/videos/{source}/merge` with `{"targetId":"t","targetRevision":7,"token":"..."}` and the quoted source revision in If-Match. Target metadata, ownership, lock and existing cover win. Versions, credits, previews and playlist entries transfer. File history follows the file ID. Favorites combine and newer ratings, reactions and watched flags win.

For deletion send DELETE to `/videos/{source}` with If-Match and the reviewed token in `If-Impact-Match`. Deletion removes the video and associated viewer data. Files remain on disk and plugins may match them again. For either operation refresh the preview after 409 `impact_changed` or 412. After a lost response inspect both IDs and the journal. Missing-file cleanup is separate and never confirms a physical deletion.

Errors normally carry code, message and optional field. Correct 400 inputs, refresh missing resources on 404 and review 409 conflicts. Respect Retry-After on 429 and 503. Retry only reads, identical operation reports and keyed writes automatically.
