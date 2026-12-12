"""Exercise catalog transactions and filtered sync on the running acceptance fixture."""
from urllib.error import HTTPError
from urllib.request import Request,urlopen
from urllib.parse import quote
import json


def check(base, library, provider, viewer, video):
    prefix=base+"/api/provider/libraries/"+library
    def send(method,path,body=None,extra=None):
        req=Request(prefix+path,method=method,headers={"Authorization":"Bearer "+provider,"Content-Type":"application/json",**(extra or {})},
                    data=json.dumps(body).encode() if body is not None else None)
        with urlopen(req) as response:
            data=response.read()
            return (json.loads(data) if data else None),response.headers
    profile={}
    create={**profile,"name":"Signal operator","externalId1":"00042","customBoolean1":False,"customInteger1":0,
            "handle":"@signal","birthDate":"1980-04-03","description":"Creator of Signal study.",
            "websiteUrl":"https://example.org/","customSocialUrl3":"https://social.example.org/signal"}
    initial,_=send("GET","/snapshot?limit=1")
    person,_=send("POST","/records/people",create,{"Idempotency-Key":"person-1"})
    retry,_=send("POST","/records/people",create,{"Idempotency-Key":"person-1"})
    assert retry==person
    path="/records/people/"+person["id"]
    value,headers=send("GET",path)
    assert value["customBoolean1"] is False and value["customInteger1"]==0
    send("PATCH",path,{**profile,"customInteger1":None,"name":"Signal director"},{"If-Match":headers["ETag"]})
    try:
        send("PATCH",path,{**profile,"name":"Stale"},{"If-Match":headers["ETag"]})
        raise AssertionError("Stale metadata update succeeded")
    except HTTPError as error:
        assert error.code==412
    snap,_=send("GET","/snapshot?cursor="+str(initial["cursor"])+"&limit=500")
    assert all(item["id"]!=person["id"] for item in snap["items"])
    changes,_=send("GET","/changes?cursor="+str(initial["cursor"]))
    assert changes["items"][-1]["data"]["name"]=="Signal director"
    assert "customInteger1" not in changes["items"][-1]["data"]
    _,headers=send("GET","/videos/"+video)
    send("PUT","/videos/"+video+"/associations/"+person["id"]+"?role=Director",None,{"If-Match":headers["ETag"]})
    details,_=send("GET","/videos/"+video)
    assert details["associations"][0]["recordId"]==person["id"]


RANK = "Rank fixture"

def check_studios(base, library, provider, viewer, newcomer, played_video):
    from provider import api

    catalog = f"/api/provider/libraries/{library}"
    media = f"/api/media/libraries/{library}"
    profile = {}
    studios = {
        name: api(base, catalog + "/records/studios", "POST", {**profile, "name": name}, provider)["id"]
        for name in (RANK + " A empty", RANK + " B large", RANK + " Z played")
    }
    studios = {name.removeprefix(RANK + " "): id for name, id in studios.items()}

    def credit(video, studio):
        path = f"{catalog}/videos/{video}"
        revision = api(base, path, token=provider)["revision"]
        request = Request(base + path + f"/associations/{studios[studio]}",
                          method="PUT", headers={"Authorization": "Bearer " + provider, "If-Match": f'"{revision}"'})
        with urlopen(request) as response:
            response.read()

    credit(played_video, "Z played")
    for title in ("Unplayed first", "Unplayed second"):
        video = api(base, catalog + "/videos", "POST", {**profile, "title": title}, provider)
        credit(video["id"], "B large")

    # Other fixtures may add studios to the shared library; only this test's studios are ranked.
    def page(query, token=viewer):
        rows = api(base, media + "/records/studios?search=" + quote(RANK) + "&" + query, token=token)
        for row in rows: row["name"] = row["name"].removeprefix(RANK + " ")
        return rows

    assert page("limit=1")[0]["name"] == "Z played"
    assert "playCount" not in page("sort=playCount&limit=1")[0]
    stats = page("sort=playCount&include=studioStats")
    assert [(s["name"], s["playCount"], s["videoCount"]) for s in stats] == [
        ("Z played", 1, 1), ("B large", 0, 2), ("A empty", 0, 0)]
    assert page("sort=playCount&offset=1&limit=1")[0]["name"] == "B large"
    assert page("sort=videoCount&limit=1")[0]["name"] == "B large"
    assert page("limit=1", newcomer)[0]["name"] == "B large"
    assert page("sort=name&limit=1")[0]["name"] == "A empty"

    feedback = media + f"/studios/{studios['Z played']}/feedback"
    assert api(base, feedback, token=viewer)["favorite"] is False
    for clear in (False, None):
        api(base, feedback, "PATCH", {"favorite": True}, viewer)
        assert api(base, feedback, token=viewer)["favorite"] is True
        assert [s["name"] for s in page("favorite=true")] == ["Z played"]
        assert page("favorite=true", newcomer) == []
        api(base, feedback, "PATCH", {"favorite": clear}, viewer)
        assert page("favorite=true") == []

    for path, body, status in (
        (feedback, {"favorite": True, "watched": True}, 400),
        (feedback.replace("/studios/", "/people/"), {"favorite": True}, 404),
    ):
        try:
            api(base, path, "PATCH", body, viewer)
        except HTTPError as error:
            assert error.code == status
        else:
            raise AssertionError(f"Expected HTTP {status}")
    assert page("favorite=true") == []
