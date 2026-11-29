"""Same-job exact-dev A/A and baseline/candidate AB/BA, with all raw retained."""
import argparse
import importlib.util
import json
import math
from pathlib import Path
import random
import statistics

HERE=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location("p01_aa",HERE/"aa-hosted.py")
aa=importlib.util.module_from_spec(spec)
spec.loader.exec_module(aa)
review=aa.review
driver=aa.driver
PLAN=json.loads((HERE/"paired-plan.json").read_text())
need=aa.need

def current_identity(binary):
    return {"fixtureSha256":review.sha(binary),"serverSha256":review.sha(binary.parent/"SharpLink.Server.dll")}

def interval(values, logarithmic):
    rng=random.Random(PLAN["bootstrapSeed"])
    transform=math.log if logarithmic else float
    undo=math.exp if logarithmic else float
    y=[transform(v) for v in values]
    n=PLAN["bootstrapResamples"]
    distribution=sorted(statistics.median(rng.choices(y,k=len(y))) for _ in range(n))
    return {"median":undo(statistics.median(y)),
            "lower95":undo(distribution[int(n*.025)]),"upper95":undo(distribution[int(n*.975)])}

def ab_statistics(pairs):
    summary={}
    for k in aa.SYMMETRIC:
        summary[k]=interval([1+p["driftPercent"][k]/100 for p in pairs],True)
    summary["managedBytesPerRpc"]=interval([p["allocationDriftBytesPerRpc"] for p in pairs],False)
    gate=(summary["throughput"]["lower95"]>=PLAN["minimumThroughputRatio"] and
        all(summary[k]["upper95"]<=PLAN["maximumCostRatio"] for k in aa.SYMMETRIC if k!="throughput") and
        summary["managedBytesPerRpc"]["upper95"]<=PLAN["maximumAllocationUpperBytesPerRpc"])
    return summary,gate

def compare(guard,arms,receipt):
    g=review.check_same_run(guard)
    need(PLAN["candidateTree"]=="c13129ed7922b1757cafbb36df0e79eb5e3076e3" and
        (PLAN["minimumThroughputRatio"],PLAN["maximumCostRatio"],PLAN["maximumAllocationUpperBytesPerRpc"])
        ==(0.98,1.02,-16.0) and PLAN["pairOrderAB"]==
        [["R","C"],["C","R"],["C","R"],["R","C"],["C","R"],["R","C"],["R","C"],["C","R"]],
        "Unexpected A/B thresholds or balanced order")
    need(all(s.is_absolute() and s.is_file() for s in arms.values()),"Use prebuilt absolute exact fixture paths")
    build=review.read(receipt)
    live={s:current_identity(path) for s,path in arms.items()}
    need(build["baseCommit"]==PLAN["baseCommit"] and build["baseTree"]==PLAN["baseTree"] and
        build["candidateTree"]==PLAN["candidateTree"] and build["patchSha256"]==review.sha(HERE/"p01-candidate.patch") and
        build["arms"]["reference"]=={"fixture":live["R"]["fixtureSha256"],"server":live["R"]["serverSha256"]} and
        build["arms"]["candidate"]=={"fixture":live["C"]["fixtureSha256"],"server":live["C"]["serverSha256"]} and
        live["R"]["fixtureSha256"]==live["C"]["fixtureSha256"] and live["R"]["serverSha256"]!=live["C"]["serverSha256"],
        "Exact build provenance mismatch")
    d=HERE/"paired"
    d.mkdir()
    identity={"guard":g,"plan":PLAN,"planSha256":review.sha(HERE/"paired-plan.json"),
        "aaPlanSha256":review.sha(HERE/"aa-plan.json"),"driverSha256":review.sha(HERE/"paired-hosted.py"),
        "armPaths":{s:str(p) for s,p in arms.items()},"arms":live,"buildReceipt":build,
        "issuerSha256":review.sha(driver.PROBE),"host":driver.host(),"start":driver.stamp()}
    driver.put(d/"manifest.json",identity)

    current_aa=None
    pairs=[]
    cells=[]
    cell=None
    phase="aa"
    def summarize(status,**extra):
        s={"phase":phase,"status":status,"aa":current_aa,"abPairs":pairs,"abCells":cells,"plannedABPairs":len(PLAN["pairOrderAB"]),
            "completedABPairs":len(pairs),"mergeEvidence":False,"qualificationScope":"fixed offered rate c8 only",
            "fixedRateCellQualified":False,"finished":driver.stamp(),**extra}
        driver.put(d/"summary.json",s)
        print(json.dumps(s,indent=2,sort_keys=True))
    try:
        aa.main(guard,arms["R"])
        current_aa=review.read(HERE/"aa/summary.json")
        if not current_aa["complete"]:
            summarize("A_A_HARD_STOP_NO_AB")
            return
        # Noise in valid A/A cannot stop the predeclared diagnostic A/B.
        phase="ab"
        for idx,order in enumerate(PLAN["pairOrderAB"],1):
            slot_metrics={}
            for slot in order:
                cell=f"pair-{idx}-{slot}"
                need(review.check_same_run(guard)==g and review.sha(driver.PROBE)==identity["issuerSha256"] and
                     {s:current_identity(path) for s,path in arms.items()}==live,
                     "Runner or exact arm identity changed")
                output=driver.collective(d,cell,aa.PLAN["count"],False,arms[slot])
                obs=aa.validate_cell(d/cell,output,arms[slot],live[slot])
                record={"pair":idx,"slot":slot,"cell":cell,"arm":"reference" if slot=="R" else "candidate",**obs}
                driver.put(d/cell/"reviewed.json",record)
                cells.append(record)
                if not obs["eligible"]:
                    summarize("A_B_HARD_STOP_INCOMPLETE",failedCell=cell)
                    return
                slot_metrics[slot]=obs["metrics"]
            pairs.append(aa.pair_result(slot_metrics["R"],slot_metrics["C"],idx,order))
        stats,passes=ab_statistics(pairs)
        gate=current_aa["aaGate"] and passes
        status="EXPLORATORY_ONLY_AA_NOISE" if not current_aa["aaGate"] else (
            "FIXED_RATE_CELL_PASSED" if gate else "FIXED_RATE_CELL_DID_NOT_PASS")
        summarize(status,uncertainty=stats,abNumericalGate=passes,fixedRateCellQualified=gate)
    except Exception as error:
        summarize("HARD_RECEIPT_INVALID",failedCell=cell,error=repr(error))
        raise

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--guard",type=Path,required=True)
    parser.add_argument("--reference",type=Path,required=True)
    parser.add_argument("--candidate",type=Path,required=True)
    parser.add_argument("--build-receipt",type=Path,required=True)
    a=parser.parse_args()
    compare(a.guard,{"R":a.reference,"C":a.candidate},a.build_receipt)
