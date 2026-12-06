#!/bin/sh
set -eu
image=${1:-pacanido:0.1.0-rc.10}
container=$(docker run -d --rm -p 127.0.0.1::8080 -v "${PACANIDO_TEST_MEDIA:-$PWD/samples/library}:/media:ro" "$image")
trap 'docker stop "$container" >/dev/null' EXIT
PACANIDO_BASE_URL=http://$(docker port "$container" 8080/tcp)
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets; print(secrets.token_urlsafe(32))')
export PACANIDO_BASE_URL PACANIDO_TEST_PASSWORD
for attempt in $(seq 1 30); do
    if curl -fsS "$PACANIDO_BASE_URL/api/discovery" >/dev/null 2>&1; then break; fi
    sleep 1
done
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$container" dotnet Pacanido.dll create-admin operator
python3 "${PACANIDO_TEST_SCRIPT:-tests/playback.py}"
