"""Prepare four independent catalogs, then run both examples from each SDK."""
import json
import os
import secrets
import subprocess
import sys
import time
from pathlib import Path

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "examples"))
from provider import api

base = os.environ["PACANIDO_BASE_URL"]
admin = api(base, "/api/login", "POST", {"username":"operator","password":os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
password = secrets.token_urlsafe(24)
user = api(base,"/admin/users","POST",{"username":"sdk-viewer","password":password},admin)["id"]
provider = api(base,"/admin/providers","POST",{"name":"SDK samples"},admin)
manifest = json.loads((root / "samples/manifest.json").read_text())
oshash = manifest["signal-320.mp4"]["oshash"]
catalogs = {}
profile = "org.pacanido.sdk"
for lang in ("dotnet","typescript","swift","kotlin"):
    lib = api(base,"/admin/libraries","POST",{"name":lang,"folders":["/media"]},admin)["id"]
    grants = "/admin/libraries/"+lib+"/grants/"
    api(base,grants+"user/"+user,"PUT",{"enabled":True},admin)
    api(base,grants+"provider/"+provider["id"],"PUT",{"enabled":True,"writable":True},admin)
    prefix = "/api/provider/libraries/"+lib
    if not catalogs:
        api(base,prefix+"/profiles/"+profile,"PUT",{"labels":{}},provider["token"])
    api(base,prefix+"/profile","PUT",{"providerProfileId":profile},provider["token"])
    catalogs[lang] = lib

for lang,lib in catalogs.items():
    for _ in range(150):
        rows = api(base,"/api/provider/libraries/"+lib+"/files?oshash="+oshash,token=provider["token"])
        if rows and rows[0]["analysisStatus"]=="ready":
            break
        time.sleep(1)
    else:
        raise RuntimeError("Sample analysis did not finish")
    env = dict(PACANIDO_BASE_URL=base, PACANIDO_LIBRARY=lib, PACANIDO_PROFILE=profile,
               PACANIDO_PROVIDER_KEY=provider["token"], PACANIDO_OSHASH=oshash,
               PACANIDO_USERNAME="sdk-viewer",PACANIDO_PASSWORD=password)
    common = ["docker","run","--rm","--network","host","--user",f"{os.getuid()}:{os.getgid()}"]
    for key in env:
        common.extend(["--env",key])
    common.extend(["-v",f"{root}:/src:ro","-w","/src"])
    commands = {
        "dotnet":["dotnet","sdk/dotnet/examples/bin/Debug/net10.0/Examples.dll"],
        "swift":common+["swift:6.2","sdk/swift/.build/debug/examples"],
        "typescript":common+["node:24-alpine","node","sdk/typescript/examples.ts"],
        "kotlin":common+["gradle:9-jdk21","sdk/kotlin/build/install/pacanido-client/bin/pacanido-client"]
    }
    for mode in ("provider","user"):
        subprocess.run(commands[lang]+[mode],cwd=root,env={**os.environ,**env},check=True)
    print(lang+" provider and user examples passed.",flush=True)
