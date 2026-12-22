#!/bin/sh
set -eu
. "$(dirname "$0")/lib.sh"
s=$(docker run --rm -d -e PACANIDO_DEMO_ADMIN_PREVIEW=true -p 127.0.0.1::8080 -v "$PWD/samples/library:/media:ro" "${1:-pacanido:0.6.0}")
trap 'docker stop "$s" >/dev/null' EXIT
PACANIDO_BASE_URL=http://$(docker port "$s" 8080/tcp)
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets;print(secrets.token_urlsafe(24))')
export PACANIDO_BASE_URL PACANIDO_TEST_PASSWORD
wait_ready "$s" "$PACANIDO_BASE_URL/api/discovery"
start_sample_source "$s"
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$s" dotnet Pacanido.dll create-admin operator
docker run --rm --network host --ipc=host -e PACANIDO_BASE_URL -e PACANIDO_TEST_PASSWORD -v "$PWD/tests:/tests:ro" pacanido-browser-test python /tests/admin-browser.py
