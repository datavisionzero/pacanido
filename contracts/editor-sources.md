# Metadata sources in the web editor

The built-in web editor adds an optional administration workflow in rc.21. Existing clients can continue using [Editor API 1.0.0](editor.md) and [the media and provider API](openapi-v1.json) unchanged. The [source protocol](metadata-source-v1.md) is implemented by the external service. Its API key belongs on the server.

All paths below are relative to `/admin/libraries/{library}/references`. Use the administrator session. A client can check availability with the first operation and hide the feature on an older server. This extension is separate from the published native editor contract.

- `GET` lists granted connections with their ID, name, local and remote collection names, and live search and browse capabilities. Local results are available even if a service is disabled.
- `POST /{plugin}?live=false` searches the completed local collection by name, exact ID or video hash. The body contains `collection`, optional `query`, optional `cursor` and `limit` from 1 to 20. Pass the returned `nextCursor` for the next page. Use `live=true` only after a deliberate choice to contact the service. An empty query uses browsing and a nonempty one uses search.
- Each result includes a review token, source and remote identity, fields, a linked local ID if known, and up to ten local candidates with their fields and revisions. A video includes versions and parts with entries for its source, classifications and credits. `versions` is an empty array for a source video without a file version: it can be reviewed and saved like any other, and no file matches it by hash. An entry can include a dependency for a category parent or studio owner. Display the proposed changes before using them. Names alone do not identify people.
- `GET /images/{token}` previews available artwork. A local review only uses cached images. Live reviews can fetch protected artwork. Previews do not replace library images.
- `GET /links/{kind}/{target}` lists the original connection names, source IDs, remote IDs and current grant status for a library record or video. Link history remains available after removal of a connection.

## Save a reviewed draft

Use the existing checked video create or replace operation, with its normal revision, lock and assignment rules. Copy only the video fields the administrator selected into the draft. Include `videoReference` with the video token to retain its provenance. For each chosen association include its `kind`, normal credit fields where applicable, and a `reference` object. Use `sourceReference` at the top level for a video source. A new video using references needs a current `fileRevision` for each assigned file.

- To create a shared record, supply `{"token":"…","create":true}`. For a subcategory or a studio with an owner, include the reviewed parent or owner choice under `dependency`.
- To reuse one, supply `{"token":"…","target":"local-id","revision":4,"update":[]}`. Include only explicitly approved field names in `update`. These edits affect every use of that shared record. An existing binding must reuse the linked ID.
- Use the same choice for both roles of a person. Preview the complete operation with `validateOnly=true` if needed. Metadata, links and file assignments commit together. Changing the upstream catalog never automatically overwrites local edits.

Review tokens are opaque, library-scoped and held in a bounded in-memory cache for up to one hour. Re-query after a restart, eviction, changed binding or replaced cached result. A stale selection returns HTTP 409. File and video preconditions still return HTTP 412. A merge moves links to the retained record. Removing a local record removes its own links.

A video link also steers later matching. When a file matches a version of a linked source video by hash, it becomes a version of the linked library video instead of a new video. The usual ownership and lock rules apply, so a match for a locked video waits as a suggestion. The server writes the same link when it imports a match, so every later version of that source video joins the same library video. A video that then shows another source video loses its former link from that connection.

A video needs no file. Create it without `files` to keep the reviewed metadata of a source video before a file exists. The built-in console creates videos for unassigned files only.

`GET /admin/libraries/{library}/metadata-sources/{plugin}/cache/{collection}` lists cached records. Each item carries `versions`, the number of file versions with a hash, which is `0` for a video without a file version.
