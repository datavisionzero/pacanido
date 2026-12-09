"""Install the hash lookup plugin from a repository and check matching, suggestions, isolation and removal."""
import io
import json
import os
import shutil
import subprocess
import sys
import time
import zipfile
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

PLUGIN = "org.pacanido.hash-lookup"
REPOSITORY = "http://lookup:8000/index.json"


def site(root, package_info):
    """Write the plugin repository and the lookup service's answers for the sample clip."""
    root = Path(root)
    package = json.loads(Path(package_info).read_text())
    url = "http://lookup:8000/packages/" + package["file"]
    index = {"schemaVersion": 1, "plugins": [
        {"id": package["id"], "name": "HTTP hash lookup", "description": "Test entry", "author": "pacanido",
         "sourceUrl": "https://github.com/datavisionzero/pacanido",
         "versions": [{"version": package["version"], "pluginApi": 1, "minServerVersion": "0.1.0-rc.10", "url": url, "sha256": package["sha256"]},
                      {"version": "99.0.0", "pluginApi": 2, "url": url, "sha256": package["sha256"]}]},
        {"id": "org.example.tampered", "name": "Tampered", "versions": [{"version": "1.0.0", "pluginApi": 1, "url": url, "sha256": "0" * 64}]}]}
    (root / "index.json").write_text(json.dumps(index))
    sample = Path("samples/library")
    document = json.loads((sample / "signal.pacanido.json").read_text())
    document["previewImages"][0]["path"] = "../artwork/signal.jpg"
    document["people"][0]["portrait"] = "../artwork/operator.png"
    document["studios"] = [{"id": "s1", "name": "Signal works", "externalId1": "studio-7"}]
    document["associatedIds"] = ["s1"]
    shutil.copytree(sample / "artwork", root / "artwork")
    (root / "hash").mkdir()
    for version in document["versions"]:
        envelope = {"document": document, "profile": {"labels": {"Video.title": "Title"}}, "note": "Found by OSHash"}
        (root / "hash" / (version["hashes"]["oshash"] + ".json")).write_text(json.dumps(envelope))


def base():
    container = os.environ["PACANIDO_TEST_CONTAINER"]
    port = subprocess.run(["docker", "port", container, "8080/tcp"], check=True, capture_output=True, text=True).stdout.split()[0]
    return "http://" + port


token = None


def call(path, method="GET", body=None, raw=None, auth=True, expect=None):
    headers = {"Content-Type": "application/zip" if raw is not None else "application/json"}
    if auth:
        headers["Authorization"] = "Bearer " + token
    data = raw if raw is not None else json.dumps(body).encode() if body is not None else None
    try:
        with urlopen(Request(base() + path, data=data, headers=headers, method=method), timeout=60) as response:
            status, text = response.status, response.read()
    except HTTPError as error:
        status, text = error.code, error.read()
    result = json.loads(text) if text else None
    if expect is None:
        assert status < 300, f"{method} {path} returned {status}: {text[:300]!r}"
    else:
        assert status == expect, f"{method} {path} returned {status}, expected {expect}: {text[:300]!r}"
    return result


def wait(check, message, seconds=120):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        try:
            value = check()
            if value:
                return value
        except (URLError, ConnectionError, AssertionError, OSError):
            pass
        time.sleep(1)
    raise AssertionError("Timed out: " + message)


def installed_plugins():
    """The installed plugins without the built-in file name plugin."""
    return [p for p in call("/admin/plugins")["plugins"] if not p.get("builtin")]


def plugin():
    return next((p for p in call("/admin/plugins")["plugins"] if p["id"] == PLUGIN), None)


def restarts():
    return int(subprocess.run(["docker", "inspect", "-f", "{{.RestartCount}}", os.environ["PACANIDO_TEST_CONTAINER"]],
                              check=True, capture_output=True, text=True).stdout.strip())


def restart():
    started = call("/api/discovery", auth=False)["serverId"]
    before = restarts()
    call("/admin/server/restart", "POST", expect=202)
    # The server stops, Docker starts it again, and it answers once more.
    wait(lambda: restarts() > before, "server restart", 60)
    wait(lambda: call("/api/discovery", auth=False)["serverId"] == started, "server back after restart", 90)


def run(package_info):
    global token
    package = json.loads(Path(package_info).read_text())
    password = os.environ["PACANIDO_TEST_PASSWORD"]
    token = call("/api/login", "POST", {"username": "operator", "password": password}, auth=False)["token"]
    assert installed_plugins() == []
    builtin = next(p for p in call("/admin/plugins")["plugins"] if p["builtin"])
    assert builtin["id"] == "org.pacanido.filenames" and builtin["libraries"] == [], builtin
    library = call("/admin/libraries", "POST", {"name": "Signals", "folders": ["/media"]})["id"]

    # Catalog: only the configured repository, newest compatible version, tampered packages refused.
    call("/admin/plugins/repositories", "PUT", {"urls": [REPOSITORY]})
    catalog = call("/admin/plugins/catalog")
    assert catalog["errors"] == [], catalog
    entry = next(p for p in catalog["plugins"] if p["id"] == PLUGIN)
    assert entry["latestVersion"] == package["version"] and entry["installedVersion"] is None and entry["compatible"], entry
    call("/admin/plugins/install", "POST", {"repository": REPOSITORY, "id": "org.example.tampered"}, expect=409)
    call("/admin/plugins/install", "POST", {"repository": "http://elsewhere.invalid/index.json", "id": PLUGIN}, expect=400)

    # Uploaded packages are checked: no manifest, or a path that leaves the plugin directory.
    empty = io.BytesIO()
    with zipfile.ZipFile(empty, "w") as archive:
        archive.writestr("readme.txt", "no manifest")
    call("/admin/plugins/upload", "POST", raw=empty.getvalue(), expect=400)
    escape = io.BytesIO()
    with zipfile.ZipFile(escape, "w") as archive:
        archive.writestr("plugin.json", json.dumps({"id": "org.example.escape", "name": "Escape", "version": "1.0.0", "pluginApi": 1, "assembly": "Escape.dll"}))
        archive.writestr("Escape.dll", "x")
        archive.writestr("../../escaped.txt", "x")
    call("/admin/plugins/upload", "POST", raw=escape.getvalue(), expect=400)

    installed = call("/admin/plugins/install", "POST", {"repository": REPOSITORY, "id": PLUGIN})
    assert installed["restartRequired"] and installed["version"] == package["version"], installed
    state = call("/admin/plugins")
    assert state["restartRequired"] and plugin()["status"] == "pending", state
    restart()
    current = plugin()
    assert current["status"] == "running" and current["version"] == package["version"], current
    assert current["capabilities"]["matchers"] == 1 and current["capabilities"]["endpoints"], current
    assert not call("/admin/plugins")["restartRequired"]

    # The plugin acts as its own provider, which the provider list leaves out.
    status = call("/admin/status")
    assert all(not p["name"].startswith("Plugin:") for p in status["providers"]), status["providers"]

    # Settings are checked against the manifest; secrets are never returned.
    call("/admin/plugins/" + PLUGIN, "PATCH", {"settings": {"unknown": "x"}}, expect=400)
    call("/admin/plugins/" + PLUGIN, "PATCH", {"settings": {"urlTemplate": "not a url"}}, expect=400)
    call("/admin/plugins/" + PLUGIN, "PATCH", {"settings": {"apiKey": "secret-value", "urlTemplate": "http://nowhere.invalid/{oshash}"}})
    current = plugin()
    key = next(s for s in current["settings"] if s["key"] == "apiKey")
    assert key["value"] is None and key["isSet"], key
    assert "secret-value" not in json.dumps(call("/admin/plugins"))

    # A failing service is recorded per file; the server and the plugin keep running.
    call(f"/admin/plugins/{PLUGIN}/libraries/{library}", "PUT", {"enabled": True})
    failed = wait(lambda: (p := plugin())["stats"]["failed"] == 2 and p, "failed lookups", 180)
    assert failed["status"] == "running" and failed["recentErrors"][0]["error"], failed
    assert call("/api/discovery", auth=False)["version"]

    # The plugin's own administration endpoint needs an administrator.
    lookup_path = f"/admin/plugins/{PLUGIN}/api/lookup?oshash=e1cd9aff5da0dca5"
    call(lookup_path, auth=False, expect=401)
    call("/admin/plugins/" + PLUGIN, "PATCH", {"autoApply": False, "settings": {"apiKey": "", "urlTemplate": "http://lookup:8000/hash/{oshash}.json"}})
    assert next(s for s in plugin()["settings"] if s["key"] == "apiKey")["isSet"], "an empty secret keeps the stored value"
    found = call(lookup_path)
    assert found["found"] and found["title"] == "Signal study" and found["confidence"] == "exact", found

    # Without automatic import, exact matches wait for confirmation.
    assert call(f"/admin/plugins/{PLUGIN}/recheck", "POST")["count"] == 2
    suggestions = wait(lambda: len(s := call("/admin/plugins/suggestions")) == 2 and s, "suggestions", 120)
    assert {s["title"] for s in suggestions} == {"Signal study"} and suggestions[0]["note"] == "Found by OSHash", suggestions
    assert call("/admin/status")["libraries"][0]["videoCount"] == 0
    call(f"/admin/plugins/suggestions/{PLUGIN}/{suggestions[0]['file']}", "POST", {"accept": True}, expect=204)

    # One accepted match imports the whole video: both versions, the director, the studio and the images.
    assert call("/admin/plugins/suggestions") == []
    lib = call("/admin/status")["libraries"][0]
    assert lib["videoCount"] == 1 and lib["assigned"] == 2, lib
    me = next(u for u in call("/admin/status")["users"] if u["name"] == "operator")
    call(f"/admin/libraries/{library}/grants/user/{me['id']}", "PUT", {"enabled": True})
    videos = call(f"/api/media/libraries/{library}/videos")
    videos = videos.get("items", videos) if isinstance(videos, dict) else videos
    assert [v["title"] for v in videos] == ["Signal study"], videos
    video = call(f"/api/media/libraries/{library}/videos/{videos[0]['id']}")
    assert video["description"] == "An original moving test pattern." and video["primaryPreviewImageId"], video
    roles = {a["role"] for a in video["associations"]}
    assert "Director" in roles and "" in roles, video["associations"]
    studios = call(f"/api/media/libraries/{library}/records/studios")
    assert [(s["name"], s.get("externalId1")) for s in studios] == [("Signal works", "studio-7")], studios
    people = call(f"/api/media/libraries/{library}/records/people")
    assert len(people) == 1 and people[0]["portraitId"], people
    changes = call(f"/api/media/libraries/{library}/changes?cursor=0&limit=500")
    assert any(item["kind"] == "videos" and item["id"] == video["id"] for item in changes["items"]), "the import reached the sync journal"
    current = plugin()
    assert current["stats"]["applied"] == 2 and current["stats"]["suggested"] == 0, current["stats"]
    # The video belongs to the plugin that imported it.
    owners = call(f"/admin/libraries/{library}/plugins")
    assert next(p for p in owners["plugins"] if p["id"] == PLUGIN)["ownedVideos"] == 1 and owners["unowned"] == 0, owners

    # Exact matches are imported without confirmation, here in a second library on the same folder.
    # Its profile is already registered, so the library selects it.
    call(f"/admin/plugins/{PLUGIN}", "PATCH", {"autoApply": True})
    second = call("/admin/libraries", "POST", {"name": "Signals copy", "folders": ["/media"]})["id"]
    call(f"/admin/plugins/{PLUGIN}/libraries/{second}", "PUT", {"enabled": True})
    copy = wait(lambda: (l := next(l for l in call("/admin/status")["libraries"] if l["id"] == second))["assigned"] == 2 and l, "automatic import", 180)
    assert copy["videoCount"] == 1, copy
    assert call("/admin/plugins/suggestions") == []
    assert plugin()["stats"]["applied"] == 4

    # Disabling stops calls into the plugin; its endpoints answer 503.
    call("/admin/plugins/" + PLUGIN, "PATCH", {"enabled": False})
    call(lookup_path, expect=503)
    call("/admin/plugins/" + PLUGIN, "PATCH", {"enabled": True})

    # Removal takes effect at the next start; the imported metadata stays.
    call("/admin/plugins/" + PLUGIN, "DELETE", expect=204)
    assert plugin()["removalPending"] and call("/admin/plugins")["restartRequired"]
    restart()
    assert installed_plugins() == []
    assert all(l["videoCount"] == 1 for l in call("/admin/status")["libraries"])
    # Its videos keep their metadata and no longer have an owner.
    assert all(l["unowned"] == 1 for l in call("/admin/status")["libraries"])
    print("Plugin catalog, checksum and package checks, installation with restart, settings, failure isolation, "
          "administration endpoint, suggestions, atomic import with images, automatic import, disabling and removal passed.")


if __name__ == "__main__":
    if sys.argv[1] == "site":
        site(sys.argv[2], sys.argv[3])
    else:
        run(sys.argv[2])
