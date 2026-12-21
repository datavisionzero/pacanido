#!/bin/sh
set -eu
. "$(dirname "$0")/lib.sh"
image=${1:-pacanido:0.5.1}
work=$(mktemp -d)
network=$(docker network create "pacanido-test-$(basename "$work")")
volume=$(docker volume create)
restored=$(docker volume create)
server=
proxy=
cleanup() {
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    if [ -n "$proxy" ]; then docker rm -f "$proxy" >/dev/null; fi
    docker network rm "$network" >/dev/null
    docker volume rm "$volume" "$restored" >/dev/null
    rm -rf "$work"
}
trap cleanup EXIT
start() {
    server=$(docker run -d --network "$network" --network-alias pacanido -v "$1:/data" -v "$PWD/samples/library:/media:ro" "$image")
}
start "$volume"
proxy=$(docker run -d --network "$network" -p 127.0.0.1::8080 -v "$PWD/deploy/nginx.conf:/etc/nginx/nginx.conf:ro" nginx:stable-alpine)
PACANIDO_BASE_URL=http://$(docker port "$proxy" 8080/tcp)
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets;print(secrets.token_urlsafe(32))')
PACANIDO_RESTORE_FIXTURE=$work/state.json
export PACANIDO_BASE_URL PACANIDO_TEST_PASSWORD PACANIDO_RESTORE_FIXTURE
wait_ready "$server" "$PACANIDO_BASE_URL/api/discovery"
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$server" dotnet Pacanido.dll create-admin operator
sh tests/media-fixture.sh "$server"
start_sample_source "$server"
python3 tests/playback.py
docker stop "$server" >/dev/null
docker run --rm --user root --entrypoint tar -v "$volume:/source:ro" "$image" -C /source -cf - . > "$work/backup.tar"
docker run --rm -i --user root --entrypoint tar -v "$restored:/destination" "$image" -C /destination -xf - < "$work/backup.tar"
docker rm "$server" >/dev/null
start "$restored"
docker restart "$proxy" >/dev/null
PACANIDO_BASE_URL=http://$(docker port "$proxy" 8080/tcp)
wait_ready "$server" "$PACANIDO_BASE_URL/api/discovery"
python3 tests/restore.py
