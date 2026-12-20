"""Loopback Metadata Source for the acceptance tests. It reads the bundled two-version sample."""
import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.request import Request, urlopen


def api(base, path, method="GET", body=None, token=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = json.dumps(body).encode() if body is not None else None
    with urlopen(Request(base + path, data=data, headers=headers, method=method), timeout=15) as response:
        raw = response.read()
        return json.loads(raw) if raw else None


def wait_for(predicate, seconds=150):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(.25)
    raise AssertionError("Timed out waiting for the sample files")


def match_sample(base, library, admin, token, endpoint="http://127.0.0.1:19091"):
    api(base, "/admin/metadata-sources", "POST",
        {"endpoint": endpoint, "libraries": [library], "matchMode": "remote"}, admin)
    prefix = "/api/provider/libraries/" + library

    def matched():
        files = api(base, prefix + "/files", token=token)
        if len(files) == 2 and all(f["analysisStatus"] == "ready" and f["videoId"] for f in files):
            if files[0]["videoId"] == files[1]["videoId"]:
                return files[0]["videoId"]

    try:
        return wait_for(matched)
    except AssertionError:
        print(api(base, prefix + "/files", token=token))
        print(api(base, "/admin/libraries/" + library + "/files", token=admin))
        raise


class Sample(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def send(self, value, status=200, mime="application/json"):
        raw = value if isinstance(value, bytes) else json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):
        if self.path.endswith("/v1/capabilities"):
            profile = "org.pacanido.ids" if self.path.startswith("/ids/") else "org.pacanido.standard"
            return self.send(dict(name="Signal archive", apiVersion="1", authentication="none",
                                  profiles=[profile], capabilities=["hashLookup", "artwork", "catalog"],
                                  collections=["people", "studios"], hashAlgorithms=["oshash"]))
        if self.path == "/v1/artwork/signal":
            return self.send((self.server.media / "artwork/signal.jpg").read_bytes(), mime="image/jpeg")
        if self.path == "/v1/artwork/operator":
            return self.send((self.server.media / "artwork/operator.png").read_bytes(), mime="image/png")
        self.send({}, 404)

    def do_POST(self):
        if self.path not in ("/v1/lookup", "/ids/v1/lookup", "/v1/catalog", "/ids/v1/catalog"):
            return self.send({}, 404)
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        sample = json.loads((self.server.media / "signal.pacanido.json").read_text())
        hashes = body.get("hashes", sample["versions"][0]["hashes"])
        version = next((v for v in sample["versions"] if hashes["oshash"] == v["hashes"]["oshash"]), None)
        if version is None:
            return self.send({}, 404)
        doc = dict(schemaVersion="1", profileId=sample["profileId"], profileRevision=1,
                   video=dict(sample["video"], alternativeTitles=["Hafen", "Hafen, Berlin"]),
                   versions=[dict(hashes=hashes, versionLabel=version["versionLabel"])],
                   people=[dict(id="p1", name="Signal director", portrait="operator", externalId1="00042",
                                customBoolean1=False, customInteger1=0, alternativeNames=["Star", "Star II"],
                                handle="@signal", birthDate="1980-04-03", description="Creator of Signal study.",
                                websiteUrl="https://example.org/", customSocialUrl3="https://social.example.org/signal")],
                   credits=sample["credits"], studios=[dict(id="s1", name="Signal Studio", alternativeNames=["Sun", "Sunrise"])],
                   associatedIds=["s1"], previewImages=[dict(id="cover", path="signal")])
        if self.path.startswith("/ids/"):
            people = [dict(id="a", name="Same name", externalId1="00042", externalId2="AbC"),
                      dict(id="b", name="Same name", externalId1="42", externalId2="abc"),
                      dict(id="c", name="Literal null", externalId1="null"), dict(id="d", name="Without ID")]
            doc = dict(schemaVersion="1", profileId="org.pacanido.ids", video=dict(id="v1", title="IDs"),
                       versions=doc["versions"], people=people,
                       credits=[dict(videoId="v1", personId=p["id"], role="Actor") for p in people],
                       studios=[dict(id="s1", name="External source", externalId1="00042")],
                       categories=[dict(id="c1", name="External category", externalId1="00042")],
                       associatedIds=["s1", "c1"])
        if self.path.endswith("/catalog"):
            return self.send(dict(items=doc[body["collection"]][:body["limit"]]))
        self.send(dict(confidence="exact", document=doc))


if __name__ == "__main__":
    with ThreadingHTTPServer(("127.0.0.1", 19091), Sample) as server:
        server.media = Path("/media")
        server.serve_forever()
