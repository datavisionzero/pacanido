#!/bin/sh
# Isolated catalog UI acceptance: browsing, reading and editing metadata. Never mount a live media library.
set -eu
. "$(dirname "$0")/lib.sh"
image=${1:-pacanido:0.4.4}
work=$(mktemp -d)
server=
cleanup() {
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    rm -rf "$work"
}
trap cleanup EXIT
mkdir -p "$work/media/Trips" "$work/media/Loose"
cp samples/library/signal-320.mp4 "$work/media/Trips/The.Big.Trip.2019.1080p.mp4"
cp samples/library/signal-320.mp4 "$work/media/Loose/Lake.Weekend.2021.720p.mp4"
cp samples/library/signal-480.webm "$work/media/Loose/Grandma reading.webm"
cp samples/library/signal-480.webm "$work/media/Loose/VID_20240102_101500.webm"
chmod -R a+rX "$work"
server=$(docker run --rm -d -p 127.0.0.1::8080 -v "$work/media:/media:ro" "$image")
PACANIDO_BASE_URL=http://$(docker port "$server" 8080/tcp)
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets;print(secrets.token_urlsafe(24))')
export PACANIDO_BASE_URL PACANIDO_TEST_PASSWORD
wait_ready "$server" "$PACANIDO_BASE_URL/api/discovery"
sh tests/media-fixture.sh "$server"
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$server" dotnet Pacanido.dll create-admin operator
artifacts=${PACANIDO_BROWSER_ARTIFACTS:-$work/artifacts}
mkdir -p "$artifacts"
artifacts=$(cd "$artifacts" && pwd)
docker run --rm --network host --ipc=host -e PACANIDO_BASE_URL -e PACANIDO_TEST_PASSWORD \
    -e PACANIDO_BROWSER_ARTIFACTS=/artifacts -v "$artifacts:/artifacts" -v "$PWD/tests:/tests:ro" \
    pacanido-browser-test python /tests/catalog-browser.py
