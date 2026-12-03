from pathlib import Path
import re,sys,json,statistics
root=Path(sys.argv[1])
rows={}
for path in sorted(root.glob("*.log")):
    version=path.stem.split("-")[0]
    s=path.read_text()
    assert "[StreamTelemetry] PASS" in s, path
    for m in re.finditer(r"\[StreamTelemetry\] mode=(\S+) sample=(\d+) streams=(\d+) bytes=(\d+) bytesPerStream=(\S+) nsPerStream=(\S+)",s):
        mode,sample,count,bytes_,b,ns=m.groups()
        rows.setdefault((version,mode),[]).append((int(count),int(bytes_),float(ns)))
def stat(x): return {"median":statistics.median(x),"min":min(x),"max":max(x),"n":len(x)}
expected={"server-off","server-sync","server-abandon","duplex-sync","duplex-abandon","server-pending"}
assert {m for v,m in rows}==expected
out=[]
for mode in sorted(expected):
    a,b=rows["A",mode],rows["B",mode]
    assert len(a)==len(b)==20
    sa,sb=stat([by/n for n,by,t in a]),stat([by/n for n,by,t in b])
    ta,tb=stat([t for n,by,t in a]),stat([t for n,by,t in b])
    row={"mode":mode,"A_bytes":sa,"B_bytes":sb,"delta_bytes":sb["median"]-sa["median"],"A_ns":ta,"B_ns":tb,"delta_ns_pct":100*(tb["median"]/ta["median"]-1)}
    out.append(row)
    print(json.dumps(row),flush=True)
(root/"summary.json").write_text(json.dumps(out,indent=2)+"\n")
