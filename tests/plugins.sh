#!/bin/sh
# Plugin catalog, installation, restart, hash lookup matching, suggestions and removal.
# The lookup service and plugin repository are a static web server on a private Docker network.
set -eu
image=${1:-pacanido:0.1.0-rc.10}
work=$(mktemp -d)
network=pacanido-plugins-$$
server=
lookup=
cleanup() {
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    if [ -n "$lookup" ]; then docker rm -f "$lookup" >/dev/null; fi
    docker network rm "$network" >/dev/null 2>&1 || true
    # The server created files as its own user; remove them with the same image.
    docker run --rm --user root -v "$work:/work" --entrypoint rm "$image" -rf /work/data >/dev/null 2>&1 || true
    rm -rf "$work"
}
trap cleanup EXIT
chmod 755 "$work"
mkdir -p "$work/data" "$work/site/packages"
sh scripts/package-plugin.sh plugins/HashLookup "$work/site/packages" > "$work/package.json"
python3 tests/plugins.py site "$work/site" "$work/package.json"
chmod -R a+rX "$work/site"
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets; print(secrets.token_urlsafe(32))')
export PACANIDO_TEST_PASSWORD
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker run --rm -i --user "$(id -u):$(id -g)" -v "$work/data:/data" "$image" create-admin operator
chmod -R a+rwX "$work/data"
docker network create "$network" >/dev/null
lookup=$(docker run -d --network "$network" --network-alias lookup -v "$work/site:/site:ro" --entrypoint python3 "$image" -m http.server 8000 --directory /site)
# Without --rm, so that Docker's restart policy brings the server back after a restart from the console.
server=$(docker run -d --restart unless-stopped --network "$network" -p 127.0.0.1::8080 -v "$work/data:/data" -v "$PWD/samples/library:/media:ro" "$image")
PACANIDO_BASE_URL=http://$(docker port "$server" 8080/tcp)
export PACANIDO_BASE_URL
for attempt in $(seq 1 30); do
    if curl -fsS "$PACANIDO_BASE_URL/api/discovery" >/dev/null 2>&1; then break; fi
    sleep 1
done
PACANIDO_TEST_CONTAINER=$server python3 tests/plugins.py run "$work/package.json"
