"""Plan or publish an explicitly requested release on the checked-out main commit."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import tempfile
import time
from xml.etree import ElementTree

ARCHIVES = {"amd64": "pacanido-image.tar.gz", "arm64": "pacanido-arm64.tar.gz"}


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def gh(*args):
    return subprocess.check_output(["gh", *args], text=True).strip()


def api(path):
    return json.loads(gh("api", "repos/{owner}/{repo}/" + path))


def check_target(tag, sha):
    version = ElementTree.parse("src/Pacanido/Pacanido.csproj").findtext(".//Version")
    require(re.fullmatch(r"v\d+\.\d+\.\d+(-[a-z0-9.-]+)?", tag) and tag == "v" + version,
            "The requested tag must match the server version.")
    ref = api("git/ref/tags/" + tag)["object"]
    if ref["type"] == "tag":
        ref = api("git/tags/" + ref["sha"])["object"]
    require(ref["type"] == "commit" and ref["sha"] == sha, "Release tag and run commit differ.")


def eligible(run, tag, sha):
    if (run["head_sha"] != sha or run["conclusion"] != "success"
            or run["head_repository"]["full_name"] != os.environ["GITHUB_REPOSITORY"]):
        return False
    if run["path"] == ".github/workflows/nightly.yml":
        return run["head_branch"] == "main" and run["event"] in ("schedule", "workflow_dispatch")
    return (run["path"] == ".github/workflows/package.yml" and run["event"] == "workflow_dispatch"
            and run["head_branch"] in ("main", tag))


def reusable(run, tag, sha):
    if not eligible(run, tag, sha):
        return False
    artifacts = api(f"actions/runs/{run['id']}/artifacts")["artifacts"]
    names = {a["name"] for a in artifacts if not a["expired"] and a["size_in_bytes"] > 0}
    return all("pacanido-" + arch in names for arch in ARCHIVES)


def find_source(tag, sha):
    for workflow in ("nightly", "package"):
        path = f"actions/workflows/{workflow}.yml/runs?head_sha={sha}&status=success"
        for run in api(path)["workflow_runs"]:
            if reusable(run, tag, sha):
                return str(run["id"])
    return ""


def main_test(sha):
    path = f"actions/workflows/test.yml/runs?branch=main&event=push&head_sha={sha}"
    for _ in range(60):
        runs = api(path)["workflow_runs"]
        require(runs and runs[0]["head_sha"] == sha, "No main push Test for this commit.")
        run = runs[0]
        if run["status"] == "completed":
            require(run["conclusion"] == "success", "Main Test did not pass.")
            return run["id"]
        time.sleep(15)
    raise SystemExit("Main Test is still running. Retry the publish job when it completes.")


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def verify_files(folder):
    expected = {*ARCHIVES.values(), "pacanido-developer-kit.tar.gz", "openapi-v1.json", "editor-v1.json"}
    for pattern in ("org.pacanido.hash-lookup-*.zip", "Pacanido.Plugins.Abstractions.*.nupkg"):
        files = list(folder.glob(pattern))
        require(len(files) == 1, f"Expected exactly one {pattern}")
        expected.add(files[0].name)
    manifests = {"SHA256SUMS", "SHA256SUMS.arm64"}
    require({p.name for p in folder.iterdir()} == expected | manifests, "Unexpected release file set.")
    digests = {name: sha256(folder / name) for name in expected | manifests}
    for manifest in manifests:
        arm = {ARCHIVES["arm64"]}
        names = arm if manifest.endswith(".arm64") else expected - arm
        lines = (folder / manifest).read_text().splitlines()
        require(sorted(lines) == sorted(f"{digests[n]}  {n}" for n in names),
                f"Incomplete or invalid {manifest}")
    for name in ("openapi-v1.json", "editor-v1.json"):
        require(digests[name] == sha256(Path("contracts") / name), f"Contract mismatch: {name}")
    return digests


def verify_images(folder, tag, sha):
    for arch, name in ARCHIVES.items():
        # Check both archives without importing tags into the local Docker daemon.
        with tarfile.open(folder / name, "r:gz") as archive:
            image, = json.load(archive.extractfile("manifest.json"))
            info = json.load(archive.extractfile(image["Config"]))
        labels = info["config"]["Labels"]
        require(info["os"] == "linux" and info["architecture"] == arch
                and labels["org.opencontainers.image.revision"] == sha
                and labels["org.opencontainers.image.version"] == tag[1:], f"Wrong image: {name}")


def missing_assets(release, digests):
    uploaded = set()
    for asset in release["assets"]:
        name = asset["name"]
        require(name in digests and asset["state"] == "uploaded"
                and asset["digest"] == "sha256:" + digests[name], f"Conflicting release asset: {name}")
        uploaded.add(name)
    return sorted(digests.keys() - uploaded)


def publish(folder, tag, sha, source, test):
    digests = verify_files(folder)
    verify_images(folder, tag, sha)
    check_target(tag, sha)
    prerelease = "-" in tag
    releases = json.loads(gh("release", "list", "--limit", "100", "--json", "tagName,isLatest"))
    if not prerelease:
        latest = next((r["tagName"] for r in releases if r["isLatest"]), None)
        if latest:
            require(tuple(map(int, tag[1:].split("."))) >= tuple(map(int, latest[1:].split("."))),
                    "Refusing to move latest backwards.")
    if not any(r["tagName"] == tag for r in releases):
        base = os.environ["GITHUB_SERVER_URL"] + "/" + os.environ["GITHUB_REPOSITORY"]
        notes = Path("docs/releases") / (tag + ".md")
        intro = notes.read_text().strip() + "\n\n" if notes.exists() else ""
        intro += (f"[Server tests]({base}/actions/runs/{test}) and "
                  f"[package acceptance]({base}/actions/runs/{source}) for [{sha[:7]}]({base}/commit/{sha}).")
        gh("release", "create", tag, "--verify-tag", "--draft", "--generate-notes", "--notes", intro,
           "--title", "Pacanido Server " + tag[1:], "--prerelease=" + str(prerelease).lower())

    def read():
        return json.loads(gh("release", "view", tag, "--json", "isDraft,isPrerelease,assets"))

    release = read()
    missing = missing_assets(release, digests)
    if release["isDraft"]:
        if missing:
            gh("release", "upload", tag, *(str(folder / n) for n in missing))
        require(not missing_assets(read(), digests), "Incomplete draft")
        check_target(tag, sha)
        gh("release", "edit", tag, "--draft=false", "--prerelease=" + str(prerelease).lower(),
           "--latest=" + str(not prerelease).lower())
    final = read()
    require(not final["isDraft"] and final["isPrerelease"] == prerelease
            and not missing_assets(final, digests), "Published release differs from the verified packages.")


def main():
    tag, sha = os.environ["RELEASE_TAG"], os.environ["GITHUB_SHA"]
    require(os.environ["GITHUB_REF"] == "refs/heads/main", "Run Release from main.")
    check_target(tag, sha)
    if sys.argv[1:] == ["plan"]:
        source = "" if os.environ.get("REBUILD") == "true" else find_source(tag, sha)
        print(f"Using verified run {source}" if source else "Building and testing both packages")
        with open(os.environ["GITHUB_OUTPUT"], "a") as out:
            print("source=" + source, file=out)
        return
    require(sys.argv[1:] == ["publish"], "Usage: release.py plan|publish")
    test = main_test(sha)
    source = os.environ.get("SOURCE_RUN") or os.environ["GITHUB_RUN_ID"]
    with tempfile.TemporaryDirectory() as tmp:
        for arch in ARCHIVES:
            gh("run", "download", source, "-n", "pacanido-" + arch, "-D", tmp)
        if source != os.environ["GITHUB_RUN_ID"]:
            require(reusable(api("actions/runs/" + source), tag, sha), "Package run is no longer eligible.")
        publish(Path(tmp), tag, sha, source, test)


if __name__ == "__main__":
    main()
