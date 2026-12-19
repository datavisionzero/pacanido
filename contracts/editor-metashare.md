# Metashare libraries in the native editor

Use the [administrator session](editor.md) and [Editor OpenAPI](editor-v1.json). All routes below are relative to `/admin/libraries/{library}/metashare`. Send JSON with a pacanido administrator Bearer token. Browser clients also send the normal admin request header. A provider key cannot sign in. A viewer or demo session cannot read comparisons. Responses are private and marked no-store.

## Establish the destination

1. Read `GET /admin/editor/libraries`. Require `libraryMode`, `metashareProfile`, `metashareSync` and `sourceLinks` before using this workflow. Older servers support ordinary catalog editing. Treat absent mode as personal. Every library has one `mode`, either `personal` or `metashare`. It applies to every existing and new video, person, studio, category, genre, tag and source.
2. Read `GET` on the library route. Check `ready`, the complete endpoint including the path, the connection ID (`plugin`), `shareId`, reviewed profile and `generation`. A personal library has no active destination. A paused library retains its identity and local work. Stop submission preparation on an error. Recheck before sending and after changing accounts or reconnecting.
3. Independently check the member's Contribution API discovery at that destination. Match the share and published profile and evaluate the member's live rights and requirements. The member on the Mac can differ from `serverMemberId`. Scope editor work by server ID, pacanido account, library, connection, endpoint, share and editor member. Invalidate outstanding requests when the context changes. Never send the Mac key to pacanido, even for approval tracking.
4. Save the operation UUID, reviewed local revisions, temporary references and submission receipt in the Mac queue. Only the Mac sends submissions, follows private decisions and presents editorial choices. Local edits and server imports never enqueue proposals. Journal changes are cache invalidations. Use explicit user intent for every submission.

Example status excerpt for an active library

```json
{
  "mode": "metashare", "plugin": "org.pacanido.remote.abc",
  "endpoint": "https://example.test/team/api/",
  "shareId": "524c867a-265a-48b0-8ff3-0cc8a6943fcb",
  "serverMemberId": "1ce051a0-b777-4e50-a198-eeb0fcb1e78a",
  "generation": "9DB15A", "ready": true, "error": null,
  "profile": {"id":"org.pacanido.standard","name":"Standard","publisherRevision":null,"revision":1},
  "states": [{"state":"current","count":42}], "checkedAt":1797378300, "nextCheck":1797379200
}
```

The full response includes the profile definition, `sources` with connection IDs and endpoints, and the last discovered `recordTypes`. A null `nextCheck` on an active library means an administrator must review the connection. State counts reflect the last persisted checks for targets still in the local catalog. The switch preview also excludes deleted targets and counts pending submissions even before their first publication link. Read the record for live local revisions and decisions.

## Review and commit mode and profile

Create the API connection in server administration with its own Read key. It can start with no library grants. Show the selected endpoint before contacting it. `POST /preview` uses the selected connection and its server credential for discovery and any advertised download. A personal preview requires no network. Send one of the following bodies.

```json
{"mode":"personal"}
```

```json
{"mode":"metashare","plugin":"org.pacanido.remote.abc","endpoint":"https://example.test/team/api/"}
```

Start without a file. When `GET contributions/v1/capabilities` reports `profile.exportAvailable: true` for the server key, pacanido checks `GET v1/capabilities` and downloads the published JSON from `GET contributions/v1/profile/export` under the same API root. The server accepts up to 1 MiB and follows no redirects. Both APIs must agree on the profile ID and publisher revision for a custom profile. Standard uses the metadata wildcard and omits the publisher revision in the export. The server validates the definition and rechecks the share, member and profile after download. A failed download stops the review. Retry after resolving the error. A supplied file must agree with the downloaded definition.

The flag states that the server key has Read access, not that requests remain today. When the share's daily allowance is used up, discovery or the download answers 429 and preview or apply fails with 429 `daily_limit_reached` and a time to try again. The library stays unchanged and the manual file import remains available. If the flag is false, pacanido checks the installed profile. For a missing or outdated custom profile, repeat the preview with the official export embedded in the request.

```json
{
  "mode":"metashare",
  "plugin":"org.pacanido.remote.abc",
  "endpoint":"https://example.test/team/api/",
  "profileFile":{
    "id":"metashare.examplecustomprof","name":"Archive","publisherRevision":7,
    "definition":{
      "labels":{"videos.customString1":"Location"},
      "externalIds":{"people.externalId1":"archive"},
      "codes":{"people.genderId":{"1":{"meaning":"Example"},"2":{"meaning":"Retired","deprecated":true}}}
    }
  }
}
```

For a manual import, compare the export with the publisher through a trusted channel. Discovery exposes enabled field semantics, systems, labels and code tables. It does not sign the file or independently attest presentation-only labels such as `credits.Actor`. The built-in Standard ID is `org.pacanido.standard`, with null publisher revision. The metadata source wildcard alone grants no profile alignment. The local profile revision drives local journals and ETags. Never compare it with a publisher revision. Display additional fields marked `requiredBy: "share"` as proposal requirements separately. Refresh them from the editor member's discovery even if no record changed.

Example preview excerpt

```json
{
  "review":{
    "mode":"metashare","addReferenceOnlyGrant":true,
    "profileSource":"download","profileDescription":"Film archive profile",
    "impact":{"videos":30,"records":14,"linked":0,"pending":0,"unresolved":0,"observationGrants":0},
    "affected":[{"id":"lib","name":"Archive","dependentRecords":0,"willPause":false}],
    "observationsUnchanged":true
  },
  "confirmation":"opaque-review-digest"
}
```

Show the origin in `review.profileSource` (`download`, `file` or `installed`) and `profileDescription` when present. Display the actual old and new destinations, both profile definitions (`before`, `after`), revisions, impacted libraries, extra requirements and consequences. A previously unassigned source gets reference-only access. Other enabled plugins must support the new profile. A switch of profile IDs with dependent values is refused. Resolve conflicting labels, code assignments and external ID systems before retrying. A shared definition update can pause other bound libraries for independent review. Installation, selection, journals and binding commit atomically.

After explicit confirmation, `PUT` the same configuration to the library route with the returned `confirmation` added. The server repeats discovery, any advertised download and the local checks. If the reviewed export or destination changes, obtain a new preview and confirmation. The background worker never installs profile updates. Success returns fresh status and replaces the generation. For a lost response, read status before retrying. A switch preserves local data, links, comparisons and decisions. Reconnect the original context to finish its work. A different connection never inherits the old links. A connection pinned to another share cannot be reused for a replacement share. Create a new connection. Disable incompatible source grants and refresh their metadata capabilities before reassigning them.

Personal mode stops record synchronization and contribution workflows. Ordinary source lookups, imports and the independent [match observation consent](editor-sources.md#automatic-match-observations) retain their settings. Review those separately when disconnecting. No mode or profile change enables OSHash feedback.

## Read and resolve records

Use `GET /records?generation=9DB15A` and repeat with `&after=<nextAfter>` until null. Pages contain up to 100 links. The cursor is local to this pass. Repeat after binding changes and use the normal editor journal to refresh local targets. Page rows include `target`, `kind`, `remoteId`, local and published revisions, last checked state and comparison version. `baseRevision` here is the **local** revision at alignment.

For details read `GET /records/videos/v?generation=9DB15A`. Substitute any of `videos`, `people`, `studios`, `categories`, `genres`, `tags`, `sources` and its local ID. An unlinked target can also have editor decisions. Example excerpt

```json
{
  "kind":"videos","target":"v","remoteId":"exvideo000000001","version":4,"state":"conflict",
  "localBase":{"revision":3,"fields":{"title":"Harbor"}},
  "base":{"revision":2,"document":{"title":"Harbor"}},
  "local":{"revision":5,"fields":{"title":"Local title"},"locked":false,"associations":[],"images":[]},
  "published":{"revision":3,"changeToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","document":{"title":"Web title"},"versions":[]},
  "decisions":[],"redirects":[]
}
```

`base` and `published` contain filtered batch results without private read proofs in the share's ID space. `localBase` and `local` use local IDs. The common pair can be null. A link proves identity only. Initial matching fields and verified associations can establish equality. Existing artwork requires review. For a missing or archived record, any retained published snapshot is historical. Display redirects by previous ID, survivor and time. Show all maintained fields and associations together.

| State | Editor behavior |
|---|---|
| unverified, review | Wait for discovery or present initial differences. |
| current | Aligned. Do not treat imported changes as contribution work. |
| incoming, approved, awaitingPublication | Allow the worker to finish or wait for a visible approved revision. |
| local, conflict, kept | Preserve local changes. Present the common pair, current local and latest publication. |
| pending, rejected, otherSource | Follow the original member operation. Preserve rejected work until a decision. |
| blocked, dependency, ambiguous | Review locks, owner priority, names, IDs, multiple bindings and artwork availability. No partial graph is committed. |
| missing, archived | Retain local data. Only an explicit archived response proves archival. Show missing as “Currently unavailable”. Show lastSuccessfulAt (nullable Unix seconds) and nextCheck from library status. Treat read_unavailable and source_authentication as separate library access problems. |

`POST /records/videos/v/resolve` with the live comparison version, local revision and published change token

```json
{"generation":"9DB15A","version":4,"localRevision":5,"changeToken":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","action":"acceptPublished"}
```

`acceptPublished` replaces the complete supported metadata and artwork after another targeted read, preserving ownership, locks, file assignments, generated images and viewer data. `keepLocal` keeps a protected local divergence. For an editorial merge, save the reviewed result through normal checked catalog editing, refresh the comparison and keep the result locally until a later explicit submission. A pending operation prevents resolution. Success returns the new record view. After an interrupted response read the view again before any further choice.

## Coordinate private decisions

Before submitting saved work, report each affected target with `POST /records/{kind}/{target}/decision`. Use a stable operation UUID for each reviewed submission attempt. Use the actual submitted pacanido revision, including when sending a late message. Never replace it with a newer local revision. The editor member UUID comes from the member's discovery. The server trusts the authenticated administrator's report of private status.

```json
{
  "generation":"9DB15A","shareId":"524c867a-265a-48b0-8ff3-0cc8a6943fcb",
  "memberId":"82b36fbc-79ce-48fc-9cc6-496e94476541","operation":"b2b8c2f4-4fdb-4710-a84d-d777ae0c3776",
  "localRevision":5,"status":"pending"
}
```

The same endpoint accepts `rejected` for a terminal nonpublication, including a confirmed withdrawal, and `approved` for confirmed publication. For approval include the verified final `remoteId` and a positive `approvedRevision` from the published **record**, obtained by reading that ID after approval. Submission revisions are independent. If the record remains unavailable keep the hold and retry the read.

```json
{
  "generation":"9DB15A","shareId":"524c867a-265a-48b0-8ff3-0cc8a6943fcb",
  "memberId":"82b36fbc-79ce-48fc-9cc6-496e94476541","operation":"b2b8c2f4-4fdb-4710-a84d-d777ae0c3776",
  "localRevision":5,"status":"approved","remoteId":"exvideo000000001","approvedRevision":3
}
```

- Persist decisions on the Mac before delivery. Replay identical messages after a lost response. Terminal outcomes cannot be replaced by a delayed pending message. The response is the current record view. Public changes alone never establish an approval or a rejection.
- When pacanido was unavailable, deliver pending or the final decision directly on reconnection after rechecking the context. A local change against the common pair is already protected without a hold. Unsaved Mac drafts remain the editor's responsibility. A server cannot protect an unreported private draft against changes to a still-aligned server copy.
- For new publications persist final IDs first. Use the [verified group link operation](editor-sources.md#link-a-published-contribution) with its own idempotency key before reporting approval. Link dependencies first. The bound source verifies links with Contribution API batch reads. Its audited link-only revision increment is safe. Any additional local edit requires review. Never resend a submission to repair a link.
- The worker reads the actual publication including web corrections and adopts it only if no intervening edit or protection prevents it. Rejection preserves work. A rejected new target with no public link can be acknowledged at `/resolve` using `keepLocal`, version 0, generation, current local revision and the rejected `operation` UUID in place of a change token.

## Scheduling, errors and recovery

The worker checks up to 25 links per page using `POST contributions/v1/records/changes` with revision and snapshot token, and `POST contributions/v1/records/batch` on first read and changes. It never pages the remote catalog. Direct dependencies use groups of up to 50. Each linked person and studio has its own check. New dependencies, associations, static images, revisions, comparison and playback journal updates commit together per root. Complete version lists including confirmation changes remain in the comparison. They never create local files or rewrite labels. The [catalog additions](editor-catalog.md) participate in local snapshots, revision checks and conflict resolution. A change to a list is a change to the record. An aligned publication can remove previously published alternatives when the field is supported. A source without that field preserves local alternatives.

pacanido requires a share that reports Contribution API contract `1.0.0-draft.3`, `1.0.0` or a later `1.x` release. It compares versions, never the exact string, and ignores response members, actions and record types it does not know. A share on `1.0.0-draft.1` or `1.0.0-draft.2` predates the contract: discovery fails with 409 `read_unavailable` and synchronization pauses until the operator updates the share and an administrator reviews the connection again. pacanido detects published changes by record identity, revision and change token, never by comparing whole responses.

On each refresh pacanido checks the server key's Contribution discovery. The booleans `recordReadProof`, `studioLogoArtwork` and `profile.exportAvailable` say what the server key may do now. With `recordReadProof: true`, batch requests send `Prefer: include-read-proof`. A directly published result can supply an opaque proof. It stays in the server database and travels only to the same connection in a changes item alongside the exact published ID, revision and change token. The editor never needs this credential. Rotation leaves comparison versions unchanged. Already visible records without a proof get a targeted batch read, including after a key change. Redirects require a direct read of the survivor for its own proof. While the flag is false, batch requests omit the header. A rejected comparison triggers rediscovery before a retry without the extension.

With `studioLogoArtwork: true` and live Source `artwork`, the worker reads visible studio `document.logoImageId` values via `GET v1/artwork/{id}` on the same connection. Reuse checks the remote ETag when available. The worker never requests private uploads. Without support it leaves the local logo in place. A published removal with support clears the aligned logo. A failed download preserves the previous image and common pair for retry. A local change, including removing the image, participates in the same conflict checks as metadata. An explicit acceptance rechecks both versions before commit.

Due work is polled every 15 seconds, with a 30-second page interval, a 15-minute interval after a completed pass and a three-minute work budget per library. A durable cursor resumes interrupted work. Already committed rows are safe to check again. Transient errors use exponential backoff and Retry-After, shared across the same share and server member on quota responses. Revocation, identity mismatch and profile drift pause synchronization. Restore authorization and repeat preview and confirmation. No background transfers run in safe mode.

Errors use the standard JSON `code`, `message` and optional `field`, for example `{"code":"stale_review","message":"Reload the library, record and review before continuing."}`.

| HTTP | Action |
|---|---|
| 400 invalid_field, invalid_profile, source_authentication | Check parameters, export and server connection. |
| 401, 403 | Reauthenticate or stop if access was revoked. |
| 404 unknown_library | Refresh the library list. |
| 409 personal, source_changed, read_unavailable, profile_changed, profile_in_use, external_id_conflict, profile_unsupported, profile_rollback, profile_revision_conflict, incompatible_profile, review_required | Keep work. Review destination, values, installed plugins and publisher export before retrying. |
| 409 pending, ambiguous, dependency, protected_video | Resolve the named precondition first. |
| 412 stale_review | Reload generation, comparison and revisions. Require a fresh choice. |
| 429 daily_limit_reached | The share's daily allowance for the server key is used up. Nothing changed. Retry after the time in the message. |
| 502 invalid_source, 503 source_unavailable | Keep the last common pair. Check service compatibility and retry later. |
