# Server and Metashare integration

Run from the root of the server repository. The test only needs Docker, Python 3 and local images. Use a disposable share. The harness creates its own accounts, keys, database and media copy. It publishes only to the temporary local service. No Editor installation, real member key or production data is used.

```sh
docker build -t pacanido:metashare-first .
docker build -t pacanido-browser-test -f tests/Browser.Dockerfile .
sh tests/share-run.sh pacanido:metashare-first metashare:0.1.0-rc.3
```

Pass your local Metashare image tag as the second argument. Docker also needs `postgres:18-alpine`. The [shell runner](../share-run.sh) creates an isolated network with loopback-only ports and removes the containers, network and temporary files on exit. The server and share use the same network namespace so the HTTP endpoint is on loopback.

The [test client](../share-run.py) checks the following sequence.

1. Scan both sample encodings and verify their placeholder titles, IDs and versions.
2. Connect a member key, preview the profile and bind the library. Verify that neither hash has a match and that observations are off.
3. Publish two videos, one studio and one person through the Contribution API using a separate member key. In Remote lookup, run one recheck. For a service with the index and video fetch, wait for the next scheduled update without touching the server.
4. Verify the retained video IDs, published records, shared credits and exact markers. Open the binding preview in Chromium, verify cancellation, enable observations for the known matches, check the share's response and turn off consent.
5. Sign in to the web player in Chromium and verify both titles.
6. Mark one video as a favorite and give it a rating. The only member is also the publisher, so the share administrator removes the wrong version through direct moderation. Verify that the share archives the video and returns `missing` in `records/batch` and, with a previous read proof, `archived` in `records/changes`. In index mode the next scheduled update must restore the placeholder with its viewer data and leave the other video intact. In Remote lookup there is no index publication to release a file.

## Timed index and withdrawal check

Metashare 0.1.0-rc.3 offers Remote lookup. Metashare 0.1.0-rc.4 offers the local index and selective fetch. Use the local test service to verify the **server** side of the index contract independently of a Metashare release. This test needs .NET 10, Python 3, FFmpeg and FFprobe.

```sh
dotnet build src/Pacanido
python3 -u tests/metadata-sources.py --scheduled
```

Allow a little over 30 minutes. The test starts the actual server, binds a library and waits for two 15-minute jobs. A publication makes one placeholder a probable match. Withdrawal of that hash restores a placeholder with the viewer's favorite and rating. The test checks the outgoing observations and fails on a remote hash lookup. The normal `python3 tests/metadata-sources.py` run advances the test database's due dates and also exercises confidence promotion, journal entries, restart, unavailable records and reassignment to another video and version.

To verify both 15-minute intervals against a real share, run `sh tests/share-run.sh pacanido:metashare-first metashare:0.1.0-rc.4` or use another local image with `hashIndex` and `videoFetch`. The runner selects the index automatically and allows 15 minutes plus processing time for each of the two publications.
