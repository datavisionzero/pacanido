"""Upgrade a disposable 0.5.1 installation and verify the source and viewer data on restart."""
import hashlib
import json
import os
import secrets
import sqlite3
import subprocess
import sys
import tempfile
import time
from contextlib import closing
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen

# The public 0.5.1 multi-platform image creates the actual schema, indexes and triggers.
previous = "ghcr.io/datavisionzero/pacanido@sha256:a99821c240f7a9750f4750aa74e2274a07fe4b7d7995300e9efe91f0022f5b01"
image = sys.argv[1]
password = secrets.token_urlsafe(32)
api_key = secrets.token_urlsafe(32)
internal_token = secrets.token_urlsafe(32)
endpoint = "https://example.invalid/api/"
source = "org.pacanido.remote.test"
names = "org.pacanido.filenames"
package = "org.example.retired"


def docker(*args, stdin=None):
    return subprocess.run(["docker", *args], input=stdin, text=True, stdout=subprocess.PIPE, check=True).stdout.strip()


def seed(db):
    assert db.execute("PRAGMA user_version").fetchone() == (27,)
    db.execute("PRAGMA foreign_keys=ON")
    db.execute("UPDATE worker SET paused=1")
    user, = db.execute("SELECT id FROM users WHERE admin").fetchone()
    db.execute("INSERT INTO libraries(id,name,scanInterval) VALUES('lib','Library',2147483647)")
    db.execute("INSERT INTO folders(id,library,path,removed) VALUES('folder','lib','/media/offline',1)")
    for priority, (id, provider) in enumerate([(package, "retired"), (source, "api"), (names, "names")], 1):
        digest = hashlib.sha256(internal_token.encode()).hexdigest() if id == source else secrets.token_hex(32)
        db.execute("INSERT INTO providers(id,name,token) VALUES(?,?,?)", (provider, id, digest))
        db.execute("INSERT INTO providerAccess VALUES(?,'lib',1)", (provider,))
        db.execute("INSERT INTO plugins(id,provider,version,name,settings,recheckDays) VALUES(?,?,'1.0',?,?,7)",
                   (id, provider, id, json.dumps({"apiKey": api_key} if id == source else {})))
        db.execute("""INSERT INTO libraryPlugins(library,plugin,priority,settings,matchMode,matchGeneration)
                      VALUES('lib',?,?,?,?,'generation')""",
                   (id, priority, json.dumps({"template": "folderTitle"} if id == names else {}),
                    "index" if id == source else "remote"))
        db.execute("INSERT INTO videos(id,library,title,createdAt,owner) VALUES(?,'lib',?,'2026-01-01',?)",
                   (provider, provider, provider))
        db.execute("""INSERT INTO files(id,folder,rel,size,modified,observed,video)
                      VALUES(?,'folder',?,100,1,1,?)""", (provider + "-file", provider + ".mp4", provider))
        db.execute("""INSERT INTO pluginMatches(plugin,file,state,video,at,confidence)
                      VALUES(?,?,'applied',?,1,'probable')""", (id, provider + "-file", provider))
    connection = {"Endpoint": endpoint, "Capabilities": {
        "ApiVersion": "1", "Name": "Share", "Authentication": "bearer", "Profiles": ["*"],
        "Capabilities": ["hashLookup", "sync", "videoFetch"], "HashAlgorithms": ["oshash"],
        "SyncCollections": ["hashIndex"]}}
    db.execute("INSERT INTO pluginMatches(plugin,file,state,at) VALUES(?,'retired-file','outranked',1)", (source,))
    db.execute("INSERT INTO metadataSources VALUES(?,?)", (source, json.dumps(connection)))
    db.execute("""INSERT INTO sourceSync(id,library,plugin,collection,images,intervalMinutes,state,checkpoint)
                  VALUES(1,'lib',?,'hashIndex',0,15,'paused','checkpoint')""", (source,))
    db.execute("INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) VALUES(1,1,0,'remote',10)")
    db.execute("INSERT INTO sourceHashes VALUES(1,'version','oshash','0123456789abcdef')")
    db.execute("INSERT INTO sourceLinks VALUES('lib',?,'videos','remote','Share',NULL,'api')", (source,))
    db.execute("INSERT INTO sharePins VALUES('lib',?,'share',?)", (source, endpoint))
    db.execute("""INSERT INTO metashare(library,plugin,share,member,endpoint,generation,profile,revision,rules,cursor,due)
                  VALUES('lib',?,'share','member',?,'binding','profile',3,'{}','cursor',NULL)""", (source, endpoint))
    db.execute("""INSERT INTO shareRecords(library,plugin,kind,target,remote,state,appliedRevision)
                  VALUES('lib',?,'videos','api','remote','current',4)""", (source,))
    db.execute("""INSERT INTO observationGrants(library,plugin,token,endpoint,permission,due)
                  VALUES('lib',?,'grant',?,'confirm',2147483647)""", (source, endpoint))
    db.execute("""INSERT INTO profiles(id,owner,name,definition,revision,source,origin)
                  VALUES('profile','retired','Legacy','{"labels":{}}',3,'plugin',?)""", (package,))
    db.execute("UPDATE libraries SET profile='profile' WHERE id='lib'")
    db.execute("INSERT INTO pluginTasks(plugin,name) VALUES(?,'job')", (package,))
    db.execute("INSERT INTO fileHashes(file,algorithm,value) VALUES('retired-file','custom','value')")
    db.execute("INSERT INTO serverSettings VALUES('pluginRepositories','[]')")
    db.execute("INSERT INTO feedback(user,subject,favorite,rating) VALUES(?,'retired',1,5)", (user,))
    db.execute("INSERT INTO playlists VALUES('playlist',?,'lib','Watch',1)", (user,))
    db.execute("INSERT INTO entries VALUES('entry','playlist','retired',1)")
    db.execute("INSERT INTO progress(user,file,positionMs) VALUES(?,'retired-file',321)", (user,))
    db.commit()
    assert not db.execute("PRAGMA foreign_key_check").fetchall()
    return db.execute("SELECT max(seq) FROM changes").fetchone()[0]


def check_server(mount):
    server = docker("run", "-d", "-p", "127.0.0.1::8080", *mount, image)
    try:
        base = "http://" + docker("port", server, "8080/tcp")
        for _ in range(90):
            try:
                with urlopen(base + "/api/discovery", timeout=2):
                    break
            except OSError:
                if docker("inspect", "-f", "{{.State.Running}}", server) != "true":
                    raise RuntimeError(docker("logs", "--tail", "20", server))
                time.sleep(0.5)
        body = json.dumps({"username": "operator", "password": password}).encode()
        with urlopen(Request(base + "/api/login", body, {"Content-Type": "application/json"}), timeout=10) as response:
            token = json.load(response)["token"]
        request = Request(base + "/admin/metadata-sources", headers={"Authorization": "Bearer " + token})
        with urlopen(request, timeout=10) as response:
            data = response.read()
        assert api_key.encode() not in data
        sources = {item["id"]: item for item in json.loads(data)["sources"]}
        assert set(sources) == {source, names} and sources[names]["builtin"]
        assert sources[source]["libraryModes"] == {"lib": "index"}
        assert sources[source]["connection"]["endpoint"] == endpoint and sources[source]["recheckDays"] == 7
        # A previous internal provider identity cannot authenticate or be made into an external key.
        for path, method, credential, expected in [
            ("/api/provider/libraries", "GET", internal_token, 401),
            ("/admin/providers/api/rotate", "POST", token, 404),
            ("/admin/providers/api/enabled", "PUT", token, 404),
            ("/admin/libraries/lib/grants/provider/api", "PUT", token, 404)
        ]:
            headers = {"Authorization": "Bearer " + credential, "Content-Type": "application/json"}
            body = b'{"enabled":true}' if method == "PUT" else None
            try:
                with urlopen(Request(base + path, body, headers, method=method), timeout=10):
                    raise AssertionError("Unexpected access to " + path)
            except HTTPError as error:
                assert error.code == expected, (path, error.code)
                error.close()
    finally:
        docker("stop", "-t", "5", server)
        docker("rm", "-v", server)


def verify(db, previous_seq):
    assert db.execute("PRAGMA user_version").fetchone()[0] >= 28
    assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
    assert not db.execute("PRAGMA foreign_key_check").fetchall()
    assert not db.execute("""SELECT name FROM sqlite_master WHERE name LIKE '%plugin%'
                             OR name IN ('fileHashes','serverSettings')""").fetchall()
    assert not db.execute("SELECT 1 FROM providers WHERE id='retired'").fetchall()
    assert not db.execute("SELECT 1 FROM sourceMatches WHERE file='retired-file'").fetchall()
    assert db.execute("SELECT id,owner FROM videos ORDER BY id").fetchall() == [
        ("api", "api"), ("names", "names"), ("retired", None)]
    assert db.execute("SELECT video FROM files WHERE id='retired-file'").fetchone() == ("retired",)
    assert db.execute("SELECT video FROM entries").fetchone() == ("retired",)
    assert db.execute("SELECT favorite,rating FROM feedback WHERE subject='retired'").fetchone() == (1, 5)
    assert db.execute("SELECT positionMs FROM progress WHERE file='retired-file'").fetchone() == (321,)
    assert db.execute("""SELECT p.id,p.source,p.origin,p.owner,p.revision,p.definition FROM profiles p
                         JOIN libraries l ON p.id=l.profile""").fetchone() == ("profile", "admin", None, None, 3, '{"labels":{}}')
    assert db.execute("SELECT apiKey FROM catalogSources WHERE id=?", (source,)).fetchone() == (api_key,)
    assert db.execute("SELECT priority,matchGeneration FROM librarySources WHERE sourceId=?", (source,)).fetchone() == (2, "generation")
    assert db.execute("SELECT json_extract(settings,'$.template') FROM librarySources WHERE sourceId=?", (names,)).fetchone() == ("folderTitle",)
    assert db.execute("SELECT sourceId,checkpoint,intervalMinutes FROM sourceSync").fetchone() == (source, "checkpoint", 15)
    assert db.execute("SELECT value FROM sourceHashes").fetchone() == ("0123456789abcdef",)
    assert db.execute("SELECT sourceId,video FROM sourceLinks").fetchone() == (source, "api")
    assert db.execute("SELECT sourceId,share FROM sharePins").fetchone() == (source, "share")
    assert db.execute("SELECT sourceId,cursor FROM metashare").fetchone() == (source, "cursor")
    assert db.execute("SELECT sourceId,appliedRevision FROM shareRecords").fetchone() == (source, 4)
    assert db.execute("SELECT sourceId,token FROM observationGrants").fetchone() == (source, "grant")
    assert db.execute("SELECT horizon FROM journal WHERE library='lib'").fetchone()[0] > previous_seq
    projections = {id: json.loads(data) for id, data in db.execute("SELECT id,data FROM changes WHERE kind='videos' ORDER BY seq")}
    assert projections["retired"]["owner"] is None and projections["names"]["generated"]
    assert projections["api"]["owner"]["kind"] == "source" and projections["api"]["matchConfidence"] == "probable"


with tempfile.TemporaryDirectory() as temp:
    root = Path(temp)
    mount = ["--user", f"{os.getuid()}:{os.getgid()}", "-v", temp + ":/data"]
    docker("run", "--rm", "-i", "--network", "none", *mount, previous, "create-admin", "operator", stdin=password + "\n")
    database = root / "pacanido.sqlite"
    with closing(sqlite3.connect(database)) as db:
        previous_seq = seed(db)
    sentinels = [root / "plugins/.pending" / package / "plugin.json", root / "plugin-data" / package / "settings"]
    for file in sentinels:
        file.parent.mkdir(parents=True)
        file.write_text("untouched")
    # Only access SQLite from the host once the container has released its WAL.
    for _ in range(2):
        check_server(mount)
        with closing(sqlite3.connect(database)) as db:
            verify(db, previous_seq)
        assert all(file.read_text() == "untouched" for file in sentinels)
    backup, = root.glob("before-schema-*.sqlite")
    with closing(sqlite3.connect(backup)) as db:
        assert db.execute("PRAGMA user_version").fetchone() == (27,)
        assert db.execute("SELECT count(*) FROM plugins").fetchone() == (3,)
        assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
print("0.5.1 upgrade, source credentials, bindings, cache, catalog, viewer data, backup and restart passed.")
