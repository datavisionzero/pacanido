#!/bin/sh
# Package the release image. Use --acceptance to run the nightly suites against it first.
# Everything is built and tested from a clean export of HEAD, never from the working tree, and each
# run starts with an empty output directory so that the checksums only cover this run.
# PACANIDO_ALLOW_DIRTY=1 exports the tracked modifications as well, for development only.
set -eu
case "$#:${1:-}" in
    0:|1:--acceptance) ;;
    *) echo "Usage: sh scripts/package-pilot.sh [--acceptance]" >&2; exit 2 ;;
esac
image=${PACANIDO_IMAGE:-pacanido:0.5.1}
output=${PACANIDO_RELEASE_DIRECTORY:-dist/pilot}
revision=HEAD
if [ -n "$(git status --porcelain --untracked-files=no)" ]; then
    if [ "${PACANIDO_ALLOW_DIRTY:-}" != 1 ]; then
        echo "Tracked files are modified. Commit them first, or set PACANIDO_ALLOW_DIRTY=1 for a development build." >&2
        exit 1
    fi
    # A commit object with the tracked modifications; neither the stash list nor the working tree changes.
    revision=$(git stash create)
fi
if [ -d "$output" ] && [ -n "$(ls -A "$output")" ]; then
    echo "$output is not empty. Remove it or set PACANIDO_RELEASE_DIRECTORY to a new directory." >&2
    exit 1
fi
mkdir -p "$output"
output=$(cd "$output" && pwd)
revision=$(git rev-parse --verify "$revision^{commit}")
source=$(mktemp -d)
cleanup() {
    rm -rf "$source" 2>/dev/null || echo "Could not remove all of $source" >&2
}
trap cleanup EXIT
git archive "$revision" | tar -xf - -C "$source"
git archive --format=tar.gz -o "$output/pacanido-developer-kit.tar.gz" "$revision" -- \
    LICENSE README.md ACCEPTANCE.md VISION.md ROADMAP.md PLUGINS.md metashare-first-server.md docs design/bildfenster Dockerfile .dockerignore compose.yaml compose.https.yaml contracts samples sdk examples plugins tests scripts deploy src web
echo "$revision" > "$output/revision.txt"
cd "$source"
dotnet test tests/Pacanido.Tests > "$output/unit-test.log"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Pacanido/Pacanido.csproj)
sh scripts/build-image.sh native --build-arg PACANIDO_VERSION="$version" --build-arg PACANIDO_REVISION="$revision" -t "$image"
if [ "${1:-}" = --acceptance ]; then
    sh tests/acceptance.sh "$image"
fi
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
sh tests/openapi.sh "$image" "$output/openapi-v1.json"
docker image inspect "$image" --format '{{.Id}} {{.Os}}/{{.Architecture}}' > "$output/image.txt"
docker save "$image" -o "$output/pacanido-image.tar"
gzip -f "$output/pacanido-image.tar"
(cd "$output" && sha256sum pacanido-image.tar.gz pacanido-developer-kit.tar.gz openapi-v1.json org.pacanido.hash-lookup-*.zip Pacanido.Plugins.Abstractions.*.nupkg > SHA256SUMS)
