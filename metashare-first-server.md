# Server tasks for the Metashare-first architecture

The server follows the Metashare-first plan in the Editor repository (`47c4600`). On server 0.4.4 (`9584cf3`), all 325 .NET tests, the Metadata Source integration and conformance tests and the Metadata Source OpenAPI validation passed. The baseline [Test](https://github.com/datavisionzero/pacanido/actions/runs/50501367378) and [Nightly acceptance](https://github.com/datavisionzero/pacanido/actions/runs/50590116597) workflows passed on Linux. The phase 0 comparison used Metashare 0.1.0-rc.3 (`5f09478`, Contribution API `1.0.0-draft.3`).

**Passed** records a server check on the integrated checkout. **Passed (test service)** records a server check against a service that implements the index contract. See [verification](#verification) for the remaining cross-product check. The findings and contract facts below describe the phase 0 baseline.

## What the review found in 0.4.4

- **Placeholders exist and are off by default.** The built-in plugin `org.pacanido.filenames` (`FileNames.cs`) creates a video for every file that no other enabled source matched. It waits until every other enabled matcher has answered for the file. A source that is down delays it for a bounded time: three retries end as `failed`, and five failed requests disable the source. Creating a library enables no plugin, and `tests/ownership.py` asserts that the file name plugin is offered and not enabled.
- **Three templates write records.** `fileName`, `folderTitle` and `dateTitle` write none. `studioTitle`, `categories`, and `custom` with `{studio}`, `{category}`, `{subcategory}` or `{tag}` write studio, category and tag records. So does `extraFolders: "tags"` with any template. With `studioTitle` the second video of a studio folder already becomes a suggestion, because reusing a studio by name alone needs a review.
- **Replacement is a takeover in place.** A match reuses the placeholder's video and keeps its ID, so favorites, ratings, playlist entries and history stay without a merge. `VideoLifecycle.Merge` runs only when the source video is already linked to another video of the library.
- **A bound library blocks replacement.** `PluginMatching.Apply` raises a suggestion whenever the file already has a video and the library has a binding. The import in `Sidecars.cs` answers 409 `review_required` for the same case. The import also links only the video in a bound library and leaves new people and studios unlinked.
- **The worker follows links only.** `MetashareWorker.cs` pages over `sourceLinks`. A fresh link lands in `review` unless the local record equals the published one, and any image or unlinked reference makes them unequal. When the worker adopts a record, it creates and links every referenced record that has no link yet. It never reuses an unlinked local record, so a person imported without a link gets a second record.
- **Conflict states come from two places.** `pending`, `rejected`, `approved`, `awaitingPublication` and `otherSource` derive from `shareDecisions`, which only the Editor route `…/decision` writes. `local`, `conflict` and `kept` derive from the stored base and the hold flag. `unverified` and `review` come from the comparison of a fresh link.
- **The worker stops instead of following.** A changed profile pauses the binding, because the profile is downloaded only when an administrator previews or saves the binding. Two linked records that the share merged end as `ambiguous`.
- **Index matching exists and has three gaps.** `SourceMatching.Local` stamps every index hit `exact`. `SourcePages.ReadRecord` rejects an index record with any member besides `id` and `versions`, and a version with any member besides `id` and `hashes`. An index match imports no artwork. The sync plan counts in hours, from 1 to 8,760, with 0 for manual.
- **Applied matches never change.** `SourceMatching.Reset` clears only `none`, `failed` and `suggested` after a publication. The worker ignores version changes of a record. Detaching a file in the console deletes its match row and wakes the runner, which applies the same hit again.
- **The recheck works in every mode.** **Check unmatched files again** (`POST /admin/plugins/{id}/recheck`) clears `none`, `failed` and `dismissed` rows in every match mode and also reaches files that have a placeholder. Only the periodic recheck (`recheckDays` 7 or 30) is limited to remote lookup.
- **Six causes produce a suggestion.** A probable match. Automatic import turned off for the source (`plugins.autoApply`). A video owned by a source of the same or higher priority, by an API key, or locked. An existing video in a bound library. A person or studio that matches by name alone. Different source IDs behind one name. A colliding or conflicting hash is a file error and no suggestion.
- **Observations are tied to remote lookup.** `ObservationSettings.Current`, `MatchObservations.Enqueue` and `PluginRunner.MatchSource` require the mode `remote`, and `PluginAdmin.EnableForLibrary` deletes the grant when the mode changes. Turning observations on queues every hashed file of the library and looks each one up remotely, which sends unmatched hashes to the share.
- **Binding turns matching off.** Saving a binding adds the source to the library with the match mode `off` (`MetashareSettings.cs`). An administrator has to choose a mode afterwards. The schema allows one binding per library, and the endpoint must use HTTPS outside loopback.
- **The marker is half there.** `owner` names the plugin or key in the video detail and in the snapshot and change journal. The video list has no marker. Nothing marks a probable match.
- **Unmatched files are hidden but not absent.** A file without a video is missing from the video list and from versions, and playing it answers 404 `unknown_file`. The media snapshot and change journal carry it with `videoId: null`, its relative path and its OSHash.
- **The worker's request use is close to the allowance.** One page costs at least two requests, plus one per adopted record and artwork download. A large library reaches about 5,800 requests a day in steady state. The share allows 10,000 a day per member, and the Editor's key belongs to the same member.
- **Plugins write through the Provider API.** Every matcher, including the Metadata Source client, imports through `POST …/imports` and `…/staged` in process. The route goes and the import code stays.
- **This repository has no `AGENTS.md`.** The Editor and Metashare require English for repository content, and every document here is English. This file follows that.

## Approach

1. Change behavior inside the existing code first. Phase 1 turns placeholders on, lets a match replace them in a bound library and makes the worker adopt. It removes two refusals and no feature.
2. Phase 2 adds what the plan needs from matching: confidence, the short schedule, re-evaluation and observations. Editing stays in place and unused.
3. Phase 3 removes editing route by route, then the tables and the tests that only editing reached.
4. Phase 4 rewrites the documents and the SDKs.

Keep `dotnet test tests/Pacanido.Tests` and `python3 tests/metadata-sources.py` passing after every step. The Docker scripts under `tests/` run in CI on Linux, which is the reference.

The server follows last in each phase. Phase 1 needs nothing new from Metashare. Tasks 2.1 to 2.5 can be built against the example service in `examples/metadata-source` before Metashare ships its index.

## Contract facts at the phase 0 baseline

Verify these again when a pinned revision changes.

- **OSHash.** Start with the file size in bytes. Add the 8,192 little-endian 64-bit words of the first 65,536 bytes and of the last 65,536 bytes, wrapping at 2⁶⁴. Write 16 lowercase hexadecimal digits with leading zeros. A file below 131,072 bytes has no hash, and the scanner records `file_too_small`.
- **Test vectors.** Metashare shares four vectors between its service and its web app. Byte `i` follows the pattern.

  | Size | Pattern | OSHash |
  | ---: | --- | --- |
  | 131,072 | `0xff` | `000000000001c000` |
  | 200,000 | `i % 251` | `e19d5212c9812cd6` |
  | 131,072 | `(i * 7 + 3) % 256` | `60a0df1f5fa1c000` |
  | 1,000,003 | `(i * 31) % 256` | `3f7fc000408ee243` |

  `samples/manifest.json` lists `e1cd9aff5da0dca5` for `signal-320.mp4` (672,100 bytes) and `875f31b11a0ff60a` for `signal-480.webm` (1,267,803 bytes).
- **Files the server scans.** `.mp4 .m4v .mkv .mov .webm .avi .mpg .mpeg .ts .m2ts`. It skips reparse points.
- **Key.** The server uses one member key with Read, plus Confirm when it sends observations. The default daily allowance of 10,000 requests counts per member across all keys and both APIs. The share answers 429 `daily_limit_reached` when it runs out.
- **What the reviewed share serves.** `hashLookup`, `batchLookup`, `catalog`, `search` and `artwork`. `POST v1/sync` and `POST v1/video` answer 404, and Metashare’s tests assert both.
- **Lookup document.** It leaves out aliases, studio logos and technical fields, and names the matching version without its version ID. A match is `exact` or `probable`. The confirmation threshold is 0 by default, so every match on such a share is exact.
- **Published records.** `POST contributions/v1/records/batch` and `POST contributions/v1/records/changes` take 1 to 50 record IDs with any permission. The batch returns the complete record with version IDs. The change token covers the confidence.
- **Observations.** `POST contributions/v1/match-observations` takes 1 to 50 items and needs Confirm. An item ends as `counted`, `already_counted`, `own_match`, `disputed` or `unavailable`.
- **Metadata Source contract.** The baseline held `1.0.0-draft.8`. Metashare pinned it at `daa6dab`. A sync page takes a limit of 1 to 100 and returns a snapshot or changes with deletions. An expired cursor answers 410. An index item holds the video ID and its complete versions. `videoFetch` requires `sync` with `hashIndex`.

## Decisions for the server

These decisions incorporate the six answers from 20 December 2026.

- **A library may have no share.** It then shows placeholders, or what another Metadata Source service supplies. The binding modes `personal` and `metashare` become bound or not bound.
- **The file name plugin is part of every library.** It cannot be turned off and stays last in the order. It derives a title and a date. The templates `fileName`, `folderTitle`, `dateTitle` and `custom` with `{title}` and `{date}` stay.
- **Every match applies.** `autoApply` goes. A probable match applies and is marked.
- **Rules replace the Suggestions list.** A match that a source of higher priority outranks is recorded as `outranked` and tried again when the order changes. A person or studio is reused only through its source link or a unique external ID, and otherwise gets its own record. A colliding hash stays a file error. A video without an owner can be taken by any source.
- **The share's record comes from one path.** In a bound library a hit identifies the video and creates the link. For an index match, the matcher checks the versions in `records/batch` against the local index. The worker adopts that same snapshot with aliases, logos and artwork. Other Metadata Source connections continue to use `videoFetch` for selective reads.
- **Worker states.** `current`, `incoming`, `dependency`, `blocked`, `ambiguous`, `missing` and `archived` stay. Match rows keep `applied`, `none` and `failed`, and gain `outranked`.
- **Media API markers.** A video carries `generated` (boolean) and `matchConfidence` (`exact`, `probable` or null). A file version carries `matchConfidence` too. Both appear in the list, the detail, versions, the snapshot and the change journal.
- **Folder grouping.** A video's folder is the directory of its file below the library folder. The media API lists directories and filters videos by directory. No record is created. The grouping covers every video, matched or not. Apps offer it as one view beside the catalog and show it by default only for a library without a share.
- **Index schedule.** Intervals count in minutes, with 15 as the default and 5 as the minimum. A bound share that offers the index gets index matching without a further setting. A 15-minute sync costs at least 96 requests a day when nothing changes.
- **Re-evaluation needs a completed publication.** Only a completed snapshot or change set of the same source moves or releases a file. An unreachable share, an expired key or a deleted cache changes nothing. A release never deletes a video or viewer data.
- **Videos without a file stay until an administrator removes them.** A video that loses its last file, or whose record the share archives, keeps its viewer data and is hidden from lists. Nothing deletes it automatically. The console removes all such videos of a library in one step.
- **Viewer data follows a lone file.** When a file moves to another video and was the only file of the video it leaves, favorites, ratings, playlist entries and history move with it. Otherwise they stay with the old video.
- **Other sources keep the in-process import.** Metadata Source services and .NET matcher plugins stay and import as today. The Provider API becomes read-only apart from generated images. The sidecar import tools and the migration from the HTTP lookup plugin go. The sidecar export stays.
- **The console keeps a read-only catalog.** The catalog and file views stay and show the match state of each file, because nothing else shows why a file is still a placeholder.
- **Observations stay opt-in.** The binding dialog offers them. They never send a hash the share has not published.
- **Transport.** HTTPS outside loopback, bearer authentication and an endpoint that ends in `/api/` stay.

## What the server needs from Metashare

Phase 1 needs nothing new. The server looks hashes up remotely and an administrator rechecks by hand.

| Need | Used by | Detail |
| --- | --- | --- |
| `sync` with `hashIndex` | 2.2 | Consistent snapshots, change lists with deletions, and 410 for an expired cursor, as the contract defines them. |
| `videoFetch` | 2.2 | `POST v1/video` for a video ID from the index, with the same IDs and hashes. |
| Confidence per indexed version | 2.1, 2.4 | Metashare pins the contract revision from task 2.1 first. Server 0.4.4 rejects an index record with an unknown member, so both sides change together. A change of confidence appears in the next change set. |
| Version IDs equal to the Contribution API's | 2.8 | The index version `id` is the ID that `records/batch` returns, so an observation needs no lookup. |
| Observations for index matches | 2.8 | `match-observations` accepts an observation that no lookup preceded. |
| Allowance | 2.2, 2.13 | A first snapshot costs one request per 100 videos. The worker, the index and the Editor share the member’s daily allowance of 10,000 requests by default. Document this or lift it for the server's key. |
| Deletion semantics | 2.5 | A hash that moves appears under its new video in the same change set. An archived or withheld video appears in `deleted`. |

## Contract changes the server makes

| Contract | Change | Task |
| --- | --- | --- |
| Metadata Source API | `1.0.0-draft.9`: optional `confidence` (`exact` or `probable`) on each version of a `hashIndex` item. Absent means exact. The guide, the OpenAPI document, the example service, the fixtures and the conformance test change together. | 2.1 |
| Metadata Source API | The text on locks, suggestions and ownership describes the new rules. No operation changes. | 3.5, 4.2 |
| Media API (`contracts/openapi-v1.json`) | `generated` and `matchConfidence` on videos, `matchConfidence` on file versions, in every response that carries them. | 2.6 |
| Media API | A directory listing per library and a directory filter on the video list. | 2.7 |
| Media API | `locked` leaves the detail and the journal. | 3.5 |
| Provider API | Every writing operation for metadata goes. Reading, the sidecar export and uploads of generated images stay. | 3.4 |
| Editor API | `contracts/editor-v1.json`, `editor.md`, `editor-catalog.md`, `editor-metashare.md` and `editor-sources.md` are retired, with the route `/openapi/editor-v1.json`. | 3.1 |
| SDKs | TypeScript, Swift, Kotlin and .NET gain the markers and the directory calls and lose the writing calls. | 2.6, 2.7, 4.3 |

## Phase 1 · First loop

Done when a file hashed in the Editor and published on a local share appears with its metadata in a playback app after a manual recheck, with no call from the Editor to the server. The server's part is proven when tasks 1.1 to 1.8 pass against a disposable share.

Do the tasks in this order. 1.2 to 1.4 give placeholders. 1.5 to 1.7 give the binding and adoption.

| ID | Task | Check | Status |
| --- | --- | --- | --- |
| 1.1 | **Baseline.** Run `dotnet test tests/Pacanido.Tests`, `python3 tests/metadata-sources.py`, `python3 tests/metadata-source-contract.py` and the contract validation on `9584cf3`, and note the CI result for the Docker scripts. Add the four shared OSHash vectors and a file of 131,071 and of 131,072 bytes to the scanner tests. | The numbers stand in the first paragraph of this file. The vectors pass. | Passed |
| 1.2 | **Placeholders for every library.** Enable `org.pacanido.filenames` when a library is created (`POST /admin/libraries` in `Program.cs`) and for every existing library at startup. Remove its switch per library from `PluginAdmin.cs` and `web/library-plugins.jsx`. Keep it last in the order. Adjust `tests/ownership.py`. | A new library with one file and no other source shows a playable video after the scan. A file below 131,072 bytes gets one too. An unreachable source does not hold up the placeholder while it retries. | Passed |
| 1.3 | **Titles only.** Remove `studioTitle`, `categories`, the placeholders `{studio}`, `{category}`, `{subcategory}` and `{tag}`, and `extraFolders` from `FileNames.cs` and its settings form. `FileNames.Document` writes no studio, category or tag. | No setting creates a record. Two files in one folder give two placeholders and no suggestion. A saved setting with a removed template falls back to `fileName`. | Passed |
| 1.4 | **Mark generated videos in the list.** Add `generated` to `GET /api/media/libraries/{library}/videos` (`Browse.cs`) and to the detail (`VideoMetadata.cs`), derived from the owner. The full marker set follows in 2.6. | A placeholder reads `generated: true` in list and detail. A matched video reads `false`. | Passed |
| 1.5 | **Binding turns matching on.** Saving a binding enables the source with remote lookup in place of `off` (`MetashareSettings.cs`). The confirmation states that OSHashes of unmatched files go to the share. Removing the binding stops lookups. | After binding, a scan looks up every hashed file with no further setting. A file without a hash is never sent. | Passed |
| 1.6 | **A match replaces the placeholder in a bound library.** Remove the refusal for bound libraries in `PluginMatching.Apply` and the 409 `review_required` in `Sidecars.cs` when the target is a placeholder. Link new people and studios at import in a bound library (`Sidecars.cs`, the guard before `SourceLinks.Insert`). | A placeholder with a favorite, a rating, a playlist entry and history is replaced. Its ID and viewer data are unchanged. Each person and studio exists once and is linked. | Passed |
| 1.7 | **The worker adopts.** A fresh link is adopted from `records/batch` without a comparison, and a published change overwrites the local record (`MetashareWorker.cs`, `MetashareRecords.cs`, `MetashareGraph.cs`). The states `unverified`, `review`, `local`, `conflict` and `kept` are no longer produced. Their removal follows in 3.6. Wake the worker after an import in place of waiting for the next page. | A record with artwork and a new studio is adopted completely within one worker pass. A local difference made through the old editor is overwritten at the next change. | Passed |
| 1.8 | **Disposable share run.** Derive a runner from `tests/joint/run.sh` that starts Metashare and the server, sets up a share, binds a library and publishes the two sample files through the Contribution API. Recheck with `POST /admin/plugins/{id}/recheck`. | Both files show as placeholders first and with the published metadata after the recheck, in the media API and in the web player. The run leaves no containers, keys or files behind. | Passed |
| 1.9 | **Status note.** State at the top of `README.md` that editing moves to Metashare and name the plan. | The first screen of the README matches the server. | Passed |

## Phase 2 · Fast and unattended

Done when the same file appears within one sync interval, with the Editor closed after publication. The server's part is proven when task 2.14 passes.

Tasks 2.2, 2.8 and 2.14 use the index test service until Metashare exposes the index and video fetch. The two-product test automatically selects the advertised mode.

| ID | Task | Check | Status |
| --- | --- | --- | --- |
| 2.1 | **Confidence in the index contract.** Provide `1.0.0-draft.9` in the repository with the optional `confidence` on index versions: `contracts/metadata-source-v1.md` and `.json`, `examples/metadata-source`, `tests/metadata-source-contract.py`. Read and store it in `SourcePages.ReadRecord` and the hash cache. | The conformance test passes with and without the member. A value other than `exact` or `probable` fails the page. | Passed |
| 2.2 | **Index matching by default.** A binding to a share that offers `sync` with `hashIndex` and `videoFetch` gets the mode `index` and a schedule without a further setting (`MetashareSettings.cs`, `SourceCache.cs`, `SourceSync.cs`). Remote lookup remains for a source without an index. | After binding, the first snapshot completes and files match with no lookup request. The share receives no hash it has not published. | Passed (test service) |
| 2.3 | **Minute intervals.** Replace `intervalHours` with minutes in the schema, `SourceCache.cs`, `SourceSync.cs` and `web/source-cache.jsx`. Allow 5 to 525,600 and 0 for manual. | A plan of 15 minutes runs on time. A failed run backs off as the contract says and does not shorten the interval. | Passed |
| 2.4 | **Apply and mark probable matches.** `SourceMatching.Local` passes the indexed confidence on. `PluginRunner.Complete` applies both levels. Store the confidence with the applied match. Remove the `autoApply` branch, and the column in 3.5. | A probable hit applies and reads `probable`. A later change set to `exact` updates the marker without touching the video. | Passed |
| 2.5 | **Re-evaluate applied matches.** After a completed publication, compare every applied match of that source with the index (`SourceMatching.Published`). Keep it when the hash still names the video. Move the file when the hash names another video. Release the file to a placeholder when the hash is gone. Move the viewer data with a file that was the only file of its video. Hide a video without a playable file from the media lists (`Browse.cs`) and keep it. Remove `DELETE /admin/libraries/{library}/files/{id}/video` with 3.5. | A hash moved on the share moves the file at the next sync. A removed hash gives a placeholder again. An aborted sync, a 401 and a deleted cache each change nothing. A video left without a file keeps its viewer data and is absent from the list. A favorite follows a lone file and stays behind when the old video has a second file. | Passed |
| 2.6 | **Media API markers.** Add `generated` and `matchConfidence` to the list (`Browse.cs`), the detail (`VideoMetadata.cs`), versions (`Catalog.cs`) and the journal triggers (`Sync.cs`). Update `contracts/openapi-v1.json`, the four SDKs and `tests/openapi.sh`. | A client that only follows the change journal sees a placeholder become a probable and then an exact match. The served contract equals the file. | Passed |
| 2.7 | **Folder grouping.** List the directories of a library with their video counts and filter the video list by directory (`Browse.cs`, `Folders.cs`). Show the grouping in the web player. | A library with nested folders lists each level. Moving a file changes its group at the next scan. No studio or category record exists for a folder. | Passed |
| 2.8 | **Observations with the index.** Allow the grant in index mode (`ObservationSettings.cs`, `MatchObservations.cs`, `PluginRunner.MatchSource`, `PluginAdmin.EnableForLibrary`). Queue a file when its index match applies and take the version ID from the index. Remove the remote lookup of queued files. | Turning observations on sends no request for an unmatched hash. Each applied match is observed once. Changing the interval keeps the grant. | Passed (test service) |
| 2.9 | **Rules in place of suggestions.** Record `outranked` and retry on a change of order. Reuse people and studios by link or unique external ID only (`PluginMatching.cs`, `Sidecars.cs`). Stop writing `suggested`. | Each of the six causes from the review ends applied, outranked or failed. The console offers no Suggestions view. | Passed |
| 2.10 | **Follow merges and archival.** When the share merges two linked records, merge the local ones and keep the viewer data of both. When it archives or withdraws a video, keep the local video with its viewer data and hide it once it has no file. `ambiguous` remains for a case the share itself reports as unresolved. | Two linked people merged on the share become one local person with all their videos. | Passed |
| 2.11 | **Remove videos without a file in one step.** Extend the cleanup in `LibraryFiles.cs` (`GET` and `POST /admin/libraries/{library}/cleanup`) and its dialog in `web/files.jsx`. The preview counts the videos without a playable file, and one confirmed run deletes all of them with their viewer data. | The preview shows the count. One confirmation removes every such video and no other. A video that regained a file after the preview makes the run answer `cleanup_preview_changed`. Nothing runs without the confirmation. | Passed |
| 2.12 | **Profile updates without an administrator.** The worker downloads and applies a changed profile of the bound share in place of pausing with `profile_changed` (`MetashareWorker.cs`, `Profiles.cs`). It still pauses for a changed share ID and for a rejected key. | A profile revision published on the share reaches the library within one worker pass. A different share at the same address pauses the binding. | Passed |
| 2.13 | **Request budget.** Ask for 50 records per page and read discovery once per pass (`MetashareWorker.cs`). Back off on 429 `daily_limit_reached` until the allowance resets. Show the day's request count in the console. | A library with 20,000 linked records stays below 3,000 requests on a day without changes. A 429 pauses the worker and loses no pending change. | Passed |
| 2.14 | **Unattended run.** Extend the runner from 1.8: publish a file while the server runs, with no console action. | The file shows its metadata within one interval. A report on the share that removes the hash returns it to a placeholder within one interval. | Passed (test service) |

## Phase 3 · Removal

Done when no product contains a code path for local metadata edits and each test suite passes. The server's part is proven when task 3.9 passes.

| ID | Task | Check | Status |
| --- | --- | --- | --- |
| 3.1 | **Editor API.** Remove `Editor.cs`, `FileOperations.cs`, the discovery and login routes of the Editor and `/openapi/editor-v1.json`. Delete `contracts/editor*.md`, `contracts/editor-v1.json`, `tests/editor.py`, `tests/editor.sh` and the two Editor steps in `.github/workflows/test.yml` and `tests/openapi.sh`. | No route below `/admin/editor` answers. CI passes without the Editor contract. | Passed |
| 3.2 | **Catalog editing routes.** In `AdminCatalog.cs` remove `POST`, `PUT` and `DELETE` for videos, `videos/bulk`, `PUT files/{id}/video`, impact and merge, and the writing record routes with `records/{kind}/bulk`. Keep the reading routes that the console uses. Remove source search and manual source links (`SourceReview.cs`, `SourceSelections.cs` and the routes in `SourceLinks.cs`). Remove the migration from the HTTP lookup plugin (`LibrarySourceSwitch.cs`, `LegacyLookup.cs` and the `metadata-sources/migrate` call in the console). | Removed paths return 404. Removed methods on a retained read path return 405. The console's catalog and file views load. | Passed |
| 3.3 | **Web catalog editor.** Delete `web/catalog-editor.jsx`, `catalog-bulk.jsx`, `catalog-controls.jsx`, `catalog-references.jsx` and `catalog-model.jsx`. Remove editing, lock, handover and suggestion controls from `catalog-video.jsx`, `catalog-records.jsx`, `catalog.jsx` and `files.jsx`. Keep the catalog and file views read-only and show the match state of each file. | No form in the console changes metadata. `tests/catalog-browser.py` and `tests/admin-browser.py` pass or are removed with their subject. | Passed |
| 3.4 | **Provider API writes.** Remove `POST` and `PATCH` videos, associations, `DELETE` videos, merge, file assignment, the writing record routes, `imports` and `staged` as routes. Keep the import code as the path plugins call in process (`Sidecars.cs`, `Plugins.cs`). Keep reading, the sidecar export and the uploads of generated images. | A provider key cannot change a record. A plugin match still imports. `tests/provider-sync.py` covers the reading half. | Passed |
| 3.5 | **Locks, handovers, suggestions and `autoApply`.** Remove the lock and handover routes and the detach route in `Ownership.cs`, `videos.locked`, the `handovers` table, `plugins.autoApply`, the match states `suggested` and `dismissed`, `GET /admin/plugins/suggestions` and its actions, and `locked` from the media API. Keep ownership and priority. | `PluginMatching.Refusal` reads owner and priority only. No response contains `locked`. | Passed |
| 3.6 | **Conflict handling.** Remove the comparison in `MetashareGraph.cs` and `MetashareRecords.cs`, the states `unverified`, `review`, `approved`, `awaitingPublication`, `local`, `conflict`, `kept`, `pending`, `rejected` and `otherSource`, the routes `metashare/records…`, `…/decision` and `…/resolve`, and the tables `shareDecisions` and `shareLinkProof`. Remove the mode `personal` from the binding and `web/metashare.jsx`. | `Link.State` returns only the states listed under the decisions. A library is bound or not bound. | Passed |
| 3.7 | **Schema.** Drop `editorOperations`, `editorItems`, `editorPaths`, `handovers`, `shareDecisions`, `shareLinkProof` and the removed columns. Raise `Database.SchemaVersion`. No migration keeps their data. | A database created by the new version has none of them. `tests/migration.py` covers only what stays. | Passed |
| 3.8 | **Tests and fixtures.** Go through `AdminCatalogTests.cs`, `OwnershipTests.cs`, `MetashareTests.cs`, `tests/ownership.py`, `tests/catalog-lifecycle.py`, `tests/sidecars.py`, `tests/metadata.py`, `tests/plugins.py`, `tests/catalog-extensions.py`, `tests/portable-tools.py` and `tests/joint`, and remove the cases whose subject is gone. Keep the cases for ownership order, adoption and re-evaluation. | Every remaining test names behavior that still exists. `dotnet test` and the CI scripts pass. | Passed |
| 3.9 | **Search for leftovers.** Search `src`, `web`, `sdk`, `contracts` and `tests` for `locked`, `suggested`, `dismissed`, `handover`, `autoApply`, `review_required`, `editor`, `decision`, `localBase` and `personal`. | Each hit is explained or removed. | Passed |

## Phase 4 · Documentation and apps

| ID | Task | Status |
| --- | --- | --- |
| 4.1 | Rewrite `README.md`, `VISION.md`, `ROADMAP.md` and `PLUGINS.md` for the new model. Section 4 of the roadmap, "Use sources in the editor", goes. | Passed |
| 4.2 | Rewrite `contracts/README.md` and the ownership text of `contracts/metadata-source-v1.md`. Bump the media API version in `contracts/openapi-v1.json`. | Passed |
| 4.3 | Update `sdk/README.md`, the four SDKs and the examples. `examples/provider.py`, `import-sidecar.py` and `import-collection.py` go with the writing routes. `export-sidecar.py` stays. | Passed |
| 4.4 | Show a subtle marker for generated placeholders and probable matches in the web player (`wwwroot/player*.js`) and hand the two fields to the native apps. | Passed |
| 4.5 | Rewrite `tests/joint/README.md` and `ACCEPTANCE.md` for the two-product run and add release notes under `docs/releases`. | Passed |
| 4.6 | Describe the setup with an own share from the server's side: key with Read, binding, observations, what a placeholder is and why a new video on a community share can stay one until it is approved. | Passed |

## Verification

The [acceptance commands](ACCEPTANCE.md) and [two-product runner](tests/joint/README.md) reproduce the checks. The release notes describe [what changes for clients and installations](docs/releases/metashare-first.md).

| Check | Result on 20 December 2026 |
| --- | --- |
| Server | All 381 .NET tests passed. The Python migration, catalog, discovery, Metadata Source and release pipeline checks passed. Both OpenAPI files validated. The served Media and Provider API matched the checked-in 3.0.0 document. |
| Disposable shares | The server and Metashare 0.1.0-rc.3 and `a4554e6` ran together using Remote lookup. Two placeholders kept their IDs, adopted the published videos, person and studio and appeared in Chromium. Opt-in and opt-out worked. The share accepted a correction from its administrator. |
| Unattended server | With `python3 -u tests/metadata-sources.py --scheduled` the hosted server ran two real 15-minute intervals against the index test service. It adopted and observed a probable match 2.0 seconds after the first job was due and restored the placeholder 1.1 seconds after the second was due. The favorite and rating survived. There was no lookup request. |
| Changes and privacy | The faster test also checked promotion to exact, journal replay, a restart, hidden records, reassignment to a different video and version, and withdrawal. Only the two applied video and version pairs were reported. Separate tests verified that a replacement version ID supersedes any queued observation, even when the video ID stays the same. The other sample and the 131,071-byte file never left the server. |
| Requests | The 20,000-link test allows for six passes at 401 requests plus 96 empty index checks. This gives an upper bound of 2,502 requests per day for the unchanged library in this test. |
| Acceptance | The catalog, file, browser and SDK suites passed. All four SDKs ran their provider and player examples. The Kotlin device test passed on an Android 15 emulator. |
| Removal audit | Old names remain in schema removal and negative tests. `editor` is also the shared dialog CSS class. `decision` records a cleanup outcome, `personal` describes viewer data, and lock and dismissal terms remain for account access, synchronization, file permissions and UI notices. |

### Cross-product check still pending

Metashare `a4554e6` does not expose `sync` with `hashIndex` and `videoFetch`. Repeat `sh tests/share-run.sh SERVER_IMAGE METASHARE_IMAGE` with a build that advertises both. Tasks 2.2, 2.8 and 2.14 then run against the share's own index, including a real correction. The server contract is available here as `1.0.0-draft.9`. Publishing a tagged release and pinning it in Metashare are separate steps.

## Open points

There are no open server design questions. The six answers from phase 0 cover removal of videos without a file, viewer data after a move, the Provider API, the read-only console, folder grouping and the schedule.
