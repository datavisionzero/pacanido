"""Check provider authentication, scoped discovery and aggregate scan status."""
import json
import os
import sqlite3
import sys
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen

database = Path(os.environ["PACANIDO_TEST_DATA"]) / "pacanido.sqlite"
media = Path(os.environ["PACANIDO_TEST_MEDIA"])


def connect():
    db = sqlite3.connect(database)
    db.execute("PRAGMA foreign_keys=ON")
    return db


if sys.argv[1:] == ["seed"]:
    with connect() as db:
        now = int(time.time())
        db.execute("UPDATE worker SET paused=1")
        # Count only hash work, even after the first file gets its placeholder.
        for library in ("status-library", "read-only", "hidden"):
            db.execute("INSERT INTO libraries(id,name,scanInterval,previewEnabled,spritesEnabled) VALUES(?,?,2147483647,0,0)", (library, library))
        for folder, reachable, removed, success in [
            ("main", 1, 0, now - 50), ("offline", 0, 0, now - 100), ("removed", 0, 1, None)
        ]:
            db.execute("""INSERT INTO folders(id,library,path,lastScan,lastSuccessfulScan,reachable,removed,activeScan)
                          VALUES(?,'status-library',?,?,?,?,?,'interrupted-before-restart')""",
                       (folder, "/media/" + folder, now, success, reachable, removed))
        for file, folder, missing, oshash in [
            ("present", "main", 0, "0123456789abcdef"), ("pending", "main", 0, None),
            ("missing", "main", 1, "0123456789abcdef"), ("offline-known", "offline", 0, "0123456789abcdef"),
            ("offline-missing", "offline", 1, "0123456789abcdef"), ("missing-no-hash", "main", 1, None)
        ]:
            db.execute("""INSERT INTO files(id,folder,rel,size,modified,observed,missing,oshash,analysis,seen)
                          VALUES(?,?,?,100,1,?,?,?,'{}','previous-scan')""",
                       (file, folder, file + ".mp4", now + 3600, missing, oshash))
    print("Provider status fixtures seeded in temporary data only.")
    sys.exit()

base = os.environ["PACANIDO_BASE_URL"]


def request(path, method="GET", body=None, token=None, status=200):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    req = Request(base + path, method=method, headers=headers,
                  data=json.dumps(body).encode() if body is not None else None)
    try:
        response = urlopen(req, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        data = response.read()
        assert response.status == status, (path, response.status, data[:500])
        return json.loads(data) if data else None


def wait(predicate):
    deadline = time.monotonic() + 15
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(0.1)
    raise AssertionError("Scanner did not converge")


admin = request("/api/login", "POST", {"username": "operator", "password": os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
root = "/api/provider/libraries"
for token in (None, "invalid", admin):
    request(root, token=token, status=401)
    request(root + "/status-library/scan-status", token=token, status=401)
provider = request("/admin/providers", "POST", {"name": "Status integration"}, admin)
key = provider["token"]
assert request(root, token=key) == []
request(root + "/status-library/scan-status", token=key, status=403)
for library, writable in (("status-library", True), ("read-only", False)):
    request(f"/admin/libraries/{library}/grants/provider/{provider['id']}", "PUT",
            {"enabled": True, "writable": writable}, admin, status=204)
assert request(root, token=key) == [
    {"id": "read-only", "name": "read-only", "writable": False},
    {"id": "status-library", "name": "status-library", "writable": True}
]
request(root + "/hidden/scan-status", token=key, status=403)
request(root + "/read-only/videos", "POST", {"title": "Refused"}, key, status=404)
empty = request(root + "/read-only/scan-status", token=key)
assert empty["lastSuccessfulScan"] is None and empty["lastScan"] is None
assert empty["folders"] == {"total": 0, "reachable": 0, "unreachable": 0}
assert all(value == 0 for value in empty["files"].values())


def status():
    return request(root + "/status-library/scan-status", token=key)


initial = status()
assert initial["scanning"] is False, initial  # restart clears interrupted scan markers
assert initial["files"] == {
    "total": 6, "available": 2, "missing": 3, "folderUnavailable": 1,
    "readyOsHash": 4, "withoutOsHash": 2, "availableWithOsHash": 1
}, initial
assert initial["folders"] == {"total": 2, "reachable": 1, "unreachable": 1}
assert initial["processing"] == {"state": "paused", "paused": True, "activeFiles": 0, "pendingFiles": 1}, initial
assert initial["lastSuccessfulScan"] < initial["lastScan"]
assert not any(secret in json.dumps(initial) for secret in ("/media", ".mp4", "path", "fileName"))
with connect() as db:
    db.execute("UPDATE folders SET activeScan='test-running' WHERE id='main'")
assert status()["scanning"] is True
with connect() as db:
    db.execute("UPDATE folders SET activeScan=NULL WHERE id='main'")
    db.execute("UPDATE folders SET lastSuccessfulScan=NULL WHERE id='offline'")
assert status()["lastSuccessfulScan"] is None  # one never-scanned folder blocks full coverage
with connect() as db:
    db.execute("UPDATE folders SET lastSuccessfulScan=? WHERE id='offline'", (initial["lastSuccessfulScan"],))
request("/admin/processing", "PUT", {"paused": False, "concurrency": 1}, admin, status=204)
assert status()["processing"]["state"] == "pending"  # waiting for file stability, not actively working
with connect() as db:
    db.execute("UPDATE files SET hashError='test-error' WHERE id='pending'")
assert status()["processing"]["state"] == "idle"
request("/admin/processing", "PUT", {"paused": True, "concurrency": 1}, admin, status=204)

# A failed scan must not advance the successful coverage timestamp.
with connect() as db:
    db.execute("UPDATE folders SET lastScan=NULL WHERE id='offline'")
wait(lambda: connect().execute("SELECT lastScan FROM folders WHERE id='offline'").fetchone()[0])
assert status()["lastSuccessfulScan"] == initial["lastSuccessfulScan"]
assert status()["scanning"] is False
# A subsequent successful scan records success and detects missing file versions.
(media / "offline").mkdir()
with connect() as db:
    db.execute("UPDATE folders SET lastScan=NULL WHERE id='offline'")
updated = wait(lambda: (value if (value := status())["folders"]["reachable"] == 2 else None))
assert updated["lastSuccessfulScan"] > initial["lastSuccessfulScan"]
assert updated["files"]["missing"] == 4 and updated["files"]["readyOsHash"] == 4
with connect() as db:
    last_success = db.execute("SELECT lastSuccessfulScan FROM folders WHERE id='offline'").fetchone()[0]
(media / "offline").rmdir()
with connect() as db:
    db.execute("UPDATE folders SET lastScan=NULL WHERE id='offline'")
wait(lambda: status()["folders"]["unreachable"] == 1)
with connect() as db:
    assert db.execute("SELECT lastSuccessfulScan FROM folders WHERE id='offline'").fetchone()[0] == last_success
assert status()["files"]["missing"] == 4  # offline does not hide already missing files

request(f"/admin/providers/{provider['id']}/enabled", "PUT", {"enabled": False}, admin, status=204)
request(root, token=key, status=401)
request(root + "/status-library/files", token=key, status=401)
request(f"/admin/providers/{provider['id']}/enabled", "PUT", {"enabled": True}, admin, status=204)
rotated = request(f"/admin/providers/{provider['id']}/rotate", "POST", token=admin)["token"]
request(root, token=key, status=401)
assert len(request(root, token=rotated)) == 2
for library in ("status-library", "read-only"):
    request(f"/admin/libraries/{library}/grants/provider/{provider['id']}", "PUT", {"enabled": False}, admin, status=204)
assert request(root, token=rotated) == []
print("Provider key isolation, grants, aggregate counts, processing state, failed/successful scans and restart recovery passed.")
