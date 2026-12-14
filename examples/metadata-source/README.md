# Run a Metadata Source API service

This [Python example](service.py) implements the [Metadata Source API v1 draft](../../contracts/metadata-source-v1.md) using only the standard library. It serves a fixed [Signal dataset](fixture.json) with one video, a second video [without a file version](../../contracts/metadata-source-v1.md#videos-without-a-file-version), two people, a studio and [sample artwork](../../samples/library/artwork). For a smaller implementation, start with [discovery and a single lookup](../../contracts/metadata-source-v1.md#getting-started-in-5-minutes).

Run all commands from the repository root or the extracted developer kit.

## Try a lookup

Start the service on loopback with Python 3.

```sh
python3 examples/metadata-source/service.py
```

In another terminal, inspect the advertised capabilities and look up [signal-320.mp4](../../samples/library/signal-320.mp4).

```sh
curl -fsS http://127.0.0.1:8787/v1/capabilities
curl -fsS http://127.0.0.1:8787/v1/lookup \
  -H 'Content-Type: application/json' \
  -d '{"hashes":{"oshash":"e1cd9aff5da0dca5"}}'
```

Expect an `exact` match for *Signal study*. The example also [filters videos by release date](../../contracts/metadata-source-v1.md#filter-videos-by-release-date): `-d '{"collection":"videos","limit":20,"filters":{"publishedFrom":"2026-03-14","publishedTo":"2026-03-14"}}'` sent to `v1/catalog` returns only *Relay notes*. The [WebM sample](../../samples/library/signal-480.webm) has a different hash and returns HTTP 404. Use `--port 8788` if the default port is busy and adjust the URLs accordingly.

For protected access, restart the service with `METADATA_SOURCE_KEY` set in its environment. Include `-H "Authorization: Bearer $METADATA_SOURCE_KEY"` in both curl commands with the same variable set in the second terminal.

## Connect pacanido

When pacanido runs directly on the same host, keep the example above running. For the [default Compose installation](../../README.md#install-the-pilot-candidate), loopback belongs to the pacanido container. Run the example in its network namespace instead, with the two required directories mounted read-only.

```sh
docker run --rm --network "container:$(docker compose ps -q pacanido)" \
  -v "$PWD/examples/metadata-source:/demo/examples/metadata-source:ro" \
  -v "$PWD/samples/library/artwork:/demo/samples/library/artwork:ro" \
  python:3-slim python /demo/examples/metadata-source/service.py
```

1. Use a test library with an unassigned copy of `signal-320.mp4`. The default Compose mount includes it under `/media`. Leave **Folder and file names** disabled for this test.
2. Open **Metadata sources → Add source → Connect an API source**. Enter `http://127.0.0.1:8787/` as the base URL. Leave the key blank for the public example.
3. Select the library and choose **Remote lookup**. Keep **Import exact matches automatically** unchecked and select **Connect source**.
4. Once the file has been scanned and hashed, open **Catalog → Suggestions** and review *Signal study*. The example advertises batch support, so pacanido can call `v1/lookup/batch` even for one file.

To try [offline matching](../../README.md#metadata-sources), use a fresh test library, select **Offline copy** and sync **Videos and versions** under **Local reference catalog**. Stop the example with Ctrl+C and add the MP4 to that library. Matching and import use the completed local copy.

## Check your own service

Serve the same [fixture](fixture.json) on a test endpoint. Advertise only the capabilities you implement. In a Python environment with `jsonschema` and `referencing` installed, replace the example URL below with your base URL. For protected access, set `METADATA_SOURCE_KEY` in the test environment.

```sh
python3 tests/metadata-source-contract.py --url http://127.0.0.1:8787/
```

See the [compatibility checklist](../../contracts/metadata-source-v1.md#implement-and-test-a-service) for expected responses and the full test commands.
