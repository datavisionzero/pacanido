"""Exercise staged artwork, atomic validation, idempotency and portable export."""
import json
from pathlib import Path
from urllib.request import Request,urlopen

def check(base,library,token,api):
    root="/api/provider/libraries/"+library
    directory=Path(__file__).resolve().parents[1]/"samples/library"
    document=json.loads((directory/"signal.pacanido.json").read_text())
    profile=document["providerProfileId"]
    plan={"document":document,"assets":{},"versions":{}}
    for asset in ["artwork/operator.png","artwork/signal.jpg"]:
        req=Request(base+root+"/staged?providerProfileId="+profile,data=(directory/asset).read_bytes(),headers={"Authorization":"Bearer "+token})
        with urlopen(req) as response: plan["assets"][asset]=json.load(response)["id"]
    # Simulate an operator explicitly accepting unmatched versions at this destination.
    plan["acceptMissing"]=True
    preview=api(base,root+"/imports?validateOnly=true","POST",plan,token)
    assert preview["unresolved"]==["versions.0","versions.1"]
    req=Request(base+root+"/imports",data=json.dumps(plan).encode(),headers={"Idempotency-Key":"sidecar-test","Content-Type":"application/json","Authorization":"Bearer "+token})
    with urlopen(req) as response: result=json.load(response)
    with urlopen(req) as response: assert json.load(response)==result
    export=api(base,root+"/videos/"+result["mapping"]["v1"]+"/export",token=token)
    assert export["people"][0]["name"]=="Signal operator" and export["credits"][0]["role"]=="Director"
    assert len(export["previewImages"])==1
