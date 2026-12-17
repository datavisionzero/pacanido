"""Start the real server twice on private loopback ports. Requires dotnet and ffmpeg."""
import base64
import concurrent.futures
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
png = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")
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


def call(path, method="GET", body=None, revision=None, token=None, expected=(200,)):
    headers = {"Content-Type": "image/png" if isinstance(body, bytes) else "application/json"}
    if token or admin:
        headers["Authorization"] = "Bearer " + (token or admin)
    if revision is not None:
        headers["If-Match"] = f'"{revision}"'
    if body is not None and not isinstance(body, bytes):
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
        result = json.loads(raw)
        if path.endswith("/logo") and response.status == 200:
            assert response.headers["ETag"] == '"%d"' % result["revision"]
        return result


with tempfile.TemporaryDirectory() as temp:
    directory = Path(temp).resolve()
    media = directory / "media"
    media.mkdir()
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
        provider = call("/admin/providers", "POST", dict(name="Provider", libraries=[dict(id=lib, writable=True)]))["token"]
        assert {"catalogAliases", "studioLogos", "metashareAvailability"} <= set(call("/admin/editor/libraries")["features"])
        titles = ["Hafen", "Hafen, Berlin"]
        video = call(provide + "/videos", "POST", dict(title="Port", alternativeTitles=titles), token=provider)["id"]
        v = "/videos/" + video
        doc = call(provide + v + "/export", token=provider)
        assert doc["video"].pop("alternativeTitles") == titles
        plan = dict(document=doc, bindings={video: dict(id=video, revision=1, action="update")}, replace=True)
        call(provide + "/imports", "POST", plan, token=provider)
        current = call(edit + v)
        assert current["fields"]["alternativeTitles"] == titles
        body = dict(fields=dict(title="Old client"), locked=True)
        call(edit + v, "PUT", body, current["revision"])
        assert call(play + v, token=viewer)["alternativeTitles"] == titles
        catalog = call(edit + "/catalog?q=hafen")
        assert catalog["total"] == 1 and catalog["items"][0]["alternativeTitles"] == titles
        revision = call(edit + v)["revision"]
        for invalid in [["  old  CLIENT "], ["Straße", "STRASSE"], [" "], ["x"*256], [3], list(map(str, range(51))), "text"]:
            body["fields"]["alternativeTitles"] = invalid
            call(edit + v + "?validateOnly=true", "PUT", body, revision, expected=(400,))
        del body["fields"]["alternativeTitles"]
        call(edit + v, "PUT", body, revision - 1, expected=(412,))
        people = edit + "/records/people"
        for name in ("Kim", "Kim"):
            call(people, "POST", dict(name=name, alternativeNames=[" Star ", "Star II"]))
        assert call(people + "?q=Star")["total"] == 2
        studio = call(edit + "/records/studios", "POST", dict(name="Day", alternativeNames=["Sun", "Sunrise"]))["id"]
        s = "/records/studios/" + studio
        call(edit + s, "PUT", dict(name="Dawn"), 1)
        assert call(edit + s)["record"]["alternativeNames"] == ["Sun", "Sunrise"]
        cursor = call(edit + "/snapshot")["cursor"]
        logo = edit + s + "/logo"
        call(logo, "PUT", png, 2, viewer, (403,))
        call(logo, "PUT", png, expected=(428,))
        call(logo, "PUT", b"invalid", 2, expected=(415,))
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            writes = list(pool.map(lambda _: call(logo, "PUT", png, 2, expected=(200, 412)), range(2)))
        assert sorted(x.get("code", "ok") for x in writes) == ["ok", "stale_revision"]
        asset = next(x["logoId"] for x in writes if "logoId" in x)
        assert call(edit + "/changes?cursor=" + str(cursor))["items"][-1]["data"]["logoId"] == asset
        assert call(edit + "/previews/" + asset) == png
        call(play + "/previews/" + asset, expected=(403,))
        assert call(play + "/previews/" + asset, token=viewer) == png
        assert call("/openapi/editor-v1.json") == json.loads((root / "contracts/editor-v1.json").read_text())
        assert call("/openapi/v1.json") == json.loads((root / "contracts/openapi-v1.json").read_text())

    with sqlite3.connect(directory / "data/pacanido.sqlite") as db:
        db.execute("DROP TABLE videosAliases")
        db.execute("DROP TABLE recordsAliases")
    with serve() as url:
        assert call(play + "/videos?search=HAFEN", token=viewer)[0]["alternativeTitles"] == titles
        assert len(call(play + "/videos?search=hafen", token=viewer)) == 1
        assert len(call(play + "/records/people?search=star", token=viewer)) == 2
        matches = call(play + "/records/studios?search=sun", token=viewer)
        assert len(matches) == 1 and matches[0]["logoId"] == asset and matches[0]["id"] == studio
        assert call(play + s, token=viewer)["logoId"] == asset
        assert call(play + "/previews/" + asset + "?size=320", token=viewer).startswith(b"\x89PNG")
        snap = {x["id"]: x["data"] for x in call(edit + "/snapshot")["items"]}
        assert snap[studio]["logoId"] == asset and snap[video]["alternativeTitles"] == titles
        replacement = call(logo, "PUT", png, 3)["logoId"]
        call(play + "/previews/" + asset, token=viewer, expected=(404,))
        call(logo, "DELETE", revision=3, expected=(412,))
        assert call(logo, "DELETE", revision=4)["logoId"] is None
        call(play + "/previews/" + replacement, token=viewer, expected=(404,))
        call(edit + s, "PUT", dict(name="Dawn", alternativeNames=[]), 5)
        assert not call(play + "/records/studios?search=sun", token=viewer)
        body["fields"]["alternativeTitles"] = None
        call(edit + v, "PUT", body, revision)
        assert not call(play + "/videos?search=hafen", token=viewer)
print("Catalog extensions verified across a server restart.")
