#!/bin/sh
# Check the contract served by the built image and keep the verified file for packaging.
set -eu
image=${1:?Expected an image}
output=${2:?Expected an output path}
container=$(docker run --rm -d -p 127.0.0.1::8080 "$image")
trap 'docker stop "$container" >/dev/null' EXIT
base=http://$(docker port "$container" 8080/tcp)
curl --retry 10 --retry-all-errors --retry-connrefused --retry-delay 1 -fsS "$base/openapi/v1.json" -o "$output"
cmp contracts/openapi-v1.json "$output"
python3 - "$output" <<'PY'
import json
import sys

with open(sys.argv[1]) as source:
    api = json.load(source)
assert api["info"]["version"] == "3.0.0"
paths = api["paths"]
media = "/api/media/libraries/{library}"
provider = "/api/provider/libraries/{library}"
writes = {(path, method) for path, methods in paths.items() if path.startswith("/api/provider/")
          for method in set(methods) & {"post", "put", "patch", "delete"}}
assert writes == {(provider + "/sprite-pages", "post"), (provider + "/files/{id}/sprites", "post")}, writes


def response(path):
    return paths[path]["get"]["responses"]["200"]["content"]["application/json"]["schema"]


def check_markers(schema):
    assert {"generated", "matchConfidence"} <= set(schema["required"])
    fields = schema["properties"]
    assert fields["generated"]["type"] == "boolean" and "locked" not in fields
    assert set(fields["matchConfidence"]["enum"]) == {"exact", "probable", None}


assert "hasShare" in response("/api/media/libraries")["items"]["required"]
assert {"directory", "includeSubdirectories"} <= {p["name"] for p in paths[media + "/videos"]["get"]["parameters"]}
assert {"path", "items"} <= set(response(media + "/directories")["required"])
check_markers(response(media + "/videos")["items"])
check_markers(response(media + "/videos/{id}/versions")["items"])
for root, item in ((media, "SyncItem"), (provider, "ProviderSyncItem")):
    check_markers(response(root + "/videos/{id}"))
    for feed in ("snapshot", "changes"):
        items = response(root + "/" + feed)["properties"]["items"]
        assert items["items"]["$ref"] == "#/components/schemas/" + item
variants = [entry["properties"] for entry in api["components"]["schemas"]["SyncItem"]["oneOf"]]
for kind in ("videos", "files"):
    check_markers(next(entry["data"] for entry in variants if entry["kind"].get("enum") == [kind]))
print("Published API 3.0.0, match markers, folder browsing and provider permissions passed.")
PY
