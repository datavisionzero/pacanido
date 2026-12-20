"""A source combines two placeholders and keeps their private viewer data."""
import os
from urllib.parse import urljoin
from urllib.request import urlopen
from urllib.error import HTTPError
from sample import api, match_sample, wait_for

base=os.environ["PACANIDO_BASE_URL"]
login={"username":"operator","password":os.environ["PACANIDO_TEST_PASSWORD"]}
admin=api(base,"/api/login","POST",login)["token"]
lib=api(base,"/admin/libraries","POST",{"name":"Lifecycle","folders":["/media"]},admin)["id"]
user=api(base,"/admin/status",token=admin)["users"][0]["id"]
prov=api(base,"/admin/providers","POST",{"name":"Catalog"},admin)
grant=f"/admin/libraries/{lib}/grants/"
api(base,grant+"user/"+user,"PUT",{"enabled":True},admin)
api(base,grant+"provider/"+prov["id"],"PUT",{"enabled":True},admin)
prefix=f"/api/provider/libraries/{lib}"
media=f"/api/media/libraries/{lib}"
token=prov["token"]
# Every library has a profile; new libraries use the standard profile.
assert api(base,prefix+"/profile",token=token)["profileId"]=="org.pacanido.standard"
def placeholders():
    rows = api(base, media + "/videos", token=admin)
    if len(rows) == 2 and all(r["generated"] and r.get("matchConfidence") is None for r in rows):
        return [r["id"] for r in rows]

source, target = wait_for(placeholders)
cursor = api(base, media + "/snapshot?limit=500", token=admin)["cursor"]
playlist=api(base,media+"/playlists","POST",{"name":"Ordered"},admin)["id"]
edits=media+"/playlists/"+playlist+"/edits"
for index,video in enumerate([source,target,source]):
    api(base,edits,"POST",{"operation":"append","revision":index+1,"videoId":video},admin)
api(base,media+"/videos/"+source+"/feedback","PATCH",{"favorite":True},admin)
api(base,media+"/videos/"+target+"/feedback","PATCH",{"rating":0},admin)
file = api(base,media+"/videos/"+source+"/versions",token=admin)[0]
play = api(base,media+"/files/"+file["id"]+"/play","POST",token=admin)
api(base,"/api/media/playback/"+play["sessionId"]+"/progress","PUT",{"positionMs":1500},admin)
matched = match_sample(base,lib,admin,token)
assert matched in (source, target)
target = matched
movie, = api(base,media+"/videos",token=admin)
assert movie["id"] == target and not movie["generated"] and movie["matchConfidence"] == "exact", movie
changes = api(base,media+"/changes?limit=500&cursor="+str(cursor),token=admin)["items"]
assert any(c["kind"] == "videos" and c["id"] == target and c.get("data",{}).get("matchConfidence") == "exact" for c in changes)
assert api(base,media+"/files/"+file["id"]+"/play","POST",token=admin)["positionMs"] == 1500
feedback=api(base,media+"/videos/"+target+"/feedback",token=admin)
assert feedback["favorite"] and feedback["rating"]==0
url=media+"/playlists/"+playlist
before=api(base,url,token=admin)
assert [e["videoId"] for e in before["entries"]]==[target]*3
api(base,edits,"POST",{"operation":"deduplicate","revision":before["revision"]},admin)
after=api(base,url,token=admin)
assert after["entries"]==before["entries"][:1]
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
