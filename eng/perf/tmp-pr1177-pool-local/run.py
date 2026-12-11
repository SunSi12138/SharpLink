import argparse, csv, json, os, statistics, subprocess
from pathlib import Path

p=argparse.ArgumentParser()
for k in ("scan","bitmap","probe","output"):
    p.add_argument("--"+k,type=Path,required=True)
args=p.parse_args()
args.output.mkdir(parents=True,exist_ok=True)
cpus=sorted(os.sched_getaffinity(0))
if len(cpus)<4: raise RuntimeError("Need four available CPUs")
mask=",".join(map(str,cpus[:4]))
triples=[]
def arm(label,dll,scenario,iterations,prefix):
    proc=subprocess.run(["taskset","-c",mask,"dotnet",str(dll),
        "--observer-pool-local",scenario,str(iterations)],text=True,capture_output=True,timeout=60)
    (args.output/(label+".log")).write_text(proc.stdout+proc.stderr)
    if proc.returncode: raise RuntimeError(label+":\n"+proc.stdout+"\n"+proc.stderr)
    lines=[x for x in proc.stdout.splitlines() if x.startswith(prefix+" ")]
    if len(lines)!=1: raise RuntimeError(label+" missing one "+prefix)
    row=json.loads(lines[0][len(prefix)+1:])
    (args.output/(label+".json")).write_text(json.dumps(row,indent=2)+"\n")
    print(label,json.dumps(row),flush=True)
    return row

witness=arm("forced-collision",args.probe,"collision",1,"POOL_COLLISION")
assert witness["Held"]==30 and witness["Hits"]==1 and witness["FallbackWithFreeSlot"]==1
for scenario in ("full","contended"):
    for label,dll in (("scan-1",args.scan),("bitmap-1",args.bitmap),
                      ("bitmap-2",args.bitmap),("scan-2",args.scan)):
        row=arm(f"{scenario}-{label}",dll,scenario,1_500_000,"POOL_LOCAL")
        assert row["Count"]==6_000_000 and row["Hits"]+row["Fallbacks"]==row["Count"]
        if scenario=="full":
            assert row["Held"]==32 and row["Hits"]==0
        else:
            assert row["Held"]==30 and row["Hits"]>0
        triples.append({"scenario":scenario,"arm":label,"hits":row["Hits"],
            "fallbacks":row["Fallbacks"],"bytes_per_rent":row["Allocated"]/row["Count"],
            "cpu_ns_per_rent":row["CpuMs"]*1e6/row["Count"],"wall_ns_per_rent":row["WallMs"]*1e6/row["Count"]})
reason_counts={}
for scenario in ("full","contended"):
    row=arm(f"{scenario}-diagnostic",args.probe,scenario,125_000,"POOL_LOCAL")
    assert row["EmptySeen"]+row["CollisionFull"]+row["CollisionOpen"]==row["Fallbacks"]
    if scenario=="full":
        assert row["Fallbacks"]==row["EmptySeen"]==row["Count"]
    reason_counts[scenario]={k:row[k] for k in ("Held","Workers","Count","Hits","Fallbacks","EmptySeen","CollisionFull","CollisionOpen")}
summary={"scope":"same product base, actual old scan file vs current bitmap; no physical RPC or latency",
         "affinity":cpus[:4],"comparison_uninstrumented":triples,
         "reasons_from_separate_instrumented_build":reason_counts,"forced_collision":witness}
(args.output/"summary.json").write_text(json.dumps(summary,indent=2)+"\n")
with (args.output/"comparison.csv").open("w") as csvfile:
    w=csv.DictWriter(csvfile,fieldnames=list(triples[0]))
    w.writeheader()
    w.writerows(triples)
print("POOL_LOCAL_SUMMARY "+json.dumps(summary),flush=True)
