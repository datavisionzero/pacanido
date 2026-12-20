"""Exact external-ID lookup on an isolated running acceptance fixture.

Run with PACANIDO_TEST_SCRIPT=tests/record-external-ids.py sh tests/docker-playback.sh.
"""
import os
from urllib.error import HTTPError
from urllib.parse import urlencode
from uuid import uuid4

from sample import api, match_sample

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
profile_id = "org.pacanido.ids"
prefix = "/api/provider/libraries/" + libraries[0]
for library in libraries:
    api(base, f"/admin/libraries/{library}/grants/provider/{provider['id']}", "PUT",
        {"enabled": True}, admin)
# Profiles live in the catalog of the admin console; the administrator selects one for each library.
api(base, "/admin/profiles", "POST", {"id": profile_id, "name": "ID lookup", "definition": {
    "externalIds": {"people.externalId1": "PRDB", "people.externalId2": "Other source"}
}}, admin)
for library in libraries:
    api(base, f"/admin/libraries/{library}/profile", "PUT", {"profileId": profile_id}, admin)
assert api(base, prefix + "/profile", token=token)["definition"]["externalIds"]["people.externalId1"] == "PRDB"


source = "http://127.0.0.1:19091/ids"
match_sample(base, libraries[0], admin, token, source)
match_sample(base, libraries[1], admin, token, source)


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


people = lookup()
assert len(people) == 4, people
first, second, third = [next(p for p in people if p.get("externalId1") == value)
                        for value in ("00042", "42", "null")]
assert first["id"] != second["id"] and first["name"] == second["name"] == "Same name"
assert ids(lookup(pairs=[("externalId1", "00042")])) == {first["id"]}
assert first["id"] not in ids(lookup(pairs=[("externalId1", "00042")], library=libraries[1]))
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

assert lookup(pairs=[("externalId1", "00042"), ("search", "other")]) == []
assert ids(lookup(pairs=[("externalId1", "00042"), ("search", "same")])) == {first["id"]}

for kind in ("studios", "categories"):
    record, = lookup(kind=kind)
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
print("Exact external IDs, duplicate names, slot validation, pagination and library access passed.")
