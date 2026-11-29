"""Re-derive baseline eligibility and verify same-run exact-dev TCP receipts."""
import argparse
import csv
import gzip
import hashlib
import importlib.util
import json
import math
import os
from pathlib import Path

HERE=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location("p01_isolated",HERE/"run-isolated.py")
isolate=importlib.util.module_from_spec(spec)
spec.loader.exec_module(isolate)
PLAN=isolate.PLAN
BASE="2bc6e9f76e4990b7bafbee9196f69deb79bfe409"
BASE_TREE="4778934708fb32429087652b299a1c205bf9a055"

def need(x,message):
    if not x: raise ValueError(message)

def read(path):
    return json.loads(Path(path).read_text())

def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()

def all_terminals_p99(directory):
    ms=[]
    with gzip.open(directory/"issuer.tsv.gz","rt",newline="") as ip,gzip.open(directory/"receiver.tsv.gz","rt",newline="") as rp:
        for issue,response in zip(csv.DictReader(ip,delimiter="\t"),csv.DictReader(rp,delimiter="\t"),strict=True):
            term=int(issue["handoff"]) if issue["status"]=="PipeFull" else int(response["terminal"])
            ms.append(term-int(issue["due"]))
    f=read(directory/"issuer.json")["frequency"]
    return sorted(ms)[math.ceil(.99*len(ms))-1]*1000/f

def replay(dir,count,pause,tcp):
    origin=read(dir/"summary.json")
    jav=read(dir/"issuer.json")
    recv=read(dir/"receiver.json")
    calc=isolate.reconcile(dir/"issuer.tsv.gz",dir/"receiver.tsv.gz",jav,recv,count,pause)
    need(all(origin[k]==v for k,v in calc.items()), "Raw replay does not match live summary")
    need(origin["tcp"] is tcp and origin["pipeCapacityBytes"]==PLAN["requestedPipeCapacityBytes"] and
         origin["pipeCapacitySetError"] is None and recv["queueCapacity"]==PLAN["perSlotQueueCapacity"],
         "Unexpected process mode or queue/pipe capacity")
    return calc,recv

def read_input_manifest(path):
    manifest=read(path)
    need(manifest["plan"]==PLAN,"Pacing plan changed")
    need(all(sha(p)==h for p,h in manifest["sha256"].items()),"Manifest source or binary changed")
    return manifest

def mark(a):
    with a.open("x") as f:
        json.dump({
          "bootId":Path("/proc/sys/kernel/random/boot_id").read_text().strip(),
          "uname":list(os.uname()),"gitHubRunId":os.environ["GITHUB_RUN_ID"],
          "gitHubRunAttempt":os.environ["GITHUB_RUN_ATTEMPT"],
          "sources": {"baseCommit":BASE,"baseTree":BASE_TREE},
          "calibrationSummarySha256":sha(HERE/"calibration/summary.json"),
          "calibrationManifestSha256":sha(HERE/"calibration/manifest.json")
        },f,indent=2)
        f.write("\n")

def verify_cal(guard):
    read_input_manifest(HERE/"calibration/manifest.json")
    positive,_=replay(HERE/"calibration/positive-pause",PLAN["positiveCount"],True,False)
    fixed,_=replay(HERE/"calibration/fixed-long",PLAN["count"],False,False)
    aggregate=read(HERE/"calibration/summary.json")
    need(aggregate["positive"] is True and positive["positivePausePassed"] is True,"Positive pause did not reproduce")
    need(aggregate["eligible"] is fixed["eligible"],"Inconsistent no-RPC eligibility")
    mark(guard)
    print("eligible=" + str(fixed["eligible"]).lower())

def check_same_run(guard):
    g=read(guard)
    need(g["bootId"]==Path("/proc/sys/kernel/random/boot_id").read_text().strip() and g["uname"]==list(os.uname())
        and g["gitHubRunId"]==os.environ["GITHUB_RUN_ID"] and g["gitHubRunAttempt"]==os.environ["GITHUB_RUN_ATTEMPT"],
        "No-RPC evidence from different run/VM")
    need(g["sources"]=={"baseCommit":BASE,"baseTree":BASE_TREE} and
         g["calibrationSummarySha256"]==sha(HERE/"calibration/summary.json") and
         g["calibrationManifestSha256"]==sha(HERE/"calibration/manifest.json") and
         read(HERE/"calibration/summary.json")["eligible"] is True,"No compatible eligible control")
    return g

def verify_tcp(guard, binary):
    g=check_same_run(guard)
    manifest=read_input_manifest(HERE/"tcp/manifest.json")
    product=binary.parent/"SharpLink.Server.dll"
    need(manifest["sha256"].get(str(product))==sha(product) and
         manifest["sha256"].get(str(binary))==sha(binary),"TCP/build source binding")
    data,recv=replay(HERE/"tcp/dev-only",PLAN["count"],False,True)
    actual=recv["exactTcp"]
    need(Path(actual["server"]).resolve()==product.resolve() and
         len(set(actual["physical"]))==PLAN["slots"] and actual["heldCounts"]==[1]*PLAN["slots"] and
         actual["beforeWarmWindow"] >= PLAN["slots"], "Generated tracked path or loaded server path changed")
    summary=read(HERE/"tcp/summary.json")
    need(summary["eligible"] is data["eligible"] and summary["formalAB"] is False,"Wrong aggregate decision")
    result={"source":g["sources"],"calibrationSha256":g["calibrationSummarySha256"],"tcpEligible":data["eligible"],
       "counts":data["counts"],"lateStarts":data["lateStarts"],"lateFraction":data["lateFraction"],
       "p99Ms":data["p99Ms"],"scheduledToAnyTerminalP99Ms":all_terminals_p99(HERE/"tcp/dev-only"),
       "exactServerSha256":sha(product),"fixtureSha256":sha(binary),"formalAB":False,"mergeEvidence":False}
    isolate.put(HERE/"tcp-reviewed.json",result)
    print(json.dumps(result,indent=2,sort_keys=True))

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("step",choices=["calibration","before-tcp","tcp"])
    parser.add_argument("--guard",type=Path,required=True)
    parser.add_argument("--binary",type=Path)
    args=parser.parse_args()
    if args.step=="calibration": verify_cal(args.guard)
    elif args.step=="before-tcp": check_same_run(args.guard)
    else:
        need(args.binary is not None and args.binary.is_absolute(),"Use reviewed absolute probe path")
        verify_tcp(args.guard,args.binary)
