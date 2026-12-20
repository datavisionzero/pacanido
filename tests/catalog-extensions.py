"""Start the real server twice on private loopback ports. Requires dotnet and ffmpeg."""
import threading
from http.server import ThreadingHTTPServer
from sample import Sample, match_sample
import contextlib
import json
import os
from pathlib import Path
import re
import secrets
import sqlite3
import subprocess
import tempfile
import time
from urllib.request import Request, urlopen
from urllib.error import HTTPError

root = Path(__file__).resolve().parents[1]
subprocess.run(["dotnet", "build", "src/Pacanido", "--no-restore"], cwd=root, check=True)
command = ["dotnet", str(root / "src/Pacanido/bin/Debug/net10.0/Pacanido.dll")]
admin = None


@contextlib.contextmanager
def serve():
    log = directory / "server.log"
    with log.open("w") as stream, subprocess.Popen(command, cwd=directory, env=env, stdout=stream, stderr=stream) as server:
        try:
            for _ in range(200):
                match = re.search(r"Now listening on: (http://127.0.0.1:\d+)", log.read_text())
                if match:
                    yield match[1]
                    return
                if server.poll() is not None:
                    break
                time.sleep(.05)
            raise AssertionError(log.read_text())
        finally:
            server.terminate()
            server.wait(timeout=10)


def call(path, method="GET", body=None, token=None, expected=(200,)):
    headers = {"Content-Type": "application/json"}
    if token or admin:
        headers["Authorization"] = "Bearer " + (token or admin)
    if body is not None:
        body = json.dumps(body).encode()
    try:
        response = urlopen(Request(url + path, method=method, headers=headers, data=body), timeout=15)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        assert response.status in expected, (method, path, response.status, raw[:200])
        if "application/json" not in response.headers.get("Content-Type", ""):
            return raw
        return json.loads(raw)


with tempfile.TemporaryDirectory() as temp:
    directory = Path(temp).resolve()
    media = root / "samples/library"
    env = {k: v for k, v in os.environ.items() if not k.startswith(("PACANIDO_", "ASPNETCORE_"))}
    env.update(PACANIDO_MEDIA=str(media), PACANIDO_DATA=str(directory / "data"), ASPNETCORE_URLS="http://127.0.0.1:0")
    login = dict(username="operator", password=secrets.token_urlsafe(24))
    subprocess.run(command + ["create-admin", "operator"], env=env, cwd=directory, check=True,
                   text=True, input=login["password"] + "\n")
    with serve() as url:
        admin = call("/api/login", "POST", login)["token"]
        lib = call("/admin/libraries", "POST", dict(name="Test", folders=[str(media)]))["id"]
        edit = "/admin/libraries/" + lib
        play = "/api/media/libraries/" + lib
        provide = "/api/provider/libraries/" + lib
        user = dict(username="viewer", password=secrets.token_urlsafe(24))
        uid = call("/admin/users", "POST", user)["id"]
        viewer = call("/api/login", "POST", user)["token"]
        call(edit + "/grants/user/" + uid, "PUT", dict(enabled=True), expected=(204,))
        provider = call("/admin/providers", "POST", dict(name="Provider", libraries=[dict(id=lib, writable=False)]))["token"]
        for path in ("/admin/editor/libraries", "/openapi/editor-v1.json", edit + "/snapshot", edit + "/changes?cursor=0"):
            call(path, expected=(404,))
        with ThreadingHTTPServer(("127.0.0.1", 0), Sample) as source:
            source.media = media
            threading.Thread(target=source.serve_forever, daemon=True).start()
            try:
                # The sample is complete, so we can skip the one-minute stability interval.
                with sqlite3.connect(directory / "data/pacanido.sqlite") as db:
                    for _ in range(100):
                        if db.execute("SELECT COUNT(*) FROM files").fetchone()[0] == 2:
                            break
                        time.sleep(.1)
                    db.execute("UPDATE files SET observed=observed-60")
                video = match_sample(url, lib, admin, provider, f"http://127.0.0.1:{source.server_port}")
            finally:
                source.shutdown()
        v = "/videos/" + video
        titles = ["Hafen", "Hafen, Berlin"]
        doc = call(provide + v + "/export", token=provider)
        assert doc["video"]["alternativeTitles"] == titles
        assert call(edit + v)["fields"]["alternativeTitles"] == titles
        assert call(play + v, token=viewer)["alternativeTitles"] == titles
        catalog = call(edit + "/catalog?q=hafen")
        assert catalog["total"] == 1 and catalog["items"][0]["alternativeTitles"] == titles
        assert call(edit + "/records/people?q=Star")["total"] == 1
        person, = call(play + "/records/people?search=star", token=viewer)
        asset = person["portraitId"]
        png = (media / "artwork/operator.png").read_bytes()
        call(play + "/previews/" + asset, expected=(403,))
        assert call(play + "/previews/" + asset, token=viewer) == png
        studio, = call(play + "/records/studios?search=sun", token=viewer)
        assert studio["alternativeNames"] == ["Sun", "Sunrise"]
        for path, method in ((edit + v, "PUT"), (edit + "/records/people", "POST"),
                             (edit + "/records/studios/" + studio["id"] + "/logo", "PUT")):
            call(path, method, {}, expected=(404, 405))
        assert call("/openapi/v1.json") == json.loads((root / "contracts/openapi-v1.json").read_text())

    with sqlite3.connect(directory / "data/pacanido.sqlite") as db:
        db.execute("DROP TABLE videosAliases")
        db.execute("DROP TABLE recordsAliases")
    with serve() as url:
        assert call(play + "/videos?search=HAFEN", token=viewer)[0]["alternativeTitles"] == titles
        assert len(call(play + "/videos?search=hafen", token=viewer)) == 1
        assert call(play + "/records/people?search=star", token=viewer) == [person]
        assert call(play + "/records/studios?search=sun", token=viewer) == [studio]
        assert call(play + "/previews/" + asset, token=viewer) == png
        snap = {x["id"]: x["data"] for x in call(provide + "/snapshot", token=provider)["items"]}
        assert snap[person["id"]]["portraitId"] == asset and snap[video]["alternativeTitles"] == titles
print("Source aliases, read-only catalog, artwork access and recovery across a restart passed.")
