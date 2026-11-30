"""Exercise catalog transactions and filtered sync on the running acceptance fixture."""
from urllib.error import HTTPError
from urllib.request import Request,urlopen
import json


def check(base, library, provider, viewer, video):
    prefix=base+"/api/provider/libraries/"+library
    def send(method,path,body=None,extra=None):
        req=Request(prefix+path,method=method,headers={"Authorization":"Bearer "+provider,"Content-Type":"application/json",**(extra or {})},
                    data=json.dumps(body).encode() if body is not None else None)
        with urlopen(req) as response:
            data=response.read()
            return (json.loads(data) if data else None),response.headers
    profile={"providerProfileId":"org.pacanido.signal"}
    create={**profile,"name":"Signal operator","externalId1":"00042","customBoolean1":False,"customInteger1":0}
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
    send("PUT","/videos/"+video+"/associations/"+person["id"]+"?role=Director&providerProfileId=org.pacanido.signal",None,{"If-Match":headers["ETag"]})
    details,_=send("GET","/videos/"+video)
    assert details["associations"][0]["recordId"]==person["id"]
