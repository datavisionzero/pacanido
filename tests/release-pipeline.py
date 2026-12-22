"""Offline regression checks for the release gates. Never upload or tag anything."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import release


@patch.dict(os.environ, GITHUB_REPOSITORY="example/pacanido", GITHUB_SERVER_URL="https://github.com")
class ReleaseTests(unittest.TestCase):
    def test_version_bump_preserves_past_release_notes(self):
        script = Path("scripts/set-version.sh").resolve()
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            files = {
                "src/Pacanido/Pacanido.csproj": "<Version>0.4.3</Version>\n",
                "docs/nas.md": "Use 0.4.3\n",
                "docs/releases/v0.4.3.md": "See v0.4.3 and pacanido:0.4.3\n",
            }
            for name, contents in files.items():
                (root / name).parent.mkdir(parents=True, exist_ok=True)
                (root / name).write_text(contents)
            subprocess.run(["git", "init", "-q"], cwd=root, check=True)
            subprocess.run(["git", "add", "."], cwd=root, check=True)
            subprocess.run(["sh", script, "0.4.4"], cwd=root, check=True, capture_output=True)
            for name, contents in files.items():
                expected = contents if name.startswith("docs/releases/") else contents.replace("0.4.3", "0.4.4")
                self.assertEqual((root / name).read_text(), expected)

    def setUp(self):
        self.run_info = dict(id=19, path=".github/workflows/nightly.yml", head_branch="main",
                             event="schedule", head_sha="abc", head_repository={"full_name": "example/pacanido"},
                             conclusion="success")
        self.artifacts = [dict(name="pacanido-" + arch, expired=False, size_in_bytes=100)
                          for arch in ("amd64", "arm64")]

    def test_only_exact_successful_source(self):
        def allowed(**changes):
            return release.eligible({**self.run_info, **changes}, "v1.0.0", "abc")
        self.assertTrue(allowed())
        self.assertTrue(allowed(path=".github/workflows/package.yml", event="workflow_dispatch", head_branch="v1.0.0"))
        for changes in (dict(head_sha="def"), dict(head_branch="dev"), dict(conclusion="failure"),
                        dict(event="pull_request"), dict(head_repository={"full_name": "other/pacanido"}),
                        dict(path=".github/workflows/test.yml")):
            self.assertFalse(allowed(**changes))

    def test_never_mix_runs_or_reuse_expired_files(self):
        with patch.object(release, "api", return_value={"artifacts": self.artifacts}):
            self.assertTrue(release.reusable(self.run_info, "v1.0.0", "abc"))
            self.artifacts[1]["expired"] = True
            self.assertFalse(release.reusable(self.run_info, "v1.0.0", "abc"))
            self.artifacts.pop()
            self.assertFalse(release.reusable(self.run_info, "v1.0.0", "abc"))

    def test_main_test_required(self):
        for runs in ([], [dict(head_sha="def")],
                     [dict(head_sha="abc", status="completed", conclusion="failure")]):
            with patch.object(release, "api", return_value={"workflow_runs": runs}), self.assertRaises(SystemExit):
                release.main_test("abc")

    def test_wrong_version_or_moved_tag(self):
        version = release.ElementTree.parse("src/Pacanido/Pacanido.csproj").findtext(".//Version")
        with patch.object(release, "api", return_value={"object": {"type": "commit", "sha": "abc"}}):
            release.check_target("v" + version, "abc")
            with self.assertRaises(SystemExit):
                release.check_target("v" + version, "def")
            with self.assertRaises(SystemExit):
                release.check_target("v" + version + "-wrong", "abc")

    def test_corrupt_or_incomplete_manifests(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            (path / "openapi-v1.json").write_bytes((Path("contracts") / "openapi-v1.json").read_bytes())
            for name in (*release.ARCHIVES.values(), "pacanido-developer-kit.tar.gz"):
                (path / name).write_bytes(b"fixture")
            for item in list(path.iterdir()):
                manifest = "SHA256SUMS.arm64" if item.name == release.ARCHIVES["arm64"] else "SHA256SUMS"
                with (path / manifest).open("a") as out:
                    print(release.sha256(item), item.name, sep="  ", file=out)
            self.assertEqual(set(release.verify_files(path)), {
                *release.ARCHIVES.values(), "pacanido-developer-kit.tar.gz", "openapi-v1.json",
                "SHA256SUMS", "SHA256SUMS.arm64",
            })
            extra = path / "obsolete.zip"
            extra.write_bytes(b"unexpected")
            with self.assertRaises(SystemExit):
                release.verify_files(path)
            extra.unlink()
            (path / release.ARCHIVES["amd64"]).write_bytes(b"tampered")
            with self.assertRaises(SystemExit):
                release.verify_files(path)
            (path / release.ARCHIVES["amd64"]).write_bytes(b"fixture")
            (path / "SHA256SUMS.arm64").write_text("")
            with self.assertRaises(SystemExit):
                release.verify_files(path)

    def test_new_release_stays_draft_until_verified(self):
        calls = []
        tag = "v2.0.0"

        def fake_gh(cmd, action, *args):
            calls.append(action)
            if action == "list":
                return json.dumps([{"tagName": "v1.0.0", "isLatest": True}])
            if action == "create":
                self.assertIn("--draft", args)
                self.assertIn("--verify-tag", args)
            elif action == "view":
                return json.dumps({"isDraft": True, "assets": []})
            elif action != "upload":
                self.fail(action)

        with patch.object(release, "gh", fake_gh), patch.object(release, "verify_files", return_value={"a": "aaa"}), \
                patch.object(release, "verify_images"), patch.object(release, "check_target"):
            with self.assertRaisesRegex(SystemExit, "Incomplete draft"):
                release.publish(Path("."), tag, "abc", 19, 20)
        self.assertEqual(calls, ["list", "create", "view", "upload", "view"])

    def test_release_retry_and_prerelease(self):
        for tag, prerelease in [("v1.0.0", False), ("v1.0.0-rc.1", True)]:
            state = {"isDraft": True, "isPrerelease": prerelease, "assets": []}
            assets = {"a": "aaa", "b": "bbb"}
            calls = []

            def fake_gh(cmd, action, *args):
                self.assertEqual(cmd, "release")
                calls.append(action)
                if action == "list":
                    return json.dumps([{"tagName": tag, "isLatest": False}])
                if action == "view":
                    return json.dumps(state)
                if action == "upload":
                    self.assertEqual(args, (tag, "b"))
                    state["assets"].append(dict(name="b", state="uploaded", digest="sha256:bbb"))
                elif action == "edit":
                    self.assertIn("--latest=" + str(not prerelease).lower(), args)
                    self.assertEqual(len(state["assets"]), 2)
                    state["isDraft"] = False
                else:
                    self.fail(action)

            state["assets"].append(dict(name="a", state="uploaded", digest="sha256:aaa"))
            with patch.object(release, "gh", fake_gh), patch.object(release, "verify_files", return_value=assets), \
                    patch.object(release, "verify_images"), patch.object(release, "check_target"):
                release.publish(Path("."), tag, "abc", 19, 20)
                release.publish(Path("."), tag, "abc", 19, 20)
                self.assertEqual(calls.count("edit"), 1)
                self.assertEqual(calls.count("upload"), 1)
                state["assets"][0]["digest"] = "sha256:other"
                with self.assertRaises(SystemExit):
                    release.publish(Path("."), tag, "abc", 19, 20)

    def test_all_integration_commands_preserved_once(self):
        # Trace the launcher without starting any containers or running the scripts.
        def trace(suite):
            return subprocess.check_output(["sh", "-c",
                'sh() { echo "$*"; }; python3() { echo "$*"; }; env() { echo "$*"; }; . tests/acceptance.sh',
                "test", "image", suite], text=True, env={"PATH": os.environ["PATH"]})
        catalog, files = trace("catalog"), trace("files")
        self.assertEqual(trace("integration"), catalog + files)
        self.assertEqual((catalog + files).count("Running "), 13)


if __name__ == "__main__":
    unittest.main()
