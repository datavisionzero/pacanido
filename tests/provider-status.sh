#!/bin/sh
# All database edits and filesystem changes target an isolated temporary fixture.
set -eu
image=${1:-pacanido:0.1.0-rc.10}
work=$(mktemp -d)
server=
cleanup() {
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    rm -rf "$work"
}
trap cleanup EXIT
mkdir "$work/data" "$work/media"
chmod 755 "$work" "$work/media"
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets; print(secrets.token_urlsafe(32))')
PACANIDO_TEST_DATA=$work/data
PACANIDO_TEST_MEDIA=$work/media
export PACANIDO_TEST_PASSWORD PACANIDO_TEST_DATA PACANIDO_TEST_MEDIA
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker run --rm -i --user "$(id -u):$(id -g)" -v "$work/data:/data" "$image" create-admin operator
python3 tests/provider-status.py seed
chmod -R a+rwX "$work/data"
server=$(docker run --rm -d -p 127.0.0.1::8080 -v "$work/data:/data" -v "$work/media:/media:ro" "$image")
PACANIDO_BASE_URL=http://$(docker port "$server" 8080/tcp)
export PACANIDO_BASE_URL
for attempt in $(seq 1 30); do
    if curl -fsS "$PACANIDO_BASE_URL/api/discovery" >/dev/null 2>&1; then break; fi
    sleep 1
done
python3 tests/provider-status.py
