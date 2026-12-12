"""Exercise a fresh server using only its public and administration HTTP interfaces."""
import os
import secrets
import sys
from pathlib import Path
from urllib.parse import urljoin
from urllib.error import HTTPError
from urllib.request import Request, urlopen

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "examples"))
from provider import api, import_sample

base = os.environ["PACANIDO_BASE_URL"]
admin = api(base, "/api/login", "POST", {"username":"operator","password":os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
library = api(base, "/admin/libraries", "POST", {"name":"Signals","folders":["/media"],"sha256":True}, admin)["id"]
viewer_login = dict(username="viewer",password=secrets.token_urlsafe(24))
user = api(base, "/admin/users", "POST", viewer_login, admin)["id"]
provider = api(base, "/admin/providers", "POST", {"name":"Signal catalog"}, admin)
grant = f"/admin/libraries/{library}/grants/"
api(base, grant+"provider/"+provider["id"], "PUT", {"enabled":True,"writable":True}, admin)
first = api(base, "/api/login", "POST", viewer_login)["token"]
assert api(base, "/api/media/libraries", token=first) == []
api(base, grant+"user/"+user, "PUT", {"enabled":True}, admin)
video = import_sample(base, library, provider["token"])["id"]
from metadata import check
check(base,library,provider["token"],first,video)
prefix = "/api/media/libraries/"+library
listing=api(base, prefix+"/videos?search=SIG", token=first)[0]
assert listing["availableVersions"] == 2
with urlopen(Request(base+prefix+"/previews/"+listing["coverImageId"],headers={"Authorization":"Bearer "+first})) as response:
    assert response.read() == (Path(__file__).resolve().parents[1]/"samples/library/artwork/signal.jpg").read_bytes()
assert api(base,"/openapi/v1.json")["info"]["version"]

versions = api(base, prefix+"/videos/"+video+"/versions", token=first)
assert len(versions) == 2
file = versions[0]["id"]
play = api(base, prefix+"/files/"+file+"/play", "POST", token=first)
with urlopen(Request(urljoin(base,play["url"]), headers={"Range":"bytes=5-19"})) as response:
    assert response.status == 206 and len(response.read()) == 15
api(base, "/api/media/playback/"+play["sessionId"]+"/progress", "PUT", {"positionMs":12500}, first)
report={"positionMs":12500,"reportId":"first-action","intervals":[{"startMs":0,"endMs":12500}]}
for _ in range(2):
    api(base,"/api/media/playback/"+play["sessionId"]+"/progress","PUT",report,first)
feedback=api(base,prefix+"/videos/"+video+"/feedback",token=first)
assert feedback["totalViewingMs"]==12500 and feedback["playCount"]==1
assert api(base,prefix+"/videos/"+video+"/feedback","PATCH",{"rating":0,"favorite":True},first)["rating"]==0
second = api(base, "/api/login", "POST", viewer_login)["token"]
assert api(base, prefix+"/files/"+file+"/play", "POST", token=second)["positionMs"] == 12500
api(base, "/api/logout", "POST", token=first)
try:
    urlopen(urljoin(base,play["url"]))
    raise AssertionError("Signed-out stream still readable")
except HTTPError as e:
    assert e.code == 403
print("Two file versions matched. Range playback, cross-device resume and stream revocation passed.")

import time
regular = api(base,prefix+"/playlists","POST",{"name":"Private list"},second)
api(base,"/admin/demo","PUT",{"enabled":True,"libraries":[library],"intervalSeconds":5},admin)
demo = api(base,"/api/discovery")["demo"]
demo_login = {k:demo[k] for k in ("username","password")}
visitor = api(base,"/api/login","POST",demo_login)["token"]

def denied(path, token, method="GET", body=None):
    try:
        api(base,path,method,body,token)
    except HTTPError as error:
        assert error.code in (401,403), error.code
        return
    raise AssertionError("Request unexpectedly succeeded")

denied("/admin/status",visitor)
# Visitors share the demo account but see and end only their own session.
other_visitor = api(base,"/api/login","POST",demo_login)["token"]
own = api(base,"/api/media/sessions",token=visitor)
assert len(own)==1 and own[0]["current"], own
api(base,"/api/media/sessions/"+own[0]["id"],"DELETE",token=other_visitor)
assert api(base,"/api/media/sessions",token=visitor)==own
demo_play =api(base,prefix+"/files/"+file+"/play","POST",token=visitor)
with urlopen(Request(urljoin(base,demo_play["url"]),headers={"Range":"bytes=0-15"})) as response:
    assert response.status == 206
api(base,"/api/media/playback/"+demo_play["sessionId"]+"/progress","PUT",{"positionMs":3000},visitor)
api(base,prefix+"/playlists","POST",{"name":"Visitor list"},visitor)
time.sleep(max(0,demo["nextReset"]-time.time()+0.1))
denied(prefix+"/playlists",visitor)
visitor = api(base,"/api/login","POST",demo_login)["token"]
assert api(base,prefix+"/playlists",token=visitor)==[]
assert api(base,prefix+"/files/"+file+"/play","POST",token=visitor)["positionMs"]==0
assert api(base,prefix+"/playlists",token=second)[0]["id"]==regular["id"]
api(base,"/admin/demo","PUT",{"enabled":False},admin)
denied(prefix+"/playlists",visitor)
print("Scheduled demo reset, visitor isolation, regular playlist retention and demo disable passed.")
if os.environ.get("PACANIDO_BROWSER_TEST")=="1":
    import subprocess
    catalog = f"/api/provider/libraries/{library}"
    studio = api(base, catalog + "/records/studios", "POST", {"name":"Signal Studio"}, provider["token"])
    path = catalog + "/videos/" + video
    revision = api(base, path, token=provider["token"])["revision"]
    with urlopen(Request(base + path + "/associations/" + studio["id"], method="PUT",
                         headers={"Authorization":"Bearer "+provider["token"],"If-Match":f'"{revision}"'})) as response:
        response.read()
    browser_login={"username":"browser-viewer","password":secrets.token_urlsafe(24)}
    browser_user=api(base,"/admin/users","POST",browser_login,admin)["id"]
    api(base,grant+"user/"+browser_user,"PUT",{"enabled":True},admin)
    env=dict(os.environ,PACANIDO_USERNAME=browser_login["username"],PACANIDO_PASSWORD=browser_login["password"])
    subprocess.run(["docker","run","--rm","--network","host","--ipc=host","-e","PACANIDO_BASE_URL","-e","PACANIDO_TEST_PASSWORD","-e","PACANIDO_USERNAME","-e","PACANIDO_PASSWORD","-v",str(Path(__file__).resolve().parent)+":/tests:ro","pacanido-browser-test","python","/tests/browser.py"],env=env,check=True)
from metadata import check_studios
new_login = {"username": "studio-viewer", "password": secrets.token_urlsafe(24)}
new_user = api(base, "/admin/users", "POST", new_login, admin)["id"]
api(base, grant+"user/"+new_user, "PUT", {"enabled": True}, admin)
check_studios(base, library, provider["token"], second, api(base, "/api/login", "POST", new_login)["token"], video)
from rules import check as check_rules
check_rules(base, api, library, provider["token"], second, video)
from sidecars import check as check_sidecars
check_sidecars(base,library,provider["token"],api)
from processing import check as check_processing
check_processing(base,api,library,video,second,admin)
from accounts import check as check_accounts
check_accounts(base,api,admin)
denied("/api/login",None,"POST",demo_login)

if os.environ.get("PACANIDO_RESTORE_FIXTURE"):
    import json
    Path(os.environ["PACANIDO_RESTORE_FIXTURE"]).write_text(json.dumps({
        "serverId":api(base,"/api/discovery")["serverId"],"viewer":viewer_login,
        "library":library,"file":file,"video":video,"playlist":regular["id"]}))
