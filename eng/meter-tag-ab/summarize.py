from pathlib import Path
import sys, re, json, statistics
root=Path(sys.argv[1])
rows={}
for path in sorted(root.glob("*.log")):
    version=path.stem.split("-")[0]
    for m in re.finditer(r"\[MeterTags\] mode=(\S+) sample=(\d+) operations=(\d+) bytes=(\d+) bytesPerOp=(\S+) nsPerOp=(\S+)",path.read_text()):
        mode,sample,count,bytes_,b,ns=m.groups()
        rows.setdefault((version,mode),[]).append((int(count),int(bytes_),float(ns)))
def stat(values):
    return {"median":statistics.median(values),"min":min(values),"max":max(values),"n":len(values)}
expected={"known-status","capacity-off","unsupported-capacity-off","attempt-failure-off","capacity-on","unsupported-capacity-on","failed-call-meter"}
assert {m for v,m in rows}==expected
result=[]
for mode in sorted(expected):
    a,b=rows[("A",mode)],rows[("B",mode)]
    assert len(a)==len(b)==20
    sa,sb=stat([by/n for n,by,t in a]),stat([by/n for n,by,t in b])
    ta,tb=stat([t for n,by,t in a]),stat([t for n,by,t in b])
    row={"mode":mode,"A_bytes":sa,"B_bytes":sb,"delta_bytes":sb["median"]-sa["median"],"A_ns":ta,"B_ns":tb,"delta_ns_pct":100*(tb["median"]/ta["median"]-1)}
    result.append(row)
    print(json.dumps(row),flush=True)
(root/"summary.json").write_text(json.dumps(result,indent=2)+"\n")
