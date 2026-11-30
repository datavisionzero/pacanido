"""Run the Android consumer against the temporary server from docker-playback.sh."""
import os
import secrets
import subprocess
import sys
from pathlib import Path
from urllib.parse import urlsplit

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "examples"))
from provider import api, import_sample

base = os.environ["PACANIDO_BASE_URL"]
admin = api(base, "/api/login", "POST", {"username": "operator", "password": os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
login = {"username": "tv-viewer", "password": secrets.token_urlsafe(32)}
user = api(base, "/admin/users", "POST", login, admin)["id"]
provider = api(base, "/admin/providers", "POST", {"name": "TV fixture"}, admin)
for name in ("Hidden", "Authorized"):
    library = api(base, "/admin/libraries", "POST", {"name": name, "folders": ["/media"]}, admin)["id"]
grants = f"/admin/libraries/{library}/grants/"
api(base, grants + "user/" + user, "PUT", {"enabled": True}, admin)
api(base, grants + "provider/" + provider["id"], "PUT", {"enabled": True, "writable": True}, admin)
import_sample(base, library, provider["token"])
viewer = api(base, "/api/login", "POST", login)["token"]
pair = api(base, "/api/device/authorize", "POST", {"name": "Android test"})
api(base, "/api/device/confirm", "POST", {"userCode": pair["user_code"]}, viewer)
device = api(base, "/api/device/token", "POST", {"deviceCode": pair["device_code"]})["access_token"]

if os.environ.get("GITHUB_ACTIONS"):
    print("::add-mask::" + device, flush=True)

subprocess.run(["adb", "reverse", f"tcp:{urlsplit(base).port}", f"tcp:{urlsplit(base).port}"], check=True)
try:
    subprocess.run(["gradle", "-p", "sdk/kotlin/android-test", "connectedDebugAndroidTest",
                    "-Pandroid.testInstrumentationRunnerArguments.baseUrl=" + base,
                    "-Pandroid.testInstrumentationRunnerArguments.library=" + library,
                    "-Pandroid.testInstrumentationRunnerArguments.deviceToken=" + device], check=True)
finally:
    subprocess.run(["adb", "reverse", "--remove", f"tcp:{urlsplit(base).port}"], check=True)
