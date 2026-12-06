"""Run the portable document tools and compare the exported media-independent assets."""
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path
import jsonschema
root=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(root/"examples"))
from provider import api

base=os.environ["PACANIDO_BASE_URL"]
admin=api(base,"/api/login","POST",{"username":"operator","password":os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
library=api(base,"/admin/libraries","POST",{"name":"Sidecar test","folders":["/media"]},admin)["id"]
provider=api(base,"/admin/providers","POST",{"name":"Sidecars"},admin)
api(base,f"/admin/libraries/{library}/grants/provider/"+provider["id"],"PUT",{"enabled":True,"writable":True},admin)
prefix="/api/provider/libraries/"+library
profile="org.pacanido.signal"
api(base,prefix+"/profiles/"+profile,"PUT",{"labels":{}},provider["token"])
api(base,prefix+"/profile","PUT",{"providerProfileId":profile},provider["token"])
env={**os.environ,"PACANIDO_PROVIDER_KEY":provider["token"]}
with tempfile.TemporaryDirectory() as tmp:
    cache=Path(tmp)/"plan.json"
    command=[sys.executable,str(root/"examples/import-sidecar.py"),base,library,str(root/"samples/library/signal.pacanido.json"),
             "--commit","--accept-missing","--key","operator-intent","--plan-cache",str(cache)]
    subprocess.run(command,env=env,check=True,stdout=subprocess.DEVNULL)
    retry=subprocess.run(command,env=env,check=True,capture_output=True,text=True)
    video=json.loads(retry.stdout)["mapping"]["v1"]
    # The sync journal must hold the complete import, not the video as it was before its
    # credits, associations, previews, cover and portraits were attached.
    snapshot=api(base,prefix+"/snapshot?limit=500",token=provider["token"])["items"]
    synced=next(item["data"] for item in snapshot if item["id"]==video)
    assert synced["associations"] and synced["previews"] and synced["primaryPreviewImageId"], synced
    assert any(item.get("kind")=="people" and item["data"].get("portraitId") for item in snapshot), snapshot
    output=Path(tmp)/"export"
    subprocess.run([sys.executable,str(root/"examples/export-sidecar.py"),base,library,video,str(output)],env=env,check=True,stdout=subprocess.DEVNULL)
    doc=json.loads(next(output.glob("*.pacanido.json")).read_text())
    jsonschema.validate(doc,json.loads((root/"contracts/sidecar-v1.schema.json").read_text()))
    for image,expected in [(doc["people"][0]["portrait"],"operator.png"),(doc["previewImages"][0]["path"],"signal.jpg")]:
        assert (output/image).read_bytes()==(root/"samples/library/artwork"/expected).read_bytes()
print("Provider CLI preflight, cached retry, schema validation and byte-exact portrait/preview export passed.")
