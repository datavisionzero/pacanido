"""File name plugin, video ownership, takeover, locks, handover and the profile catalog on a running server."""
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
    # Files that are no valid video: analysis fails, the hashes are computed, and the plugins match them.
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

# The file name plugin is offered, not enabled; the preview shows the result first.
plugins = A(f"libraries/{lib}/plugins")
assert any(p["id"] == "org.pacanido.filenames" and not p["enabled"] for p in plugins["plugins"]), plugins
preview = A(f"libraries/{lib}/plugins/org.pacanido.filenames/preview", "POST", {"template": "studioTitle", "extraFolders": "tags"})
rows = {row["file"]: row for row in preview}
assert rows["Studio A/The.Big.Trip.2019.1080p.BluRay.mkv"]["title"] == "The Big Trip (2019)", preview
assert rows["Studio A/The.Big.Trip.2019.1080p.BluRay.mkv"]["versionLabel"] == "1080p", preview
assert rows["Studio A/Extras/Making of.mp4"]["tags"] == ["Extras"], preview
assert rows["Trips/2023-05-01 Birthday party.mp4"]["recordedOn"] == "2023-05-01", preview
A(f"libraries/{lib}/plugins/org.pacanido.filenames/settings", "PUT", {"template": "studioTitle"}, expect=409)
A(f"plugins/org.pacanido.filenames/libraries/{lib}", "PUT", {"enabled": True}, expect=204)
A(f"libraries/{lib}/plugins/org.pacanido.filenames/settings", "PUT", {"template": "unknown"}, expect=400)
A(f"libraries/{lib}/plugins/org.pacanido.filenames/settings", "PUT", {"template": "studioTitle", "extraFolders": "tags"}, expect=204)
A("plugins/org.pacanido.filenames", "DELETE", expect=409)


def confirm_studio(video=None, file=None):
    # Either the trip or the extra can be scanned first. Confirm only the expected
    # name-only suggestion. One confirmation imports all versions of that video.
    suggestions = wait(lambda: A("plugins/suggestions"), "studio identity review", 180)
    for item in suggestions:
        assert item["library"] == lib and item["plugin"] == "org.pacanido.filenames", item
        assert item["studios"] == ["Studio A"] and not item["people"], item
        assert item["error"].startswith("Review person and studio identities."), item
        assert item["video"] == video and (file is None or item["file"] == file), item
    item = suggestions[0]
    A(f"plugins/suggestions/{item['plugin']}/{item['file']}", "POST", {"accept": True}, expect=204)


# Both versions of the trip become one video. The second video needs studio review.
confirm_studio()
done = wait(lambda: (l := library())["assigned"] == 4 and l, "file name plugin", 180)
assert done["videoCount"] == 3 and done["unowned"] == 0, done

key = A("providers", "POST", {"name": "Script", "libraries": [{"id": lib, "writable": True}]})
root = f"/api/provider/libraries/{lib}"
files = call(root + "/files?limit=500", token=key["token"])[0]
trip = {"id": next(f["videoId"] for f in files if "Big.Trip" in f["fileName"])}
detail, etag = call(root + "/videos/" + trip["id"], token=key["token"])
assert detail["title"] == "The Big Trip (2019)" and detail["owner"]["kind"] == "plugin", detail
assert detail["owner"]["id"] == "org.pacanido.filenames" and not detail["locked"], detail
studio, = detail["associations"]
extra = next(f["videoId"] for f in files if f["fileName"] == "Making of.mp4")
assert extra != trip["id"]
making_of, _ = call(root + "/videos/" + extra, token=key["token"])
assert studio["recordId"] in {a["recordId"] for a in making_of["associations"]}, making_of
versions = lambda: [f for f in call(root + "/files?limit=500", token=key["token"])[0] if f["videoId"] == trip["id"]]
assert sorted(f["versionLabel"] for f in versions()) == ["1080p", "720p"], versions()

# The key writes only after taking the video over, here with a lock that keeps the correction.
error, _ = call(root + "/videos/" + trip["id"], "PATCH", {"title": "Mine"}, key["token"], {"If-Match": etag}, expect=403)
assert error["code"] == "not_owner", error
call(root + "/videos/" + trip["id"], "PATCH", {"title": "The Big Trip", "takeover": True, "locked": True}, key["token"], {"If-Match": etag}, expect=204)
detail, etag = call(root + "/videos/" + trip["id"], token=key["token"])
assert detail["owner"]["kind"] == "key" and detail["owner"]["name"] == "Script" and detail["locked"], detail
error, _ = call(root + "/videos/" + trip["id"], "PATCH", {"title": "Again"}, key["token"], {"If-Match": etag}, expect=409)
assert error["code"] == "video_locked", error
call(root + "/videos/" + trip["id"], "PATCH", {"title": "Again", "locked": True}, key["token"], {"If-Match": etag}, expect=204)
assert A(f"libraries/{lib}/plugins")["locked"] == 1
A(f"libraries/{lib}/videos/{trip['id']}/lock", "PUT", {"locked": False}, expect=204)

# A disabled key leaves its videos without an owner; the administrator hands them to a plugin.
A(f"providers/{key['id']}/enabled", "PUT", {"enabled": False}, expect=204)
assert A(f"libraries/{lib}/plugins")["unowned"] == 1
assert A(f"libraries/{lib}/handover", "POST", {"plugin": "org.pacanido.filenames", "unowned": True})["count"] == 1
confirm_studio(video=trip["id"])
wait(lambda: A(f"libraries/{lib}/plugins")["unowned"] == 0, "handover", 120)
A(f"providers/{key['id']}/enabled", "PUT", {"enabled": True}, expect=204)
detail, _ = call(root + "/videos/" + trip["id"], token=key["token"])
assert detail["title"] == "The Big Trip (2019)" and detail["owner"]["kind"] == "plugin", detail

# Releasing a version makes the file unassigned again, and the plugin matches it once more.
file = versions()[0]["id"]
A(f"libraries/{lib}/files/{file}/video", "DELETE", expect=204)
confirm_studio(file=file)
wait(lambda: library()["assigned"] == 4, "released file matched again", 120)

assert len(versions()) == 2 and not A("plugins/suggestions")
assert call(root + "/videos/" + trip["id"], token=key["token"])[0]["associations"] == [studio]

# The profile catalog: uploaded profiles, selection, and the switch lock once records use profile fields.
A("profiles", "POST", {"id": "org.example.archive", "name": "Archive", "definition": {"externalIds": {"people.externalId1": "Archive ID"}}})
A(f"libraries/{lib}/profile", "PUT", {"profileId": "org.example.archive"}, expect=204)
assert call(root + "/profile", token=key["token"])[0]["profileId"] == "org.example.archive"
call(root + "/records/people", "POST", {"name": "Person", "externalId1": "42"}, key["token"])
error = A(f"libraries/{lib}/profile", "PUT", {"profileId": "org.pacanido.standard"}, expect=409)
assert error["code"] == "profile_in_use", error
A("profiles/org.example.archive", "DELETE", expect=409)
A("profiles/org.pacanido.standard", "DELETE", expect=409)
call(root + "/videos", "POST", {"title": "Old field", "providerProfileId": "x"}, key["token"], expect=400)
print("File name plugin, ownership, takeover, locks, handover, release and the profile catalog passed.")
