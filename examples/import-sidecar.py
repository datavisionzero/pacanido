"""Validate and atomically import one sidecar with its assets and explicitly matched files."""
import argparse
import json
import os
from pathlib import Path
from urllib.request import Request, urlopen
from urllib.parse import quote
from provider import api

parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument("base")
parser.add_argument("library")
parser.add_argument("sidecar",type=Path)
parser.add_argument("--bindings",type=Path,help="JSON mapping of local IDs to destination IDs, revisions and actions")
parser.add_argument("--plan-cache",type=Path,help="Persist the exact submitted plan for safe retries")
parser.add_argument("--commit",action="store_true")
parser.add_argument("--accept-missing",action="store_true")
parser.add_argument("--key",help="Idempotency key for the submitted plan")
args=parser.parse_args()
token=os.environ["PACANIDO_PROVIDER_KEY"]
doc=json.loads(args.sidecar.read_text())
root="/api/provider/libraries/"+args.library
bindings_input=json.loads(args.bindings.read_text()) if args.bindings else {}
# Reuse a cached plan only when it was built from the same options; otherwise rebuild and validate again.
inputs={"acceptMissing":args.accept_missing,"bindings":bindings_input}
stored=json.loads(args.plan_cache.read_text()) if args.plan_cache is not None and args.plan_cache.exists() else None
# Caches from earlier versions hold the bare plan. Reuse one built without --bindings so a retry resubmits the exact plan.
if isinstance(stored,dict) and "inputs" not in stored and "document" in stored and not args.bindings:
    stored={"inputs":{"acceptMissing":bool(stored.get("acceptMissing")),"bindings":{}},"plan":stored}
cached=isinstance(stored,dict) and stored.get("inputs")==inputs
if cached:
    plan=stored["plan"]
else:
    plan={"document":doc,"versions":{},"assets":{},"acceptMissing":args.accept_missing,
          "bindings":json.loads(json.dumps(bindings_input))}
    decisions=[]
    for kind in ("people","studios","genres","sources","tags","categories"):
        rows=sorted(doc.get(kind,[]),key=lambda record:bool(record.get("parentId")))
        for record in rows:
            local=record["id"]
            if local in plan["bindings"]:
                decision=plan["bindings"][local].get("action","update")
                if decision=="create":del plan["bindings"][local]
                decisions.append({"id":local,"action":decision})
                continue
            matches=[]
            offset=0
            while True:
                page=api(args.base,root+"/records/"+kind+"?limit=100&offset="+str(offset)+"&search="+quote(record["name"],safe=""),token=token)
                matches.extend(r for r in page if r["name"].casefold()==record["name"].casefold())
                if len(page)<100:break
                offset+=100
            if kind=="categories":
                parent=record.get("parentId")
                if parent and parent not in plan["bindings"]:matches=[]
                else:
                    parent_id=plan["bindings"][parent]["id"] if parent else None
                    matches=[r for r in matches if r.get("parentId")==parent_id]
            if matches and (kind in ("people","studios") or len(matches)!=1):
                choices=[{"id":r["id"],"name":r["name"],"revision":r["revision"]} for r in matches]
                raise SystemExit("Resolve "+local+" with --bindings before import. Candidates: "+json.dumps(choices))
            if matches:
                plan["bindings"][local]={"id":matches[0]["id"],"revision":matches[0]["revision"],"action":"reuse"}
            decisions.append({"id":local,"action":"reuse" if matches else "create"})
    print(json.dumps({"records":decisions},indent=2))
    for i,version in enumerate(doc["versions"]):
        oshash=version["hashes"].get("oshash")
        if not oshash:
            continue
        matches=api(args.base,root+"/files?oshash="+quote(oshash),token=token)
        if len(matches)==1:
            plan["versions"][str(i)]={k:matches[0][k] for k in ("id","revision")}
    base_dir=args.sidecar.resolve().parent
    assets={p["path"] for p in doc.get("previewImages",[])}
    assets.update(p["portrait"] for p in doc.get("people",[]) if "portrait" in p)
    assets.update(image["path"] for version in doc["versions"] for sheet in version.get("spriteSheets",[]) for image in sheet["images"])
    for relative in sorted(assets):
        path=(base_dir/relative).resolve()
        if not path.is_relative_to(base_dir):
            raise ValueError("Asset outside the sidecar folder")
        if path.is_file():
            req=Request(args.base+root+"/staged",data=path.read_bytes(),
                        headers={"Authorization":"Bearer "+token,"Content-Type":"application/octet-stream"})
            with urlopen(req) as response:
                plan["assets"][relative]=json.load(response)["id"]
    if args.plan_cache:
        temp=args.plan_cache.with_suffix(".tmp")
        temp.write_text(json.dumps({"inputs":inputs,"plan":plan}))
        os.replace(temp,args.plan_cache)
if not (cached and args.commit):
    preview=api(args.base,root+"/imports?validateOnly=true","POST",plan,token)
    print(json.dumps(preview,indent=2))
if args.commit:
    headers={"Authorization":"Bearer "+token,"Content-Type":"application/json"}
    if args.key: headers["Idempotency-Key"]=args.key
    with urlopen(Request(args.base+root+"/imports",data=json.dumps(plan).encode(),headers=headers)) as response:
        print(json.dumps(json.load(response),indent=2))
