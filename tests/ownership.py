"""Generated videos, naming rules, directory grouping and the profile catalog on a running server."""
import json
import os
import sys
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen

base = os.environ.get("PACANIDO_BASE_URL", "")
media = Path(os.environ["PACANIDO_TEST_MEDIA"])


def call(path, method="GET", body=None, token=None, headers=None, expect=None):
    request = Request(base + path, method=method, data=json.dumps(body).encode() if body is not None else None,
                      headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {}), **(headers or {})})
    try:
        with urlopen(request, timeout=30) as response:
            status, text, etag = response.status, response.read(), response.headers.get("ETag")
    except HTTPError as error:
        status, text, etag = error.code, error.read(), None
    value = json.loads(text) if text else None
    if expect is None:
        assert status < 300, f"{method} {path} returned {status}: {text[:300]!r}"
    else:
        assert status == expect, f"{method} {path} returned {status}, expected {expect}: {text[:300]!r}"
    return value, etag


def wait(check, message, seconds=120):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if value := check():
            return value
        time.sleep(1)
    raise AssertionError("Timed out: " + message)


if sys.argv[1:] == ["seed"]:
    # Small files without OSHash or usable video streams must still get placeholders.
    for index, name in enumerate(["Studio A/The.Big.Trip.2019.1080p.BluRay.mkv", "Studio A/The.Big.Trip.2019.720p.mkv",
                                  "Studio A/Extras/Making of.mp4", "Trips/2023-05-01 Birthday party.mp4"]):
        path = media / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(bytes([index]) * 70000)
    sys.exit()

admin = call("/api/login", "POST", {"username": "operator", "password": os.environ["PACANIDO_TEST_PASSWORD"]})[0]["token"]


def A(path, method="GET", body=None, expect=None):
    return call("/admin/" + path, method, body, admin, expect=expect)[0]


assert any(p["id"] == "org.pacanido.standard" for p in A("status")["profiles"])
lib = A("libraries", "POST", {"name": "Names", "folders": ["/media"]})["id"]
library = lambda: next(l for l in A("status")["libraries"] if l["id"] == lib)
assert library()["profileId"] == "org.pacanido.standard"
wait(lambda: library()["discovered"] == 4, "scan")

builtin = "org.pacanido.filenames"
sources = A(f"libraries/{lib}/metadata-sources")["sources"]
assert sources[-1]["id"] == builtin and sources[-1]["enabled"], sources
A(f"metadata-sources/{builtin}/libraries/{lib}", "PUT", {"enabled": False}, expect=409)
A("metadata-sources/" + builtin, "PATCH", {"enabled": False}, expect=409)
A("metadata-sources/" + builtin, "DELETE", expect=409)
settings = f"libraries/{lib}/file-names"
preview = A(settings + "/preview", "POST", {"template": "fileName"})
rows = {row["file"]: row for row in preview}
trip = rows["Studio A/The.Big.Trip.2019.1080p.BluRay.mkv"]
assert (trip["title"], trip["versionLabel"]) == ("The Big Trip (2019)", "1080p"), preview
assert "tags" not in rows["Studio A/Extras/Making of.mp4"]
assert rows["Trips/2023-05-01 Birthday party.mp4"]["recordedOn"] == "2023-05-01", preview
for invalid in ({"template": "studioTitle"}, {"template": "categories"}, {"extraFolders": "tags"},
                {"template": "custom", "pattern": "{studio}/{title}"}):
    A(settings, "PUT", invalid, expect=400)
A(settings, "PUT", {"template": "fileName"}, expect=204)
done = wait(lambda: (l := library())["assigned"] == 4 and l, "file name source", 180)
assert done["videoCount"] == 4 and done["unowned"] == 0, done
key = A("providers", "POST", {"name": "Script", "libraries": [{"id": lib, "writable": False}]})
root = f"/api/provider/libraries/{lib}"
files = call(root + "/files?limit=500", token=key["token"])[0]
assert len({f["videoId"] for f in files}) == 4
assert {f["versionLabel"] for f in files if f["fileName"].startswith("The.Big.Trip")} == {"1080p", "720p"}
for file in files:
    assert file["oshash"] is None
    detail, etag = call(root + "/videos/" + file["videoId"], token=key["token"])
    assert detail["owner"]["kind"] == "source" and detail["owner"]["id"] == builtin and "locked" not in detail, detail
    assert detail["generated"] and detail.get("matchConfidence") is None and not detail["associations"]
for kind in ("studios", "categories", "tags"):
    assert call(root + "/records/" + kind, token=key["token"])[0] == []
uid = A("status")["users"][0]["id"]
A(f"libraries/{lib}/grants/user/{uid}", "PUT", {"enabled": True})
media_root = f"/api/media/libraries/{lib}"
groups = call(media_root + "/directories", token=admin)[0]["items"]
assert [(r["path"], r["videoCount"]) for r in groups] == [("Studio A", 3), ("Trips", 1)], groups
assert len(call(media_root + "/videos?directory=Studio%20A", token=admin)[0]) == 2
assert len(call(media_root + "/videos?directory=Studio%20A&includeSubdirectories=true", token=admin)[0]) == 3
A("plugins/suggestions", expect=404)
A(f"libraries/{lib}/files/{files[0]['id']}/video", "DELETE", expect=404)

# Selecting a profile leaves the file-name titles intact.
A("profiles", "POST", {"id": "org.example.archive", "name": "Archive", "definition": {"externalIds": {"people.externalId1": "Archive ID"}}})
A(f"libraries/{lib}/profile", "PUT", {"profileId": "org.example.archive"}, expect=204)
assert call(root + "/profile", token=key["token"])[0]["profileId"] == "org.example.archive"
A("profiles/org.example.archive", "DELETE", expect=409)
A("profiles/org.pacanido.standard", "DELETE", expect=409)
print("Automatic placeholders, naming rules, directory grouping, owner, profile and API boundaries passed.")
