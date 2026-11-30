"""Check optional jobs, track-scoped subtitle delivery and streaming authorization."""
import json
import time
from urllib.parse import urljoin
from urllib.request import Request,urlopen
from urllib.error import HTTPError

def check(base,api,library,video,viewer,admin):
    root="/api/media/libraries/"+library
    api(base,"/admin/libraries/"+library+"/processing","PATCH",{"generateSprites":True},admin)
    versions=api(base,root+"/videos/"+video+"/versions",token=viewer)
    file=next(v["id"] for v in versions if v["versionLabel"]=="480 px")
    for _ in range(30):
        sheets=api(base,root+"/files/"+file+"/sprites",token=viewer)
        if sheets:break
        time.sleep(1)
    assert sheets and sheets[0]["tiles"][0]["startMs"]==0
    with urlopen(Request(base+sheets[0]["url"],headers={"Authorization":"Bearer "+viewer})) as response:
        assert response.read(2)==bytes.fromhex("ffd8")
    play=api(base,root+"/files/"+file+"/play","POST",token=viewer)
    sub=play["subtitles"][0]
    assert sub["language"]=="en" and sub["valid"]
    with urlopen(urljoin(base,sub["url"])+"?webvtt=true") as response:
        assert response.read().startswith(b"WEBVTT")
    renewed=api(base,"/api/media/playback/"+play["sessionId"]+"/renew","POST",token=viewer)
    assert play["sessionId"]==renewed["sessionId"] and play["url"]!=renewed["url"]
    for url in (sub["url"],play["url"]):
        try:
            urlopen(urljoin(base,url))
            raise AssertionError("Superseded URL granted access")
        except HTTPError as error:assert error.code==403
    print("Generated sprite sheet, external subtitles and scoped URL renewal passed.")
