"""Validate the protocol guide against the OpenAPI schemas and shared sidecar definitions."""
import argparse
import json
import os
import re
import secrets
import subprocess
import sys
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

from jsonschema import Draft202012Validator
from referencing import Registry, Resource
from referencing.jsonschema import DRAFT202012

contracts = Path(__file__).resolve().parents[1] / "contracts"
spec = json.loads((contracts / "metadata-source-v1.json").read_text())
sidecar = json.loads((contracts / "sidecar-v1.schema.json").read_text())
base = "https://example.test/contracts/"
registry = Registry().with_resources([
    (base + "metadata-source-v1.json", Resource(spec, DRAFT202012)),
    (base + "sidecar-v1.schema.json", Resource.from_contents(sidecar)),
    (sidecar["$id"], Resource.from_contents(sidecar)),
])

def validator_for(name):
    schema = {"$ref": base + "metadata-source-v1.json#/components/schemas/" + name}
    return Draft202012Validator(schema, registry=registry)


example = contracts.parent / "examples/metadata-source"
fixture = json.loads((example / "fixture.json").read_text())
guide = (contracts / "metadata-source-v1.md").read_text()
examples = [json.loads(body) for body in re.findall(r"```json\n(.*?)\n```", guide, re.S)]
names = [
    "Capabilities", "Lookup", "Match",  # Two-endpoint quick start
    "Capabilities", "Lookup", "Match", "BatchLookup", "BatchResponse", "Search", "Page", "Catalog", "Page",
    "Sync", "SyncPage", "SyncPage", "SyncPage", "HashIndexRecord", "VideoFetch",
]
assert len(examples) == len(names)
for name, payload in zip(names, examples):
    validator = validator_for(name)
    validator.validate(payload)
    assert not validator.is_valid({})
    if name == "Lookup":
        assert payload["hashes"] == {"oshash": fixture["hashes"]["oshash"]}
    if name == "Match":
        assert payload["document"]["versions"][0]["hashes"] == {"oshash": fixture["hashes"]["oshash"]}
# A video may have no file version. A lookup match and a version always carry a hash.
announced = {"schemaVersion": "1", "video": fixture["videoWithoutVersion"], "versions": []}
validator_for("SyncVideo").validate(announced)
validator_for("Page").validate({"items": [announced]})
validator_for("SyncPage").validate({"mode": "snapshot", "items": [announced], "deleted": [], "checkpoint": "r1"})
assert not validator_for("Match").is_valid({"confidence": "exact", "document": announced})
assert not validator_for("SyncVideo").is_valid(dict(announced, versions=[{"id": "v1", "hashes": {}}]))
# An index version may state its confidence. Without it the version is exact.
indexed = {"id": "signal", "versions": [{"id": "320", "hashes": fixture["hashes"]}]}
validator_for("HashIndexRecord").validate(indexed)
for confidence in ("exact", "probable"):
    validator_for("HashIndexRecord").validate({"id": "signal", "versions": [dict(indexed["versions"][0], confidence=confidence)]})
assert not validator_for("HashIndexRecord").is_valid({"id": "signal", "versions": [dict(indexed["versions"][0], confidence="likely")]})
# Release date filters are opt-in, only for videos, and contain only the two inclusive ends.
day = {"publishedFrom": "2026-02-28", "publishedTo": "2026-02-28"}
validator_for("Capabilities").validate(dict(examples[0], capabilities=["search"], collections=["videos"], filters={"videos": ["publishedOn"]}))
validator_for("Search").validate({"collection": "videos", "limit": 1, "query": "Signal", "filters": {"publishedTo": "2026-02-28"}})
for invalid in ({}, {"publishedOn": "2026-02-28"}, {"publishedFrom": "28.02.2026"}, dict(day, rating=1)):
    assert not validator_for("Catalog").is_valid({"collection": "videos", "limit": 1, "filters": invalid}), invalid
assert not validator_for("Catalog").is_valid({"collection": "people", "limit": 1, "filters": day})
print("Metadata source v1 examples passed.")


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def fixture_hashes(info):
    # A sync-only service need not declare lookup algorithms. Keep the full fixture in that case.
    algorithms = info.get("hashAlgorithms") or fixture["hashes"]
    return {k: v for k, v in fixture["hashes"].items() if k in algorithms}


for algorithm in ("oshash", "sha256"):
    assert fixture_hashes({"hashAlgorithms": [algorithm]}) == {algorithm: fixture["hashes"][algorithm]}
assert fixture_hashes({}) == fixture["hashes"]


def conform(url, key):
    parsed = urlsplit(url)
    assert parsed.scheme == "https" or (parsed.scheme == "http" and parsed.hostname in ("localhost", "127.0.0.1", "::1"))
    assert parsed.hostname and not (parsed.username or parsed.password or parsed.query or parsed.fragment)
    client = build_opener(NoRedirect)

    def call(path, schema=None, data=None, expected=(200,), credential=key, limit=2 * 1024 * 1024):
        headers = {"Content-Type": "application/json"}
        if credential:
            headers["Authorization"] = "Bearer " + credential
        request = Request(url.rstrip("/") + "/v1/" + path, json.dumps(data).encode() if data else None, headers)
        try:
            response = client.open(request, timeout=20)
        except HTTPError as error:
            response = error
        with response:
            assert response.status in expected, (path, response.status)
            if response.status != 200:
                return
            body = response.read(limit + 1)
            assert len(body) <= limit
            if schema is None:
                assert response.headers.get_content_type() in ("image/jpeg", "image/png", "image/webp") and body
                return
            value = json.loads(body)
            validator_for(schema).validate(value)
            return value

    info = call("capabilities", "Capabilities", limit=65536)
    assert info["authentication"] == ("bearer" if key else "none")
    features = info["capabilities"]
    if key:
        call("capabilities", credential=None, expected=(401, 403))
    hashes = fixture_hashes(info)
    if "hashLookup" in features:
        known = {"hashes": hashes}
        missing = {"hashes": {k: "0" * len(v) for k, v in hashes.items()}}
        match = call("lookup", "Match", known)
        assert match["document"]["versions"][0]["hashes"].items() <= hashes.items()
        call("lookup", data=missing, expected=(404,))
        if key:
            call("lookup", data=known, credential=None, expected=(401, 403))
        if "artwork" in features:
            images = match["document"]["previewImages"]
            token = images[0]["path"]
            assert re.fullmatch("[a-zA-Z0-9_-]{1,128}", token)
            call("artwork/" + token, limit=16 * 1024 * 1024)
            if key:
                call("artwork/" + token, credential=None, expected=(401, 403))
        if "batchLookup" in features:
            size = info["maxBatchSize"]
            body = {"items": [{"id": i, **(known if i % 2 else missing)} for i in range(size)]}
            validator_for("BatchLookup").validate(body)
            results = call("lookup/batch", "BatchResponse", body, limit=8 * 1024 * 1024)["results"]
            assert sorted(r["id"] for r in results) == list(range(size))
            for result in results:
                assert result["status"] == ("match" if result["id"] % 2 else "missing")
                if result["status"] == "match":
                    assert result["match"]["document"]["versions"][0]["hashes"].items() <= hashes.items()
            call("lookup/batch", data={"items": body["items"] + [{"id": size, **missing}]}, expected=(400, 413))
    for op in ("catalog", "search"):
        if op not in features:
            continue
        for collection in set(info["collections"]) & {"people", "studios", "videos"}:
            body = {"collection": collection, "limit": 1}
            if op == "search":
                body["query"] = "Signal"
            validator_for(op.title()).validate(body)
            first = call(op, "Page", body)
            assert len(first["items"]) == 1
            if collection == "videos":
                assert first["items"][0]["video"]["id"] == "signal"
                if op == "catalog":
                    # Videos with and without a file version share the catalog.
                    second = call(op, "Page", dict(body, cursor=first["nextCursor"]))["items"][0]
                    assert second["video"] == fixture["videoWithoutVersion"] and second["versions"] == []
                else:
                    found = call(op, "Page", dict(body, query="Relay"))["items"]
                    assert [item["video"]["id"] for item in found] == ["relay"] and found[0]["versions"] == []
            elif op == "search":
                assert "signal" in first["items"][0]["name"].casefold()
            elif collection == "people":
                second = call(op, "Page", dict(body, cursor=first["nextCursor"]))
                assert len(second["items"]) == 1 and second["items"][0]["id"] != first["items"][0]["id"]
            if collection == "videos" and "publishedOn" in info.get("filters", {}).get("videos", []):
                # Inclusive ends, open ends and paging with a filter; fixture videos have different release dates.
                signal, relay = fixture["video"]["publishedOn"], fixture["videoWithoutVersion"]["publishedOn"]
                def dated(filters, query=None, cursor=None):
                    request = dict(body, limit=10, filters=filters)
                    if op == "search":
                        request["query"] = query or ""
                    if cursor:
                        request["cursor"] = cursor
                    validator_for(op.title()).validate(request)
                    return call(op, "Page", request)
                term = "Signal" if op == "search" else None
                found = dated({"publishedFrom": signal, "publishedTo": signal}, term)
                assert [item["video"]["id"] for item in found["items"]] == ["signal"] and "nextCursor" not in found
                if op == "catalog":
                    assert [i["video"]["id"] for i in dated({"publishedFrom": relay})["items"]] == ["relay"]
                    assert [i["video"]["id"] for i in dated({"publishedTo": relay})["items"]] == ["signal", "relay"]
                    assert dated({"publishedFrom": "1900-01-01", "publishedTo": "1900-01-01"})["items"] == []
                else:
                    assert dated({"publishedFrom": relay}, "Signal")["items"] == []
                for invalid in ({"publishedFrom": relay, "publishedTo": signal}, {"publishedFrom": "2026-02-30"}, {"rating": 5}):
                    request = dict(body, filters=invalid)
                    call(op, data=request, expected=(400,))
    if "sync" in features:
        for collection in set(info["syncCollections"]) & {"people", "studios", "videos", "hashIndex"}:
            body = {"collection": collection, "limit": 1}
            validator_for("Sync").validate(body)
            if key:
                call("sync", data=body, credential=None, expected=(401, 403))
            records = {}
            while True:
                page = call("sync", "SyncPage", body, limit=8 * 1024 * 1024)
                assert page["mode"] == "snapshot" and len(page["items"]) <= 1
                for item in page["items"]:
                    entry = item["video"] if collection == "videos" else item
                    assert entry["id"] not in records
                    records[entry["id"]] = item
                if "checkpoint" in page:
                    break
                assert page["items"] and len(records) < 10 and page["nextCursor"] != body.get("cursor")
                body["cursor"] = page["nextCursor"]
            if collection == "hashIndex":
                index = records["signal"]
                validator_for("HashIndexRecord").validate(index)
                assert index["versions"][0]["hashes"] == hashes
                assert index["versions"][0].get("confidence", "exact") in ("exact", "probable")
                assert not records.get("relay", {}).get("versions")
                if "videoFetch" in features:
                    fetch = {"id": "signal"}
                    validator_for("VideoFetch").validate(fetch)
                    if key:
                        call("video", data=fetch, credential=None, expected=(401, 403))
                    doc = call("video", "SyncVideo", fetch, limit=8 * 1024 * 1024)
                    assert doc["video"]["id"] == index["id"]
                    assert {v["id"]: v["hashes"] for v in doc["versions"]} == {v["id"]: v["hashes"] for v in index["versions"]}
                    call("video", data={"id": "unknown-fixture-id"}, expected=(404,))
                    call("video", data=dict(fetch, hashes=hashes), expected=(400,))
            elif collection == "videos":
                assert records["signal"]["versions"][0]["hashes"] == hashes
                assert records["relay"]["video"] == fixture["videoWithoutVersion"] and records["relay"]["versions"] == []
            else:
                assert set(records) == {item["id"] for item in fixture[collection]}
            delta = call("sync", "SyncPage", dict(body, cursor=page["checkpoint"]))
            assert delta["mode"] == "changes" and not delta["items"] and not delta["deleted"] and delta["checkpoint"]
            call("sync", data=dict(body, cursor="expired-fixture-cursor"), expected=(410,))
    print("Source conformance passed for", info["authentication"], features)


parser = argparse.ArgumentParser(description="Check a source serving the Signal fixture, or run the bundled example.")
parser.add_argument("--url")
args = parser.parse_args()
if args.url:
    conform(args.url, os.environ.get("METADATA_SOURCE_KEY"))
else:
    for secret in ("", secrets.token_hex(24)):
        process = subprocess.Popen([sys.executable, str(example / "service.py"), "--port", "0"],
                                   env=dict(os.environ, METADATA_SOURCE_KEY=secret), stdout=subprocess.PIPE, text=True)
        try:
            conform(process.stdout.readline().strip(), secret)
        finally:
            process.terminate()
            process.wait(timeout=10)
