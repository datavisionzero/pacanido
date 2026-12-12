#!/bin/sh
set -eu
. "$(dirname "$0")/lib.sh"
media=$(mktemp -d)
mkdir "$media/in" "$media/out" "$media/shared"
chmod 755 "$media" "$media"/*
cp samples/library/signal-320.mp4 "$media/in/source.mp4"
cp "$media/in/source.mp4" "$media/in/copy.mp4"
ln -s ../in "$media/out/link"
container=$(docker run -d -e PACANIDO_DEMO_ADMIN_PREVIEW=true -p 127.0.0.1::8080 -v "$media:/media:ro" "${1:?Expected an image}")
trap 'docker rm -fv "$container" >/dev/null; rm -rf "$media"' EXIT
base=http://$(docker port "$container" 8080/tcp)
wait_ready "$container" "$base/api/discovery"
password=$(python3 -c 'import secrets;print(secrets.token_urlsafe(24))')
printf '%s\n' "$password" | docker exec -i "$container" dotnet Pacanido.dll create-admin operator
PACANIDO_TEST_PASSWORD=$password python3 tests/editor.py "$container" "$media" "$base" || {
    docker logs --tail 60 "$container"
    exit 1
}
