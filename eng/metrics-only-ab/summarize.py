import json, statistics, sys
from pathlib import Path
kind,root=sys.argv[1],Path(sys.argv[2])
def stat(xs): return {"median":round(statistics.median(xs),3),"min":round(min(xs),3),"max":round(max(xs),3),"n":len(xs)}
data={}
if kind=="micro":
    for p in sorted(root.glob("*.jsonl")):
        for l in p.read_text().splitlines():
            r=json.loads(l)
            key=(r["mode"],r["version"])
            data.setdefault(key,[]).append((r["bytesPerOp"],r["nsPerOp"],r["gen0"]))
else:
    for p in sorted(root.glob("*.json")):
        if p.name=="summary.json": continue
        version,mode,profile,concurrency,repeat=p.stem.split("__")
        r=json.loads(p.read_text())
        if r["receipt"]!="PASS": raise RuntimeError(f"Invalid run: {p}")
        for s in r["samples"]:
            if s["kind"]!="rpc": continue
            if not s["valid"]: raise RuntimeError(f"Invalid window: {p}")
            key=(f"{mode}/{profile}/c{concurrency}/n{s['requested']}",version)
            data.setdefault(key,[]).append((s["allocatedBytesPerOperation"],s["operationsPerSecond"],s["tailBytes"]))
out=[]
for scenario in sorted({k[0] for k in data}):
    a,b=[data[(scenario,v)] for v in ("A","B")]
    aa,bb=stat([x[0] for x in a]),stat([x[0] for x in b])
    at,bt=stat([x[1] for x in a]),stat([x[1] for x in b])
    row={"scenario":scenario,"A_alloc":aa,"B_alloc":bb,"delta_B_minus_A":round(bb["median"]-aa["median"],3),
         "A_"+("ns" if kind=="micro" else "qps"):at,"B_"+("ns" if kind=="micro" else "qps"):bt,
         "performance_delta_percent":round(100*(bt["median"]/at["median"]-1),3),
         "A_"+("gen0" if kind=="micro" else "tail_bytes"):stat([x[2] for x in a]),
         "B_"+("gen0" if kind=="micro" else "tail_bytes"):stat([x[2] for x in b])}
    out.append(row)
    print(json.dumps(row),flush=True)
(root/"summary.json").write_text(json.dumps(out,indent=2)+"\n")
