"""Exercise administrative inventory and conservative, preview-bound DB-only cleanup."""
import hashlib
import json
import os
import sqlite3
import sys
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen

media = Path(os.environ["PACANIDO_TEST_MEDIA"])
database = Path(os.environ["PACANIDO_TEST_DATA"]) / "pacanido.sqlite"


def connect():
    db = sqlite3.connect(database)
    db.execute("PRAGMA foreign_keys=ON")
    return db


if sys.argv[1:] == ["seed"]:
    with connect() as db:
        now = int(time.time())
        user = db.execute("SELECT id FROM users WHERE admin").fetchone()[0]
        # Leave SHA-256 pending so the file name fallback cannot assign our preview files.
        db.execute("UPDATE worker SET paused=1")
        for library in ("files-test", "other-library"):
            db.execute("INSERT INTO libraries(id,name,scanInterval,sha256) VALUES(?,?,2147483647,1)", (library, library))
        for folder, library, reachable, removed, active in [
            ("main", "files-test", 1, 0, None), ("other", "other-library", 1, 0, None),
            ("offline", "files-test", 0, 0, None), ("removed", "files-test", 1, 1, None),
            ("scanning", "files-test", 1, 0, "running")
        ]:
            path = "/media" if folder in ("main", "other") else "/media/" + folder
            db.execute("INSERT INTO folders(id,library,path,lastScan,lastSuccessfulScan,reachable,removed,activeScan) VALUES(?,?,?,?,?,?,?,?)",
                       (folder, library, path, now, now, reachable, removed, active))
        db.execute("INSERT INTO videos(id,library,title,createdAt) VALUES('video','files-test','Protected video','2026-12-02')")
        def file(id, rel=None, missing=True, folder="main", video=None, since=None):
            rel = rel or id + ".mp4"
            stat = (media / rel).stat() if (media / rel).exists() else None
            db.execute("""INSERT INTO files(id,folder,rel,size,modified,observed,missing,missingSince,video,analysis,oshash)
                          VALUES(?,?,?,?,?,?,?,?,?,?,?)""",
                       (id, folder, rel, stat.st_size if stat else 100,
                        stat.st_mtime_ns // 100 + 621355968000000000 if stat else 1,
                        now, missing, (since or now - 1) if missing else None, video,
                        json.dumps({"durationMs": 24000}) if not missing else None,
                        "0123456789abcdef" if not missing else None))
        file("present", "present.mp4", False)
        file("literal", "literal%_name.mp4", False)
        file("eligible")
        file("other-eligible", folder="other")
        for id in ("history", "interval", "session", "sprite", "preview", "track"):
            file(id)
        file("assigned", video="video")
        file("returned", "returned.mp4")
        file("offline-file", folder="offline")
        file("removed-file", folder="removed")
        file("scanning-file", folder="scanning")
        file("traversal", "../outside.mp4")
        file("unconfirmed", since=now + 100)
        db.execute("INSERT INTO progress(user,file,positionMs) VALUES(?, 'history',100)", (user,))
        db.execute("INSERT INTO intervals VALUES(?, 'interval','past-session',0,10,?)", (user, now))
        db.execute("INSERT INTO sessions VALUES('fixture-session',?,'fixture-session',?,NULL,?)", (user, now, now))
        db.execute("INSERT INTO playback VALUES('fixture-play','fixture-session','session',?,'fixture-ticket')", (now + 3600,))
        db.execute("INSERT INTO sprites(id,file,map) VALUES('sprite-asset','sprite','[]')")
        db.execute("INSERT INTO previews(id,video,format,width,height,size,sourceFile) VALUES('preview-asset','video','jpeg',1,1,1,'preview')")
        db.execute("INSERT INTO trackChoices VALUES(?,'track','audio',NULL)", (user,))
        db.execute("INSERT INTO subtitles VALUES('subtitle','eligible','subtitle.srt','srt',NULL,0,1,'scan')")
        db.execute("INSERT INTO imageErrors VALUES('eligible','preview','test')")
    print("Library file fixtures seeded in temporary data only.")
    sys.exit()

base = os.environ["PACANIDO_BASE_URL"]


def request(path, method="GET", body=None, token=None, status=200, headers=None, raw=False):
    values = {"Content-Type": "application/json", **(headers or {})}
    if token:
        values["Authorization"] = "Bearer " + token
    req = Request(base + path, method=method, headers=values,
                  data=json.dumps(body).encode() if body is not None else None)
    try:
        response = urlopen(req, timeout=20)
    except HTTPError as e:
        response = e
    with response:
        data = response.read()
        assert response.status == status, (path, response.status, data[:500])
        return data if raw else json.loads(data) if data else None


admin = request("/api/login", "POST", {"username": "operator", "password": os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
# Startup clears stale scan markers. Simulate a scan in progress after startup.
with connect() as db:
    db.execute("UPDATE folders SET activeScan='running' WHERE id='scanning'")
root = "/admin/libraries/files-test"
request(root + "/files", status=401)
request("/admin/users", "POST", {"username": "viewer", "password": os.environ["PACANIDO_TEST_PASSWORD"]}, admin)
viewer = request("/api/login", "POST", {"username": "viewer", "password": os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
for path in ("/files", "/cleanup", "/files/present/content"):
    request(root + path, token=viewer, status=403)
request(root + "/cleanup", "POST", {"confirm": True}, viewer, status=403)
request("/admin/libraries/unknown/files", token=admin, status=404)
request(root + "/files?folder=other", token=admin, status=404)
request(root + "/files?status=invalid", token=admin, status=400)
page = request(root + "/files?limit=2", token=admin)
assert len(page["items"]) == 2 and page["summary"]["available"] == 2
next_page = request(root + "/files?limit=2&offset=2", token=admin)
assert not {x["id"] for x in page["items"]} & {x["id"] for x in next_page["items"]}
assert request(root + "/files?q=%25_", token=admin)["total"] == 1  # literal wildcard characters
assert request(root + "/files?status=available", token=admin)["total"] == 2
assert request(root + "/files?q=0123456789abcdef", token=admin)["total"] == 2
assert request(root + "/files?status=unassigned", token=admin)["total"] == page["total"] - 1
body = request(root + "/files/present/content", token=admin, headers={"Range": "bytes=0-31"}, status=206, raw=True)
assert body == (media / "present.mp4").read_bytes()[:32]
request(root + "/files/other-eligible/content", token=admin, status=404)
request(root + "/files/eligible/content", token=admin, status=409)
preview = request(root + "/cleanup", token=admin)
assert preview["eligible"] == 1 and preview["protected"] == 6 and preview["videos"] == 1 and preview["blocked"] == 6, preview
cookie_login = Request(base + "/admin/login", method="POST",
                      headers={"Content-Type": "application/json", "X-Pacanido-Request": "admin"},
                      data=json.dumps({"username": "operator", "password": os.environ["PACANIDO_TEST_PASSWORD"]}).encode())
with urlopen(cookie_login) as response:
    cookie = response.headers["Set-Cookie"].split(";")[0]
assert request(root + "/files", headers={"Cookie": cookie})["total"] == page["total"]
request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": True},
        headers={"Cookie": cookie}, status=403)
original = (media / "present.mp4").read_bytes()
original_stat = (media / "present.mp4").stat()
(media / "present.mp4").write_bytes(original + b"changed")
request(root + "/files/present/content", token=admin, status=409)
(media / "present.mp4").write_bytes(original)
os.utime(media / "present.mp4", ns=(original_stat.st_atime_ns, original_stat.st_mtime_ns))
request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": False}, admin, status=400)
request("/admin/libraries/other-library/cleanup", "POST", {"token": preview["token"], "confirm": True}, admin, status=409)
request(root + "/cleanup", "POST", {"token": "0.invalid", "confirm": True}, admin, status=409)
with connect() as db:
    db.execute("UPDATE files SET revision=revision+1 WHERE id='eligible'")
request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": True}, admin, status=409)
preview = request(root + "/cleanup", token=admin)
(media / "eligible.mp4").write_bytes(b"Returned after preview")
request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": True}, admin, status=409)
(media / "eligible.mp4").unlink()
preview = request(root + "/cleanup", token=admin)
(media / "assigned.mp4").write_bytes(b"Assigned version returned after preview")
request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": True}, admin, status=409)
assert request(root + "/cleanup", token=admin)["videos"] == 0
(media / "assigned.mp4").unlink()
preview = request(root + "/cleanup", token=admin)
before = {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in media.iterdir() if p.is_file()}
result = request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": True}, admin)
assert result == {"removed": 1, "removedVideos": 1}
with connect() as db:
    assert not db.execute("SELECT 1 FROM videos WHERE id='video'").fetchone()
    assert not db.execute("SELECT 1 FROM files WHERE id='assigned'").fetchone()
    assert db.execute("SELECT count(*) FROM files WHERE id='eligible'").fetchone()[0] == 0
    assert db.execute("SELECT count(*) FROM files WHERE id='other-eligible'").fetchone()[0] == 1
    assert db.execute("SELECT count(*) FROM subtitles WHERE file='eligible'").fetchone()[0] == 0
    assert db.execute("SELECT count(*) FROM imageErrors WHERE file='eligible'").fetchone()[0] == 0
    assert db.execute("SELECT data FROM changes WHERE id='eligible' ORDER BY seq DESC LIMIT 1").fetchone() == (None,)
    assert not db.execute("PRAGMA foreign_key_check").fetchall()
assert before == {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in media.iterdir() if p.is_file()}
# The generated preview belonged to the deleted video. Its source file was protected at preview time.
again = request(root + "/cleanup", token=admin)
assert again["eligible"] == 1 and again["videos"] == 0, again
assert request(root + "/cleanup", "POST", {"token": again["token"], "confirm": True}, admin) == {"removed": 1, "removedVideos": 0}
with connect() as db:
    assert not db.execute("SELECT 1 FROM files WHERE id='preview'").fetchone()
(media / "nested").mkdir()
with connect() as db:
    now = int(time.time())
    db.execute("INSERT INTO folders(id,library,path,lastScan,lastSuccessfulScan,reachable) VALUES('nested','files-test','/media/nested',?,?,1)", (now, now))
    db.execute("INSERT INTO files(id,folder,rel,size,modified,observed,missing,missingSince) VALUES('nested-file','nested','gone.mp4',1,1,?,1,?)", (now, now - 1))
preview = request(root + "/cleanup", token=admin)
assert preview["eligible"] == 1
os.chmod(media / "nested", 0)
try:
    request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": True}, admin, status=409)
    assert request(root + "/cleanup", token=admin)["eligible"] == 0
finally:
    os.chmod(media / "nested", 0o755)
(media / "nested").rmdir()
request(root + "/cleanup", "POST", {"token": preview["token"], "confirm": True}, admin, status=409)
print("Inventory, literal search, pagination, unassigned range preview, authorization, protected records, stale previews, returning files, tombstones and DB-only cleanup passed.")
