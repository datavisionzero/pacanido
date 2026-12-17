# Alternative titles, names, studio logos and availability

Check the features array in GET /admin/editor/libraries. Paths below are relative to /admin/libraries/{library}. All additions are optional for older clients and servers.

## catalogAliases

Catalog video rows include `alternativeTitles`. Video detail and POST/PUT use `fields.alternativeTitles`. People and studio list items, the `record` in record detail and flat record POST/PUT bodies use `alternativeNames`. Snapshot and change data use these keys directly. In Metashare comparisons see local.fields and localBase.fields. Examples of editable fields

```json
{"title":"Harbor","alternativeTitles":["Port","Hafen"]}
```
```json
{"name":"Sunrise","alternativeNames":["Daybreak","Aube"]}
```

These ordered string arrays are optional. Missing on read means empty. Omit on write to preserve even on replacement. Send [] or null to clear. Keep the primary value. Use at most 50 alternatives of 1–255 text elements each after trimming (also at most 4080 Unicode code points each). Within one record all names including the primary must be distinct after collapsing whitespace, lowercasing invariantly and expanding ß to ss. Accents remain significant. Use normal validation and If-Match. Search with q on catalog and record lists. Always identify targets by ID.

## studioLogos

Read nullable `logoId` on studio records, including snapshot and change data. Resolve it through GET /previews/{id} with optional size 320 or 1280. In comparisons local.logoId and localBase.logoId are local asset IDs. Published document.logoImageId belongs to the share. Never PUT either ID in metadata.

PUT /records/studios/{id}/logo with raw static PNG, JPEG or WebP (Content-Length required, 16 MiB and 40 million pixels maximum), or DELETE this path to remove. Both require the quoted studio revision in If-Match. Success returns HTTP 200, the new quoted ETag and e.g. `{"id":"s","revision":4,"logoId":"asset"}` (null on deletion). Refresh on 412, including after a lost response. Save metadata and image sequentially using the returned revision.

## metashareAvailability

GET /metashare/records and GET /metashare/records/{kind}/{target} include nullable `lastSuccessfulAt` (Unix seconds of last confirmed publication). Only state `archived` proves archival. Render `missing` as “Currently unavailable” (German “Derzeit nicht verfügbar”). Both retain historical snapshots and local work. Display the library's nextCheck for automatic retries. A paused library with error source_authentication requires restoring access and reviewing the binding.
