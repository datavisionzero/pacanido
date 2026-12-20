"""Check that a unique full-file match preserves identity and a replacement receives a new ID."""
import os
import shutil
import time
from pathlib import Path
from sample import api, wait_for

base=os.environ["PACANIDO_BASE_URL"]
directory=Path(os.environ["PACANIDO_TEST_MEDIA"])
admin=api(base,"/api/login","POST",{"username":"operator","password":os.environ["PACANIDO_TEST_PASSWORD"]})["token"]
library=api(base,"/admin/libraries","POST",{"name":"File identity","folders":["/media"],"sha256":True},admin)["id"]
operator = api(base, "/admin/status", token=admin)["users"][0]["id"]
api(base, f"/admin/libraries/{library}/grants/user/{operator}", "PUT", {"enabled": True}, admin)
media = f"/api/media/libraries/{library}"
provider=api(base,"/admin/providers","POST",{"name":"Identity check"},admin)
api(base,f"/admin/libraries/{library}/grants/provider/"+provider["id"],"PUT",{"enabled":True},admin)
def inventory():
    return api(base,f"/api/provider/libraries/{library}/files",token=provider["token"])
def wait(check):
    deadline=time.monotonic()+120
    while time.monotonic()<deadline:
        value=check(inventory())
        if value:return value
        time.sleep(1)
    raise RuntimeError("Inventory did not converge")
original=wait(lambda rows:rows[0] if rows and rows[0]["sha256"] and rows[0]["videoId"] else None)
assert api(base, media + "/directories", token=admin)["items"] == []
assert api(base, media + "/videos?directory=", token=admin)[0]["id"] == original["videoId"]
(directory/"Moved").mkdir()
(directory/"clip.mp4").rename(directory/"Moved/renamed.mp4")
api(base,f"/admin/libraries/{library}/scan","POST",token=admin)
wait(lambda rows:any(row["id"]==original["id"] and row["fileName"]=="renamed.mp4" and row["relativeDirectory"]=="Moved"
                      and row["videoId"]==original["videoId"] and row["availability"]=="available" for row in rows))
folder, = api(base, media + "/directories", token=admin)["items"]
assert folder == {"name": "Moved", "path": "Moved", "videoCount": 1, "directVideoCount": 1, "hasSubdirectories": False}, folder
assert api(base, media + "/videos?directory=", token=admin) == []
assert api(base, media + "/videos?directory=Moved", token=admin)[0]["id"] == original["videoId"]
assert api(base, media + "/videos/" + original["videoId"] + "/versions", token=admin)[0]["directory"] == "Moved"
shutil.copyfile(Path(__file__).resolve().parents[1]/"samples/library/signal-480.webm",directory/"Moved/renamed.mp4")
api(base,f"/admin/libraries/{library}/scan","POST",token=admin)
wait(lambda rows:any(row["id"]==original["id"] and row["availability"]=="missing" for row in rows)
     and any(row["id"]!=original["id"] and row["availability"]=="available" and row["videoId"] and row["videoId"]!=original["videoId"] for row in rows))
# The new file occupies the old path. A changed file on disk still invalidates consent.
cleanup = f"/admin/libraries/{library}/cleanup"
preview = api(base, cleanup, token=admin)
assert preview["videos"] == 1, preview
path = directory / "Moved/renamed.mp4"
data = path.read_bytes()
backup = path.rename(directory / "replacement.tmp")
path.write_bytes(b"changing")
wait_for(lambda: api(base, cleanup, token=admin)["videos"] == 0, seconds=10)
backup.replace(path)
preview = wait_for(lambda: (plan := api(base, cleanup, token=admin))["videos"] == 1 and plan, seconds=10)
assert preview["videos"] == 1, preview
result = api(base, cleanup, "POST", {"confirm": True, "token": preview["token"]}, admin)
assert result == {"removed": 0, "removedVideos": 1}, result
remaining, = inventory()
assert remaining["videoId"] != original["videoId"] and path.read_bytes() == data
print("A move preserved the ID and changed the folder. Confirmed cleanup kept the replacement and its placeholder.")
