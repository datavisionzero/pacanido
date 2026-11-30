import json
import os
import sys
from pathlib import Path
from urllib.parse import urljoin
from urllib.request import Request,urlopen
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"examples"))
from provider import api

base=os.environ["PACANIDO_BASE_URL"]
fixture=json.loads(Path(os.environ["PACANIDO_RESTORE_FIXTURE"]).read_text())
assert api(base,"/api/discovery")["serverId"]==fixture["serverId"]
token=api(base,"/api/login","POST",fixture["viewer"])["token"]
prefix="/api/media/libraries/"+fixture["library"]
assert api(base,prefix+"/playlists",token=token)[0]["id"]==fixture["playlist"]
assert api(base,prefix+"/videos/"+fixture["video"],token=token)["title"]=="Signal study"
play=api(base,prefix+"/files/"+fixture["file"]+"/play","POST",token=token)
assert play["positionMs"]==12500
with urlopen(Request(urljoin(base,play["url"]),headers={"Range":"bytes=100-199"})) as response:
    assert response.status==206 and response.headers["Content-Range"].startswith("bytes 100-199/")
    assert len(response.read())==100
print("Restored installation identity, viewer login, playlist, file version and progress. Reverse-proxy range passed.")
