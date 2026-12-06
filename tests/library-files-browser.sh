#!/bin/sh
# Isolated file-browser and cleanup UI acceptance. Never mount a live media library.
set -eu
image=${1:-pacanido:0.1.0-rc.10}
work=$(mktemp -d)
server=
cleanup() {
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    rm -rf "$work"
}
trap cleanup EXIT
mkdir -p "$work/media/current/Trailers"
chmod 755 "$work" "$work/media" "$work/media/current" "$work/media/current/Trailers"
for n in $(seq -w 1 52); do
    cp samples/library/signal-480.webm "$work/media/current/Trailers/Signal $n.webm"
done
server=$(docker run --rm -d -p 127.0.0.1::8080 -v "$work/media:/media:ro" "$image")
PACANIDO_BASE_URL=http://$(docker port "$server" 8080/tcp)
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets;print(secrets.token_urlsafe(24))')
export PACANIDO_BASE_URL PACANIDO_TEST_PASSWORD
for attempt in $(seq 1 30); do
    if curl -fsS "$PACANIDO_BASE_URL/api/discovery" >/dev/null 2>&1; then break; fi
    sleep 1
done
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$server" dotnet Pacanido.dll create-admin operator
artifacts=${PACANIDO_BROWSER_ARTIFACTS:-$work/artifacts}
mkdir -p "$artifacts"
artifacts=$(cd "$artifacts" && pwd)
docker run --rm --network host --ipc=host -e PACANIDO_BASE_URL -e PACANIDO_TEST_PASSWORD \
    -e PACANIDO_BROWSER_ARTIFACTS=/artifacts -v "$artifacts:/artifacts" -v "$PWD/tests:/tests:ro" \
    pacanido-browser-test python /tests/library-files-browser.py
