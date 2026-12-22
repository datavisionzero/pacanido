"""Run after dotnet build src/Pacanido. Uses disposable servers, a sample file and no external network."""
import json
import os
import secrets
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

server = ["dotnet", "src/Pacanido/bin/Debug/net10.0/Pacanido.dll"]
password = secrets.token_hex(24)
keys = {"one": secrets.token_hex(20), "two": secrets.token_hex(20)}
lookups = []
batches = []
catalog_requests = []
sync_requests = []
page_started = threading.Event()
release_page = threading.Event()


class Service(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, body, status=200):
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(body).encode())

    def do_GET(self):
        if self.path == "/sync/v1/capabilities":
            return self.reply({"name": "Sync", "apiVersion": "1", "authentication": "none",
                               "profiles": ["*"], "capabilities": ["sync"], "syncCollections": ["people"]})
        if self.path == "/catalog/v1/capabilities":
            return self.reply({"name": "People", "apiVersion": "1", "authentication": "none",
                               "profiles": ["*"], "capabilities": ["search"], "collections": ["people"]})
        if self.path == "/batch/v1/capabilities":
            return self.reply({"name": "Batch", "apiVersion": "1", "authentication": "none",
                               "profiles": ["*"], "capabilities": ["hashLookup", "batchLookup"],
                               "maxBatchSize": 20, "hashAlgorithms": ["oshash"]})
        if self.path != "/test/v1/capabilities" or self.headers.get("Authorization") not in ["Bearer " + k for k in keys.values()]:
            return self.reply({}, 401)
        self.reply({"name": "Test", "apiVersion": "1", "authentication": "bearer",
                    "profiles": ["*"], "capabilities": ["hashLookup"], "hashAlgorithms": ["oshash"]})

    def do_POST(self):
        key = self.headers.get("Authorization")
        source = next((name for name, value in keys.items() if key == "Bearer " + value), None)
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path == "/sync/v1/sync":
            assert body["collection"] == "people" and set(body) <= {"collection", "limit", "cursor"}
            cursor = body.get("cursor")
            sync_requests.append(cursor)
            if cursor is None:
                if "expired" in sync_requests:
                    return self.reply({"mode": "snapshot", "items": [{"id": "c", "name": "New"}], "deleted": [], "checkpoint": "ok"})
                return self.reply({"mode": "snapshot", "items": [{"id": "a", "name": "Person", "externalId1": "ext"}],
                                   "deleted": [], "nextCursor": "second"})
            if cursor == "second":
                attempt = sync_requests.count("second")
                if 2 <= attempt <= 4:
                    self.send_response(429 if attempt == 2 else 503)
                    self.send_header("Retry-After", "30")
                    self.end_headers()
                    return
                page_started.set()
                assert release_page.wait(10)
                return self.reply({"mode": "snapshot", "items": [{"id": "b", "name": "Archive"}],
                                   "deleted": [], "checkpoint": "rev1"})
            if cursor == "rev1":
                return self.reply({"mode": "changes", "items": [{"id": "a", "name": "Updated"}], "deleted": [], "nextCursor": "last"})
            if cursor == "last":
                if sync_requests.count("last") == 1:
                    return self.reply({"mode": "changes", "items": [], "deleted": ["a"], "checkpoint": "bad"})
                return self.reply({"mode": "changes", "items": [], "deleted": ["b"], "checkpoint": "rev2"})
            if cursor == "rev2":
                return self.reply({"mode": "changes", "items": [], "deleted": [], "checkpoint": "expired"})
            if cursor == "ok":
                return self.reply({}, 503)
            return self.reply({}, 410)
        if self.path.startswith("/catalog/"):
            catalog_requests.append((self.path, body))
            return self.reply({"items": [{"id": "test", "name": "Demo"}]})
        if self.path == "/batch/v1/lookup/batch":
            items = body["items"]
            batches.append((time.monotonic(), items))
            if len(batches) == 1:
                self.send_response(429)
                self.send_header("Retry-After", "3")
                self.end_headers()
                return
            results = []
            for item in reversed(items):
                status = "retry" if len(batches) == 2 and item["id"] == 0 else "missing"
                results.append({"id": item["id"], "status": status})
            return self.reply({"results": results})
        lookups.append((source, self.path, body))
        self.reply({"confidence": "exact", "document": {"schemaVersion": "1", "video": {"id": "v", "title": source},
                                                        "versions": [{"hashes": body["hashes"]}]}})


def wait(check, timeout=135, delay=.25):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if result := check():
            return result
        time.sleep(delay)
    raise AssertionError(f"Timed out with lookups {lookups}")


@contextmanager
def running(env):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        url = "http://127.0.0.1:" + str(sock.getsockname()[1])
    process = subprocess.Popen(server + ["--urls", url], env=env)
    token = None

    def call(path, method="GET", body=None, expect=None, retry=None):
        headers = {"Content-Type": "application/json"}
        if retry:
            headers["Idempotency-Key"] = retry
        if token:
            headers["Authorization"] = "Bearer " + token
        data = json.dumps(body).encode() if body is not None else None
        try:
            response = urlopen(Request(url + path, data=data, headers=headers, method=method), timeout=10)
        except HTTPError as error:
            response = error
        with response:
            if response.headers.get_content_type().startswith("image/"):
                assert response.status == 200
                return response.read()
            text = response.read().decode()
            assert all(key not in text for key in keys.values())
            assert (response.status == expect if expect else response.status < 300), (path, response.status, text)
            return json.loads(text) if text else None

    def ready():
        assert process.poll() is None
        try:
            return call("/api/discovery")
        except URLError:
            return False

    try:
        wait(ready)
        call("/admin/metadata-sources", "GET", expect=401)
        call("/admin/metadata-sources", "POST", {}, 401)
        token = call("/api/login", "POST", {"username": "operator", "password": password})["token"]
        yield call
    finally:
        process.terminate()
        process.wait(timeout=15)


def check(directory, endpoint):
    media = directory / "media"
    media.mkdir()
    shutil.copy("samples/library/signal-320.mp4", media)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    with running(env) as call:
        library = call("/admin/libraries", "POST", {"name": "Test", "folders": [str(media)], "sha256": True})["id"]
        call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "apiKey": "wrong"}, 400)
        call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "apiKey": keys["one"], "libraries": [library, "missing"]}, 404)
        assert len(call("/admin/metadata-sources")["sources"]) == 1
        for path, method in [("plugins", "GET"), ("plugins/catalog", "GET"), ("plugins/install", "POST"),
                             ("plugins/upload", "POST"), ("plugins/repositories", "PUT"), ("server/restart", "POST"),
                             (f"libraries/{library}/plugins", "GET")]:
            call("/admin/" + path, method, None if method == "GET" else {}, 404)
        ids = [call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "name": name, "apiKey": key,
               "libraries": [library]})["id"] for name, key in keys.items()]
        assert ids[0] != ids[1]
        refresh = f"/admin/metadata-sources/{ids[0]}/refresh"
        call(refresh, "POST", {"apiKey": "bad-key"}, 400)
        assert call(refresh, "POST", {})["verifiedAt"]
        call(f"/admin/metadata-sources/{ids[0]}", "PATCH", {"settings": {"apiKey": "bad-key"}}, 400)
        call(f"/admin/metadata-sources/org.pacanido.filenames/libraries/{library}", "PUT", {"enabled": False}, 409)
        # Skip the scanner's one-minute settling interval for the already copied fixture.
        with sqlite3.connect(directory / "data" / "pacanido.sqlite") as db:
            wait(lambda: db.execute("SELECT id FROM files").fetchone())
            db.execute("UPDATE files SET observed=observed-60")
        wait(lambda: any(p["id"] == ids[0] and p["ownedVideos"] == 1 for p in call("/admin/metadata-sources")["sources"]))
        assert "restartRequired" not in call("/admin/metadata-sources")
        assert lookups and all(name in keys and path == "/test/v1/lookup" and body == {"hashes": {"oshash": "e1cd9aff5da0dca5"}}
                               for name, path, body in lookups), lookups

    with running(env) as call:
        library_path = f"/admin/libraries/{library}/metadata-sources"
        assert [p["id"] for p in call(library_path)["sources"]] == ids + ["org.pacanido.filenames"]
        assert call(library_path)["sources"][0]["ownedVideos"] == 1
        # The new first source can replace the old first source. The same file stays playable.
        for incomplete in [ids[:1], ids[:1] * 2, ids + ["org.pacanido.filenames"]]:
            call(library_path + "/order", "PUT", {"sources": incomplete}, 400)
        call(library_path + "/order", "PUT", {"sources": ids[::-1]})
        wait(lambda: call(library_path)["sources"][0]["ownedVideos"] == 1)
        assert set(k for k, _, _ in lookups) == set(keys)
        call(library_path + "/order", "PUT", {"sources": ids})
        wait(lambda: call(library_path)["sources"][0]["ownedVideos"] == 1)
        call("/admin/metadata-sources/" + ids[0], "DELETE")
        state = call(library_path)
        assert [p["id"] for p in state["sources"]] == ids[1:] + ["org.pacanido.filenames"]
        # Removing the owner releases earlier outranked results for a new attempt.
        wait(lambda: call(library_path)["sources"][0]["ownedVideos"] == 1)
        assert call("/admin/status")["libraries"][0]["videoCount"] == 1


def check_modules(directory, endpoint):
    media = directory / "media"
    media.mkdir()
    for i in range(55):
        with (media / f"private-{i:02}.mp4").open("wb") as file:
            file.truncate(131072)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    with running(env) as call:
        library = call("/admin/libraries", "POST", {"name": "Test", "folders": [str(media)]})["id"]

        def add(url, **options):
            return call("/admin/metadata-sources", "POST", {"endpoint": url, "libraries": [library], **options})["id"]

        def status(connection):
            return next(p for p in call("/admin/metadata-sources")["sources"] if p["id"] == connection)

        people = add(endpoint + "/catalog")
        assert not status(people)["matches"]
        preview = f"/admin/metadata-sources/{people}/preview"
        call(preview, "POST", {"collection": "people"}, 400)
        assert call(preview, "POST", {"collection": "people", "query": "Demo"})["items"][0]["id"] == "test"
        # Seed the scanner's completed state to exercise deterministic multi-request batches.
        database = directory / "data" / "pacanido.sqlite"
        with sqlite3.connect(database) as db:
            assert db.execute("SELECT writable FROM providerAccess a JOIN catalogSources p ON a.provider=p.provider WHERE p.id=?", (people,)).fetchone() == (0,)
            wait(lambda: db.execute("SELECT count(*) FROM files").fetchone()[0] == 55)
            hashes = [f"{i:016x}" for i in range(54)] + ["e1cd9aff5da0dca5"]
            db.executemany("UPDATE files SET oshash=?,analysisError='fixture' WHERE rel=?",
                           [(value, f"private-{i:02}.mp4") for i, value in enumerate(hashes)])
        batch = add(endpoint + "/batch")
        wait(lambda: status(batch)["stats"]["none"] == 55)
        assert batches[1][0] - batches[0][0] >= 2.0
        assert batches[0][1] == batches[1][1]
        sent = []
        for _, items in batches[1:]:
            assert 0 < len(items) <= 20
            for i, item in enumerate(items):
                assert set(item) == {"id", "hashes"} and item["id"] == i and set(item["hashes"]) == {"oshash"}
                sent.append(item["hashes"]["oshash"])
        assert sorted(sent) == sorted(hashes + [sent[0]]), "Only the transient item should be retried"
        assert catalog_requests == [("/catalog/v1/search", {"collection": "people", "query": "Demo", "limit": 20})]

        # Verify the independent example against pacanido, including protected portrait and cover downloads.
        process = subprocess.Popen([sys.executable, "examples/metadata-source/service.py", "--port", "0"],
                                   env=dict(os.environ, METADATA_SOURCE_KEY=keys["one"]), stdout=subprocess.PIPE, text=True)
        try:
            example = add(process.stdout.readline().strip(), apiKey=keys["one"])
            page = call(f"/admin/metadata-sources/{example}/preview", "POST", {"collection": "studios"})
            assert page["items"][0]["name"] == "Signal works"
            cache = f"/admin/libraries/{library}/metadata-sources/{example}/cache"
            for kind in ("people", "videos"):
                call(cache + "/" + kind, "PUT", {"images": True})
            wait(lambda: all(job["state"] == "idle" for job in call(cache)))
            wait(lambda: status(example)["ownedVideos"] == 1)
            with sqlite3.connect(database) as db:
                assert db.execute("SELECT count(*) FROM portraits").fetchone()[0] == 1
                assert db.execute("SELECT count(*) FROM previews WHERE origin='uploaded'").fetchone()[0] == 1
                assert db.execute("SELECT count(*) FROM records WHERE kind='people'").fetchone()[0] == 1
        finally:
            process.terminate()
            process.wait(timeout=10)
        # With the example offline, both search and protected images must still work.
        person, = call(cache + "/people?query=operator")
        video, = call(cache + "/videos?field=hash&query=e1cd9aff5da0dca5")
        assert video["id"] == "signal"
        assert call(cache + "/people/images/" + str(person["image"])) == Path("samples/library/artwork/operator.png").read_bytes()
        assert call(cache + "/videos/images/" + str(video["image"])) == Path("samples/library/artwork/signal.jpg").read_bytes()
        call(cache + "/people/images/" + str(video["image"]), expect=404)
        call(cache + "/videos", "DELETE")
        with sqlite3.connect(database) as db:
            assert not db.execute("SELECT * FROM sourceHashes").fetchall()


def check_artwork(directory):
    """Keep the entire gallery and cast, even when the cover comes last."""
    import runpy
    sample = runpy.run_path("examples/metadata-source/service.py")
    images = [f"image-{i}" for i in range(8)]
    portraits = [f"person-{i}" for i in range(10)]
    requested = []

    class Gallery(sample["Service"]):
        def do_GET(self):
            if not self.path.startswith("/v1/artwork/"):
                return super().do_GET()
            token = self.path.split("/")[-1]
            requested.append(token)
            if token == "missing":
                return self.reply({}, 404)
            mime, name = sample["images"]["operator" if token in portraits else "signal"]
            self.reply((sample["artwork"] / name).read_bytes(), mime=mime)

        def do_POST(self):
            assert self.path == "/v1/lookup/batch"
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            result = sample["batch"](body["items"])
            doc = result["results"][0]["match"]["document"]
            doc["people"] = [{"id": p, "name": p, "portrait": p} for p in portraits]
            doc["credits"] = [{"videoId": "signal", "personId": p, "role": "Actor"} for p in portraits]
            doc["previewImages"] = [{"id": p, "path": p} for p in ["missing", *images]]
            doc["previewImages"].insert(1, {"id": "copy", "path": images[0]})
            doc["video"]["primaryPreviewImageId"] = images[-1]
            self.reply(result)

    media = directory / "media"
    media.mkdir()
    shutil.copy("samples/library/signal-320.mp4", media)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), Gallery) as service, running(env) as call:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        try:
            library = call("/admin/libraries", "POST", {"name": "Gallery", "folders": [str(media)]})["id"]
            source = call("/admin/metadata-sources", "POST", {"endpoint": f"http://127.0.0.1:{service.server_port}",
                          "libraries": [library]})["id"]
            with sqlite3.connect(directory / "data" / "pacanido.sqlite") as db:
                wait(lambda: db.execute("SELECT id FROM files").fetchone())
                db.execute("UPDATE files SET observed=observed-60")
                db.commit()
                wait(lambda: db.execute("SELECT state FROM sourceMatches WHERE sourceId=?", (source,)).fetchone())
                assert db.execute("SELECT state,error FROM sourceMatches WHERE sourceId=?", (source,)).fetchone() == ("applied", None)
                assert requested[0] == images[-1]
                assert sorted(requested) == sorted(["missing", *images, *portraits]), requested
                assert db.execute("SELECT count(*) FROM portraits").fetchone()[0] == len(portraits)
                previews = db.execute("SELECT id FROM previews WHERE origin='uploaded' ORDER BY rowid").fetchall()
                assert len(previews) == len(images) + 1
                assert db.execute("SELECT preview FROM covers").fetchone() == previews[-1]
        finally:
            service.shutdown()


def check_unversioned(directory):
    """Use a catalog video that has no file version yet, then match its first version by hash."""
    import runpy
    sample = runpy.run_path("examples/metadata-source/service.py")
    state = {"released": False}
    requests = []

    class Catalog(sample["Service"]):
        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            requests.append(self.path)
            if self.path != "/v1/sync" or body["collection"] != "videos":
                return self.reply({}, 400)
            signal, announced = sample["collection_items"]("videos")
            if not state["released"]:
                signal["versions"] = []
            self.reply({"mode": "changes" if "cursor" in body else "snapshot", "items": [signal, announced], "deleted": [],
                        "checkpoint": "released" if state["released"] else "announced"})

    media = directory / "media"
    media.mkdir()
    shutil.copy("samples/library/signal-320.mp4", media)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    with ThreadingHTTPServer(("127.0.0.1", 0), Catalog) as service, running(env) as call:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        try:
            library = call("/admin/libraries", "POST", {"name": "Announced", "folders": [str(media)]})["id"]
            source = call("/admin/metadata-sources", "POST", {"endpoint": f"http://127.0.0.1:{service.server_port}",
                          "libraries": [library], "matchMode": "offline"})["id"]
            lib = f"/admin/libraries/{library}"
            cache = lib + "/metadata-sources/" + source + "/cache"

            def sync():
                call(cache + "/videos", "PUT", {})
                wait(lambda: call(cache)[0]["state"] != "syncing")
                assert call(cache)[0]["state"] == "idle", call(cache)

            def match():
                with sqlite3.connect(database) as db:
                    return db.execute("SELECT state,video FROM sourceMatches WHERE sourceId=?", (source,)).fetchone()

            with sqlite3.connect(database) as db:
                file, = wait(lambda: db.execute("SELECT id FROM files").fetchone())
                db.execute("UPDATE files SET observed=observed-60")
            sync()
            # Both videos are cached and found by title. Neither has a hash, so the file matches nothing and gets a placeholder.
            assert wait(match) == ("none", None)
            placeholder, = wait(lambda: sqlite3.connect(database).execute("SELECT video FROM files WHERE video IS NOT NULL").fetchone())
            assert call(cache)[0]["records"] == 2
            assert [(v["id"], v["versions"]) for v in call(cache + "/videos")] == [("relay", 0), ("signal", 0)]
            assert not call(cache + "/videos?field=hash&query=e1cd9aff5da0dca5")
            with sqlite3.connect(database) as db:
                assert not db.execute("SELECT 1 FROM sourceHashes").fetchall()
                assert db.execute("SELECT id FROM videos").fetchall() == [(placeholder,)]
            state["released"] = True
            sync()
            assert [(v["id"], v["versions"]) for v in call(cache + "/videos")] == [("relay", 0), ("signal", 1)]
            found, = call(cache + "/videos?field=hash&query=e1cd9aff5da0dca5")
            assert found["id"] == "signal"
            wait(lambda: match() == ("applied", placeholder))
            with sqlite3.connect(database) as db:
                assert db.execute("SELECT id,title FROM videos").fetchall() == [(placeholder, "Signal study")]
                assert db.execute("SELECT video FROM files WHERE id=?", (file,)).fetchone() == (placeholder,)
                assert db.execute("SELECT count(*) FROM records").fetchone() == (2,)
                assert db.execute("SELECT remoteId,video FROM sourceLinks WHERE kind='videos'").fetchall() == [("signal", placeholder)]
            assert set(requests) == {"/v1/sync"}, requests
        finally:
            service.shutdown()


def check_versions(directory):
    """Recognize a second version late: it leaves its file name video and joins the video of its source video."""
    import runpy
    sample = runpy.run_path("examples/metadata-source/service.py")
    first, second = "e1cd9aff5da0dca5", "875f31b11a0ff60a"
    known = {first}
    asked = []

    class Lookup(sample["Service"]):
        def log_message(self, *args):
            pass

        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            if self.path != "/v1/lookup/batch":
                return self.reply({}, 400)
            results = []
            for item in body["items"]:
                value = item["hashes"]["oshash"]
                asked.append(value)
                match = sample["lookup"](sample["fixture"]["hashes"])
                # Make the first late import fail after planning the merge.
                if value == second and asked.count(second) == 2:
                    match["document"]["video"] = dict(match["document"]["video"], publishedOn="invalid")
                # Both files are versions of the one source video.
                match["document"]["versions"] = [{"hashes": {"oshash": value}}]
                results.append({"id": item["id"], "status": "match", "match": match} if value in known
                               else {"id": item["id"], "status": "missing"})
            self.reply({"results": results})

    media = directory / "media"
    for folder, name in (("one", "signal-320.mp4"), ("two", "signal-480.webm")):
        (media / folder).mkdir(parents=True)
        shutil.copy("samples/library/" + name, media / folder)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"

    def rows(sql, *args):
        with sqlite3.connect(database) as db:
            return db.execute(sql, args).fetchall()

    with ThreadingHTTPServer(("127.0.0.1", 0), Lookup) as service, running(env) as call:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        try:
            library = call("/admin/libraries", "POST", {"name": "Versions", "folders": [str(media)]})["id"]
            source = call("/admin/metadata-sources", "POST", {"endpoint": f"http://127.0.0.1:{service.server_port}",
                          "libraries": [library], "matchMode": "remote"})["id"]
            names = "org.pacanido.filenames"
            wait(lambda: rows("SELECT count(*) FROM files")[0][0] == 2)
            rows("UPDATE files SET observed=observed-60")

            def answers():
                return dict(rows("SELECT f.oshash,m.state FROM sourceMatches m JOIN files f ON f.id=m.file WHERE m.sourceId=?", source))

            # The source knows the first file. The other one gets its video from the file name source.
            wait(lambda: rows("SELECT count(*) FROM videos")[0][0] == 2)
            assert answers() == {first: "applied", second: "none"}, answers()
            (video,), = rows("SELECT video FROM files WHERE oshash=?", first)
            (placeholder,), = rows("SELECT video FROM files WHERE oshash=?", second)
            assert placeholder and placeholder != video
            # An applied match remembers its source video without the administrator's help.
            assert rows("SELECT remoteId,video,sourceName FROM sourceLinks WHERE kind='videos'") == [("signal", video, "Signal archive")]
            embedded = rows("SELECT kind,remoteId,record FROM sourceLinks WHERE kind<>'videos' ORDER BY kind")
            assert [(kind, key) for kind, key, _ in embedded] == [("people", "p1"), ("studios", "s1")]
            rows("INSERT INTO feedback(user,subject,favorite,favoriteAt) SELECT id,?,1,1 FROM users", placeholder)

            # Remote lookup asks once. A source can have files without a match asked again after a week or a month.
            settings = "/admin/metadata-sources/" + source
            state = lambda: next(p for p in call("/admin/metadata-sources")["sources"] if p["id"] == source)
            assert state()["recheckDays"] == 0
            call(settings, "PATCH", {"recheckDays": 5}, 400)
            call("/admin/metadata-sources/" + names, "PATCH", {"recheckDays": 7}, 400)
            call(settings, "PATCH", {"recheckDays": 7})
            assert state()["recheckDays"] == 7
            known.add(second)
            time.sleep(3)
            assert asked.count(second) == 1 and answers()[second] == "none"

            # After a week the source is asked again. It now knows the file as a version of the same video.
            rows("UPDATE sourceMatches SET at=at-8*86400 WHERE state='none'")
            call(settings, "PATCH", {"recheckDays": 7})
            # The old answer is forgotten first, so the file has none for a moment.
            wait(lambda: answers().get(second) == "failed")
            assert rows("SELECT video FROM files WHERE oshash=?", second) == [(placeholder,)]
            assert rows("SELECT subject,favorite FROM feedback") == [(placeholder, 1)]
            assert rows("SELECT count(*) FROM videos") == [(2,)]
            call(settings + "/recheck", "POST")
            wait(lambda: answers().get(second) == "applied")
            assert asked.count(second) == 3 and asked.count(first) == 1, asked
            assert rows("SELECT id,title FROM videos") == [(video, "Signal study")]
            assert rows("SELECT DISTINCT video FROM files") == [(video,)]
            assert rows("SELECT remoteId,video FROM sourceLinks WHERE kind='videos'") == [("signal", video)]
            assert rows("SELECT kind,remoteId,record FROM sourceLinks WHERE kind<>'videos' ORDER BY kind") == embedded
            assert rows("SELECT subject,favorite FROM feedback") == [(video, 1)]
            assert rows("SELECT count(*) FROM records") == [(2,)]
        finally:
            service.shutdown()


def check_matching(directory):
    """Match the same file against an index and an offline copy, with no lookup fallback."""
    import runpy
    sample = runpy.run_path("examples/metadata-source/service.py")
    requests = []
    scenario = "normal"

    class Local(sample["Service"]):
        def do_GET(self):
            requests.append(self.path)
            super().do_GET()

        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            requests.append((self.path, body))
            if self.path == "/v1/video":
                doc = sample["collection_items"]("videos")[0]
                if scenario == "stale":
                    doc["versions"][0]["id"] = "new"
                return self.reply(doc)
            if self.path != "/v1/sync":
                return self.reply({}, 400)
            items = sample["collection_items"](body["collection"])
            if body["collection"] == "hashIndex":
                versions = items[0]["versions"]
                if scenario == "ambiguous":
                    versions.append(dict(versions[0], id="duplicate"))
                if scenario == "conflict":
                    versions[0]["hashes"] = dict(versions[0]["hashes"], sha256="0" * 64)
                if scenario == "missing":
                    versions[0]["hashes"] = {"sha256": "0" * 64}
            return self.reply({"mode": "changes" if "cursor" in body else "snapshot",
                               "items": items, "deleted": [], "checkpoint": scenario})

    media = directory / "media"
    for folder in ("a", "b"):
        (media / folder).mkdir(parents=True)
        shutil.copy("samples/library/signal-320.mp4", media / folder)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    with ThreadingHTTPServer(("127.0.0.1", 0), Local) as source, running(env) as call:
        threading.Thread(target=source.serve_forever, daemon=True).start()
        endpoint = f"http://127.0.0.1:{source.server_port}"
        a, b = [call("/admin/libraries", "POST", {"name": name, "folders": [str(media / name)], "sha256": True})["id"]
                for name in ("a", "b")]
        sourceId = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "libraries": [a, b], "matchMode": "index"})["id"]
        grant = f"/admin/metadata-sources/{sourceId}/libraries/"
        cache = lambda lib: f"/admin/libraries/{lib}/metadata-sources/{sourceId}/cache"
        call(grant + a, "PUT", {"enabled": True, "matchMode": "bad"}, 400)
        with sqlite3.connect(database) as db:
            wait(lambda: db.execute("SELECT count(*) FROM files").fetchone()[0] == 2)
            db.execute("UPDATE files SET observed=observed-60")

        def state(lib):
            with sqlite3.connect(database) as db:
                return db.execute("""SELECT m.state,m.error FROM sourceMatches m JOIN files f ON f.id=m.file
                                   JOIN folders d ON d.id=f.folder WHERE d.library=? AND m.sourceId=?""", (lib, sourceId)).fetchone()

        def sync(lib, kind, **settings):
            call(cache(lib) + "/" + kind, "PUT", settings)
            wait(lambda: all(j["state"] != "syncing" for j in call(cache(lib))))
            assert all(j["state"] == "idle" for j in call(cache(lib))), call(cache(lib))

        wait(lambda: state(a) and state(b))
        assert state(a) == state(b) == ("none", None)
        assert requests == ["/v1/capabilities"]
        requests.clear()
        for scenario, reason in [("ambiguous", "multiple"), ("conflict", "conflicting"), ("missing", None),
                                 ("stale", "Refresh"), ("normal", "applied")]:
            sync(a, "hashIndex", intervalMinutes=15)
            status, error = wait(lambda: state(a))
            assert status == ("applied" if reason == "applied" else "failed" if reason else "none"), (status, error)
            if status == "failed":
                assert reason in error
            assert requests[0][0] == "/v1/sync" and set(requests[0][1]) <= {"collection", "limit", "cursor"}
            assert requests[1:] == ([("/v1/video", {"id": "signal"})] if scenario in ("stale", "normal") else []), requests
            requests.clear()
            assert state(b) == ("none", None)
        # Dropping the cache does not publish an empty snapshot or undo the match.
        assert call(cache(a))[0]["intervalMinutes"] == 15
        call(cache(a) + "/hashIndex", "DELETE")
        assert state(a) == ("applied", None)
        call(grant + b, "PUT", {"enabled": True, "matchMode": "off"})
        sync(b, "people", images=True)
        requests.clear()
        sync(b, "videos", images=True)
        assert requests == [("/v1/sync", {"collection": "videos", "limit": 8}), "/v1/artwork/signal"], requests
        assert not state(b)
        source.shutdown()

    # Start with the socket closed. Matching, automatic import and both images must work.
    with running(env) as call:
        call(grant + b, "PUT", {"enabled": True, "matchMode": "offline"})
        call(cache(b) + "/videos", "PUT", {"intervalMinutes": 5}, 400)
        assert wait(lambda: state(b))[0] == "applied", state(b)
        with sqlite3.connect(database) as db:
            assert db.execute("SELECT count(*) FROM videos WHERE title='Signal study'").fetchone()[0] == 2
            assert db.execute("SELECT count(*) FROM portraits").fetchone()[0] == 1
            assert db.execute("SELECT count(*) FROM previews WHERE origin='uploaded'").fetchone()[0] == 1


def check_profile_revisions(directory):
    """A downloaded profile at publisher revision 3 serves a source and its documents at local revision 1."""
    document_revision = 3

    class Archive(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def reply(self, body, status=200):
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps(body).encode())

        def do_GET(self):
            minimum = {"/v1/capabilities": 3, "/strict/v1/capabilities": 8}.get(self.path)
            if minimum is None:
                return self.reply({}, 404)
            self.reply({"name": "Archive", "apiVersion": "1", "authentication": "none", "profiles": ["org.example.archive"],
                        "profileRevisions": {"org.example.archive": minimum}, "capabilities": ["hashLookup"], "hashAlgorithms": ["oshash"]})

        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            if self.path != "/v1/lookup":
                return self.reply({}, 404)
            self.reply({"confidence": "exact", "document": {
                "schemaVersion": "1", "profileId": "org.example.archive", "profileRevision": document_revision,
                "video": {"id": "v", "title": "Archived"}, "versions": [{"hashes": body["hashes"]}],
                "people": [{"id": "p", "name": "Archivist", "externalId1": "A-1"}],
                "credits": [{"videoId": "v", "personId": "p", "role": "Actor"}]}})

    media = directory / "media"
    for folder in ("a", "b"):
        (media / folder).mkdir(parents=True)
        shutil.copy("samples/library/signal-320.mp4", media / folder)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    profile = {"id": "org.example.archive", "name": "Archive", "publisherRevision": 3,
               "definition": {"labels": {"videos.title": "Title"}, "externalIds": {"people.externalId1": "Archive ID"}}}

    def settle(count):
        with sqlite3.connect(database) as db:
            wait(lambda: db.execute("SELECT count(*) FROM files").fetchone()[0] >= count)
            db.execute("UPDATE files SET observed=observed-60")

    def archived(library):
        with sqlite3.connect(database) as db:
            return db.execute("SELECT count(*) FROM videos WHERE library=? AND title='Archived'", (library,)).fetchone()[0]

    with ThreadingHTTPServer(("127.0.0.1", 0), Archive) as source:
        threading.Thread(target=source.serve_forever, daemon=True).start()
        endpoint = f"http://127.0.0.1:{source.server_port}"
        with running(env) as call:
            added = call("/admin/profiles", "POST", profile)
            assert (added["revision"], added["publisherRevision"], added["revised"]) == (1, 3, False), added
            again = call("/admin/profiles", "POST", profile)
            assert (again["revision"], again["publisherRevision"], again["revised"], again["changed"]) == (1, 3, True, False), again
            first = call("/admin/libraries", "POST", {"name": "a", "folders": [str(media / "a")], "profileId": "org.example.archive"})["id"]
            error = call("/admin/metadata-sources", "POST", {"endpoint": endpoint + "/strict", "libraries": [first]}, 409)
            assert "revision 8" in error["message"] and "revision 3 is installed" in error["message"], error
            sourceId = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "libraries": [first]})["id"]
            settle(1)
            # Discovery and the document both require publisher revision 3; the local revision is 1.
            wait(lambda: archived(first) == 1)

            # The document now requires 4 while discovery still requires 3: the connection works, the import does not.
            document_revision = 4
            second = call("/admin/libraries", "POST", {"name": "b", "folders": [str(media / "b")], "profileId": "org.example.archive"})["id"]
            call(f"/admin/metadata-sources/{sourceId}/libraries/{second}", "PUT", {"enabled": True})
            settle(2)
            with sqlite3.connect(database) as db:
                error, = wait(lambda: db.execute("""SELECT m.error FROM sourceMatches m JOIN files f ON f.id=m.file
                    JOIN folders d ON d.id=f.folder WHERE d.library=? AND m.sourceId=? AND m.state='failed'""",
                    (second, sourceId)).fetchone())
                assert "revision 4" in error and "revision 3 is installed" in error, error
            assert archived(second) == 0
            # A direct update from 3 to 7 with the same definition is still a new local revision.
            updated = call("/admin/profiles", "POST", dict(profile, publisherRevision=7))
            assert (updated["revision"], updated["publisherRevision"], updated["changed"]) == (2, 7, True), updated
            call("/admin/profiles", "POST", dict(profile, publisherRevision=5), 409)

        with running(env) as call:
            listed = next(p for p in call("/admin/profiles") if p["id"] == "org.example.archive")
            assert (listed["revision"], listed["publisherRevision"]) == (2, 7), listed
            call(f"/admin/metadata-sources/{sourceId}/recheck", "POST", {})
            wait(lambda: archived(second) == 1)
        source.shutdown()


def check_sync(directory, endpoint):
    media = directory / "media"
    for folder in ("a", "b"):
        (media / folder).mkdir(parents=True)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    with running(env) as call:
        a, b = [call("/admin/libraries", "POST", {"name": name, "folders": [str(media / name)]})["id"] for name in ("a", "b")]
        one, two = [call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "libraries": grants})["id"]
                    for grants in ([a, b], [a])]
        root = f"/admin/libraries/{a}/metadata-sources/{one}/cache"
        people = root + "/people"
        other = root.replace(one, two)
        call(other.replace(a, b), expect=404)
        call(people, "PUT", {"images": True}, 400)
        call(root + "/studios", "PUT", {}, 400)
        call(people, "PUT", {}, 202)
        assert page_started.wait(10)
        assert call(root)[0]["processed"] == 1 and not call(people)
        call(people + "/pause", "POST")
        release_page.set()
        assert call(root)[0]["state"] == "paused"

    with running(env) as call:
        assert call(root)[0]["state"] == "paused" and not call(people)
        for minutes in (-1, 1, 4, 525601):
            call(people, "PUT", {"intervalMinutes": minutes}, 400)
        call(people, "PUT", {"intervalMinutes": 15})
        wait(lambda: call(root)[0]["error"])
        assert call(root)[0]["state"] == "syncing" and call(root)[0]["due"] > time.time() + 20

    # Restart while waiting for a retry. Make it due without waiting for the real rate limit.
    with sqlite3.connect(database) as db:
        assert db.execute("SELECT cursor,attempts FROM sourceSync").fetchone() == ("second", 1)
        db.execute("UPDATE sourceSync SET due=0")
    with running(env) as call:
        # A cold catalog can still be preparing the same page after three requests.
        with sqlite3.connect(database) as db:
            for attempt in (2, 3):
                wait(lambda: db.execute("SELECT attempts FROM sourceSync").fetchone() == (attempt,)
                     or call(root)[0]["state"] == "failed")
                job = call(root)[0]
                assert job["state"] == "syncing" and job["due"] > time.time() + 20
                assert job["processed"] == 1 and not call(people)
                db.execute("UPDATE sourceSync SET due=0")
                db.commit()
        wait(lambda: call(root)[0]["state"] == "idle")
        assert sync_requests == [None] + ["second"] * 5
        with sqlite3.connect(database) as db:
            assert db.execute("SELECT attempts FROM sourceSync").fetchone() == (0,)
        assert call(root)[0]["records"] == 2 and call(root)[0]["bytes"] > 0
        assert call(people + "?query=ARCHIVE")[0]["id"] == "b"
        assert call(people + "?field=id&query=ext")[0]["id"] == "a"
        assert call(people + "?limit=1&offset=1")[0]["id"] == "a"
        assert not call(root.replace(a, b)) and not call(other)
        call(f"/admin/metadata-sources/{one}", "PATCH", {"enabled": False})
        assert len(call(people)) == 2
        call(people, "PUT", {}, 400)
        call(f"/admin/metadata-sources/{one}", "PATCH", {"enabled": True})
        with sqlite3.connect(database) as db:
            assert not db.execute("SELECT id FROM records").fetchall()
            assert not db.execute("SELECT id FROM videos").fetchall()
            with sqlite3.connect(directory / "backup.sqlite") as copy:
                db.backup(copy)
                assert copy.execute("SELECT count(*) FROM sourceRecords WHERE pending=0").fetchone() == (2,)
                assert not copy.execute("PRAGMA foreign_key_check").fetchall()
                assert copy.execute("SELECT checkpoint FROM sourceSync").fetchone() == ("rev1",)
                payloads = [json.loads(row[0]) for row in copy.execute("SELECT payload FROM sourcePayloads")]
                assert {r["id"] for r in payloads} == {"a", "b"}
            db.execute("UPDATE sourceSync SET due=0")
        wait(lambda: call(root)[0]["state"] == "failed")
        assert sync_requests[-2:] == ["rev1", "last"]
        assert len(call(people)) == 2 and not call(people + "?query=updated")
        call(people, "PUT", {})
        wait(lambda: call(root)[0]["state"] == "idle")
        assert [r["name"] for r in call(people)] == ["Updated"]
        call(people, "PUT", {})
        wait(lambda: call(root)[0]["state"] == "idle")
        assert sync_requests[-1] == "rev2" and call(root)[0]["processed"] == 0
        call(people, "PUT", {})
        wait(lambda: call(root)[0]["state"] == "idle")
        assert sync_requests[-2:] == ["expired", None] and call(people)[0]["id"] == "c"
        # Exhaust the retry budget without sleeping through the backoff. Keep the published copy.
        call(people, "PUT", {})
        with sqlite3.connect(database) as db:
            for attempt, delay in enumerate((2, 4, 8, 16, 32, 64, 120, 120), 1):
                wait(lambda: db.execute("SELECT attempts FROM sourceSync").fetchone() == (attempt,))
                job = call(root)[0]
                assert job["state"] == "syncing" and delay - 2 < job["due"] - time.time() <= delay + 1
                db.execute("UPDATE sourceSync SET due=0")
                db.commit()
        wait(lambda: call(root)[0]["state"] == "failed")
        assert sync_requests.count("ok") == 9 and call(people)[0]["id"] == "c"
        call(other + "/people", "PUT", {})
        wait(lambda: call(other)[0]["state"] == "idle")
        call(people, "DELETE")
        assert not call(root) and call(other)[0]["records"] == 1
        call(f"/admin/metadata-sources/{two}/libraries/{a}", "PUT", {"enabled": False})
        call(other, expect=404)
        call(people, "PUT", {})
        wait(lambda: call(root)[0]["state"] == "idle")
        call(f"/admin/metadata-sources/{one}", "DELETE")
        with sqlite3.connect(database) as db:
            for table in ("sourceSync", "sourceRecords", "sourcePayloads", "sourceHashes"):
                assert not db.execute("SELECT * FROM " + table).fetchall()


def check_metashare(directory, scheduled=False):
    """Exercise the hosted worker, index, observations and journal before and after a restart."""
    media = directory / "media"
    media.mkdir()
    shutil.copy("samples/library/signal-320.mp4", media)
    # This file never appears in the index. Its hash may not reach the share.
    shutil.copy("samples/library/signal-480.webm", media)
    (media / "small.mp4").write_bytes(b"x" * 131071)
    oshash = "e1cd9aff5da0dca5"
    confidence = None
    observations = []
    version = {"id": "exver00001", "hashes": {"oshash": oshash}}
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media))
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    video, person = "exvideo000000001", "experson00000001"
    replaced = None
    import base64
    studio = "exstudio00000001"
    logo = base64.b64decode("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA")
    revisions = {video: 1, person: 1, studio: 1}
    hidden = {}
    proofs = {}
    calls = []
    batches = []
    exports = []

    class Share(Service):
        def do_GET(self):
            assert self.headers["Authorization"] == "Bearer " + keys["one"]
            if self.path == "/api/v1/capabilities":
                return self.reply({"name": "Share", "apiVersion": "1", "authentication": "bearer",
                                   "profiles": ["*"], "capabilities": ["hashLookup", "artwork", "sync", "videoFetch"],
                                   "syncCollections": ["hashIndex"], "hashAlgorithms": ["oshash"]})
            if self.path == "/api/v1/artwork/ExampleStudioLogo00001":
                self.send_response(200)
                self.send_header("Content-Type", "image/webp")
                self.end_headers()
                self.wfile.write(logo)
                return
            if self.path == "/api/contributions/v1/profile/export":
                exports.append(self.path)
                return self.reply({"id": "org.pacanido.standard", "name": "Standard", "definition": {"labels": {
                    "videos.title": "Title", "videos.description": "Description", "videos.recordedOn": "Recorded",
                    "videos.publishedOn": "Published", "videos.sourceUrl": "Source URL", "people.name": "Name",
                    "people.birthDate": "Born", "studios.name": "Studio", "credits.Actor": "Cast", "credits.Director": "Director"
                }}})
            assert self.path == "/api/contributions/v1/capabilities"
            fields = {"video": {"title": "Title", "description": "Description", "recordedOn": "Recorded",
                                "publishedOn": "Published", "sourceUrl": "Source URL"},
                      "person": {"name": "Name", "birthDate": "Born"}, "studio": {"name": "Studio"}}
            types = [{"type": kind, "fields": [{"name": field, "label": label, "kind": "name"}
                                               for field, label in fields.get(kind, {"name": None}).items()]}
                     for kind in ("video", "person", "studio", "genre", "category", "source", "tag")]
            self.reply({"apiVersion": "1", "contractVersion": "1.0.0-draft.4",
                        "recordReadProof": True, "studioLogoArtwork": True,
                        "shareId": "524c867a-265a-48b0-8ff3-0cc8a6943fcb", "memberId": "1ce051a0-b777-4e50-a198-eeb0fcb1e78a",
                        "rights": {"effectivePermissions": ["read", "confirm"], "actions": [
                            {"action": "read_records", "allowed": True}, {"action": "observe_matches", "allowed": True}]},
                        "profile": {"id": "org.pacanido.standard", "standard": True, "revision": None, "exportAvailable": True}, "recordTypes": types})

        def do_POST(self):
            calls.append(self.path)
            assert self.headers["Authorization"] == "Bearer " + keys["one"]
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            if self.path == "/api/v1/sync":
                assert body["collection"] == "hashIndex" and set(body) <= {"collection", "limit", "cursor"}
                items = [{"id": video, "versions": [dict(version, confidence=confidence)]}] if confidence else []
                deleted = [replaced] if replaced and confidence else [video] if not confidence else []
                return self.reply({"mode": "changes" if "cursor" in body else "snapshot", "items": items,
                                   "deleted": deleted if "cursor" in body else [],
                                   "checkpoint": video + "-" + (confidence or "empty")})
            if self.path == "/api/v1/video":
                assert body == {"id": video}
                return self.reply({"schemaVersion": "1", "video": {"id": video, "title": "Harbor"}, "versions": [version]})
            if self.path == "/api/contributions/v1/match-observations":
                assert body == {"items": [{"videoId": video, "versionId": version["id"], "oshash": oshash}]}
                observations.append(body)
                return self.reply({"items": [{"status": "counted"}]})
            assert self.path in ("/api/contributions/v1/records/batch", "/api/contributions/v1/records/changes")
            if self.path.endswith("/batch"):
                batches.append(body["items"])
            results = []
            for item in body["items"]:
                changes = self.path.endswith("/changes")
                key = item["id"] if changes else item
                revision = revisions[key]
                row = dict(id=key, currentId=key, revision=revision, changeToken=str(revision) * 43)
                if changes:
                    assert set(item) == {"id", "revision", "changeToken", "readProof"}
                    assert proofs[(key, item["revision"], item["changeToken"])] == item["readProof"]
                    if key in hidden:
                        results.append(dict(id=key, status=hidden[key]))
                        continue
                    row.update(comparison="snapshot", status="unchanged" if item["changeToken"] == row["changeToken"] else "changed")
                elif key == studio:
                    row.update(status="published", type="studio", document={"name": "Studio", "alternativeNames": ["Sunrise"],
                                                                          "logoImageId": "ExampleStudioLogo00001"})
                elif key == person:
                    row.update(status="published", type="person", document={"name": "Anna" if revision == 1 else "Jane", "alternativeNames": ["A. Star", "Star II"]})
                else:
                    doc = {"title": "Harbor"} if revision == 1 else {"title": "Bay", "alternativeTitles": ["Port", "Port II"], "studioIds": [studio], "credits": [{"personId": person, "role": "Actor"}]}
                    row.update(status="published", type="video", document=doc, versions=[{"id": version["id"], "oshash": oshash, "confidence": confidence}])
                if not changes:
                    assert self.headers["Prefer"] == "include-read-proof"
                    row["readProof"] = proofs[key, revision, row["changeToken"]] = secrets.token_urlsafe(24)
                results.append(row)
            self.reply({"items": results})

    with ThreadingHTTPServer(("127.0.0.1", 0), Share) as service, sqlite3.connect(database) as db:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        endpoint = f"http://127.0.0.1:{service.server_port}/api/"
        try:
            with running(env) as call:
                library = call("/admin/libraries", "POST", {"name": "Share", "folders": [str(media)]})["id"]
                lib = f"/admin/libraries/{library}"
                admin, = db.execute("SELECT id FROM users WHERE admin").fetchone()
                call(lib + "/grants/user/" + admin, "PUT", {"enabled": True})
                media_root = f"/api/media/libraries/{library}"
                wait(lambda: db.execute("SELECT COUNT(*) FROM files").fetchone()[0] == 3)
                db.execute("UPDATE files SET observed=observed-90")
                db.commit()

                def by_title():
                    return {v["title"]: v for v in call(media_root + "/videos")}

                wait(lambda: len(by_title()) == 3)
                initial = by_title()
                assert all(v["generated"] and v["matchConfidence"] is None for v in initial.values()), initial
                # Withdrawal releases the file before the matcher builds a new placeholder.
                # Count, generated flags and the returned ID must come from the same response.
                def restored_placeholder():
                    rows = by_title()
                    if rows.keys() == initial.keys() and all(v["generated"] for v in rows.values()):
                        return rows["signal-320"]["id"]

                target = initial["signal-320"]["id"]
                assert db.execute("SELECT oshash FROM files WHERE rel='small.mp4'").fetchone() == (None,)
                cursor = call(media_root + "/snapshot")["cursor"]
                call(media_root + "/videos/" + target + "/feedback", "PATCH", {"favorite": True, "rating": 4})
                sourceId = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "apiKey": keys["one"], "libraries": []})["id"]
                root = lib + "/metashare"
                assert not call(root)["bound"]
                config = dict(sourceId=sourceId, endpoint=endpoint)
                preview = call(root + "/preview", "POST", config)
                assert preview["review"]["profileSource"] == "download" and len(exports) == 1
                assert not call(root)["bound"] and preview["review"]["matchMode"] == "index"
                config["confirmation"] = preview["confirmation"]
                assert call(root, "PUT", config)["ready"] and len(exports) == 2
                wait(lambda: db.execute("SELECT 1 FROM sourceSync WHERE state='idle' AND intervalMinutes=15").fetchone())
                route = lib + "/references/" + sourceId + "/match-observations"
                assert call(route, "PUT", {"enabled": True, "endpoint": endpoint})["pending"] == 0

                # With --scheduled, leave the 15 minute schedule and both workers untouched.
                def next_sync():
                    due, = db.execute("SELECT due FROM sourceSync WHERE collection='hashIndex' AND state='idle'").fetchone()
                    remaining = due - time.time()
                    assert 0 < remaining <= 900, remaining
                    print(f"Waiting for the automatic sync in {remaining:.1f} seconds.", flush=True)
                    before = calls.count("/api/v1/sync")
                    wait(lambda: calls.count("/api/v1/sync") > before, timeout=remaining + 15, delay=1)
                    assert due - 1 <= time.time() <= due + 15
                    return due

                if scheduled:
                    confidence = "probable"
                    due = next_sync()
                    wait(lambda: db.execute("SELECT 1 FROM shareRecords WHERE state='current'").fetchone(), timeout=20)
                    wait(lambda: observations, timeout=45)
                    assert by_title()["Harbor"]["id"] == target
                    assert by_title()["Harbor"]["matchConfidence"] == "probable"
                    assert "/api/v1/video" not in calls and batches == [[video]], batches
                    print(f"Published metadata adopted and observed {time.time() - due:.1f} seconds after the job was due.", flush=True)
                    confidence = None
                    due = next_sync()
                    returned = wait(restored_placeholder, timeout=20)
                    feedback = call(media_root + "/videos/" + returned + "/feedback")
                    assert feedback["favorite"] and feedback["rating"] == 4, feedback
                    assert len(observations) == 1 and not any("lookup" in path for path in calls), calls
                    print(f"Withdrawal applied {time.time() - due:.1f} seconds after the next job was due.", flush=True)
                    return

                # CI advances the due date so it can also exercise exact confidence and a restart.
                def advance():
                    db.execute("UPDATE sourceSync SET due=0")
                    db.commit()

                confidence = "probable"
                advance()
                wait(lambda: db.execute("SELECT 1 FROM shareRecords WHERE state='current'").fetchone())
                wait(lambda: observations)
                assert len(observations) == 1
                assert by_title()["Harbor"]["id"] == target
                assert by_title()["Harbor"]["matchConfidence"] == "probable"
                assert call(media_root + "/videos/" + target + "/versions")[0]["matchConfidence"] == "probable"
                confidence = "exact"
                advance()
                wait(lambda: by_title()["Harbor"]["matchConfidence"] == "exact")
                changes = call(media_root + "/changes?cursor=" + str(cursor))["items"]
                states = [item["data"]["matchConfidence"] for item in changes if item["kind"] == "videos" and item["id"] == target]
                assert "probable" in states and states[-1] == "exact", states
                assert "/api/v1/video" not in calls
                assert batches == [[video]], batches
                revisions[video] += 1
                # Advance only the test clock for this job. No manual sync endpoint.
                db.execute("UPDATE metashare SET due=0")
                db.commit()
                media_root = f"/api/media/libraries/{library}"
                def playback():
                    return call(media_root + "/videos/" + target)
                wait(lambda: playback()["title"] == "Bay")
                who = next(a["recordId"] for a in playback()["associations"] if a["role"] == "Actor")
                assert len(call(media_root + "/videos?search=port")) == 1
                entry, = call(media_root + "/records/studios?search=sun")
                asset = entry["logoId"]
                assert call(media_root + "/videos?search=port")[0]["studios"][0]["logoId"] == asset
                assert call(media_root + "/previews/" + asset) == logo
                status = json.dumps(call(root))
                assert not any(proof in status for proof in proofs.values())
            hidden[studio] = "archived"
            hidden[video] = "missing"
            revisions[person] += 1
            db.execute("UPDATE metashare SET due=0")
            db.commit()
            with running(env) as call:
                wait(lambda: call(media_root + "/records/people/" + who)["name"] == "Jane")
                wait(lambda: db.execute("SELECT COUNT(*) FROM shareRecords WHERE state IN ('missing','archived')").fetchone()[0] == 2)
                assert playback()["title"] == "Bay"
                assert len(call(media_root + "/records/people?search=star")) == 1
                assert call(media_root + "/previews/" + asset) == logo
                assert {r["state"]: r["count"] for r in call(root)["states"]} == {"current": 1, "archived": 1, "missing": 1}
                assert "readProof" not in json.dumps(call(root))
                hidden.clear()
                db.execute("UPDATE metashare SET due=0")
                db.commit()
                wait(lambda: db.execute("SELECT COUNT(*) FROM shareRecords WHERE state='current'").fetchone()[0] == 3)
                assert call(media_root + "/previews/" + asset) == logo
                assert len(exports) == 2

                # Move a known hash in one complete publication. It must arrive on the new
                # video, and only the new video/version tuple is another observation.
                replaced, video = video, "exvideo000000002"
                hidden[replaced] = "archived"
                revisions[video] = 1
                version = dict(version, id="exver00002")
                advance()
                wait(lambda: "Harbor" in by_title() and len(observations) == 2)
                after_move = by_title()
                moved = after_move["Harbor"]
                assert moved["id"] != target and moved["matchConfidence"] == "exact", moved
                assert len(after_move) == 3 and "Bay" not in after_move
                assert "/api/v1/video" not in calls
                assert [batch for batch in batches if video in batch] == [[video]], batches
                assert [entry["items"][0]["videoId"] for entry in observations] == [replaced, video]
                feedback = call(media_root + "/videos/" + moved["id"] + "/feedback")
                assert feedback["favorite"] and feedback["rating"] == 4, feedback
                assert not call(media_root + "/videos/" + target + "/feedback")["favorite"]
                confidence = None
                advance()
                returned = wait(restored_placeholder)
                assert returned not in (target, moved["id"]) and playback()["title"] == "Bay"
                feedback = call(media_root + "/videos/" + returned + "/feedback")
                assert feedback["favorite"] and feedback["rating"] == 4, feedback
                assert len(observations) == 2 and not any("lookup" in path for path in calls), calls
        finally:
            service.shutdown()


if __name__ == "__main__" and sys.argv[1:] == ["--scheduled"]:
    with tempfile.TemporaryDirectory() as share_dir:
        check_metashare(Path(share_dir).resolve(), scheduled=True)
    print("Unattended match and withdrawal with the scheduled test source passed.")
elif __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temp, ThreadingHTTPServer(("127.0.0.1", 0), Service) as service:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        try:
            base_url = f"http://127.0.0.1:{service.server_port}"
            with tempfile.TemporaryDirectory() as share_dir:
                check_metashare(Path(share_dir).resolve())
            with tempfile.TemporaryDirectory() as gallery_dir:
                check_artwork(Path(gallery_dir).resolve())
            with tempfile.TemporaryDirectory() as unversioned_dir:
                check_unversioned(Path(unversioned_dir).resolve())
            with tempfile.TemporaryDirectory() as versions_dir:
                check_versions(Path(versions_dir).resolve())
            with tempfile.TemporaryDirectory() as matching_dir:
                check_matching(Path(matching_dir).resolve())
            with tempfile.TemporaryDirectory() as revisions_dir:
                check_profile_revisions(Path(revisions_dir).resolve())
            with tempfile.TemporaryDirectory() as sync_dir:
                check_sync(Path(sync_dir).resolve(), base_url + "/sync")
            check(Path(temp).resolve(), base_url + "/test")
            with tempfile.TemporaryDirectory() as modules:
                check_modules(Path(modules).resolve(), base_url)
        finally:
            service.shutdown()
    print("Metadata source integration passed.")
