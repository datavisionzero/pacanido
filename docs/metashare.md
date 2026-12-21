# Use a Metashare share

Write titles, people, studios, covers and file assignments on your Metashare share. Pacanido reads the published records and keeps playback and viewer data on your server.

[Match observations](#match-observations) are the only optional reports to the share.

## What you need

- A share that reports Contribution API `1.0.0-draft.3`, `1.0.0-draft.4` or a stable 1.x release. Other drafts and major versions return `read_unavailable`. Upgrade pacanido Server to 0.5.1 or later before upgrading a bound share from Metashare 0.1.0-rc.3 (draft 3) to 0.1.0-rc.4 (draft 4).
- The share's API address, for example `https://share.example/api/`. The address must end in `/api/` and use HTTPS. Plain HTTP is accepted only on loopback.
- A member key with **Read**. Create it in your Metashare account and use it for this server only. To send match observations, the key needs **Confirm** as well. It needs no other permission.

The key acts for its member. The share counts requests per member, so a second key of the same member does not add to the allowance. See [the request allowance](#the-request-allowance).

## Connect the share

1. Open **Metadata sources → Add source → Connect an API source**.
2. Enter the share's API address and the key. You can leave the library selection empty, because binding a library adds it.
3. Choose **Connect source**. The server reads the share's capabilities and keeps the key in its database. Protect the data volume and its backups.

The connection alone changes nothing in a library.

## Bind a library

A library is bound to one share or to none. Open **Libraries → your library → Settings → Metashare**, select the connection and choose **Preview binding**.

The preview uses the key to read the share's identity, the server's member and the profile the share publishes. It downloads the profile when the share offers the export to the key. Otherwise expand **Import the profile file manually** and supply the share's official pacanido JSON export. Nothing is changed yet. Review these details before confirming.

- the share ID and the member the key belongs to,
- the library's profile before and after, and every other library that uses this profile,
- how many videos and records the library holds and how many links will be checked,
- whether the binding turns on file matching, and in which mode.

Choose **Confirm binding**. If the share, the key, the profile or the library changed since the preview, the server answers `stale_review` and you preview again. If the day's allowance is used up, the preview answers `daily_limit_reached` with the time of the reset and leaves the library unchanged.

Confirmation changes how this library works.

- **The profile is the share's.** The server installs the published profile and selects it for the library. When the share later publishes a new revision of the same profile, the server installs it on its own.
- **Files are matched against the share.** When the share advertises its hash index and video fetch, the server compares hashes locally and requests matching videos by ID. With Remote lookup the share receives supported hashes, which can include hashes it has never seen. Both modes keep file names, paths and media bytes local.
- **The published record replaces local metadata.** A match only identifies the video and assigns the file. The server then reads the complete record from the share: title, description, dates, alternative titles, people with their credits, studios with their logos, genres, categories, tags, the source and the artwork. Identifying a person or studio requires a source link or a unique external ID. A name alone can refer to several people or studios.
- **Later changes follow.** The server checks every linked record again and again and takes over each published change. A local difference is overwritten at the next check. When the share merges two records that the library holds, the server merges the local ones the same way and keeps the favorites, ratings, playlist entries and history of both.

The **Metashare** section shows the share, the time of the last and the next check, and how many linked records are up to date, waiting for the published record, waiting for a referenced record, not applied, ambiguous, currently unavailable or archived. A record that the share no longer shows to the key keeps its last local state.

The server pauses the binding and asks for a new review when the address answers with another share ID or another member, when the share publishes a different profile, when the key is rejected or loses Read, and when the source is disabled or removed from the library. A share that is only unreachable, or an allowance that is used up, does not pause it. The server retries.

**Remove binding…** stops the checks and the file matching against the share. The library keeps its metadata, the connection and the profile. The videos stay as they are, and nothing updates them any more.

## Placeholders

The built-in source **Folder and file names** is part of every library and cannot be turned off. For every file that no other source recognized it creates a video with a title from the file or folder name, a recording date when the name starts with one, and a version label. It creates no person, studio, category or tag. This video is a placeholder. APIs mark it with `generated: true`, and the catalog shows **Placeholder**.

A placeholder is playable as soon as the scanner and file name plugin have processed it. It keeps favorites, ratings, playlist entries and history like any video. When a source later recognizes the file, the match normally keeps the same video ID. If this file belongs to a video already in the library, the server moves its viewer data to that video. Viewers see a placeholder turn into a described video.

There are several reasons a file can remain a placeholder.

- the share does not know its OSHash,
- the file is smaller than 131,072 bytes, because such a file has no OSHash,
- the share knows the video but has not published it, see [a new video on a community share](#a-new-video-on-a-community-share),
- the server asked before the hash was published and has not asked again, see below.

Configure how names become titles under **Libraries → your library → Metadata → Folder and file names → Configure**: the file name, the folder as title, a leading date with a title, or a custom pattern such as `**/{date} {title}`.

## How the server notices a new record

How soon a newly published file is recognized depends on how the library finds its files in the share.

**Remote lookup.** Metashare 0.1.0-rc.3 and development revision `a4554e6` expose hash lookup. The server cannot read an index from either version. The server asks once for each file, in batches. A hash that the share learns afterwards is not noticed on its own. You can repeat the lookup in two ways.

- **Check unmatched files again** on the connection's **Overview** asks at once about every file of this source without a match, with a failed lookup or with an outranked match.
- **Check files without a match again** on the connection sets a recheck every week or every month. It starts with never.

Both cost one request per batch of files, see [the request allowance](#the-request-allowance).

**Local hash index.** A share can publish its index of hashes through the Metadata Source API (`sync` with `hashIndex`, and `videoFetch`). When the connected share advertises both at the time of binding, the server chooses the index instead of remote lookup. It reads the index immediately and every 15 minutes by default, compares hashes on the server and reads up to 50 distinct matched video IDs at a time through `records/batch`. It checks every published version ID and OSHash against the index. The background worker reuses the same response for the initial import, including its read proof when available. The share learns no hash that it has not published itself. The schedule can be changed under **Metadata sources → the connection → Libraries → Local reference catalog**, from every five minutes to weekly or manual.

With the index, each completed update is also compared with the matches already applied. A file whose hash the share has moved to another video moves with it, and a file whose hash the share has withdrawn returns to its placeholder. A report on the share that removes a wrong hash therefore corrects every bound server without any action there.

A library that was bound while the share offered only lookup keeps Remote lookup. To change it later, choose **Verify and refresh** on the connection, select **Local hash index** under **File matching** for the library and sync the **Hash index** collection with a schedule. The [joint checks](../tests/joint/README.md) cover Remote lookup on Metashare 0.1.0-rc.3 and automatic synchronization on a share that advertises the index and video fetch. A draft 4 share still uses the same profile export, batch reads, read proofs and observation requests as draft 3.

## Match observations

This is off by default. An observation tells the share that this server holds a file with the OSHash of one of the share's published versions. It counts toward the share's trust in that match. It says that a file was present. It makes no claim that a person checked the match.

1. Give the server's key **Confirm** in addition to **Read**.
2. Choose the option in the binding preview or use **Libraries → your library → Metadata → Configure** on the share connection. The library must use **Remote lookup** or **Local hash index**.
3. Check the destination and enable observations. If the share or the key lacks the required capability, leave the option off. File matching works independently.

The server checks existing applied matches as well as new ones. It verifies published versions against the current local index or the share's records, then sends up to 50 reports at a time. Each contains the share's video ID, version ID and OSHash. Exact and probable matches qualify. A corrected version ID can be reported once for the new version. A confidence change on its own does not trigger a second report. It sends no observation for a placeholder, an unknown hash or a stale version.

**Turn off observations** clears pending reports. It cannot retract a report already received. Switching between Remote lookup and Local hash index keeps the grant. Disabling the connection, revoking its access or moving to Reference only or Offline copy ends consent.

Metashare counts a member once per file and version, across keys, libraries and earlier confirmations.

## The request allowance

The default allowance is 10,000 authenticated requests per member per UTC day. The share's administrator sets the number per role. All keys of a member and both APIs share one counter, and every request counts, whatever its outcome. When it is used up, the share answers 429 `daily_limit_reached` until midnight UTC.

Use the following estimates when choosing a schedule.

| Work | Requests |
| --- | --- |
| Local hash index | One request per page, including empty updates. A 15-minute interval costs at least 96 requests a day per library. No request for a local miss. |
| Remote lookup | One per batch of files. The batch size is the share's, up to 100. A first scan of 10,000 files costs about 100 requests. A recheck costs the same for the files without a match. |
| Reading a matched video | One read per batch of up to 50 IDs. An initial import of 200 distinct matches in four full batches costs four requests. Related records need further batches and each cover, portrait and logo needs a download. |
| Following changes | One comparison per 50 linked records in each pass, one read for the records that changed, and one capabilities request per pass. Videos, people, studios and the other records each count as a linked record. |
| Binding and profile | A few requests for the preview and the confirmation, and one download when the profile changes. |
| Observations | A few requests per batch of up to 50 files. |

The pause between two passes over a library is at least 15 minutes. For a large library the server stretches it so that a day of passes without changes stays near 2,400 requests: a library with 20,000 linked records is checked about six times a day. A library with up to 1,200 linked records is checked every 15 minutes and uses up to 2,400 requests a day for it.

`GET /admin/libraries/{library}/metashare` reports `requestsToday`: the requests this server has sent to the share's address since midnight UTC, for all libraries together. Requests that other applications send with a key of the same member are not included, but the share counts them against the same allowance.

When the allowance is used up, lookups wait until the time the share names, and the checks of every library bound to this share with this member wait as well. Nothing is lost. The **Metashare** section shows the pause and that the server will retry.

## A new video on a community share

On your own share your contributions are published at once, because you are its administrator. On a community share a contribution from a member without that trust is a submission that a reviewer approves first. Until then the share answers a lookup for the file's hash as if it did not know it.

So a video that you contributed can stay a placeholder on your server although you see your submission on the share. After the approval, the file is recognized at the next recheck in Remote lookup, or with the next update of the hash index once the share offers it.

A match on a community share can also be `probable`: the share knows the hash, but too few members have confirmed that it belongs to the video. The server applies it like an exact match, and clients mark the video as a probable match. Which matches count as exact is the share's setting.
