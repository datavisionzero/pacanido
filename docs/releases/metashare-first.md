# Metashare-first · Unreleased

Build the [server from source](../../README.md#install-pacanido) to try these changes. The published 0.4.4 images and developer kit predate them.

## Library and playback

Every library creates a playable placeholder for each unrecognized file. Files smaller than 131,072 bytes have no OSHash and keep their placeholders. The player groups videos by directory by default in libraries without a share. It labels placeholders and probable matches. Directory names never create catalog records.

[Bind a library](../metashare.md) to one share with a dedicated member key with Read. Publish metadata on Metashare. The server follows published records, artwork, merges and profile revisions. It applies probable matches immediately and updates their markers when confidence changes. Report incorrect matches to the share.

When the share advertises `sync` with `hashIndex` and `videoFetch`, binding starts a local index with a default interval of 15 minutes. A complete index publication can move a file to another video or restore its placeholder. Viewer data follows the only file of a video. When several versions lose their matches together, viewer data stays with the original video. A connection failure or an empty cache leaves applied matches alone.

Videos left without a file remain available for administrator cleanup. Review the counts in the library's file view before confirming. One confirmation removes the listed videos and their viewer data. A file that returns before confirmation invalidates the preview.

## Service availability and privacy

Metashare 0.1.0-rc.3 and the tested development revision `a4554e6` support Remote lookup. This mode sends file hashes to the share. For a publication after scanning, choose **Check unmatched files again** or configure a periodic recheck. The [integration tests](../../tests/joint/README.md) cover Remote lookup with Metashare and scheduled index matching and withdrawal with a test service. The real index check requires a Metashare build that exposes both endpoints.

Local index matching keeps unknown hashes on the server. Optional match observations send the OSHash and published video and version IDs of known matches. They require explicit consent and Confirm in addition to Read. The default request allowance is 10,000 a day across all keys of a member. See the [request estimates](../metashare.md#the-request-allowance) before shortening an interval.

## Breaking changes

- The Editor connects directly to Metashare. The server's Editor API and console editing tools are gone, including locks, handovers, suggestions and local conflict resolution. Source priority still decides which match applies.
- [Media and Provider APIs 3.0.0](../../contracts/openapi-v1.json) expose `generated`, `matchConfidence`, `hasShare` and directory navigation. Start a fresh snapshot and use the [updated SDKs](../../sdk/README.md). Provider credentials allow reads and optional generated sprite uploads. Metadata writes and sidecar imports have been removed. Sidecar export still uses schema 1.
- [Metadata Source API 1.0.0-draft.9](../../contracts/metadata-source-v1.md) adds optional per-version `confidence` in the index. Omitted confidence means `exact`. Other Metadata Source services continue to work.
- Rebuild .NET plugins against [plugin API 2.0.0](../../PLUGINS.md). Matchers return results for in-process import. To try the reference plugin before new packages are published, run `sh scripts/package-plugin.sh plugins/HashLookup out` and install the ZIP from `out`. Packages for API 1 in the published catalog target earlier servers.

## Storage and rollback

Use a fresh volume or back up the entire data volume with the server stopped. Schema 27 removes the old editing, review and lock data and resets the sync journal on upgrade. There is no conversion of pending edits or proposals. To roll back, restore the pre-upgrade data volume with its original server image. Keep the media folders unchanged.
