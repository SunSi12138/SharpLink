import argparse, csv, json, os, statistics, subprocess
from pathlib import Path

p=argparse.ArgumentParser()
for k in ("current","retry","current-probe","retry-probe","output"):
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


for scenario in ("full","contended"):
    for label,dll in (("A0",args.current),("A1",args.current),("B1",args.retry),
                      ("B2",args.retry),("A2",args.current)):
        row=arm(f"{scenario}-{label}",dll,scenario,2_000_000,"POOL_LOCAL")
        assert row["Count"]==8_000_000 and row["Hits"]+row["Fallbacks"]==row["Count"]
        assert (row["Held"]==32 and row["Hits"]==0) if scenario=="full" else (row["Held"]==30 and row["Hits"]>0)
        triples.append({"scenario":scenario,"arm":label,"hits":row["Hits"],
            "fallbacks":row["Fallbacks"],"bytes_per_rent":row["Allocated"]/row["Count"],
            "cpu_ns_per_rent":row["CpuMs"]*1e6/row["Count"],"wall_ns_per_rent":row["WallMs"]*1e6/row["Count"]})
reason_counts={}
for scenario in ("full","contended"):
    for label,dll in (("current",args.current_probe),("retry",args.retry_probe)):
        row=arm(f"{scenario}-{label}-diagnostic",dll,scenario,250_000,"POOL_LOCAL")
        assert row["Count"]==1_000_000 and row["EmptySeen"]+row["CollisionFull"]+row["CollisionOpen"]==row["Fallbacks"]
        assert row["RetryWon"]<=row["Hits"] and (label=="retry" or row["RetryWon"]==0)
        if scenario=="full":
            assert row["Fallbacks"]==row["EmptySeen"]==row["Count"] and row["RetryWon"]==0
        reason_counts[scenario+"-"+label]={k:row[k] for k in ("Held","Workers","Count","Hits","Fallbacks","EmptySeen","CollisionFull","CollisionOpen","RetryWon")}
summary={"scope":"exact current bitmap A versus one bounded retry B; process CPU only, no RPC",
         "affinity":cpus[:4],"comparison_uninstrumented":triples,
         "reasons_from_separate_instrumented_build":reason_counts}
(args.output/"summary.json").write_text(json.dumps(summary,indent=2)+"\n")
with (args.output/"comparison.csv").open("w") as csvfile:
    w=csv.DictWriter(csvfile,fieldnames=list(triples[0]))
    w.writeheader()
    w.writerows(triples)
print("POOL_RETRY_SUMMARY "+json.dumps(summary),flush=True)
