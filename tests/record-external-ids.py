"""Exact external-ID lookup on an isolated running acceptance fixture.

Run with PACANIDO_TEST_SCRIPT=tests/record-external-ids.py sh tests/docker-playback.sh.
"""
import json
import os
import sys
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from provider import api

base = os.environ["PACANIDO_BASE_URL"]
admin = api(base, "/api/login", "POST", {
    "username": "operator", "password": os.environ["PACANIDO_TEST_PASSWORD"]
})["token"]
suffix = uuid4().hex
provider = api(base, "/admin/providers", "POST", {"name": "ID lookup " + suffix}, admin)
token = provider["token"]
libraries = [api(base, "/admin/libraries", "POST", {
    "name": name + suffix, "folders": ["/media"]
}, admin)["id"] for name in ("ID lookup ", "Other IDs ")]
profile_id = "org.pacanido.ids." + suffix
prefix = "/api/provider/libraries/" + libraries[0]
for library in libraries:
    api(base, f"/admin/libraries/{library}/grants/provider/{provider['id']}", "PUT",
        {"enabled": True, "writable": True}, admin)
# Profiles live in the catalog of the admin console; the administrator selects one for each library.
api(base, "/admin/profiles", "POST", {"id": profile_id, "name": "ID lookup", "definition": {
    "externalIds": {"people.externalId1": "PRDB", "people.externalId2": "Other source"}
}}, admin)
for library in libraries:
    api(base, f"/admin/libraries/{library}/profile", "PUT", {"profileId": profile_id}, admin)
assert api(base, prefix + "/profile", token=token)["definition"]["externalIds"]["people.externalId1"] == "PRDB"


def create(kind, name, first=None, second=None, library=None):
    body = {"name": name}
    if first is not None:
        body["externalId1"] = first
    if second is not None:
        body["externalId2"] = second
    path = f"/api/provider/libraries/{library or libraries[0]}/records/{kind}"
    return api(base, path, "POST", body, token)


def lookup(kind="people", pairs=(), credential=token, library=None, audience="provider"):
    path = f"/api/{audience}/libraries/{library or libraries[0]}/records/{kind}?" + urlencode(pairs)
    return api(base, path, token=credential)


def ids(rows):
    return {row["id"] for row in rows}


def reject(status, **kwargs):
    try:
        lookup(**kwargs)
    except HTTPError as error:
        assert error.code == status, (error.code, error.read())
    else:
        raise AssertionError(f"Expected HTTP {status}")


first = create("people", "Same name", "00042", "AbC")
second = create("people", "Same name", "42", "abc")
third = create("people", "Literal null", "null")
create("people", "Without ID")
create("people", "Different library", "00042", library=libraries[1])
assert ids(lookup(pairs=[("externalId1", "00042")])) == {first["id"]}
assert ids(lookup(pairs=[("externalId1", "42")])) == {second["id"]}
assert ids(lookup(pairs=[("externalId2", "AbC")])) == {first["id"]}
assert ids(lookup(pairs=[("externalId2", "abc")])) == {second["id"]}
assert ids(lookup(pairs=[("externalId1", "null")])) == {third["id"]}
assert lookup(pairs=[("externalId1", "004")]) == []
assert lookup(pairs=[("externalId1", " 00042")]) == []
assert ids(lookup(pairs=[("externalId1", "00042"), ("externalId1", "42")])) == {first["id"], second["id"]}
assert ids(lookup(pairs=[("externalId1", "00042"), ("externalId2", "AbC")])) == {first["id"]}
assert lookup(pairs=[("externalId1", "00042"), ("externalId2", "abc")]) == []
assert len(lookup(pairs=[("externalId1", "00042"), ("externalId1", "42"), ("limit", "1")])) == 1

path = base + prefix + "/records/people/" + first["id"]
with urlopen(Request(path, headers={"Authorization": "Bearer " + token})) as response:
    etag = response.headers["ETag"]
with urlopen(Request(path, method="PATCH", data=json.dumps({"name": "Renamed person"}).encode(),
                     headers={"Authorization": "Bearer " + token, "Content-Type": "application/json", "If-Match": etag})) as response:
    response.read()
assert lookup(pairs=[("externalId1", "00042")])[0]["name"] == "Renamed person"
assert lookup(pairs=[("externalId1", "00042"), ("search", "Same name")]) == []
assert ids(lookup(pairs=[("externalId1", "00042"), ("search", "renamed")])) == {first["id"]}

for kind in ("studios", "categories"):
    record = create(kind, "External source", "00042")
    assert ids(lookup(kind=kind, pairs=[("externalId1", "00042")])) == {record["id"]}
for kind in ("sources", "tags", "genres"):
    reject(400, kind=kind, pairs=[("externalId1", "00042")])
for field, value in (("externalId3", "00042"), ("externalId0", "00042"),
                     ("ExternalId1", "00042"), ("externalId1", "x" * 37),
                     ("externalId1') OR 1=1 --", "00042")):
    reject(400, pairs=[(field, value)])
assert lookup(pairs=[("externalId1", "' OR 1=1 --")]) == []

user = api(base, "/admin/status", token=admin)["users"][0]["id"]
api(base, f"/admin/libraries/{libraries[0]}/grants/user/{user}", "PUT", {"enabled": True}, admin)
assert ids(lookup(pairs=[("externalId1", "00042")], credential=admin, audience="media")) == {first["id"]}
api(base, f"/admin/libraries/{libraries[0]}/grants/provider/{provider['id']}", "PUT",
    {"enabled": True, "writable": False}, admin)
assert ids(lookup(pairs=[("externalId1", "00042")])) == {first["id"]}
api(base, f"/admin/libraries/{libraries[1]}/grants/provider/{provider['id']}", "PUT", {"enabled": False}, admin)
reject(403, pairs=[("externalId1", "00042")], library=libraries[1])
reject(401, pairs=[("externalId1", "00042")], credential=None)
print("Exact external IDs, rename stability, duplicate names, slot validation, pagination and library access passed.")
