"""Import independent sidecars, retain per-video outcomes, and resume outstanding plans."""
import argparse
import hashlib
import json
import os
import subprocess
import sys
from pathlib import Path

parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument("base")
parser.add_argument("library")
parser.add_argument("directory",type=Path)
parser.add_argument("--state",required=True,type=Path,help="Writable import state outside read-only media")
parser.add_argument("--accept-missing",action="store_true")
args=parser.parse_args()
args.state.mkdir(parents=True,exist_ok=True)
index=args.state/"results.json"
results=json.loads(index.read_text()) if index.exists() else {}
seen=set()
for path in sorted(args.directory.rglob("*.pacanido.json")):
    rel=str(path.relative_to(args.directory))
    identity=hashlib.sha256((args.base+"\0"+args.library+"\0"+rel).encode()+path.read_bytes()).hexdigest()
    seen.add(identity)
    if results.get(identity,{}).get("status")=="complete":continue
    plan=args.state/(identity+".json")
    command=[sys.executable,str(Path(__file__).with_name("import-sidecar.py")),args.base,args.library,str(path),
             "--commit","--key",identity,"--plan-cache",str(plan)]
    if args.accept_missing:command.append("--accept-missing")
    process=subprocess.run(command,capture_output=True,text=True)
    results[identity]={"source":rel,"status":"complete" if process.returncode==0 else "pending",
                       "output":process.stdout if process.returncode==0 else process.stderr[-1500:]}
    temporary=index.with_suffix(".tmp")
    temporary.write_text(json.dumps(results,indent=2)+"\n")
    os.replace(temporary,index)
    print(rel,results[identity]["status"])
# Only sidecars present in this scan count; superseded or deleted ones stay in the history.
sys.exit(1 if any(results[i]["status"]=="pending" for i in seen) else 0)
