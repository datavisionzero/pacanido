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
        if self.path.startswith("/test/lookup/"):
            return self.reply({"confidence": "exact", "document": {"schemaVersion": "1",
                              "video": {"id": "v", "title": "Original"},
                              "people": [{"id": "old", "name": "Alex"}],
                              "credits": [{"videoId": "v", "personId": "old", "role": "Actor"}],
                              "versions": [{"hashes": {"oshash": self.path.split("/")[-1]}}]}})
        if self.path == "/names/v1/capabilities":
            return self.reply({"name": "Names", "apiVersion": "1", "authentication": "none",
                               "profiles": ["org.pacanido.standard"], "capabilities": ["hashLookup"], "hashAlgorithms": ["oshash"]})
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
        if self.path == "/names/v1/lookup":
            return self.reply({"confidence": "exact", "document": {"schemaVersion": "1", "profileId": "org.pacanido.standard",
                               "video": {"id": "v", "title": "New credits"}, "versions": [{"hashes": body["hashes"]}],
                               "people": [{"id": p, "name": "Alex", "externalId1": p} for p in ("alice", "alex")],
                               "credits": [{"videoId": "v", "personId": p, "role": "Actor"} for p in ("alice", "alex")]}})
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


def wait(check):
    end = time.monotonic() + 135
    while time.monotonic() < end:
        if result := check():
            return result
        time.sleep(0.25)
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
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    with running(env) as call:
        library = call("/admin/libraries", "POST", {"name": "Test", "folders": [str(media)], "sha256": True})["id"]
        call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "apiKey": "wrong"}, 400)
        call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "apiKey": keys["one"], "libraries": [library, "missing"]}, 404)
        assert len(call("/admin/plugins")["plugins"]) == 1
        ids = [call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "name": name, "apiKey": key,
               "libraries": [library], "autoApply": name == "two"})["id"] for name, key in keys.items()]
        assert ids[0] != ids[1]
        refresh = f"/admin/metadata-sources/{ids[0]}/refresh"
        call(refresh, "POST", {"apiKey": "bad-key"}, 400)
        assert call(refresh, "POST", {})["verifiedAt"]
        call(f"/admin/plugins/{ids[0]}", "PATCH", {"settings": {"apiKey": "bad-key"}}, 400)
        call(f"/admin/plugins/org.pacanido.filenames/libraries/{library}", "PUT", {"enabled": True})
        # Skip the scanner's one-minute settling interval for the already copied fixture.
        with sqlite3.connect(directory / "data" / "pacanido.sqlite") as db:
            wait(lambda: db.execute("SELECT id FROM files").fetchone())
            db.execute("UPDATE files SET observed=observed-60")
        wait(lambda: any(p["id"] == ids[1] and p["ownedVideos"] == 1 for p in call("/admin/plugins")["plugins"]))
        assert not call("/admin/plugins")["restartRequired"]
        assert sorted(lookups) == [(name, "/test/v1/lookup", {"hashes": {"oshash": "e1cd9aff5da0dca5"}}) for name in keys]

    with running(env) as call:
        library_path = f"/admin/libraries/{library}/plugins"
        assert [p["id"] for p in call(library_path)["plugins"]] == ids + ["org.pacanido.filenames"]
        suggestion, = call("/admin/plugins/suggestions")
        assert suggestion["plugin"] == ids[0] and suggestion["title"] == "one"
        call(f"/admin/plugins/suggestions/{ids[0]}/{suggestion['file']}", "POST", {"accept": True})
        assert call(library_path)["plugins"][0]["ownedVideos"] == 1
        call("/admin/metadata-sources/" + ids[0], "DELETE")
        state = call(library_path)
        assert state["unowned"] == 1 and [p["id"] for p in state["plugins"]] == ids[1:] + ["org.pacanido.filenames"]
        assert call("/admin/status")["libraries"][0]["videoCount"] == 1
        assert not call("/admin/plugins/suggestions")


def check_modules(directory, endpoint):
    media = directory / "media"
    media.mkdir()
    for i in range(55):
        (media / f"private-{i:02}.mp4").touch()
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    with running(env) as call:
        library = call("/admin/libraries", "POST", {"name": "Test", "folders": [str(media)]})["id"]

        def add(url, **options):
            return call("/admin/metadata-sources", "POST", {"endpoint": url, "libraries": [library], **options})["id"]

        def status(connection):
            return next(p for p in call("/admin/plugins")["plugins"] if p["id"] == connection)

        people = add(endpoint + "/catalog")
        assert status(people)["capabilities"]["matchers"] == 0
        call(f"/admin/libraries/{library}/handover", "POST", {"plugin": people, "unowned": True}, 400)
        preview = f"/admin/metadata-sources/{people}/preview"
        call(preview, "POST", {"collection": "people"}, 400)
        assert call(preview, "POST", {"collection": "people", "query": "Demo"})["items"][0]["id"] == "test"
        # Seed the scanner's completed state to exercise deterministic multi-request batches.
        database = directory / "data" / "pacanido.sqlite"
        with sqlite3.connect(database) as db:
            assert db.execute("SELECT writable FROM providerAccess a JOIN plugins p ON a.provider=p.provider WHERE p.id=?", (people,)).fetchone() == (0,)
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
            example = add(process.stdout.readline().strip(), apiKey=keys["one"], autoApply=True)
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
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    with ThreadingHTTPServer(("127.0.0.1", 0), Gallery) as service, running(env) as call:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        try:
            library = call("/admin/libraries", "POST", {"name": "Gallery", "folders": [str(media)]})["id"]
            source = call("/admin/metadata-sources", "POST", {"endpoint": f"http://127.0.0.1:{service.server_port}",
                          "libraries": [library], "autoApply": True})["id"]
            with sqlite3.connect(directory / "data" / "pacanido.sqlite") as db:
                wait(lambda: db.execute("SELECT id FROM files").fetchone())
                db.execute("UPDATE files SET observed=observed-60")
                db.commit()
                wait(lambda: db.execute("SELECT state FROM pluginMatches WHERE plugin=?", (source,)).fetchone())
                assert db.execute("SELECT state,error FROM pluginMatches WHERE plugin=?", (source,)).fetchone() == ("applied", None)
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
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    with ThreadingHTTPServer(("127.0.0.1", 0), Catalog) as service, running(env) as call:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        try:
            library = call("/admin/libraries", "POST", {"name": "Announced", "folders": [str(media)]})["id"]
            source = call("/admin/metadata-sources", "POST", {"endpoint": f"http://127.0.0.1:{service.server_port}",
                          "libraries": [library], "matchMode": "offline", "autoApply": True})["id"]
            lib = f"/admin/libraries/{library}"
            cache = lib + "/metadata-sources/" + source + "/cache"
            refs = lib + "/references"

            def sync():
                call(cache + "/videos", "PUT", {})
                wait(lambda: call(cache)[0]["state"] != "syncing")
                assert call(cache)[0]["state"] == "idle", call(cache)

            def match():
                with sqlite3.connect(database) as db:
                    return db.execute("SELECT state,video FROM pluginMatches WHERE plugin=?", (source,)).fetchone()

            with sqlite3.connect(database) as db:
                file, = wait(lambda: db.execute("SELECT id FROM files").fetchone())
                db.execute("UPDATE files SET observed=observed-60")
            sync()
            # Both videos are cached and found by title. Neither has a hash, so the file matches nothing.
            assert wait(match) == ("none", None)
            assert call(cache)[0]["records"] == 2
            assert [(v["id"], v["versions"]) for v in call(cache + "/videos")] == [("relay", 0), ("signal", 0)]
            assert not call(cache + "/videos?field=hash&query=e1cd9aff5da0dca5")
            entry, = call(refs + "/" + source, "POST", {"collection": "videos", "query": "signal"})["items"]
            assert entry["versions"] == [] and not entry["linked"] and len(entry["parts"]) == 2
            with sqlite3.connect(database) as db:
                assert not db.execute("SELECT 1 FROM sourceHashes").fetchall() and not db.execute("SELECT 1 FROM videos").fetchall()

            # The administrator uses the metadata for a library video, here before any file belongs to it.
            links = [{"kind": p["entry"]["kind"], "role": p.get("role"), "reference": {"token": p["entry"]["token"], "create": True}}
                     for p in entry["parts"]]
            video = call(lib + "/videos", "POST", {"fields": entry["fields"], "locked": True, "associations": links,
                                                   "videoReference": entry["token"]})["id"]
            assert call(refs + "/links/videos/" + video)[0]["remoteId"] == "signal"

            # The source adds the first version under the same ID. The link stays and the file now matches by hash.
            state["released"] = True
            sync()
            assert [(v["id"], v["versions"]) for v in call(cache + "/videos")] == [("relay", 0), ("signal", 1)]
            found, = call(cache + "/videos?field=hash&query=e1cd9aff5da0dca5")
            assert found["id"] == "signal"
            entry, = call(refs + "/" + source, "POST", {"collection": "videos", "query": "signal"})["items"]
            assert entry["linked"] == video and entry["versions"][0]["hashes"]["oshash"] == "e1cd9aff5da0dca5"
            # The linked video is locked, so the match waits for the administrator instead of creating a duplicate.
            suggestion, = wait(lambda: call("/admin/plugins/suggestions"))
            assert suggestion["file"] == file and "linked to" in suggestion["error"] and "locked" in suggestion["error"], suggestion
            with sqlite3.connect(database) as db:
                assert db.execute("SELECT id FROM videos").fetchall() == [(video,)]
                assert db.execute("SELECT video FROM files").fetchone() == (None,)
            call(f"/admin/plugins/suggestions/{source}/{file}", "POST", {"accept": True})
            assert match() == ("applied", video)
            with sqlite3.connect(database) as db:
                assert db.execute("SELECT id,title,locked FROM videos").fetchall() == [(video, "Signal study", 1)]
                assert db.execute("SELECT video FROM files").fetchone() == (video,)
                assert db.execute("SELECT count(*) FROM records").fetchone() == (2,)
            assert call(refs + "/links/videos/" + video)[0]["remoteId"] == "signal"
            assert set(requests) == {"/v1/sync"}, requests
        finally:
            service.shutdown()


def check_published_links(directory):
    """Bind a published group without importing, then match another version using the same identities."""
    media = directory / "media"
    for folder in ("one", "two"):
        (media / folder).mkdir(parents=True)
    for name in ("signal-320.mp4", "signal-480.webm"):
        shutil.copy("samples/library/" + name, media / "one")
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    requests = []
    state = {"status": 200}
    document = {"schemaVersion": "1", "video": {"id": "v", "title": "Published"}, "versions": [],
                "studios": [{"id": "s", "name": "Remote studio"}], "associatedIds": ["s"],
                "people": [{"id": "p", "name": "Remote person"}],
                "credits": [{"videoId": "v", "personId": "p", "role": "Actor"}]}

    class Published(Service):
        def do_GET(self):
            if self.path == "/catalog/v1/capabilities":
                return self.reply({"name": "Published", "apiVersion": "1", "authentication": "none", "profiles": ["*"],
                                   "capabilities": ["search"], "collections": ["videos"]})
            assert self.path == "/share/v1/capabilities" and self.headers["Authorization"] == "Bearer " + keys["one"]
            self.reply({"name": "Published", "apiVersion": "1", "authentication": "bearer", "profiles": ["*"],
                        "capabilities": ["sync", "videoFetch", "hashLookup", "search"], "syncCollections": ["hashIndex"],
                        "collections": ["people", "tags", "genres", "categories", "sources"], "hashAlgorithms": ["oshash"]})

        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            requests.append((self.path, body))
            if self.path == "/catalog/v1/search":
                assert "Authorization" not in self.headers
                return self.reply({"items": [document] if body["query"] == "Published" else []})
            assert self.headers["Authorization"] == "Bearer " + keys["one"]
            if self.path == "/share/v1/video":
                if action := state.pop("during", None):
                    action()
                return self.reply(document, state["status"])
            if self.path == "/share/v1/search":
                kind = body["collection"]
                return self.reply({"items": [{"id": kind + "-1", "name": "Remote"}]})
            assert self.path == "/share/v1/lookup"
            if body["hashes"]["oshash"] != "875f31b11a0ff60a":
                return self.reply({}, 404)
            self.reply({"confidence": "exact", "document": dict(document, versions=[{"hashes": body["hashes"]}])})

    with ThreadingHTTPServer(("127.0.0.1", 0), Published) as service, running(env) as call, sqlite3.connect(database) as db:
        threading.Thread(target=service.serve_forever, daemon=True).start()
        try:
            a, b = [call("/admin/libraries", "POST", {"name": n, "folders": [str(media / n)]})["id"] for n in ("one", "two")]
            lib = f"/admin/libraries/{a}"
            other = f"/admin/libraries/{b}"
            refs = lib + "/references"
            endpoint = f"http://127.0.0.1:{service.server_port}/share"
            plugin = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "apiKey": keys["one"],
                          "libraries": [a], "matchMode": "off", "autoApply": True})["id"]
            cap = call("/admin/editor/libraries")
            assert "sourceLinks" in cap["features"] and cap["limits"]["sourceLinks"] == 50 and cap["limits"]["sourceLinkPage"] == 500
            connection, = call(refs)
            assert connection["endpoint"] == endpoint + "/" and connection["id"] == plugin and connection["videoFetch"]
            assert call(other + "/references") == []
            path = refs + "/" + plugin + "/links"
            page = refs + "/links?plugin=" + plugin + "&kind=people&limit="
            assert call(page + "501", expect=400)["code"] == "invalid_field"
            wait(lambda: db.execute("SELECT count(*) FROM files").fetchone()[0] == 2)
            file, revision = db.execute("SELECT id,revision FROM files WHERE rel LIKE '%mp4'").fetchone()
            video = call(lib + "/videos", "POST", {"fields": {"title": "Local", "description": "Keep me"}, "locked": False,
                         "checked": True, "files": [{"id": file, "fileRevision": revision, "versionLabel": "Original"}],
                         "associations": [{"kind": "studios", "name": "Edited studio"},
                                          {"kind": "people", "name": "Edited person", "role": "Director"}]})["id"]
            current = call(lib + "/videos/" + video)
            local = {link["kind"]: link["recordId"] for link in current["associations"]}
            v = dict(kind="videos", remoteId="v", target=video, revision=current["revision"])
            p = dict(kind="people", remoteId="p", target=local["people"], revision=1)
            s = dict(kind="studios", remoteId="s", target=local["studios"], revision=1)
            group = [p, v, s]

            def bind(links, status=200, key="published", route=path):
                return call(route, "POST", {"links": links}, status, key)

            foreign = call(other + "/records/people", "POST", {"name": "Foreign"})["id"]
            assert bind([dict(p, target=foreign)], 409, route=other + "/references/" + plugin + "/links")["code"] == "reference_changed"
            for bad in (dict(p, target=foreign), dict(p, target=local["studios"]), dict(p, revision=2)):
                assert bind([v, bad], 412)["code"] == "stale_revision"
            for bad in ([], [v, v], [dict(v, apiKey="secret")], [dict(v, endpoint=endpoint)], [dict(v, kind="files")], [v] * 51):
                assert bind(bad, 400)["code"] == "invalid_selection"
            assert bind(group, 400, None)["code"] == "invalid_key"
            locked = call(lib + "/videos", "POST", {"fields": {"title": "Locked"}, "locked": True})["id"]
            assert bind([dict(v, target=locked)], 409)["code"] == "video_locked"
            call("/admin/providers", "POST", {"name": "Other owner", "libraries": [{"id": a, "writable": True}]})
            with db:
                db.execute("UPDATE videos SET owner=(SELECT id FROM providers WHERE name='Other owner') WHERE id=?", (video,))
            assert bind(group, 403)["code"] == "not_owner"
            with db:
                db.execute("UPDATE videos SET owner=NULL WHERE id=?", (video,))
            assert not requests
            state["status"] = 503
            assert bind(group, 503)["code"] == "source_unavailable"
            state["status"] = 404
            assert bind(group, 409)["code"] == "remote_unverified"
            state["status"] = 200
            assert bind([dict(v, remoteId="alias")], 409)["code"] == "remote_unverified"
            assert bind([v, s, dict(p, remoteId="s")], 409)["code"] == "remote_unverified"
            # Revoking and restoring a grant during verification invalidates the old selection.
            grant = f"/admin/plugins/{plugin}/libraries/{a}"

            def replace_grant():
                call(grant, "PUT", {"enabled": False})
                call(grant, "PUT", {"enabled": True, "matchMode": "off"})

            state["during"] = replace_grant
            assert bind(group, 409)["code"] == "reference_changed"
            # The source responds only after a concurrent editor has committed a change.
            state["during"] = lambda: call(lib + "/videos/" + video + "/lock", "PUT", {"locked": True})
            assert bind(group, 412)["code"] == "stale_revision"
            assert not db.execute("SELECT * FROM sourceLinks").fetchall()
            call(lib + "/videos/" + video + "/lock", "PUT", {"locked": False})
            current = call(lib + "/videos/" + video)
            v["revision"] = current["revision"]
            records = db.execute("SELECT id,kind,data FROM records ORDER BY id").fetchall()
            cursor = call(lib + "/snapshot")["cursor"]
            requests.clear()
            result = bind(group)
            assert requests == [("/share/v1/video", {"id": "v"})]
            assert result == {"plugin": plugin, "links": [dict(l, created=True, revision=l["revision"] + 1) for l in group]}
            assert call(lib + "/videos/" + video) == dict(current, revision=v["revision"] + 1)
            assert records == db.execute("SELECT id,kind,data FROM records ORDER BY id").fetchall()
            assert (media / "one/signal-320.mp4").read_bytes() == Path("samples/library/signal-320.mp4").read_bytes()
            for l in group:
                assert call(refs + "/links/" + l["kind"] + "/" + l["target"]) == [
                    dict(plugin=plugin, remoteId=l["remoteId"], sourceName="Published", connected=1)]
            state["status"] = 503
            assert bind(group) == result and len(requests) == 1
            assert bind([p], 409)["code"] == "idempotency_conflict"
            same = bind([dict(l, revision=l["revision"] + 1) for l in group], key="same")
            assert not any(l["created"] for l in same["links"]) and len(requests) == 1
            assert sorted(i["id"] for i in call(lib + "/changes?cursor=" + str(cursor))["items"]) == sorted(l["target"] for l in group)
            assert bind([dict(v, revision=v["revision"] + 1, remoteId="other")], 409, "other")["code"] == "link_conflict"
            extra = []
            for kind in ("people", "tags", "genres", "categories", "sources"):
                record = call(lib + "/records/" + kind, "POST", {"name": "More " + kind})
                extra.append(dict(kind=kind, remoteId=kind + "-1", target=record["id"], revision=1, query="Remote"))
            assert bind(extra + [dict(p, target=extra[0]["target"], remoteId="p2")], 400, "duplicate")["code"] == "invalid_selection"
            assert bind(extra[1:] + [dict(p, target=extra[0]["target"])], 409, "conflict")["code"] == "link_conflict"
            assert db.execute("SELECT count(*) FROM sourceLinks").fetchone() == (3,)
            state["status"] = 200
            bind(extra, key="more")
            first = call(page + "1")
            assert first["nextAfter"] == "p" and first["items"][0]["target"] == local["people"]
            last = call(page + "1&after=p")
            assert last["nextAfter"] is None and last["items"][0]["remoteId"] == "people-1"
            assert not call(page.replace(lib, other) + "5")["items"]
            # The later import uses the bound local IDs despite names and credits differing.
            call(grant, "PUT", {"enabled": True, "matchMode": "remote"})
            with db:
                db.execute("UPDATE files SET observed=observed-60")
            wait(lambda: db.execute("SELECT count(*) FROM files WHERE video=?", (video,)).fetchone()[0] == 2)
            assert {r["recordId"] for r in call(lib + "/videos/" + video)["associations"]} == set(local.values())
            after = db.execute("SELECT id,kind,data FROM records").fetchall()
            assert len(after) == len(records) + len(extra) and set(records) <= set(after)
            # Same display name and host, different base path and authentication. This service searches titles only.
            catalog = call("/admin/metadata-sources", "POST", {"endpoint": endpoint.removesuffix("/share") + "/catalog",
                           "libraries": [a]})["id"]
            connections = {c["id"]: c for c in call(refs)}
            assert connections[plugin]["name"] == connections[catalog]["name"]
            assert connections[plugin]["endpoint"] != connections[catalog]["endpoint"]
            assert not connections[catalog]["videoFetch"]
            alternate = refs + "/" + catalog + "/links"
            selection = dict(v, target=call(lib + "/videos", "POST", {"fields": {"title": "Another"}, "locked": False})["id"], revision=1)
            assert bind([selection], 409, "title", alternate)["code"] == "remote_unverified"
            assert bind([dict(selection, query="Published")], key="title", route=alternate)["plugin"] == catalog
            assert ("/catalog/v1/search", {"collection": "videos", "query": "Published", "limit": 20}) in requests
            retained = extra[0]["target"]
            call(lib + "/records/people/bulk", "POST", {"action": "merge", "ids": [p["target"], retained], "targetId": retained})
            assert {row["target"] for row in call(page + "5")["items"]} == {retained}
            assert bind([dict(p, revision=2)], 412, "merged")["code"] == "stale_revision"
            call("/admin/metadata-sources/" + plugin, "DELETE")
            assert not call(page + "5")["items"][0]["connected"]
            assert not call(refs + "/links/videos/" + video)[0]["connected"]
            assert bind(group, 409, "removed")["code"] == "reference_changed"
        finally:
            service.shutdown()
    # A replay returns the original receipt without restoring the old links or contacting the service.
    with running(env) as call:
        assert call(path, "POST", {"links": group}, retry="published") == result
        assert {row["target"] for row in call(page + "5")["items"]} == {retained}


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
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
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
                          "libraries": [library], "matchMode": "remote", "autoApply": True})["id"]
            names = "org.pacanido.filenames"
            call(f"/admin/plugins/{names}/libraries/{library}", "PUT", {"enabled": True})
            wait(lambda: rows("SELECT count(*) FROM files")[0][0] == 2)
            rows("UPDATE files SET observed=observed-60")

            def answers():
                return dict(rows("SELECT f.oshash,m.state FROM pluginMatches m JOIN files f ON f.id=m.file WHERE m.plugin=?", source))

            # The source knows the first file. The other one gets its video from the file name plugin.
            wait(lambda: rows("SELECT count(*) FROM videos")[0][0] == 2)
            assert answers() == {first: "applied", second: "none"}, answers()
            (video,), = rows("SELECT video FROM files WHERE oshash=?", first)
            (placeholder,), = rows("SELECT video FROM files WHERE oshash=?", second)
            assert placeholder and placeholder != video
            # An applied match remembers its source video without the administrator's help.
            assert rows("SELECT remoteId,video,sourceName FROM sourceLinks WHERE kind='videos'") == [("signal", video, "Signal archive")]
            embedded = rows("SELECT kind,remoteId,record FROM sourceLinks WHERE kind<>'videos' ORDER BY kind")
            assert [(kind, key) for kind, key, _ in embedded] == [("people", "p1"), ("studios", "s1")]
            assert call(f"/admin/libraries/{library}/references/links/videos/{video}")[0]["remoteId"] == "signal"
            rows("INSERT INTO feedback(user,subject,favorite,favoriteAt) SELECT id,?,1,1 FROM users", placeholder)

            # Remote lookup asks once. A source can have files without a match asked again after a week or a month.
            settings = "/admin/plugins/" + source
            state = lambda: next(p for p in call("/admin/plugins")["plugins"] if p["id"] == source)
            assert state()["recheckDays"] == 0
            call(settings, "PATCH", {"recheckDays": 5}, 400)
            call("/admin/plugins/" + names, "PATCH", {"recheckDays": 7}, 400)
            call(settings, "PATCH", {"recheckDays": 7})
            assert state()["recheckDays"] == 7
            known.add(second)
            time.sleep(3)
            assert asked.count(second) == 1 and answers()[second] == "none"

            # After a week the source is asked again. It now knows the file as a version of the same video.
            rows("UPDATE pluginMatches SET at=at-8*86400 WHERE state='none'")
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
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    with ThreadingHTTPServer(("127.0.0.1", 0), Local) as source, running(env) as call:
        threading.Thread(target=source.serve_forever, daemon=True).start()
        endpoint = f"http://127.0.0.1:{source.server_port}"
        a, b = [call("/admin/libraries", "POST", {"name": name, "folders": [str(media / name)], "sha256": True})["id"]
                for name in ("a", "b")]
        plugin = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "libraries": [a, b], "matchMode": "index"})["id"]
        grant = f"/admin/plugins/{plugin}/libraries/"
        cache = lambda lib: f"/admin/libraries/{lib}/metadata-sources/{plugin}/cache"
        call(grant + a, "PUT", {"enabled": True, "matchMode": "bad"}, 400)
        with sqlite3.connect(database) as db:
            wait(lambda: db.execute("SELECT count(*) FROM files").fetchone()[0] == 2)
            db.execute("UPDATE files SET observed=observed-60")

        def state(lib):
            with sqlite3.connect(database) as db:
                return db.execute("""SELECT m.state,m.error FROM pluginMatches m JOIN files f ON f.id=m.file
                                   JOIN folders d ON d.id=f.folder WHERE d.library=? AND m.plugin=?""", (lib, plugin)).fetchone()

        def sync(lib, kind, **settings):
            call(cache(lib) + "/" + kind, "PUT", settings)
            wait(lambda: all(j["state"] != "syncing" for j in call(cache(lib))))
            assert all(j["state"] == "idle" for j in call(cache(lib))), call(cache(lib))

        wait(lambda: state(a) and state(b))
        assert state(a) == state(b) == ("none", None)
        assert requests == ["/v1/capabilities"]
        requests.clear()
        for scenario, reason in [("ambiguous", "multiple"), ("conflict", "conflicting"), ("missing", None),
                                 ("stale", "Refresh"), ("normal", "suggested")]:
            sync(a, "hashIndex", intervalHours=24)
            status, error = wait(lambda: state(a))
            assert status == ("suggested" if reason == "suggested" else "failed" if reason else "none"), (status, error)
            if status == "failed":
                assert reason in error
            assert requests[0][0] == "/v1/sync" and set(requests[0][1]) <= {"collection", "limit", "cursor"}
            assert requests[1:] == ([("/v1/video", {"id": "signal"})] if scenario in ("stale", "normal") else []), requests
            requests.clear()
            assert state(b) == ("none", None)
        previous, = call("/admin/plugins/suggestions")
        call(grant + a, "PUT", {"enabled": True, "matchMode": "offline"})
        assert not call("/admin/plugins/suggestions")
        assert call(cache(a))[0]["intervalHours"] == 0
        call(cache(a) + "/videos", "PUT", {"intervalHours": 1}, 400)
        sync(a, "people", images=True)
        requests.clear()
        sync(a, "videos", images=True)
        suggestion, = wait(lambda: call("/admin/plugins/suggestions"))
        assert suggestion["matchGeneration"] != previous["matchGeneration"]
        for accept in (True, False):
            call(f"/admin/plugins/suggestions/{plugin}/{suggestion['file']}", "POST",
                 {"accept": accept, "matchGeneration": previous["matchGeneration"]}, 409)
        assert requests == [("/v1/sync", {"collection": "videos", "limit": 8}), "/v1/artwork/signal"], requests
        requests.clear()
        call(cache(a) + "/videos", "DELETE")
        assert not call("/admin/plugins/suggestions")
        call(grant + a, "PUT", {"enabled": True, "matchMode": "off"})
        sync(a, "videos", images=True)
        assert not state(a)
        call(grant + b, "PUT", {"enabled": True, "matchMode": "offline"})
        sync(b, "videos", images=True)
        suggestion, = wait(lambda: call("/admin/plugins/suggestions"))
        requests.clear()
        call(f"/admin/plugins/suggestions/{plugin}/{suggestion['file']}", "POST", {"accept": True})
        assert state(b)[0] == "applied" and not requests

        # A lower-priority source may not take over b. The file-name fallback still runs in a.
        lower = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "libraries": [b],
                     "matchMode": "offline", "autoApply": True})["id"]
        lower_cache = f"/admin/libraries/{b}/metadata-sources/{lower}/cache"
        call(lower_cache + "/videos", "PUT", {})
        wait(lambda: call(lower_cache)[0]["state"] == "idle")
        call(f"/admin/plugins/org.pacanido.filenames/libraries/{a}", "PUT", {"enabled": True})
        with sqlite3.connect(database) as db:
            wait(lambda: db.execute("SELECT id FROM videos WHERE library=?", (a,)).fetchone())
            db.execute("UPDATE videos SET locked=1 WHERE library=?", (a,))
        call(grant + a, "PUT", {"enabled": True, "matchMode": "offline"})
        sync(a, "videos", images=True)
        source.shutdown()

    # Start with the socket closed. Matching, automatic import and both images must work.
    with running(env) as call:
        call(f"/admin/plugins/{plugin}", "PATCH", {"autoApply": True})
        with sqlite3.connect(database) as db:
            assert not state(a)
            assert not db.execute("SELECT 1 FROM pluginMatches WHERE plugin=?", (lower,)).fetchone()
            assert db.execute("SELECT locked FROM videos WHERE library=?", (a,)).fetchone() == (1,)
            db.execute("UPDATE videos SET locked=0 WHERE library=?", (a,))
        assert wait(lambda: state(a))[0] == "applied", state(a)
        with sqlite3.connect(database) as db:
            assert not db.execute("SELECT 1 FROM pluginMatches WHERE plugin=?", (lower,)).fetchone()
            assert db.execute("SELECT count(*) FROM videos WHERE title='Signal study'").fetchone()[0] == 2
            assert db.execute("SELECT count(*) FROM portraits").fetchone()[0] == 1
            assert db.execute("SELECT count(*) FROM previews WHERE origin='uploaded'").fetchone()[0] == 2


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
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    profile = {"id": "org.example.archive", "name": "Archive", "publisherRevision": 3,
               "definition": {"labels": {"videos.title": "Title"}, "externalIds": {"people.externalId1": "Archive ID"}}}

    def settle(count):
        with sqlite3.connect(database) as db:
            wait(lambda: db.execute("SELECT count(*) FROM files WHERE oshash IS NOT NULL").fetchone()[0] >= count)
            db.execute("UPDATE files SET observed=observed-60")

    def archived(library):
        with sqlite3.connect(database) as db:
            return db.execute("SELECT count(*) FROM videos WHERE library=? AND title='Archived'", (library,)).fetchone()[0]

    with ThreadingHTTPServer(("127.0.0.1", 0), Archive) as source:
        threading.Thread(target=source.serve_forever, daemon=True).start()
        endpoint = f"http://127.0.0.1:{source.server_port}"
        with running(env) as call:
            def suggestion(library):
                return wait(lambda: next((s for s in call("/admin/plugins/suggestions") if s["library"] == library), None))

            added = call("/admin/profiles", "POST", profile)
            assert (added["revision"], added["publisherRevision"], added["revised"]) == (1, 3, False), added
            again = call("/admin/profiles", "POST", profile)
            assert (again["revision"], again["publisherRevision"], again["revised"], again["changed"]) == (1, 3, True, False), again
            first = call("/admin/libraries", "POST", {"name": "a", "folders": [str(media / "a")], "profileId": "org.example.archive"})["id"]
            error = call("/admin/metadata-sources", "POST", {"endpoint": endpoint + "/strict", "libraries": [first]}, 409)
            assert "revision 8" in error["message"] and "revision 3 is installed" in error["message"], error
            plugin = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "libraries": [first]})["id"]
            settle(1)
            # Discovery and the document both require publisher revision 3; the local revision is 1.
            offer = suggestion(first)
            call(f"/admin/plugins/suggestions/{plugin}/{offer['file']}", "POST", {"accept": True})
            assert archived(first) == 1

            # The document now requires 4 while discovery still requires 3: the connection works, the import does not.
            document_revision = 4
            second = call("/admin/libraries", "POST", {"name": "b", "folders": [str(media / "b")], "profileId": "org.example.archive"})["id"]
            call(f"/admin/plugins/{plugin}/libraries/{second}", "PUT", {"enabled": True})
            settle(2)
            offer = suggestion(second)
            error = call(f"/admin/plugins/suggestions/{plugin}/{offer['file']}", "POST", {"accept": True}, 409)
            assert error["code"] == "match_failed" and "revision 4" in error["message"] and "revision 3 is installed" in error["message"], error
            assert archived(second) == 0
            # A direct update from 3 to 7 with the same definition is still a new local revision.
            updated = call("/admin/profiles", "POST", dict(profile, publisherRevision=7))
            assert (updated["revision"], updated["publisherRevision"], updated["changed"]) == (2, 7, True), updated
            call("/admin/profiles", "POST", dict(profile, publisherRevision=5), 409)

        with running(env) as call:
            listed = next(p for p in call("/admin/profiles") if p["id"] == "org.example.archive")
            assert (listed["revision"], listed["publisherRevision"]) == (2, 7), listed
            call(f"/admin/plugins/suggestions/{plugin}/{offer['file']}", "POST", {"accept": True})
            assert archived(second) == 1


def check_editor(directory):
    """Review live and local metadata, then commit it with the edited video."""
    media = directory / "media"
    for folder in ("a", "b"):
        (media / folder).mkdir(parents=True)
    for i in range(3):
        (media / "a" / f"clip{i}.mp4").touch()
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    with running(env) as call:
        a, b = [call("/admin/libraries", "POST", {"name": name, "folders": [str(media / name)]})["id"] for name in ("a", "b")]
        lib = f"/admin/libraries/{a}"
        refs = lib + "/references"
        process = subprocess.Popen([sys.executable, "examples/metadata-source/service.py", "--port", "0"],
                                   env=dict(os.environ, METADATA_SOURCE_KEY=keys["one"]), stdout=subprocess.PIPE, text=True)
        try:
            source = call("/admin/metadata-sources", "POST", {"endpoint": process.stdout.readline().strip(),
                          "apiKey": keys["one"], "libraries": [a, b]})["id"]
            cache = lib + "/metadata-sources/" + source + "/cache"
            for kind in ("people", "videos"):
                call(cache + "/" + kind, "PUT", {"images": True})
            wait(lambda: all(j["state"] == "idle" for j in call(cache)))
            assert set(call(refs)[0]["local"]) == {"people", "videos"}
            live, = call(refs + "/" + source + "?live=true", "POST", {"collection": "people", "query": "operator"})["items"]
            assert call(refs + "/images/" + live["token"]) == Path("samples/library/artwork/operator.png").read_bytes()
            assert live["id"] == "p1"
            clip, = call(refs + "/" + source + "?live=true", "POST", {"collection": "videos", "query": "Signal"})["items"]
            assert clip["id"] == "signal" and clip["parts"][1]["role"] == "Director"
            # A live result without a file version is reviewed like any other video.
            announced, = call(refs + "/" + source + "?live=true", "POST", {"collection": "videos", "query": "Relay"})["items"]
            assert announced["id"] == "relay" and announced["versions"] == [] and announced["parts"][1]["role"] == "Actor"
            # The example filters live search and browsing by release date; an empty query lists the whole day.
            dated = {"videos": ["publishedOn"]}
            assert call(refs)[0]["filters"] == {"local": dated, "search": dated, "browse": dated}
            day = {"publishedFrom": "2026-03-14", "publishedTo": "2026-03-14"}
            found = call(refs + "/" + source + "?live=true", "POST", {"collection": "videos", "filters": day})
            assert [item["id"] for item in found["items"]] == ["relay"] and found["nextCursor"] is None
            assert not call(refs + "/" + source + "?live=true", "POST", {"collection": "videos", "query": "Signal", "filters": day})["items"]
            invalid = call(refs + "/" + source + "?live=true", "POST", {"collection": "videos", "filters": {"publishedFrom": "2026-03-15", "publishedTo": "2026-03-14"}}, 400)
            assert invalid["code"] == "invalid_field"
        finally:
            process.terminate()
            process.wait(timeout=10)

        def search(kind="people", term="operator"):
            result, = call(refs + "/" + source, "POST", {"collection": kind, "query": term})["items"]
            return result

        person = search()
        assert call(refs + "/images/" + person["token"]) == Path("samples/library/artwork/operator.png").read_bytes()
        # The local copy filters by the release dates stored during synchronization, with or without a query.
        def local_dates(body):
            return [item["id"] for item in call(refs + "/" + source, "POST", {"collection": "videos", **body})["items"]]
        assert local_dates({"filters": {"publishedFrom": "2026-02-28", "publishedTo": "2026-02-28"}}) == ["signal"]
        assert local_dates({"filters": {"publishedFrom": "2026-03-01"}}) == ["relay"]
        assert local_dates({"query": "Signal", "filters": {"publishedTo": "2026-03-14"}}) == ["signal"]
        assert local_dates({"filters": {"publishedTo": "2026-01-01"}}) == []
        call(refs + "/" + source, "POST", {"collection": "people", "filters": {"publishedTo": "2026-01-01"}}, 400)
        video = search("videos", "e1cd9aff5da0dca5")
        assert video["fields"]["title"] == "Signal study" and len(video["parts"]) == 2
        with sqlite3.connect(database) as db:
            wait(lambda: db.execute("SELECT count(*) FROM files").fetchone()[0] == 3)
            files = [{"id": k, "fileRevision": r} for k, r in db.execute("SELECT id,revision FROM files")]
            assert not db.execute("SELECT id FROM records").fetchall()
        def create(file, selections, **options):
            return {"fields": video["fields"], "locked": True, "files": [file], "associations": selections, **options}

        links = [{"kind": p["entry"]["kind"], "role": p.get("role"), "reference": {"token": p["entry"]["token"], "create": True}}
                 for p in video["parts"]]
        body = create(files[0], links, videoReference=video["token"])
        call(f"/admin/libraries/{b}/videos", "POST", body, 409)
        call(lib + "/videos?validateOnly=true", "POST", body)
        call(lib + "/videos", "POST", dict(body, files=[dict(files[0], fileRevision=-1)]), 412)
        with sqlite3.connect(database) as db:
            assert not db.execute("SELECT id FROM records").fetchall()
            assert not db.execute("SELECT * FROM sourceLinks").fetchall()
        first = call(lib + "/videos", "POST", body)["id"]
        result = call(lib + "/videos/" + first)
        assert result["locked"] and len(result["associations"]) == 2
        assert {a["role"] for a in result["associations"]} == {None, "Director"}
        assert call(refs + "/links/videos/" + first)[0]["remoteId"] == "signal"
        # A stale preview cannot race the first save into duplicating the person.
        credit = {"kind": "people", "role": "Actor", "reference": {"token": live["token"], "create": True}}
        call(lib + "/videos", "POST", create(files[1], [credit]), 409)
        current = search()
        local = current["linked"]
        assert local and current["matches"][0]["id"] == local
        with sqlite3.connect(database) as db:
            db.execute("UPDATE records SET data=json_set(data,'$.name','Correction'),revision=revision+1 WHERE id=?", (local,))
        credit["reference"] = {"token": current["token"], "target": local, "revision": current["matches"][0]["revision"]}
        call(lib + "/videos", "POST", create(files[1], [credit]), 409)
        current = search()
        assert current["matches"][0]["name"] == "Correction"
        credit["reference"] = {"token": current["token"], "target": local, "revision": current["matches"][0]["revision"]}
        second = call(lib + "/videos", "POST", create(files[1], [credit]))["id"]
        assert call(lib + "/videos/" + second)["associations"][0]["name"] == "Correction"
        with sqlite3.connect(database) as db:
            assert db.execute("SELECT count(*) FROM records WHERE kind='people'").fetchone() == (1,)
        credit["reference"]["update"] = ["name"]
        call(lib + "/videos", "POST", create(files[2], [credit]))
        assert search()["matches"][0]["name"] == "Signal operator"
        # Merge into a namesake, then discard the cache and remove the connection.
        with sqlite3.connect(database) as db:
            db.execute("INSERT INTO records VALUES('twin',?,'people',?,1)", (a, json.dumps({"name": "Signal operator"})))
        assert len(search()["matches"]) == 2
        call(lib + "/records/people/bulk", "POST", {"action": "merge", "ids": [local, "twin"], "targetId": "twin"})
        assert search()["linked"] == "twin"
        call(cache + "/people", "DELETE")
        call(refs + "/images/" + person["token"], expect=409)
        call("/admin/metadata-sources/" + source, "DELETE")
        origin, = call(refs + "/links/people/twin")
        assert not origin["connected"] and origin["remoteId"] == "p1"
        assert call(lib + "/videos/" + second)["associations"][0]["recordId"] == "twin"
        assert call(lib + "/videos/" + first)["locked"]


def check_sync(directory, endpoint):
    media = directory / "media"
    for folder in ("a", "b"):
        (media / folder).mkdir(parents=True)
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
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
        call(people, "PUT", {"intervalHours": 24})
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
        call(f"/admin/plugins/{one}", "PATCH", {"enabled": False})
        assert len(call(people)) == 2
        call(people, "PUT", {}, 400)
        call(f"/admin/plugins/{one}", "PATCH", {"enabled": True})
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
        call(f"/admin/plugins/{two}/libraries/{a}", "PUT", {"enabled": False})
        call(other, expect=404)
        call(people, "PUT", {})
        wait(lambda: call(root)[0]["state"] == "idle")
        call(f"/admin/metadata-sources/{one}", "DELETE")
        with sqlite3.connect(database) as db:
            for table in ("sourceSync", "sourceRecords", "sourcePayloads", "sourceHashes"):
                assert not db.execute("SELECT * FROM " + table).fetchall()


def check_migration(directory, endpoint):
    """Load the real HTTP lookup package and switch only after verified discovery."""
    subprocess.run(["dotnet", "build", "plugins/HashLookup", "--nologo"], check=True)
    media = directory / "media"
    media.mkdir()
    for folder in ("first", "second", "keep", "names"):
        (media / folder).mkdir()
    shutil.copy("samples/library/signal-320.mp4", media / "first")
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS=str(Path("plugins/HashLookup/bin/Debug/net10.0").resolve()), PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    legacy = "org.pacanido.hash-lookup"
    with running(env) as call:
        first, second, library = [call("/admin/libraries", "POST", {"name": name, "folders": [str(media / name)]})["id"]
                                  for name in ("first", "second", "keep")]
        call(f"/admin/plugins/{legacy}", "PATCH", {"settings": {"urlTemplate": endpoint + "/lookup/{oshash}", "apiKey": keys["two"]}})
        for lib in (first, second, library):
            call(f"/admin/plugins/{legacy}/libraries/{lib}", "PUT", {"enabled": True})
        switch = lambda lib: f"/admin/libraries/{lib}/plugins/{legacy}/switch-to-api"
        def grants(lib):
            return {p["id"]: p for p in call(f"/admin/libraries/{lib}/plugins")["plugins"] if p["enabled"]}
        with sqlite3.connect(directory / "data" / "pacanido.sqlite") as db:
            wait(lambda: db.execute("SELECT id FROM files").fetchone())
            db.execute("UPDATE files SET observed=observed-60")
            db.commit()
            wait(lambda: grants(first)[legacy]["ownedVideos"] == 1)
            video, = db.execute("SELECT id FROM videos WHERE title='Original'").fetchone()
            call(f"/admin/libraries/{first}/videos/{video}/lock", "PUT", {"locked": True})
            previous = grants(first)[legacy]
            assert previous["autoApply"]
            call(switch(first), "POST", {"endpoint": endpoint, "apiKey": "bad"}, 400)
            call(switch(first), "POST", {"endpoint": endpoint.removesuffix("/test") + "/catalog"}, 409)
            assert grants(first)[legacy] == previous and not db.execute("SELECT 1 FROM metadataSources").fetchone()
            source = call(switch(first), "POST", {"endpoint": endpoint, "apiKey": keys["one"],
                                                  "name": "New API", "autoApply": True})["id"]
            assert list(grants(first)) == [source] and list(grants(second)) == [legacy]
            api = grants(first)[source]
            assert api["priority"] == previous["priority"] and api["matchMode"] == "remote" and api["autoApply"]
            assert db.execute("SELECT title,locked FROM videos WHERE id=?", (video,)).fetchone() == ("Original", 1)
            call(f"/admin/libraries/{first}/videos/{video}/lock", "PUT", {"locked": False})
            wait(lambda: grants(first)[source]["ownedVideos"] == 1)
            assert db.execute("SELECT id,title FROM videos").fetchall() == [(video, "one")]
            assert not call("/admin/plugins/suggestions")
            call(switch(first), "POST", {"endpoint": endpoint, "apiKey": keys["one"]}, 409)
            call(switch(second), "POST", {"sourceId": source, "autoApply": False}, 409)
            assert list(grants(second)) == [legacy]
            assert call(switch(second), "POST", {"sourceId": source, "autoApply": True})["id"] == source
            assert list(grants(second)) == [source] and list(grants(library)) == [legacy]
            assert db.execute("SELECT count(*) FROM metadataSources").fetchone() == (1,)
            assert db.execute("SELECT library FROM providerAccess WHERE provider=(SELECT provider FROM plugins WHERE id=?)",
                              (legacy,)).fetchall() == [(library,)]
        # A name-only plugin binding cannot silently combine two incoming API identities.
        shutil.copy("samples/library/signal-320.mp4", media / "names")
        names = call("/admin/libraries", "POST", {"name": "Names", "folders": [str(media / "names")]})["id"]
        call(f"/admin/plugins/{legacy}/libraries/{names}", "PUT", {"enabled": True})
        with sqlite3.connect(directory / "data" / "pacanido.sqlite") as db:
            wait(lambda: db.execute("SELECT id FROM files WHERE folder IN (SELECT id FROM folders WHERE library=?)", (names,)).fetchone())
            db.execute("UPDATE files SET observed=observed-60 WHERE folder IN (SELECT id FROM folders WHERE library=?)", (names,))
            db.commit()
            wait(lambda: grants(names)[legacy]["ownedVideos"] == 1)
            new = call(switch(names), "POST", {"endpoint": endpoint.removesuffix("/test") + "/names", "autoApply": True})["id"]
            suggestion, = wait(lambda: call("/admin/plugins/suggestions"))
            assert suggestion["plugin"] == new and "Different person IDs" in suggestion["error"]
            assert grants(names)[new]["suggestions"] == 1
            assert db.execute("SELECT title FROM videos WHERE library=?", (names,)).fetchone() == ("Original",)
            call(f"/admin/plugins/suggestions/{new}/{suggestion['file']}", "POST", {"accept": True})
            assert db.execute("""SELECT json_extract(r.data,'$.externalId1') FROM records r JOIN associations a ON r.id=a.record
                                 WHERE r.library=? AND r.kind='people' ORDER BY 1""", (names,)).fetchall() == [("alex",), ("alice",)]
        original = next(p for p in call("/admin/plugins")["plugins"] if p["id"] == legacy)
        assert original["status"] == "running" and original["migration"]["endpoint"] == endpoint + "/"
        call("/admin/metadata-sources/migrate", "POST", {"endpoint": endpoint + "/"}, 400)
        assert next(p for p in call("/admin/plugins")["plugins"] if p["id"] == legacy)["libraries"] == [library]
        target = call("/admin/metadata-sources/migrate", "POST", {"endpoint": endpoint + "/", "apiKey": keys["one"]})["id"]
    with running(env) as call:
        state = {p["id"]: p for p in call("/admin/plugins")["plugins"]}
        assert set(state[source]["libraries"]) == {first, second} and state[source]["autoApply"]
        assert not state[legacy]["enabled"] and not state[legacy]["libraries"]
        assert state[target]["libraries"] == [library] and state[target]["enabled"] and not state[target]["autoApply"]
        assert state[target]["connection"]["restrictHash"] == "oshash"


def check_metashare(directory):
    """Run the actual hosted worker before and after a process restart, without editor polling."""
    media = directory / "media"
    media.mkdir()
    env = dict(os.environ, PACANIDO_DATA=str(directory / "data"), PACANIDO_MEDIA=str(media),
               PACANIDO_PLUGIN_PATHS="", PACANIDO_SAFE_MODE="0")
    subprocess.run(server + ["create-admin", "operator"], env=env, input=password + "\n", text=True, check=True)
    database = directory / "data" / "pacanido.sqlite"
    video, person = "exvideo000000001", "experson00000001"
    import base64
    studio = "exstudio00000001"
    logo = base64.b64decode("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA")
    revisions = {video: 1, person: 1, studio: 1}
    hidden = {}
    proofs = {}
    calls = []
    exports = []

    class Share(Service):
        def do_GET(self):
            assert self.headers["Authorization"] == "Bearer " + keys["one"]
            if self.path == "/api/v1/capabilities":
                return self.reply({"name": "Share", "apiVersion": "1", "authentication": "bearer",
                                   "profiles": ["*"], "capabilities": ["hashLookup", "artwork"], "hashAlgorithms": ["oshash"]})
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
            self.reply({"apiVersion": "1", "contractVersion": "1.0.0-draft.3",
                        "recordReadProof": True, "studioLogoArtwork": True,
                        "shareId": "524c867a-265a-48b0-8ff3-0cc8a6943fcb", "memberId": "1ce051a0-b777-4e50-a198-eeb0fcb1e78a",
                        "rights": {"effectivePermissions": ["read"], "actions": [{"action": "read_records", "allowed": True}]},
                        "profile": {"id": "org.pacanido.standard", "standard": True, "revision": None, "exportAvailable": True}, "recordTypes": types})

        def do_POST(self):
            calls.append(self.path)
            assert self.headers["Authorization"] == "Bearer " + keys["one"]
            assert self.path in ("/api/contributions/v1/records/batch", "/api/contributions/v1/records/changes")
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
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
                    row.update(status="published", type="video", document=doc, versions=[])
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
                target = call(lib + "/videos", "POST", {"fields": {"title": "Harbor"}, "locked": False})["id"]
                plugin = call("/admin/metadata-sources", "POST", {"endpoint": endpoint, "apiKey": keys["one"], "libraries": []})["id"]
                root = lib + "/metashare"
                assert call(root)["mode"] == "personal"
                config = dict(mode="metashare", plugin=plugin, endpoint=endpoint)
                preview = call(root + "/preview", "POST", config)
                assert preview["review"]["profileSource"] == "download" and len(exports) == 1
                assert call(root)["mode"] == "personal"
                config["confirmation"] = preview["confirmation"]
                assert call(root, "PUT", config)["ready"] and len(exports) == 2
                call(lib + "/references/" + plugin + "/links", "POST",
                     {"links": [dict(kind="videos", remoteId=video, target=target, revision=1)]}, retry="publish")
                wait(lambda: db.execute("SELECT 1 FROM shareRecords WHERE state='current'").fetchone())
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
                generation = call(root)["generation"]
                page = call(root + "/records?generation=" + generation)
                assert {r["remoteId"]: r["state"] for r in page["items"]} == {video: "missing", person: "current", studio: "archived"}
                detail = call(root + "/records/videos/" + target + "?generation=" + generation)
                assert detail["lastSuccessfulAt"] and "readProof" not in json.dumps(detail)
                hidden.clear()
                db.execute("UPDATE metashare SET due=0")
                db.commit()
                wait(lambda: db.execute("SELECT COUNT(*) FROM shareRecords WHERE state='current'").fetchone()[0] == 3)
                assert call(media_root + "/previews/" + asset) == logo
                assert len(exports) == 2
                assert all(path.endswith(("/changes", "/batch")) for path in calls)
        finally:
            service.shutdown()


with tempfile.TemporaryDirectory() as temp, ThreadingHTTPServer(("127.0.0.1", 0), Service) as service:
    threading.Thread(target=service.serve_forever, daemon=True).start()
    try:
        base_url = f"http://127.0.0.1:{service.server_port}"
        with tempfile.TemporaryDirectory() as share_dir:
            check_metashare(Path(share_dir).resolve())
        with tempfile.TemporaryDirectory() as published_dir:
            check_published_links(Path(published_dir).resolve())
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
        with tempfile.TemporaryDirectory() as editor_dir:
            check_editor(Path(editor_dir).resolve())
        with tempfile.TemporaryDirectory() as sync_dir:
            check_sync(Path(sync_dir).resolve(), base_url + "/sync")
        check(Path(temp).resolve(), base_url + "/test")
        with tempfile.TemporaryDirectory() as modules:
            check_modules(Path(modules).resolve(), base_url)
        with tempfile.TemporaryDirectory() as migration:
            check_migration(Path(migration).resolve(), base_url + "/test")
    finally:
        service.shutdown()
print("Metadata source integration passed.")
