#!/bin/sh
# Build, run acceptance, and package the exact image that passed.
set -eu
image=${PACANIDO_IMAGE:-pacanido:0.1.0-rc.10}
output=${PACANIDO_RELEASE_DIRECTORY:-dist/pilot}
mkdir -p "$output"
dotnet test tests/Pacanido.Tests > "$output/unit-test.log"
docker build -t "$image" .
docker build -t pacanido-browser-test -f tests/Browser.Dockerfile .
sh tests/lan-discovery.sh "$image" > "$output/lan-discovery-test.log"
sh tests/provider-status.sh "$image" > "$output/provider-status-test.log"
sh tests/provider-sync.sh "$image" > "$output/provider-sync-test.log"
PACANIDO_TEST_SCRIPT=tests/record-external-ids.py sh tests/docker-playback.sh "$image" > "$output/record-external-ids-test.log"
PACANIDO_BROWSER_TEST=1 sh tests/restore-proxy.sh "$image" > "$output/installation-test.log"
sh tests/library-files.sh "$image" > "$output/library-files-test.log"
sh tests/library-files-browser.sh "$image" > "$output/library-files-browser-test.log"
sh tests/admin-browser.sh "$image" > "$output/admin-browser-test.log"
sh tests/https.sh "$image" > "$output/https-test.log"
sh tests/file-identity.sh "$image" > "$output/file-identity-test.log"
sh tests/player-session.sh "$image" > "$output/player-session-test.log"
sh tests/sdk-build.sh "$image" > "$output/sdk-test.log"
sh tests/plugins.sh "$image" > "$output/plugins-test.log"
sh tests/plugin-template.sh > "$output/plugin-template-test.log"
# Plugin packages and the plugin API package are release assets; the plugin index points at them.
sh scripts/package-plugin.sh plugins/HashLookup "$output" > "$output/plugin-packages.json"
dotnet pack src/Pacanido.Plugins.Abstractions -c Release -o "$output" > /dev/null
python3 - <<'PY'
from pathlib import Path
import json,jsonschema,hashlib,struct
root=Path('samples/library')
manifest=json.loads(Path('samples/manifest.json').read_text())
assert set(manifest)=={p.relative_to(root).as_posix() for p in root.rglob('*') if p.is_file()}
for name,entry in manifest.items():
    data=(root/name).read_bytes()
    assert len(data)==entry['sizeBytes'] and hashlib.sha256(data).hexdigest()==entry['sha256']
    if 'oshash' in entry:
        value=len(data)+sum(i for (i,) in struct.iter_unpack('<Q',data[:65536]+data[-65536:]))
        assert f'{value % 2**64:016x}'==entry['oshash']
jsonschema.validate(json.loads((root/'signal.pacanido.json').read_text()),json.loads(Path('contracts/sidecar-v1.schema.json').read_text()))
PY
container=$(docker run --rm -d -p 127.0.0.1::8080 "$image")
trap 'docker stop "$container" >/dev/null' EXIT
base=http://$(docker port "$container" 8080/tcp)
curl --retry 10 --retry-all-errors --retry-connrefused --retry-delay 1 -fsS "$base/openapi/v1.json" -o "$output/openapi-v1.json"
cmp contracts/openapi-v1.json "$output/openapi-v1.json"
docker image inspect "$image" --format '{{.Id}} {{.Os}}/{{.Architecture}}' > "$output/image.txt"
docker save "$image" -o "$output/pacanido-image.tar"
gzip -f "$output/pacanido-image.tar"
tar --exclude=node_modules --exclude=.build --exclude=.gradle --exclude=.kotlin --exclude=build --exclude=bin --exclude=obj --exclude=__pycache__ -czf "$output/pacanido-developer-kit.tar.gz" \
    LICENSE README.md ACCEPTANCE.md VISION.md PLUGINS.md Dockerfile .dockerignore compose.yaml compose.https.yaml compose.discovery.yaml contracts samples sdk examples plugins tests scripts deploy src web
(cd "$output" && sha256sum pacanido-image.tar.gz pacanido-developer-kit.tar.gz openapi-v1.json org.pacanido.hash-lookup-*.zip Pacanido.Plugins.Abstractions.*.nupkg > SHA256SUMS)
