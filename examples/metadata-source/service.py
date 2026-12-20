"""Small, independent metadata source using only Python's standard library."""
import argparse
import datetime
import hmac
import json
import os
import re
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

here = Path(__file__).resolve().parent
fixture = json.loads((here / "fixture.json").read_text())
artwork = here.parents[1] / "samples/library/artwork"
images = {"signal": ("image/jpeg", "signal.jpg"), "operator": ("image/png", "operator.png")}
key = os.environ.get("METADATA_SOURCE_KEY")
capabilities = {"name": "Signal archive", "apiVersion": "1", "authentication": "bearer" if key else "none",
                "profiles": ["*"], "capabilities": ["hashLookup", "batchLookup", "catalog", "search", "artwork", "sync", "videoFetch"],
                "hashAlgorithms": ["oshash", "sha256"], "maxBatchSize": 50, "collections": ["people", "studios", "videos"],
                "syncCollections": ["people", "studios", "videos", "hashIndex"], "filters": {"videos": ["publishedOn"]}}


def lookup(hashes):
    if not isinstance(hashes, dict) or not hashes:
        raise ValueError()
    for name, value in hashes.items():
        pattern = {"oshash": "[0-9a-f]{16}", "sha256": "[0-9a-f]{64}"}[name]
        if not re.fullmatch(pattern, value):
            raise ValueError()
    if not hashes.items() <= fixture["hashes"].items():
        return None
    return {"confidence": "exact", "document": {
        "schemaVersion": "1", "video": fixture["video"], "versions": [{"hashes": hashes}],
        "people": fixture["people"][:1], "credits": [{"videoId": "signal", "personId": "p1", "role": "Director"}],
        "studios": fixture["studios"], "associatedIds": ["s1"], "previewImages": fixture["previewImages"]}}


def batch(items):
    if not isinstance(items, list) or not 1 <= len(items) <= capabilities["maxBatchSize"]:
        raise ValueError()
    results = {}
    for item in items:
        index = item["id"]
        if type(index) is not int or not 0 <= index < 100 or index in results:
            raise ValueError()
        try:
            match = lookup(item["hashes"])
            results[index] = {"id": index, "status": "match", "match": match} if match else {"id": index, "status": "missing"}
        except (KeyError, TypeError, ValueError):
            results[index] = {"id": index, "status": "error"}
    return {"results": list(reversed(results.values()))}


def collection_items(collection):
    if collection == "hashIndex":
        return [{"id": fixture["video"]["id"], "versions": [{"id": "320", "hashes": fixture["hashes"], "confidence": "exact"}]}]
    if collection != "videos":
        return fixture[collection]
    doc = lookup(fixture["hashes"])["document"]
    doc["versions"][0]["id"] = "320"
    # Published before anyone has a file of it: found by title, matched by no hash and absent from the index.
    announced = fixture["videoWithoutVersion"]
    return [doc, {"schemaVersion": "1", "video": announced, "versions": [],
                  "people": fixture["people"][1:], "credits": [{"videoId": announced["id"], "personId": "p2", "role": "Actor"}],
                  "studios": fixture["studios"], "associatedIds": ["s1"]}]


def day(value):
    """Return a yyyy-MM-dd date unchanged, or raise ValueError."""
    if not isinstance(value, str) or not re.fullmatch("[0-9]{4}-[0-9]{2}-[0-9]{2}", value):
        raise ValueError()
    datetime.date.fromisoformat(value)
    return value


def published_range(collection, filters):
    """Validate the optional release date filter. Both ends are inclusive and either can be left open."""
    if filters is None:
        return None
    allowed = {"publishedFrom", "publishedTo"}
    if not isinstance(filters, dict) or not filters or not set(filters) <= allowed \
            or "publishedOn" not in capabilities["filters"].get(collection, []):
        raise ValueError()
    first, last = day(filters.get("publishedFrom", "0001-01-01")), day(filters.get("publishedTo", "9999-12-31"))
    if first > last:
        raise ValueError()
    return first, last


def page(body, search):
    collection = body["collection"]
    query = body["query"].strip().casefold() if search else ""
    if collection not in capabilities["collections"] or (search and not query) or len(query) > 200:
        raise ValueError()
    limit, start = body["limit"], int(body.get("cursor", "0"))
    if start < 0 or type(limit) is not int or not 1 <= limit <= 100:
        raise ValueError()
    dates = published_range(collection, body.get("filters"))
    records = [r for r in collection_items(collection)
               if query in (r["video"]["title"] if collection == "videos" else r["name"]).casefold()
               and (dates is None or dates[0] <= r["video"].get("publishedOn", "") <= dates[1])]
    result = {"items": records[start:start + limit]}
    if start + limit < len(records):
        result["nextCursor"] = str(start + limit)
    return result


def sync(body):
    collection, limit = body["collection"], body["limit"]
    if collection not in capabilities["syncCollections"] or type(limit) is not int or not 1 <= limit <= 100:
        raise ValueError()
    records = collection_items(collection)
    # The fixture never changes. A real service pins a revision until the final page.
    cursor = body.get("cursor")
    checkpoint = collection + "-rev1"
    if cursor == checkpoint:
        return {"mode": "changes", "items": [], "deleted": [], "checkpoint": checkpoint}
    start = 0
    if cursor is not None:
        if not isinstance(cursor, str) or not re.fullmatch(checkpoint + "-[0-9]{1,6}", cursor):
            return None
        start = int(cursor.rsplit("-", 1)[1])
        if not 0 < start < len(records):
            return None
    result = {"mode": "snapshot", "items": records[start:start + limit], "deleted": []}
    if start + limit < len(records):
        result["nextCursor"] = checkpoint + "-" + str(start + limit)
    else:
        result["checkpoint"] = checkpoint
    return result


class Service(BaseHTTPRequestHandler):
    def reply(self, body, status=200, mime="application/json"):
        data = body if isinstance(body, bytes) else json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def authorized(self):
        if not key or hmac.compare_digest(self.headers.get("Authorization", "").encode(), ("Bearer " + key).encode()):
            return True
        self.reply({}, 401)
        return False

    def do_GET(self):
        if not self.authorized():
            return
        if self.path == "/v1/capabilities":
            return self.reply(capabilities)
        prefix = "/v1/artwork/"
        token = self.path[len(prefix):]
        if self.path.startswith(prefix) and token in images:
            mime, name = images[token]
            return self.reply((artwork / name).read_bytes(), mime=mime)
        self.reply({}, 404)

    def do_POST(self):
        if not self.authorized():
            return
        try:
            length = int(self.headers["Content-Length"])
            if not 0 < length <= 65536:
                return self.reply({}, 413)
            body = json.loads(self.rfile.read(length))
            if self.path == "/v1/video":
                if not isinstance(body, dict) or set(body) != {"id"} or not isinstance(body["id"], str) or not 1 <= len(body["id"]) <= 200:
                    return self.reply({}, 400)
                found = [doc for doc in collection_items("videos") if doc["video"]["id"] == body["id"]]
                return self.reply(found[0] if found else {}, 200 if found else 404)
            if self.path == "/v1/lookup":
                match = lookup(body["hashes"])
                return self.reply(match or {}, 200 if match else 404)
            if self.path == "/v1/lookup/batch":
                return self.reply(batch(body["items"]))
            if self.path == "/v1/sync":
                result = sync(body)
                return self.reply(result or {}, 200 if result else 410)
            if self.path in ("/v1/catalog", "/v1/search"):
                return self.reply(page(body, self.path == "/v1/search"))
            self.reply({}, 404)
        except (KeyError, TypeError, ValueError, AttributeError):
            self.reply({}, 400)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=8787)
    with ThreadingHTTPServer(("127.0.0.1", parser.parse_args().port), Service) as server:
        print(f"http://127.0.0.1:{server.server_port}/", flush=True)
        server.serve_forever()
