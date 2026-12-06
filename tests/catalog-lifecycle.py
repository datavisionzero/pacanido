"""Exercise optimistic metadata merges and preservation of private playlist references."""
import json
import os
import sys
import time
from pathlib import Path
from urllib.parse import urljoin
from urllib.request import Request,urlopen
from urllib.error import HTTPError
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"examples"))
from provider import api

base=os.environ["PACANIDO_BASE_URL"]
login={"username":"operator","password":os.environ["PACANIDO_TEST_PASSWORD"]}
admin=api(base,"/api/login","POST",login)["token"]
lib=api(base,"/admin/libraries","POST",{"name":"Lifecycle","folders":["/media"]},admin)["id"]
user=api(base,"/admin/status",token=admin)["users"][0]["id"]
prov=api(base,"/admin/providers","POST",{"name":"Catalog"},admin)
grant=f"/admin/libraries/{lib}/grants/"
api(base,grant+"user/"+user,"PUT",{"enabled":True},admin)
api(base,grant+"provider/"+prov["id"],"PUT",{"enabled":True,"writable":True},admin)
prefix=f"/api/provider/libraries/{lib}"
media=f"/api/media/libraries/{lib}"
token=prov["token"]
profile={"providerProfileId":"org.pacanido.lifecycle"}
api(base,prefix+"/profiles/"+profile["providerProfileId"],"PUT",{"labels":{}},token)
api(base,prefix+"/profile","PUT",profile,token)
source,target=[api(base,prefix+"/videos","POST",{**profile,"title":name},token)["id"] for name in ("Source","Target")]
playlist=api(base,media+"/playlists","POST",{"name":"Ordered"},admin)["id"]
edits=media+"/playlists/"+playlist+"/edits"
for index,video in enumerate([source,target,source]):
    api(base,edits,"POST",{"operation":"append","revision":index+1,"videoId":video},admin)
api(base,media+"/videos/"+source+"/feedback","PATCH",{"favorite":True},admin)
api(base,media+"/videos/"+target+"/feedback","PATCH",{"rating":0},admin)
def mutate(path,method,body,etag):
    req=Request(base+prefix+path,data=json.dumps(body).encode() if body else None,method=method,
                headers={"Authorization":"Bearer "+token,"Content-Type":"application/json","If-Match":etag})
    with urlopen(req) as response:response.read()
mutate("/videos/"+source+"/merge","POST",{**profile,"targetId":target,"targetRevision":1},'"1"')
assert len(api(base,media+"/videos",token=admin))==1
feedback=api(base,media+"/videos/"+target+"/feedback",token=admin)
assert feedback["favorite"] and feedback["rating"]==0
url=media+"/playlists/"+playlist
before=api(base,url,token=admin)
assert [e["videoId"] for e in before["entries"]]==[target]*3
api(base,edits,"POST",{"operation":"deduplicate","revision":before["revision"]},admin)
after=api(base,url,token=admin)
assert after["entries"]==before["entries"][:1]
mutate("/videos/"+target+"?providerProfileId="+profile["providerProfileId"],"DELETE",None,'"2"')
assert api(base,url,token=admin)["entries"]==[]
deadline=time.monotonic()+150
while not (ready:=[f for f in api(base,prefix+"/files",token=token) if f["analysisStatus"]=="ready"]):
    if time.monotonic()>deadline:raise AssertionError("No analyzed file in the lifecycle library")
    time.sleep(1)
file=ready[0]
api(base,prefix+"/videos","POST",{**profile,"title":"Stream","files":[{"id":file["id"],"revision":file["revision"],"versionLabel":"Main"}]},token)
stream=urljoin(base,api(base,media+"/files/"+file["id"]+"/play","POST",token=admin)["url"])
with urlopen(stream) as response:assert response.status==200
api(base,grant+"user/"+user,"PUT",{"enabled":False},admin)
try:urlopen(stream)
except HTTPError as error:assert error.code==403
else:raise AssertionError("Revoked library stream remained readable")
try:api(base,url,token=admin)
except HTTPError as error:assert error.code==403
else:raise AssertionError("Revoked library playlist remained accessible")
print("Atomic video merge, zero-star rating, favorite union, stable playlist ordering, deduplication and library revocation of playlists and active streams passed.")
