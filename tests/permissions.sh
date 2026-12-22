#!/bin/sh
# The server runs as any user and group (Compose: PUID and PGID) and explains an unwritable data folder.
set -eu
. "$(dirname "$0")/lib.sh"
image=${1:-pacanido:0.6.0}
work=$(mktemp -d)
volume=pacanido-permissions-$$
server=
cleanup() {
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    docker volume rm -f "$volume" >/dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT
mkdir "$work/data" "$work/media"
chmod 755 "$work" "$work/data" "$work/media"

# Use a root-owned Linux directory even on Docker hosts that remap bind mount owners.
# A one-shot command also fails promptly if the permission check ever regresses.
status=0
docker run --rm --user 4321:4321 --tmpfs /data:mode=0755 "$image" create-admin operator >"$work/out.txt" 2>&1 || status=$?
test "$status" -eq 78 || { cat "$work/out.txt" >&2; echo "Expected exit code 78, got $status" >&2; exit 1; }
grep -q 'The server runs as UID 4321, GID 4321. Set PUID and PGID' "$work/out.txt" || { cat "$work/out.txt" >&2; exit 1; }

# A host data folder owned by the chosen user and group.
server=$(docker run -d -p 127.0.0.1::8080 --user "$(id -u):$(id -g)" -v "$work/data:/data" -v "$work/media:/media:ro" "$image")
wait_ready "$server" "http://$(docker port "$server" 8080/tcp)/api/discovery"
test -f "$work/data/pacanido.sqlite"
docker rm -f "$server" >/dev/null
server=

# A new Docker volume is writable for any user, so the default Compose setup starts with every PUID.
server=$(docker run -d -p 127.0.0.1::8080 --user 4321:4321 -v "$volume:/data" "$image")
wait_ready "$server" "http://$(docker port "$server" 8080/tcp)/api/discovery"
echo "Permissions test passed"
