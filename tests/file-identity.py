"""Check that a unique full-file match preserves identity and a replacement receives a new ID."""
import os
import shutil
import sys
import time
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"examples"))
from provider import api

base=os.environ["PACANIDO_BASE_URL"]
directory=Path(os.environ["PACANIDO_TEST_MEDIA"])
admin=api(base,"/api/login","POST",{"username":"operator","password":os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
library=api(base,"/admin/libraries","POST",{"name":"File identity","folders":["/media"],"sha256":True},admin)["id"]
provider=api(base,"/admin/providers","POST",{"name":"Identity check"},admin)
api(base,f"/admin/libraries/{library}/grants/provider/"+provider["id"],"PUT",{"enabled":True,"writable":True},admin)
def inventory():
    return api(base,f"/api/provider/libraries/{library}/files",token=provider["token"])
def wait(check):
    deadline=time.monotonic()+120
    while time.monotonic()<deadline:
        value=check(inventory())
        if value:return value
        time.sleep(1)
    raise RuntimeError("Inventory did not converge")
original=wait(lambda rows:rows[0] if rows and rows[0]["sha256"] else None)
(directory/"clip.mp4").rename(directory/"renamed.mp4")
api(base,f"/admin/libraries/{library}/scan","POST",token=admin)
wait(lambda rows:any(row["id"]==original["id"] and row["fileName"]=="renamed.mp4" and row["availability"]=="available" for row in rows))
shutil.copyfile(Path(__file__).resolve().parents[1]/"samples/library/signal-480.webm",directory/"renamed.mp4")
api(base,f"/admin/libraries/{library}/scan","POST",token=admin)
wait(lambda rows:any(row["id"]==original["id"] and row["availability"]=="missing" for row in rows)
     and any(row["id"]!=original["id"] and row["availability"]=="available" and row["videoId"] is None for row in rows))
print("Unique SHA-256 move retained file ID. Replacement kept the old missing file and registered a new unassigned version.")
