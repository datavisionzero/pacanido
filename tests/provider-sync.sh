#!/bin/sh
# Test the exact release binaries against an isolated database using the host .NET 10 runtime.
set -eu
image=${1:-pacanido:0.1.0-rc.13}
work=$(mktemp -d)
container=$(docker create "$image")
cleanup() {
    docker rm "$container" >/dev/null
    rm -rf "$work"
}
trap cleanup EXIT
docker cp "$container:/app/." "$work/"
PACANIDO_TEST_DLL="$work/Pacanido.dll" python3 tests/provider-sync.py
