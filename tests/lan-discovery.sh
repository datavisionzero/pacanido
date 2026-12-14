#!/bin/sh
# Browse from a second container on an isolated multicast network. The advertiser detects the
# server's address from the default route, as it does in the host network of a NAS.
set -eu
image=${1:-pacanido:0.1.0-rc.25}
network=$(docker network create "pacanido-discovery-$$")
server=
publisher=
cleanup() {
    if [ -n "$publisher" ]; then docker rm -f "$publisher" >/dev/null; fi
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    docker network rm "$network" >/dev/null
}
trap cleanup EXIT
server=$(docker run -d --network "$network" "$image")
address=$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$server")
publisher=$(docker run -d --network "container:$server" --cap-drop ALL --read-only \
    -e 'PACANIDO_DISCOVERY_NAME=Living room' \
    --entrypoint python3 "$image" -u /app/advertise.py)
docker run --rm -i --network "$network" --entrypoint python3 "$image" - "$address" <<'PY'
import json
import sys
import threading
from urllib.request import urlopen
from zeroconf import ServiceBrowser, ServiceStateChange, Zeroconf

service = "_pacanido._tcp.local."
found = threading.Event()
def changed(zeroconf, service_type, name, state_change):
    if name == "Living room." + service and state_change == ServiceStateChange.Added:
        found.set()

with Zeroconf() as network:
    browser = ServiceBrowser(network, service, handlers=[changed])
    assert found.wait(35), "No Pacanido LAN announcement"
    info = network.get_service_info(service, "Living room." + service)
    assert info and info.parsed_addresses() == [sys.argv[1]] and info.port == 8080
    assert info.properties == {b"scheme": b"http", b"path": b"/api/discovery"}
    url = f"http://{info.parsed_addresses()[0]}:{info.port}/api/discovery"
    with urlopen(url, timeout=5) as response:
        assert info.server == "pacanido-" + json.load(response)["serverId"] + ".local."
    print("Found and verified Pacanido through DNS-SD")
PY
