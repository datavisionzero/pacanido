# Metadata sources

The [vision](VISION.md#metadata-sources) describes how viewers use the catalog. The [acceptance record](ACCEPTANCE.md) covers the current workflows. The [original Metashare migration plan](https://github.com/datavisionzero/pacanido/blob/v0.5.1/metashare-first-server.md) records the earlier transition.

## Give every file a video

- The scanner and built-in file name source give an unrecognized file a playable placeholder. Directories provide a second view of the same videos and create no records.
- A later match keeps viewer data. A second version of a linked video joins that video. Clients distinguish generated, probable and exact results and follow changes through the journal.
- Providers can inspect the inventory and export sidecars. Metadata editing belongs on the share. The administration console manages library access, sources, priorities, scan status and confirmed cleanup.

## Connect a share or another source

- A library can bind one Metashare share. The server follows published records through the Contribution API, including dependencies, profile revisions and merges. [Set up a share](docs/metashare.md) with a dedicated member key.
- A library can also use independent [Metadata Source services](contracts/metadata-source-v1.md). Priority determines which result applies. Connection keys and local reference collections are separate for each source.
- Choose remote lookup, local index, offline copy or reference-only use per library. A bound share offering both `hashIndex` and `videoFetch` gets an automatic index schedule. Only a completed publication can withdraw a match. Correct errors at the source.
- Explicit consent enables match observations for published OSHashes with Remote lookup or Local hash index.

## Verify the protocol

The [example service](examples/metadata-source/README.md), [fixtures](examples/metadata-source/fixture.json), [OpenAPI document](contracts/metadata-source-v1.json) and [conformance suite](tests/metadata-source-contract.py) cover the wire protocol. The [server integration suite](tests/metadata-sources.py) exercises independent credentials, batching, backoff, offline matching, interrupted updates, applied matches and automatic publication changes.

## Check the next Metashare release

The [two-product run](tests/joint/README.md) verifies a disposable share, server and web player. Metashare 0.1.0-rc.3 supports Remote lookup. Metashare 0.1.0-rc.4 supports a local hash index with selective fetch. Check publication and withdrawal against each new release and record the result in [acceptance](ACCEPTANCE.md).
