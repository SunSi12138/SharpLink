#!/usr/bin/env python3
"""#1021 pinned, one-host S2C probe. No uploads; invoke a single job for both arms."""
import argparse, csv, hashlib, json, math, os, pathlib, platform, shutil, statistics, subprocess, sys
P=pathlib.Path
SRC=P(__file__).resolve().parent
BASE="008489317b8e1744440845c32dc329176043d140"
HEAD="385fd4488128d9e82e37c59da3e12828f2b54db4"
CELLS=[(257,8),(257,1),(16,8),(16,1)]
# Frozen before first timed window: all three use the SAME two-percent budget.
LIMIT=.02
METRICS=("throughput","cpuUs","p99")
ENV=dict(os.environ,DOTNET_PROCESSOR_COUNT="4",DOTNET_gcServer="0",
         MSBUILDDISABLENODEREUSE="1",DOTNET_CLI_USE_MSBUILD_SERVER="0",DOTNET_CLI_TELEMETRY_OPTOUT="1")
def save(f,o):
    f.parent.mkdir(parents=True,exist_ok=True);f.write_text(json.dumps(o,indent=2),encoding="utf-8")
def get(f):return json.loads(f.read_text(encoding="utf-8"))
def sha(f):return hashlib.sha256(f.read_bytes()).hexdigest()
def log(cmd,cwd,f):
    with f.open("w",encoding="utf-8") as s:
        p=subprocess.run([str(v) for v in cmd],cwd=cwd,env=ENV,stdout=s,stderr=subprocess.STDOUT,timeout=420)
    if p.returncode:raise RuntimeError(f"{p.returncode}: {cmd}; see {f}\n"+f.read_text(encoding='utf-8',errors='replace')[-2200:])
def git(cwd,*args):return subprocess.check_output(["git","-C",str(cwd),*args],env=ENV,text=True,encoding="utf-8").strip()
def replace1(s,a,b):
    if s.count(a)!=1: raise ValueError(f'instrumentation signature drift: {a}')
    return s.replace(a,b,1)
def overlay(repo,folder):
    f=repo/"src/SharpLink.Runtime/PooledAsyncStreamDispatcher.cs"
    original=f.read_text(encoding="utf-8")
    t=original
    marker="    private void Enqueue(T item, int encodedByteCount)\n    {"
    t=replace1(t,marker,marker+'\n        Interlocked.Increment(ref ProbeEnqueued);\n        Interlocked.Add(ref ProbeWireBytes, encodedByteCount);')
    a='            Volatile.Write(ref segment.Next, next);'
    t=replace1(t,a,'            Interlocked.Increment(ref ProbeExpanded);\n'+a)
    a='                Volatile.Write(ref segment.Published, 0);'
    # Only the consumer crossing, never quiescent cleanup, counts as recycle.
    start=t.index('    private bool TryDequeueCore(');end=t.index('    private bool IsEmpty()',start)
    t=t[:start]+replace1(t[start:end],a,'                Interlocked.Increment(ref ProbeRecycled);\n'+a)+t[end:]
    a='        dispatcher.ActivateLease();'
    t=replace1(t,a,a+'\n        Interlocked.Increment(ref ProbeRented);')
    a='            Pool.Push(this);'
    t=replace1(t,a,a+'\n            Interlocked.Increment(ref ProbeReturned);')
    a='        Interlocked.Decrement(ref s_retainedCount);\n    }\n\n    internal static int RetainedCountForTests'
    t=replace1(t,a,'        Interlocked.Decrement(ref s_retainedCount);\n        Interlocked.Increment(ref ProbeReturned);\n    }\n\n    internal static int RetainedCountForTests')
    a='        => _bytesConsumed?.Invoke(_flowControlRequestId, _flowControlStreamId, encodedByteCount);'
    t=replace1(t,a,'''    {
        var cb = _bytesConsumed;
        if (cb is not null)
        {
            cb(_flowControlRequestId, _flowControlStreamId, encodedByteCount);
            Interlocked.Increment(ref ProbeCredited);
            Interlocked.Add(ref ProbeCreditBytes, encodedByteCount);
        }
    }''')
    a='                await WaitForDataAsync().ConfigureAwait(false);'
    t=replace1(t,a,'''                var data = WaitForDataAsync();
                if (!data.IsCompleted) Interlocked.Increment(ref ProbePending);
                await data.ConfigureAwait(false);''')
    a='    private static readonly ConcurrentStack<PooledAsyncStreamDispatcher<T>> Pool = [];'
    t=replace1(t,a,a+'\n    internal static long ProbeEnqueued, ProbeWireBytes, ProbeCredited, ProbeCreditBytes, ProbeExpanded, ProbeRecycled, ProbeRented, ProbeReturned, ProbePending;')
    f.write_text(t,encoding="utf-8")
    (folder/"overlay.patch").write_text(git(repo,"diff","--",str(f.relative_to(repo))),encoding="utf-8")
def build(dotnet,repo,out):
    out.mkdir(parents=True,exist_ok=False)
    info={"base":BASE,"candidate":HEAD,"sdk":None,"arms":{},"driver":{n:sha(SRC/n) for n in ("Probe.csproj","Program.cs","paired.py")}}
    log([dotnet,"--info"],repo,out/"dotnet-info.log")
    for arm,commit in [('A',BASE),('B',HEAD)]:
        s=out/("src-"+arm)
        log(["git","-C",repo,"worktree","add","--detach",s,commit],repo,out/(arm+"-checkout.log"))
        if git(s,"rev-parse","HEAD")!=commit or git(s,"status","--porcelain"):raise ValueError("Incorrect tree")
        for mode in ("pristine","probe"):
            d=out/(arm+"-"+mode);d.mkdir()
            for n in ("Probe.csproj","Program.cs"):shutil.copy2(SRC/n,d/n)
            shutil.copy2(s/"global.json",d/"global.json")
            if mode=="probe":overlay(s,d)
            log([dotnet,"build","Probe.csproj","-c","Release","-m:1","-p:UseSharedCompilation=false",f"-p:SharpLinkRoot={s}","-v:q"],d,d/"build.log")
            bin=d/"bin/Release/net10.0"
            k=arm+"-"+mode
            info["arms"][k]=dict(source=commit,tree=git(s,"rev-parse","HEAD^{tree}"),entry=str((bin/"SharpLink.Benchmarks.dll").relative_to(out)),runtimeSha=sha(bin/"SharpLink.Runtime.dll"),entrySha=sha(bin/"SharpLink.Benchmarks.dll"))
        if info["arms"][arm+"-pristine"]["runtimeSha"]==info["arms"][arm+"-probe"]["runtimeSha"]:raise ValueError("Overlay rebuild missed")
    if info["arms"]["A-pristine"]["runtimeSha"]==info["arms"]["B-pristine"]["runtimeSha"]:raise ValueError("Distinct production runtime required")
    save(out/"manifest.json",info)
def stage(dotnet,w,info,out,kind,arm,mode,cell,seq):
    k=arm+("-probe" if mode=="probe" else "-pristine");d=info["arms"][k];dll=w/d["entry"]
    if sha(dll)!=d["entrySha"] or sha(dll.parent/"SharpLink.Runtime.dll")!=d["runtimeSha"]:raise ValueError("Binary changed")
    i,c=cell;path=out/f"{i}-c{c}-{kind}-{seq}-{arm}.log"
    log([dotnet,dll,mode,i,c],dll.parent,path)
    lines=[l[7:] for l in path.read_text(encoding="utf-8",errors="replace").splitlines() if l.startswith("RESULT ")]
    if len(lines)!=1:raise RuntimeError(f"Wrong result count: {path}")
    q=json.loads(lines[0]);q.update(arm=arm,source=d["source"],runtimeSha=d["runtimeSha"])
    save(path.with_suffix(".json"),q)
    if q["items"]!=i or q["concurrency"]!=c or q["mode"]!=mode or q["operations"]<=0 or q["validatedItems"]!=q["operations"]*i or q["pending"]<1 or (i==257 and q["midPending"]<1):raise ValueError("Invalid work or pending")
    if mode=="measure" and (q["operations"]<1000 or q["duration"]<30 or q["duration"]>31.5 or q["physicalDrainSeconds"]>1 or q["delta"] is not None):raise ValueError("Unqualified full window")
    print(f"{kind} {i}/c{c} {arm} {q['operations']} streams; pending {q['pending']}; CPU {q['cpuUs']:.2f}us; P99 {q['p99']:.2f}us",flush=True)
    return q
def sameconfig(x,y):
    return all(x[k]==y[k] for k in ("processorCount","runtime","serverGc","frequency","items","concurrency"))
def ratio(a,b):return {k:b[k]/a[k]-1 for k in METRICS}
def run(args):
    w=args.work.resolve();info=get(w/"manifest.json");out=args.output.resolve();out.mkdir(parents=True,exist_ok=False)
    if info["driver"]!={n:sha(SRC/n) for n in ("Probe.csproj","Program.cs","paired.py")}:raise ValueError("Driver changed after build")
    summary=dict(status="STARTED",arms=info["arms"],cells=CELLS,limit=LIMIT,aaOrder="AA",abOrder="ABBABAAB",host=platform.platform(),cores=os.cpu_count(),perCell={})
    def finish(s,code):summary["status"]=s;save(out/"summary.json",summary);return code
    try:
        for cell in CELLS:
            key="%d-c%d"%cell
            if args.mode=="preflight":
                for mode in ("probe","smoke"):
                    for arm in "AB":stage(args.dotnet,w,info,out,mode,arm,mode,cell,0)
                continue
            if not args.preflight or get(args.preflight.resolve()/"summary.json")["status"]!="PREFLIGHT_PASS":raise ValueError("Preflight required for timing")
            prev=get(args.preflight.resolve()/"summary.json")
            if prev["arms"]!=info["arms"]:raise ValueError("Preflight binary manifest mismatch")
            aa=[stage(args.dotnet,w,info,out,"aa","A","measure",cell,n) for n in (1,2)]
            row=summary["perCell"][key]=dict(aaDeltas=ratio(*aa))
            if not sameconfig(*aa) or any(abs(v)>LIMIT for v in row["aaDeltas"].values()):return finish("INCONCLUSIVE_AA_"+key,2)
            order="ABBABAAB"
            ab=[stage(args.dotnet,w,info,out,"ab",arm,"measure",cell,j+1) for j,arm in enumerate(order)]
            if any(not sameconfig(aa[0],q) for q in ab):raise ValueError("Window config drift")
            anchors=[*aa,*(q for q in ab if q["arm"]=="A")]
            row["anchorMaxDrift"]={k:max(q[k] for q in anchors)/min(q[k] for q in anchors)-1 for k in METRICS}
            if any(v>LIMIT for v in row["anchorMaxDrift"].values()):return finish("INCONCLUSIVE_ANCHORS_"+key,2)
            pairs=[(ab[0],ab[1]),(ab[3],ab[2]),(ab[5],ab[4]),(ab[6],ab[7])]
            assert all(a["arm"]=="A" and b["arm"]=="B" for a,b in pairs)
            row["pairs"]=[ratio(a,b) for a,b in pairs]
            row["estimate"]={}
            for m in METRICS:
                xs=[math.log(b[m]/a[m]) for a,b in pairs]
                mean=statistics.mean(xs);half=2.353363*statistics.stdev(xs)/2  # one-sided 95%, df=3
                row["estimate"][m]=dict(change=math.expm1(mean),lo=math.expm1(mean-half),hi=math.expm1(mean+half))
            e=row["estimate"]
            if e["throughput"]["lo"] < -LIMIT or e["p99"]["hi"]>LIMIT or e["cpuUs"]["hi"]>LIMIT:
                return finish("NONREGRESSION_NOT_ESTABLISHED_"+key,3)
            save(out/"summary.json",summary)
        return finish("PREFLIGHT_PASS" if args.mode=="preflight" else "NONREGRESSION_PASS_SCOPED",0)
    except Exception as exc:
        summary["error"]=str(exc);finish("ERROR",1);raise
def main():
    p=argparse.ArgumentParser();p.add_argument("mode",choices=["build","preflight","time"]);p.add_argument("--repo",type=P,default=P.cwd());p.add_argument("--work",type=P,required=True);p.add_argument("--output",type=P);p.add_argument("--preflight",type=P);p.add_argument("--dotnet",default="dotnet");args=p.parse_args()
    if args.mode=="build":return build(args.dotnet,args.repo.resolve(),args.work.resolve())
    if not args.output:raise ValueError("--output is required")
    return run(args)
if __name__=="__main__":sys.exit(main())
