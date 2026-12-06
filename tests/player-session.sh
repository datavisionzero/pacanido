#!/bin/sh
# The browser player keeps its session across reloads; pages load without content policy violations.
set -eu
s=$(docker run --rm -d -p 127.0.0.1::8080 -v "$PWD/samples/library:/media:ro" "${1:-pacanido:0.1.0-rc.10}")
trap 'docker stop "$s" >/dev/null' EXIT
PACANIDO_BASE_URL=http://$(docker port "$s" 8080/tcp)
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets;print(secrets.token_urlsafe(24))')
export PACANIDO_BASE_URL PACANIDO_TEST_PASSWORD
for attempt in $(seq 1 30); do
    if curl -fsS "$PACANIDO_BASE_URL/api/discovery" >/dev/null 2>&1; then break; fi
    sleep 1
done
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$s" dotnet Pacanido.dll create-admin operator
docker run --rm --network host --ipc=host -e PACANIDO_BASE_URL -e PACANIDO_TEST_PASSWORD -v "$PWD/tests:/tests:ro" pacanido-browser-test python /tests/player-session.py
