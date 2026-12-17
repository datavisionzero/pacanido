"""One administrator session, a writable host directory and the server's read-only mount."""
import hashlib
import json
import os
import re
import secrets
import subprocess
import sys
import time
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

import jsonschema

container, directory, base = sys.argv[1:]
media = Path(directory)
contract = Path("contracts/editor-v1.json")
spec = json.loads(contract.read_text())
validator = jsonschema.Draft202012Validator(spec)
admin = None
root = ""


def call(path, method="GET", body=None, headers=None, token=None, status=200):
    auth = token or admin
    headers = {"Content-Type": "application/json", **(headers or {})}
    if auth:
        headers["Authorization"] = "Bearer " + auth
    request = Request(base + path, method=method, headers=headers,
                      data=json.dumps(body).encode() if body is not None else None)
    try:
        response = urlopen(request, timeout=15)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        assert response.status == status, (method, path, response.status, raw[:400])
        if not raw or "json" not in response.headers.get("Content-Type", ""):
            return raw
        value = json.loads(raw)
        if status < 300:
            route = next((p for p in spec["paths"] if re.fullmatch(re.sub(r"\{[^}]+\}", "[^/]+", p), path.split("?")[0])
                          and method.lower() in spec["paths"][p]), None)
            if route:
                operation = spec["paths"][route][method.lower()]
                schema = operation["responses"][str(status)]["content"]["application/json"]["schema"]
                validator.evolve(schema=schema).validate(value)
                if body is not None:
                    schema = operation["requestBody"]["content"]["application/json"]["schema"]
                    validator.evolve(schema=schema).validate(body)
        return value


def wait(check, timeout=30):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        try:
            if value := check():
                return value
        except (URLError, ConnectionError):
            pass
        time.sleep(.5)
    raise AssertionError("Timed out waiting for " + str(check))


def edit(path, *args, **kwargs):
    return call(root + path, *args, **kwargs)


def etag(obj):
    return {"If-Match": '"%d"' % obj["revision"]}


login = {"username": "operator", "password": os.environ["PACANIDO_TEST_PASSWORD"]}
admin = call("/api/login", "POST", login)["token"]
assert call("/api/media/libraries") == []
lib = call("/admin/libraries", "POST", {"name": "Editor", "folders": ["/media/in", "/media/out", "/media/shared"]})["id"]
root = "/admin/libraries/" + lib
cap = "/admin/editor/libraries"
assert call(cap)["serverId"] == call("/api/discovery")["serverId"]
folders = wait(lambda: (fs := call(cap)["libraries"][0]["folders"]) and all(f["reachable"] for f in fs) and fs)
assert len(folders) == 3
viewer = dict(username="reader", password=secrets.token_urlsafe(24))
uid = call("/admin/users", "POST", viewer)["id"]
reader = call("/api/login", "POST", viewer)["token"]
edit("/grants/user/" + uid, "PUT", {"enabled": True}, status=204)
key = call("/admin/providers", "POST", {"name": "Provider", "libraries": [{"id": lib, "writable": True}]})["token"]
call("/admin/demo", "PUT", {"enabled": True, "libraries": [lib]}, status=204)
demo = call("/api/login", "POST", call("/api/discovery")["demo"])["token"]
for credential, status in [(key, 401), (reader, 403), (demo, 403)]:
    for route in [cap, root + "/snapshot", root + "/file-operations/test", root + "/references",
                  root + "/references/test/match-observations", root + "/references/links/videos/test", root + "/references/links?plugin=test&kind=videos"]:
        call(route, token=credential, status=status)
    edit("/references/test/match-observations", "PUT", {"enabled": False}, token=credential, status=status)
    edit("/references/test/links", "POST", {"links": []}, token=credential, status=status)

assert {"sourceLinks", "matchObservations"}.issubset(call(cap)["features"])
assert edit("/references") == []
assert edit("/references/links/videos/test") == []
assert edit("/references/links?plugin=test&kind=videos") == {"items": [], "nextAfter": None}

snap = edit("/snapshot?limit=1")
assert snap["nextAfter"]
assert edit(f'/snapshot?cursor={snap["cursor"]}&after={snap["nextAfter"]}')["items"]
edit("/changes?cursor=-1", status=409)
files = {f["relativePath"]: f["id"] for f in edit("/files")["items"]}
fid = files["source.mp4"]
file = lambda id=fid: edit("/files/" + id)["file"]
video = lambda id: edit("/videos/" + id)
original = (media / "in/source.mp4").read_bytes()
assert edit("/files/" + fid + "/content", headers={"Range": "bytes=4-20"}, status=206) == original[4:21]
assert file()["modifiedUtcTicks"] > 0 and file()["sha256"] is None
create = {"fields": {"title": "Source"}, "locked": True, "checked": True,
          "files": [{"id": fid, "fileRevision": file()["revision"], "versionLabel": "Original"}],
          "associations": [{"kind": "people", "name": "Sam", "role": "Actor"}, {"kind": "tags", "name": "Existing"}]}
retry = {"Idempotency-Key": "video-1"}
source = edit("/videos", "POST", create, retry)["id"]
assert edit("/videos", "POST", create, retry)["id"] == source
edit("/videos", "POST", {**create, "locked": False}, retry, status=409)
assert edit("/records/people")["total"] == 1
person = edit("/records/people", "POST", {"name": "Sam"}, retry)
assert person == edit("/records/people", "POST", {"name": "Sam"}, retry)
assert edit("/records/people")["total"] == 2
person_path = "/records/people/" + person["id"]
assert edit(person_path)["record"]["name"] == "Sam"
person = edit(person_path, "PUT", {"name": "Sam B"}, etag(person))
edit(person_path, "DELETE", headers=etag(person), status=204)
replace = {"fields": {"title": "Source"}, "locked": True, "checked": True,
           "associations": video(source)["associations"], "versions": [{"id": fid, "fileRevision": 999, "versionLabel": "Bad"}]}
edit("/videos/" + source, "PUT", replace, etag(video(source)), status=412)
assert file()["versionLabel"] == "Original"
second = edit("/videos", "POST", {"fields": {"title": "Reviewed"}, "locked": False})["id"]
bulk = {"videoIds": [source, second], "expectedRevisions": {k: video(k)["revision"] for k in [source, second]},
        "add": [{"kind": "studios", "name": "Studio"}]}
assert edit("/videos/bulk", "POST", {**bulk, "dryRun": True})["valid"]
other = call("/api/login", "POST", login)["token"]
edit("/videos/" + second, "PUT", {"fields": {"title": "Correction"}, "locked": False}, etag(video(second)), token=other)
assert edit("/videos/bulk", "POST", bulk, status=412)["conflicts"][0]["id"] == second
assert edit("/records/studios")["total"] == 0
bulk["videoIds"].remove(second)
del bulk["expectedRevisions"][second]
bulk["add"].append({"kind": "tags", "name": "New"})
assert edit("/videos/bulk", "POST", bulk, retry) == edit("/videos/bulk", "POST", bulk, retry)
detail = video(source)
assert detail["locked"] and len(detail["associations"]) == 4
tags = edit("/records/tags")["items"]
selection = {"action": "merge", "ids": [r["id"] for r in tags], "targetId": tags[0]["id"],
             "expectedRevisions": {r["id"]: r["revision"] for r in tags}}
edit("/records/tags/bulk", "POST", {**selection, "dryRun": True})
edit("/records/tags/bulk", "POST", selection, retry)
assert edit("/records/tags/bulk", "POST", selection, retry)["changed"] == 2
assert len(video(source)["associations"]) == 3
copy = files["copy.mp4"]
assign = "/files/" + copy + "/video?expectedVideoId="
edit(assign, "PUT", {"videoId": second}, etag(file(copy)), status=204)
edit(assign, "DELETE", headers=etag(file(copy)), status=412)
before = video(second)["revision"]
edit(assign + second, "DELETE", headers=etag(file(copy)), status=204)
assert video(second)["revision"] == before + 1
edit(assign, "PUT", {"videoId": second}, etag(file(copy)), status=204)
assert edit("/catalog")["total"] == 2
print("Session isolation, preview, sync, atomic bulk conflicts, retries and assignment guards passed.", flush=True)


def loc(n, rel):
    return dict(folderId=folders[n]["id"], generation=folders[n]["generation"], relativePath=rel)


def intent(kind="move", item="a", to=None, id=fid):
    req = dict(kind=kind, itemId=item, videoId=source, videoRevision=video(source)["revision"])
    if kind != "addVersion":
        f = file(id)
        req.update(fileId=id, fileRevision=f["revision"],
                   **{"from": loc(next(n for n, d in enumerate(folders) if d["id"] == f["folderId"]), f["relativePath"])})
    if kind != "deleteFile":
        req.update(to=to or loc(1, "moved.mp4"))
    return req


def poll(op):
    return wait(lambda: (items := edit("/file-operations/" + op)["items"])
                and all(i["state"] not in ("pending", "preparing") for i in items) and items)


def prepare(op, *items):
    edit("/file-operations", "POST", dict(operationId=op, items=list(items)))
    return poll(op)


def report(op, item="a", outcome="succeeded", digest=None):
    entry = dict(itemId=item, outcome=outcome)
    if digest:
        entry["sha256"] = digest
    return edit("/file-operations/" + op + "/complete", "POST", {"items": [entry]})


assert prepare("occupied", intent(to=loc(0, "copy.mp4")))[0]["error"] == "destination_occupied"
assert prepare("unsafe", intent(to=loc(1, "../test.mp4")))[0]["error"] == "invalid_path"
assert prepare("link", intent(to=loc(1, "link/new.mp4")))[0]["error"] == "unsafe_path"
shared = call("/admin/libraries", "POST", {"name": "Overlap", "folders": ["/media/shared"]})["id"]
assert shared in prepare("shared", intent(to=loc(2, "one.mp4")))[0]["impact"]["affectedLibraries"]
foreign = call("/admin/libraries/" + shared + "/videos", "POST", {"fields": {"title": "Foreign"}, "locked": False})["id"]
edit("/videos/" + source + "/impact?targetId=" + foreign, status=404)
assert prepare("cancel", intent())[0]["state"] == "ready"
assert prepare("reserved", intent())[0]["error"] == "path_reserved"
edit("/file-operations", "POST", {"operationId": "cancel", "items": [intent("deleteFile")]}, status=409)
report("cancel", outcome="cancelled")
assert poll("cancel")[0]["state"] == "cancelled"
assert prepare("expiry", intent("deleteFile"))[0]["impact"]["lastAvailableVersion"]
# Advance the deadline only in the disposable container. The worker must recheck the untouched source.
subprocess.run(["docker", "exec", container, "python3", "-c", """
import sqlite3
with sqlite3.connect('/data/pacanido.sqlite') as db:
    db.execute("UPDATE editorOperations SET expires=unixepoch()-1 WHERE id='expiry'")
    db.execute("UPDATE editorItems SET due=0 WHERE operation='expiry'")
"""], check=True)
wait(lambda: poll("expiry")[0]["state"] == "expired")
assert not file()["missing"]
# Only shorten the settling delay in this fixture. Analysis and preview generation run normally.
subprocess.run(["docker", "exec", container, "python3", "-c", """
import sqlite3
with sqlite3.connect('/data/pacanido.sqlite') as db:
    db.execute("UPDATE files SET observed=observed-60")
"""], check=True)
preview = wait(lambda: video(source)["previewImages"], 120)[0]["id"]
assert edit("/previews/" + preview + "?size=320")
assert file()["sha256"] is None
call("/admin/plugins/org.pacanido.filenames/libraries/" + lib, "PUT", {"enabled": True}, status=204)
prefix = "/api/media/libraries/" + lib
play = lambda: call(prefix + "/files/" + fid + "/play", "POST", token=reader)
session = play()
progress = "/api/media/playback/" + session["sessionId"] + "/progress"
call(progress, "PUT", {"positionMs": 3000}, token=reader, status=204)
move = intent()
assert prepare("rename", move)[0]["state"] == "ready"
(media / "in/source.mp4").rename(media / "out/moved.mp4")
(media / "out/moved.en.srt").write_text("1\n00:00:00,000 --> 00:00:01,000\nCaption\n")
edit("/scan", "POST", status=202)
time.sleep(2)
assert len(edit("/files")["items"]) == 2 and not file()["missing"]
subprocess.run(["docker", "restart", container], check=True, stdout=subprocess.DEVNULL)
base = "http://" + subprocess.check_output(["docker", "port", container, "8080/tcp"], text=True).strip()
assert poll("rename")[0]["state"] == "ready"
report("rename")
assert poll("rename")[0]["state"] == "completed"
assert report("rename")["items"][0]["fileId"] == fid
assert prepare("rename", move)[0]["state"] == "completed"
assert file()["subtitles"][0]["language"] == "en" and file()["versionLabel"] == "Original"
assert file()["videoId"] == source and edit("/files/" + fid + "/content") == original
assert play()["positionMs"] == 3000
print("Reserved cross-folder move, SHA-256, subtitles, restart, duplicate copy and history passed.", flush=True)

output = subprocess.check_output(["docker", "exec", container, "ffmpeg", "-loglevel", "error", "-i", "/media/out/moved.mp4",
                                  "-t", "1", "-vf", "scale=-2:720", "-c:v", "libx264", "-threads", "1",
                                  "-movflags", "frag_keyframe+empty_moov", "-f", "mp4", "pipe:1"])
items = [{**intent("addVersion", name, loc(1, name + ".mp4")), "versionLabel": "720p"} for name in ("first", "next")]
assert all(i["state"] == "ready" for i in prepare("outputs", *items))
for name in ("first", "next"):
    report("outputs", name, digest=hashlib.sha256(output).hexdigest())
    (media / ("out/" + name + ".mp4")).write_bytes(output)
    result = poll("outputs")
assert all(i["state"] == "completed" for i in result), result
added = result[0]["fileId"]
assert file(added)["versionLabel"] == "720p" and len(video(source)["versions"]) == 3
assert prepare("delete", intent("deleteFile", id=added))[0]["state"] == "ready"
(media / "out").rename(media / "offline")
report("delete")
edit("/scan", "POST", status=202)
wait(lambda: not file(added)["available"])
assert edit("/file-operations/delete")["items"][0]["state"] == "pending" and not file(added)["missing"]
(media / "offline/first.mp4").unlink()
(media / "offline").rename(media / "out")
edit("/scan", "POST", status=202)
assert poll("delete")[0]["state"] == "completed"
assert file(added)["missing"] and file(added)["videoId"] == source
assert edit("/catalog")["total"] == 2
changes = edit('/changes?limit=500&cursor=' + str(snap["cursor"]))["items"]
assert any(c["id"] == fid and c["data"]["relativePath"] == "moved.mp4" for c in changes)
assert any(c["id"] == added and c["data"]["fileMissing"] for c in changes)

# Distinct owners and a locked target. A changed progress value invalidates the first confirmation.
providers = "/api/provider/libraries/" + lib
key2 = call("/admin/providers", "POST", {"name": "Other", "libraries": [{"id": lib, "writable": True}]})["token"]
for k, id in [(key, source), (key2, second)]:
    call(providers + "/videos/" + id, "PATCH", {"title": video(id)["fields"]["title"], "takeover": True, "locked": True},
         etag(video(id)), token=k, status=204)
playlist = prefix + "/playlists/" + call(prefix + "/playlists", "POST", {"name": "List"}, token=reader)["id"]
call(playlist + "/edits", "POST", {"operation": "append", "revision": 1, "videoId": source}, token=reader)
call(prefix + "/videos/" + source + "/feedback", "PATCH", {"favorite": True}, token=reader)
impact = lambda: edit("/videos/" + source + "/impact?targetId=" + second)
merge = lambda plan, status: edit("/videos/" + source + "/merge", "POST",
    {k: plan[k] for k in ("targetId", "targetRevision", "token")}, etag(plan), status=status)
plan = impact()
assert plan["counts"]["playlistEntries"] == 1 and plan["counts"]["progress"] == 1
call(progress, "PUT", {"positionMs": 4000}, token=reader, status=204)
merge(plan, 409)
merge(impact(), 200)
assert video(second)["owner"]["name"] == "Other" and video(second)["locked"]
assert len(video(second)["versions"]) == 4 and play()["positionMs"] == 4000
assert call(playlist, token=reader)["entries"][0]["videoId"] == second
assert call(prefix + "/videos/" + second + "/feedback", token=reader)["favorite"]
call("/admin/plugins/org.pacanido.filenames/libraries/" + lib, "PUT", {"enabled": False}, status=204)
plan = edit("/videos/" + second + "/impact")
assert plan["pluginsMayRematch"]
edit("/videos/" + second, "DELETE", headers={**etag(plan), "If-Impact-Match": "old"}, status=409)
edit("/videos/" + second, "DELETE", headers={**etag(plan), "If-Impact-Match": plan["token"]}, status=204)
assert (media / "out/moved.mp4").read_bytes() == original
# A wrong move must leave the old file identity on the original missing path.
wrong = {"itemId": "wrong", "kind": "move", "fileId": fid, "fileRevision": file()["revision"],
         "videoId": file()["videoId"], "from": loc(1, "moved.mp4"), "to": loc(0, "different.mp4")}
if wrong["videoId"]:
    wrong["videoRevision"] = video(wrong["videoId"])["revision"]
assert prepare("wrong", wrong)[0]["state"] == "ready"
(media / "out/moved.mp4").unlink()
(media / "in/different.mp4").write_bytes(original[::-1])
report("wrong", "wrong")
assert poll("wrong")[0]["error"] == "digest_mismatch"
assert file()["relativePath"] == "moved.mp4"
call("/api/logout", "POST", status=204)
call(cap, status=401)
print("Multiple outputs, unavailable share, missing file, sync, impact, merge and catalog deletion passed.")
