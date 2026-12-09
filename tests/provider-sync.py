"""Deterministic provider inventory, upgrade and filtered-cursor integration checks.

Run after building the server, or set PACANIDO_TEST_DLL to a published DLL.
Only a temporary database is modified; no real media files are needed.
"""
import json
import os
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import time
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

root = Path(__file__).resolve().parents[1]
dll = Path(os.environ.get("PACANIDO_TEST_DLL", root / "src/Pacanido/bin/Debug/net10.0/Pacanido.dll")).resolve()
with tempfile.TemporaryDirectory(prefix="pacanido-sync-") as temp:
    env = {**os.environ, "PACANIDO_DATA": temp, "PACANIDO_MEDIA": temp}
    command = ["dotnet", str(dll)]
    password = secrets.token_urlsafe(32)
    subprocess.run(command + ["create-admin", "operator"], env=env, cwd=temp,
                   input=password + "\n", text=True, capture_output=True, check=True)
    database = Path(temp) / "pacanido.sqlite"
    token = secrets.token_hex(32)
    import hashlib
    with sqlite3.connect(database) as db:
        db.execute("UPDATE worker SET paused=1")
        db.execute("INSERT INTO providers(id,name,token) VALUES('provider','Sync',?)",
                   (hashlib.sha256(token.encode()).hexdigest(),))
        for library in ("library", "hidden"):
            db.execute("INSERT INTO libraries(id,name) VALUES(?,?)", (library, library))
        db.execute("INSERT INTO providerAccess VALUES('provider','library',1)")
        db.execute("INSERT INTO videos(id,library,title,createdAt,data) VALUES('video','library','Private title','now','{}')")
        for reachable in (0, 1):
            folder = "folder" + str(reachable)
            # Removed folders are intentionally excluded from scanning in this synthetic fixture.
            db.execute("INSERT INTO folders(id,library,path,reachable,removed) VALUES(?,'library',?,?,1)",
                       (folder, str(Path(temp) / folder), reachable))
            for missing in (0, 1):
                ident = f"file{reachable}{missing}"
                db.execute("INSERT INTO files(id,folder,rel,size,modified,observed,missing,oshash,sha256,analysis) VALUES(?,?,?,123,0,0,?,?,?,?)",
                           (ident, folder, ident + '.mp4', missing, '0000000000000042', 'a' * 64,
                            json.dumps({"privateAnalysis": "sensitive"})))
        db.execute("INSERT INTO files(id,folder,rel,size,modified,observed) VALUES('pending','folder1','pending.mp4',7,0,0)")
        # Model the previous release's journal. Initialization must add current
        # states without rewriting the captured snapshot or changing revisions.
        db.execute("UPDATE changes SET data=json_remove(data,'$.fileMissing','$.folderReachable') WHERE kind='files'")
        legacy_cursor = db.execute("SELECT max(seq) FROM changes WHERE library='library'").fetchone()[0]
    # CLI initializes the upgraded journal, and a second initialization must be idempotent.
    for iteration in range(2):
        subprocess.run(command + ["reset-admin", "operator"], env=env, cwd=temp,
                       input=password + "\n", text=True, capture_output=True, check=True)
        with sqlite3.connect(database) as db:
            head = db.execute("SELECT max(seq) FROM changes WHERE library='library'").fetchone()[0]
            if iteration == 0:
                upgraded_cursor = head
                # Five current file states, and the standard profile for the library created without one.
                kinds = dict(db.execute("SELECT kind,count(*) FROM changes WHERE library='library' AND seq>? GROUP BY kind", (legacy_cursor,)).fetchall())
                assert kinds == {"files": 5, "profile": 1}, kinds
                assert head == legacy_cursor + 6
            else:
                assert head == upgraded_cursor, "Restart duplicated upgraded journal entries"
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    env["ASPNETCORE_URLS"] = f"http://127.0.0.1:{port}"
    base = env["ASPNETCORE_URLS"]
    prefix = "/api/provider/libraries/library"
    def get(path, key=token):
        request = Request(base + path, headers={"Authorization": "Bearer " + key})
        with urlopen(request, timeout=10) as response:
            return json.load(response)
    def error(path, status, code):
        try:
            get(path)
        except HTTPError as failure:
            assert failure.code == status
            assert json.load(failure)["code"] == code
        else:
            raise AssertionError(f"Expected {status}: {path}")
    with open(Path(temp) / "server.log", "w+") as log:
        server = subprocess.Popen(command, env=env, cwd=temp, stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 30
            while True:
                try:
                    get("/api/discovery")
                    break
                except (URLError, ConnectionError):
                    if server.poll() is not None or time.monotonic() >= deadline:
                        log.seek(0)
                        raise RuntimeError(log.read())
                    time.sleep(.1)
            files = {item["id"]: item for item in get(prefix + "/files")}
            for reachable in (0, 1):
                for missing in (0, 1):
                    item = files[f"file{reachable}{missing}"]
                    assert item["fileMissing"] is bool(missing)
                    assert item["folderReachable"] is bool(reachable)
                    assert item["availability"] == ("folderUnavailable" if not reachable else "missing" if missing else "available")
            error(prefix + f"/snapshot?view=hashes&cursor={legacy_cursor}", 409, "snapshot_required")
            legacy = get(prefix + f"/snapshot?cursor={legacy_cursor}")
            assert all("fileMissing" not in item["data"] for item in legacy["items"] if item["kind"] == "files")
            error(prefix + "/snapshot?view=unknown", 400, "unknown_view")
            error(prefix + "/snapshot?view=hashes&hash=invalid", 400, "unknown_hash")
            error("/api/provider/libraries/hidden/snapshot?view=hashes", 403, "access_denied")
            first = get(prefix + "/snapshot?view=hashes&limit=2")
            cursor = first["cursor"]
            items = list(first["items"])
            next_offset = first["nextOffset"]
            while next_offset is not None:
                page = get(prefix + f"/snapshot?view=hashes&cursor={cursor}&offset={next_offset}&limit=2")
                assert page["cursor"] == cursor
                items.extend(page["items"])
                next_offset = page["nextOffset"]
            expected = {"id", "oshash", "sizeBytes", "revision", "availability", "fileMissing", "folderReachable", "videoId"}
            assert len(items) == 5
            assert all(item["kind"] == "files" and set(item["data"]) == expected for item in items)
            assert all(item["data"]["revision"] == files[item["id"]]["revision"] for item in items)
            assert all(item["data"]["fileMissing"] == files[item["id"]]["fileMissing"] for item in items)
            assert get(prefix + "/snapshot?view=hashes&hash=oshash")["items"] == [i for i in items if i["id"] != "pending"]
            assert len(get(prefix + "/snapshot?view=hashes&hash=sha256")["items"]) == 4
            full = get(prefix + "/snapshot")
            assert any(item["kind"] == "videos" for item in full["items"])
            assert any("relativePath" in item["data"] for item in full["items"] if item["kind"] == "files")
            with sqlite3.connect(database) as db:
                # The first delta is unrelated, so limit=1 yields an empty
                # compact page with a progressing cursor and hasMore=true.
                db.execute("UPDATE videos SET title='Changed',revision=revision+1 WHERE id='video'")
                db.execute("UPDATE files SET video='video',revision=revision+1 WHERE id='file10'")
                db.execute("UPDATE folders SET reachable=0 WHERE id='folder1'")
                db.execute("DELETE FROM files WHERE id='file01'")
            empty = get(prefix + f"/changes?view=hashes&cursor={cursor}&limit=1")
            assert empty["items"] == [] and empty["hasMore"] and empty["nextCursor"] > cursor
            changes = get(prefix + f"/changes?view=hashes&cursor={cursor}")
            assert not changes["hasMore"] and changes["nextCursor"] > cursor
            assert changes["items"][-1] == {"kind": "files", "id": "file01", "deleted": True, "data": None}
            assert all(set(item["data"]) == expected for item in changes["items"] if not item["deleted"])
            offline_missing = next(item["data"] for item in changes["items"] if item["id"] == "file11")
            assert offline_missing["fileMissing"] is True and offline_missing["folderReachable"] is False
            filtered = get(prefix + f"/changes?view=hashes&assigned=false&hash=oshash&cursor={cursor}")
            removed = [item for item in filtered["items"] if item["id"] == "file10"]
            assert removed == [{"kind": "files", "id": "file10", "deleted": True, "data": None}]
            frozen = get(prefix + f"/snapshot?view=hashes&cursor={cursor}")["items"]
            assert frozen == items, "Captured snapshot changed after new journal events"
            tail = get(prefix + f"/changes?view=hashes&cursor={changes['nextCursor']}")
            assert tail == {"nextCursor": changes["nextCursor"], "hasMore": False, "items": []}
        finally:
            server.terminate()
            server.wait(timeout=15)
print("Provider inventory states, compact projection, upgrade replay, frozen snapshots and filtered change cursors passed.")
