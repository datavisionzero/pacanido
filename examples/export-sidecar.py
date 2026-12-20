"""Save a portable document and the artwork it references beside a media collection."""
import argparse
import json
import os
from pathlib import Path
from urllib.request import Request,urlopen

parser=argparse.ArgumentParser(description=__doc__)
for field in ("base","library","video"):parser.add_argument(field)
parser.add_argument("destination",type=Path)
args=parser.parse_args()
root="/api/provider/libraries/"+args.library
token=os.environ["PACANIDO_PROVIDER_KEY"]
with urlopen(Request(args.base+root+"/videos/"+args.video+"/export", headers={"Authorization":"Bearer "+token})) as response:
    document=json.load(response)
assets={p["path"] for p in document.get("previewImages",[])}
assets.update(p["portrait"] for p in document.get("people",[]) if "portrait" in p)
assets.update(i["path"] for version in document["versions"] for sheet in version.get("spriteSheets",[]) for i in sheet["images"])
args.destination.mkdir(parents=True,exist_ok=True)
for relative in sorted(assets):
    file=(args.destination/relative).resolve()
    if not file.is_relative_to(args.destination.resolve()):raise ValueError("Invalid asset path")
    file.parent.mkdir(parents=True,exist_ok=True)
    with urlopen(Request(args.base+root+"/assets/"+file.stem,headers={"Authorization":"Bearer "+token})) as response:
        content=response.read()
    file.write_bytes(content)
output=args.destination/(args.video+".pacanido.json")
output.write_text(json.dumps(document,indent=2)+"\n")
print(output)
