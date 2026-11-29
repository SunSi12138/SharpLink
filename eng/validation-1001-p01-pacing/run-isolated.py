"""Launch a nonblocking independent issuer and a bounded receiver, reconcile raw IDs."""
from datetime import datetime, timezone
import argparse
import collections
import csv
import fcntl
import gzip
import hashlib
import itertools
import json
import math
import os
from pathlib import Path
import subprocess
import time

HERE=Path(__file__).resolve().parent
PLAN=json.loads((HERE/"plan.json").read_text())
DOTNET=HERE.parent/".sharplink-sdk-10.0.115/dotnet"
PROBE=HERE/"bin/P01Pace.dll"
ENV={k:v for k,v in os.environ.items() if not k.lower().startswith(("dotnet_","coreclr_","complus_"))}
ENV["DOTNET_CLI_TELEMETRY_OPTOUT"]="1"

def need(value,message):
    if not value: raise ValueError(message)

def stamp():
    return {"utc":datetime.now(timezone.utc).isoformat(),"monotonicNs":time.monotonic_ns()}

def read(path):
    try: return Path(path).read_text().strip()
    except OSError: return None

def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()

def put(path, data):
    with path.open("x") as f:
        json.dump(data,f,indent=2,sort_keys=True)
        f.write("\n")

def host():
    paths=(["/proc/self/cgroup","/proc/thread-self/schedstat","/proc/sys/kernel/sched_schedstats",
             "/sys/fs/cgroup/cpu.max","/sys/fs/cgroup/cpu.stat","/sys/fs/cgroup/cpuset.cpus.effective"]+
             [f"/sys/devices/system/cpu/cpu{i}/topology/thread_siblings_list" for i in (0,1,2,3)])
    return {"uname":list(os.uname()),"affinity":sorted(os.sched_getaffinity(0)),
            "telemetry":{p:read(p) for p in paths},
            "cgroupMounts":[s for s in (read("/proc/mounts") or "").splitlines() if "cgroup" in s],
            "reservedPhysicalCoreVerified":False,"schedstatEnabledVerified":False}

def q(values):
    return sorted(values)[math.ceil(len(values)*.99)-1] if values else None

def reconcile(issued,sink,json_issued,json_sink,count,pause):
    need(json_issued["count"]==json_sink["count"]==count and
         json_issued["runtime"]==json_sink["runtime"]==PLAN["runtime"],"identity")
    f,zero=json_issued["frequency"],json_issued["epoch"]
    need(f==json_sink["frequency"] and zero==json_sink["epoch"] and json_issued["rate"]==PLAN["rate"], "clock")
    counts=collections.Counter()
    wake_lag=[]; handoff_lag=[]; pipe_lag=[]; start_lag=[]; actual=[]; scheduled=[]; gaps=[]
    pause_ids={}
    previous=None
    with gzip.open(issued,"rt") as a, gzip.open(sink,"rt") as b:
        for ident,(p,s) in enumerate(itertools.zip_longest(csv.DictReader(a,delimiter="\t"),csv.DictReader(b,delimiter="\t"))):
            need(p is not None and s is not None,"incomplete")
            need(int(p["id"])==int(s["id"])==ident and ident<count,"id sequence")
            due,wake,handoff,cpu=map(int,(p["due"],p["wake"],p["handoff"],p["cpu"]))
            need(due==zero+ident*f//PLAN["rate"] and due<=wake<=handoff and cpu==PLAN["issuerLogicalCpu"],"clock/pin")
            wake_lag.append(wake-due); handoff_lag.append(handoff-wake)
            if previous is not None: gaps.append((wake-previous,ident))
            previous=wake
            if p["status"]=="PipeFull":
                need(s["status"]=="NotReceived" and not any(int(s[k]) for k in ("received","started","terminal")),
                     "pipe-full item unexpectedly delivered")
                counts["PipeFull"]+=1
                continue
            need(p["status"]=="Issued" and (int(s["due"]),int(s["wake"]))==(due,wake),"delivered frame mismatch")
            recv,handed,start,terminal,ccpu=map(int,(s["received"],s["handed"],s["started"],s["terminal"],s["consumerCpu"]))
            result=s["status"]
            need(wake<=recv<=handed and recv<=terminal<=json_sink["drained"],"receiver chronology")
            pipe_lag.append(recv-wake)
            need(result in {"Success","SinkFull","Missed","Timeout","Fault","Cancelled"},"unresolved")
            counts[result]+=1
            if result in {"SinkFull","Missed"}:
                need(start==0,"drop started")
                if result=="Missed": need(terminal-due>f*PLAN["discardAfterMs"]//1000 and ccpu in {1,2,3},"miss policy")
            else:
                need(recv<=start<=terminal and start-due<=f*PLAN["discardAfterMs"]//1000 and ccpu in {1,2,3},"started/pin")
                start_lag.append(start-due)
                if result=="Success":
                    actual.append(terminal-start)
                    scheduled.append(terminal-due)
            if pause and ident in {64,400}: pause_ids[ident]=(result,start-due if start else None)
    need(sum(counts.values())==count and sum(counts.values())-counts["PipeFull"]==json_sink["seen"],"math")
    late=sum(x>f*PLAN["lateStartMs"]//1000 for x in start_lag)
    pos = (pause_ids.get(64,("",0))[0]=="Success" and pause_ids[64][1]>f*PLAN["lateStartMs"]//1000
           and pause_ids.get(400,("",0))[0]=="Missed" and counts["SinkFull"]>0 and len(json_sink["pauses"])==2) if pause else None
    if pause: need(pos,"positive pause not detected in both forms")
    speed=counts["Success"]*f/(json_sink["drained"]-zero)
    eligible=not pause and counts["Success"]==count and late/count<=PLAN["maxLateFraction"] and speed>=PLAN["rate"]*PLAN["minCompletionRateFraction"]
    vals={"wakeLag":wake_lag,"nonblockingSend":handoff_lag,"pipeTransfer":pipe_lag,
          "startLag":start_lag,"actualStartSuccess":actual,"intendedToSuccess":scheduled}
    return {"count":count,"counts":dict(counts),"lateStarts":late,"lateFraction":late/count,
            "completedThroughDrainPerSecond":speed,"eligible":eligible,"positivePausePassed":pos,
            "p99Ms":{k:(1000*q(v)/f if v else None) for k,v in vals.items()},
            "largestWakeGapsMs":[[i,1000*t/f] for t,i in sorted(gaps,reverse=True)[:10]],
            "issuerClockWallMs":(json_issued["finished"]-zero)*1000/f,
            "issuerThreadCpuMs":json_issued["issuerCpuNs"]/1e6, "raw":{str(x.name):sha(x) for x in (issued,sink)}}

def collective(directory,name,count,pause,tcp):
    d=directory/name; d.mkdir()
    files={k:d/k for k in ("issuer.tsv.gz","receiver.tsv.gz","issuer.json","receiver.json","ready")}
    start=stamp()
    r,w=os.pipe()
    capacity_requested=PLAN["requestedPipeCapacityBytes"]
    cap_error=None
    try: fcntl.fcntl(w,fcntl.F_SETPIPE_SZ,capacity_requested)
    except OSError as e: cap_error=str(e)
    cap=fcntl.fcntl(w,fcntl.F_GETPIPE_SZ)
    sink=None; issuer=None
    try:
        with (d/"receiver.stdout").open("xb") as sout,(d/"receiver.stderr").open("xb") as serr,(d/"issuer.stderr").open("xb") as ierr:
            worker= tcp if tcp is not None else PROBE
            prefix=["external"] if tcp else ["sink"]
            sink=subprocess.Popen(["taskset","-c",PLAN["receiverLogicalCpus"],DOTNET,worker,*prefix,
                    str(count),"yes" if pause else "no",files["ready"],files["receiver.tsv.gz"],files["receiver.json"]],
                    stdin=r,stdout=sout,stderr=serr,env=ENV)
            os.close(r); r=-1
            until=time.monotonic()+12
            while not files["ready"].exists():
                need(sink.poll() is None and time.monotonic()<until,"receiver never ready")
                time.sleep(.005)
            issuer=subprocess.Popen(["taskset","-c",str(PLAN["issuerLogicalCpu"]),DOTNET,PROBE,"issue",
                        str(count),str(PLAN["rate"]),files["issuer.tsv.gz"],files["issuer.json"]],
                        stdout=w,stderr=ierr,env=ENV)
            os.close(w); w=-1
            need(issuer.wait(timeout=95)==0,"issuer failed")
            need(sink.wait(timeout=16)==0,"receiver failed")
        reports={v:json.loads(files[v].read_text()) for v in ("issuer.json","receiver.json")}
        if tcp:
            extra=reports["receiver.json"].get("exactTcp")
            need(extra is not None and extra["heldCounts"]==[1]*PLAN["slots"] and len(set(extra["physical"]))==PLAN["slots"],
                "exact generated path not proven")
        output=reconcile(files["issuer.tsv.gz"],files["receiver.tsv.gz"],
                         reports["issuer.json"],reports["receiver.json"],count,pause)
        output.update({"start":start,"finish":stamp(),"pipeCapacityBytes":cap,
                       "pipeCapacitySetError":cap_error,"tcp":bool(tcp)})
        put(d/"summary.json",output)
        print(name,json.dumps(output,sort_keys=True),flush=True)
        return output
    finally:
        for fd in r,w:
            if fd>=0: os.close(fd)
        for p in sink,issuer:
            if p is not None and p.poll() is None:
                p.kill()
                p.wait(timeout=5)

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("mode",choices=["calibration","tcp"])
    parser.add_argument("--tcp",type=Path)
    args=parser.parse_args()
    if args.mode=="tcp":
        cal=json.loads((HERE/"calibration/summary.json").read_text())
        need(cal["eligible"] and args.tcp is not None and args.tcp.is_file(),"Exact TCP only after successful calibration.")
    d=HERE/args.mode; d.mkdir()
    source=[HERE/"plan.json",HERE/"run-isolated.py",HERE/"probe/Program.cs",HERE/"probe/PipePacing.cs",PROBE,DOTNET]
    if args.tcp: source.extend([args.tcp,args.tcp.parent/"SharpLink.Server.dll"])
    put(d/"manifest.json",{"host":host(),"plan":PLAN,"sha256":{str(x):sha(x) for x in source},"start":stamp()})
    if args.mode=="calibration":
        control=collective(d,"positive-pause",PLAN["positiveCount"],True,None)
        result=collective(d,"fixed-long",PLAN["count"],False,None)
        put(d/"summary.json",{"eligible":result["eligible"],"positive":control["positivePausePassed"],"result":result})
    else:
        result=collective(d,"dev-only",PLAN["count"],False,args.tcp)
        put(d/"summary.json",{"eligible":result["eligible"],"formalAB":False,"result":result})

if __name__=="__main__": main()
