#!/bin/sh
# Check the contract served by the built image and keep the verified file for packaging.
set -eu
image=${1:?Expected an image}
output=${2:?Expected an output path}
container=$(docker run --rm -d -p 127.0.0.1::8080 "$image")
trap 'docker stop "$container" >/dev/null' EXIT
base=http://$(docker port "$container" 8080/tcp)
curl --retry 10 --retry-all-errors --retry-connrefused --retry-delay 1 -fsS "$base/openapi/v1.json" -o "$output"
cmp contracts/openapi-v1.json "$output"
editor=$(dirname "$output")/editor-v1.json
curl -fsS "$base/openapi/editor-v1.json" -o "$editor"
cmp contracts/editor-v1.json "$editor"
