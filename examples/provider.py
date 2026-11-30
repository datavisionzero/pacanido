"""Import the bundled Signal study clip using the public provider API."""
import argparse
import json
import os
import time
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


def import_sample(base, library, token):
    doc = json.loads((Path(__file__).resolve().parents[1] / "samples/library/signal.pacanido.json").read_text())
    prefix = "/api/provider/libraries/" + library
    profile = doc["providerProfileId"]
    api(base, prefix + "/profiles/" + profile, "PUT", {"labels": {"Video.title": "Title"}}, token)
    api(base, prefix + "/profile", "PUT", {"providerProfileId": profile}, token)
    files = []
    for version in doc["versions"]:
        deadline = time.monotonic() + 150
        while time.monotonic() < deadline:
            matches = api(base, prefix + "/files?oshash=" + version["hashes"]["oshash"], token=token)
            if len(matches) == 1 and matches[0]["analysisStatus"] == "ready":
                break
            time.sleep(1)
        else:
            raise RuntimeError("Expected one analyzed file matching the sample OSHash")
        file = matches[0]
        files.append(dict(id=file["id"], revision=file["revision"], versionLabel=version["versionLabel"]))
    video = api(base, prefix + "/videos", "POST", dict(title=doc["video"]["title"], files=files, providerProfileId=profile), token)
    preview = (Path(__file__).resolve().parents[1] / "samples/library/artwork/signal.jpg").read_bytes()
    url = base + prefix + "/videos/" + video["id"] + "/previews?providerProfileId=" + profile
    with urlopen(Request(url, data=preview, headers={"Authorization":"Bearer "+token, "Content-Type":"image/jpeg"})) as response:
        video["coverImageId"] = json.load(response)["id"]
    return video


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("base_url")
    parser.add_argument("library_id")
    args = parser.parse_args()
    print(import_sample(args.base_url, args.library_id, os.environ["PACANIDO_PROVIDER_KEY"])["id"])
