#!/bin/sh
# First loop against a disposable share: sh tests/share-run.sh SERVER_IMAGE METASHARE_IMAGE
# Builds nothing. The share, its database, the server and the browser share one private network
# and one loopback interface, so the server reaches the share without HTTPS as on a single host.
# Every container, the network and the temporary files are removed at the end.
set -eu
. "$(dirname "$0")/lib.sh"
image=${1:?Usage: sh tests/share-run.sh SERVER_IMAGE METASHARE_IMAGE}
share=${2:?Usage: sh tests/share-run.sh SERVER_IMAGE METASHARE_IMAGE}
project=pacanido-share-$(python3 -c 'import secrets; print(secrets.token_hex(6))')
work=$(mktemp -d)
cleanup() {
    status=$?
    if [ "$status" != 0 ]; then
        docker logs --tail "${PACANIDO_LOG_LINES:-60}" "$project-server" >&2 2>&1 || true
    fi
    for name in server share pg; do docker rm -fv "$project-$name" >/dev/null 2>&1 || true; done
    docker network rm "$project" >/dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
secret() { python3 -c 'import secrets; print(secrets.token_urlsafe(32))'; }
database=$(secret)
METASHARE_SETUP_CODE=$(secret)
PACANIDO_TEST_PASSWORD=$(secret)
export METASHARE_SETUP_CODE PACANIDO_TEST_PASSWORD
mkdir "$work/media"
cp samples/library/signal-320.mp4 samples/library/signal-480.webm "$work/media"
printf '%s' "$METASHARE_SETUP_CODE" >"$work/setup"
chmod 755 "$work" "$work/media"
chmod 644 "$work/setup" "$work/media"/*

docker network create "$project" >/dev/null
docker run -d --name "$project-pg" --network "$project" --shm-size 256m \
    -e POSTGRES_USER=metashare -e POSTGRES_DB=metashare -e POSTGRES_PASSWORD="$database" postgres:18-alpine >/dev/null
# The share's port and the server's port are both published by this container, which owns the network namespace.
docker run -d --name "$project-share" --network "$project" -p 127.0.0.1::8081 -p 127.0.0.1::8080 \
    -e METASHARE_PUBLIC_URL=http://127.0.0.1:8081/ -e METASHARE_HTTP_PORT=8081 \
    -e METASHARE_DATABASE_HOST="$project-pg" -e METASHARE_DATABASE_NAME=metashare -e METASHARE_DATABASE_USER=metashare \
    -e METASHARE_DATABASE_PASSWORD="$database" -e METASHARE_SETUP_CODE_FILE=/run/setup \
    -v "$work/setup:/run/setup:ro" "$share" >/dev/null
wait_ready "$project-share" "http://$(docker port "$project-share" 8081/tcp)/readyz"
docker run -d --name "$project-server" --network "container:$project-share" -v "$work/media:/media:ro" "$image" >/dev/null
wait_ready "$project-server" "http://$(docker port "$project-share" 8080/tcp)/api/discovery"
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$project-server" dotnet Pacanido.dll create-admin operator
PACANIDO_FAST_FIXTURES=1 sh tests/media-fixture.sh "$project-server"
docker run --rm --network "container:$project-share" --ipc=host \
    -e METASHARE_BASE_URL=http://127.0.0.1:8081 -e PACANIDO_BASE_URL=http://127.0.0.1:8080 \
    -e METASHARE_SETUP_CODE -e PACANIDO_TEST_PASSWORD \
    -v "$PWD/tests:/tests:ro" -v "$PWD/samples:/samples:ro" pacanido-browser-test python /tests/share-run.py
