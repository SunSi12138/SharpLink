"""Fixed baseline-only P01 A/A planned pairs. Presence of output is not acceptance."""
import argparse
import importlib.util
import json
import math
from pathlib import Path

HERE=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location("p01_hosted_review",HERE/"verify-hosted.py")
review=importlib.util.module_from_spec(spec)
spec.loader.exec_module(review)
driver=review.isolate
PLAN=json.loads((HERE/"aa-plan.json").read_text())
SYMMETRIC=("throughput","receiverCpuNsPerRpc","actualStartP99Ms","scheduledP99Ms")

def need(value,message):
    if not value: raise ValueError(message)

def hard_measurement(window,recv):
    w=recv["tcpWindow"]
    count=window["count"]
    need(w["scope"]==PLAN["windowScope"] and
         0<w["counterStart"]<=recv["epoch"]<recv["drained"]<=w["counterEnd"],
         "Counter interval fails to enclose scheduled issues through physical drain")
    need(w["bytesAfter"]>=w["bytesBefore"]>=0 and w["cpuAfter"]>w["cpuBefore"]>=0,
         "Invalid process allocation or CPU counters")
    n=window["counts"].get("Success",0)
    if n==0: return None
    need(n<=count,"Incorrect success total")
    result={"throughput":window["completedThroughDrainPerSecond"],
            "receiverCpuNsPerRpc":100*(w["cpuAfter"]-w["cpuBefore"])/n,
            "actualStartP99Ms":window["p99Ms"]["actualStartSuccess"],
            "scheduledP99Ms":window["p99Ms"]["intendedToSuccess"],
            "managedBytesPerRpc":(w["bytesAfter"]-w["bytesBefore"])/n,
            "counter":w}
    need(all(math.isfinite(result[k]) and result[k]>0 for k in SYMMETRIC),
         "Unusable timing/CPU metric")
    return result

def pair_result(a,b,idx,order):
    return {"pair":idx,"order":order,
            "driftPercent":{k:100*(b[k]-a[k])/a[k] for k in SYMMETRIC},
            "allocationDriftBytesPerRpc":b["managedBytesPerRpc"]-a["managedBytesPerRpc"]}

def decision(pairs):
    complete=len(pairs)==len(PLAN["pairOrder"])
    if not complete:
        return {"complete":False,"aaGate":False,"reason":"Hard workload stop; no inference from partial A/A"}
    max_percent={k:max(abs(p["driftPercent"][k]) for p in pairs) for k in SYMMETRIC}
    max_b=max(abs(p["allocationDriftBytesPerRpc"]) for p in pairs)
    return {"complete":True,
            "aaGate":max(max_percent.values())<=PLAN["maxPercent"] and max_b<=PLAN["maxBytesPerRpc"],
            "maxDriftPercent":max_percent,"maxDriftBytesPerRpc":max_b}

def validate_cell(raw,out,expected_binary,identity):
    checked,recv=review.replay(raw,PLAN["count"],False,True)
    need(all(out[k]==v for k,v in checked.items()),"Live/raw discrepancy")
    server=expected_binary.parent/"SharpLink.Server.dll"
    actual=recv["exactTcp"]
    need(actual["source"]=="standalone generated P01" and Path(actual["server"]).resolve()==server.resolve() and
         review.sha(server)==identity["serverSha256"] and review.sha(expected_binary)==identity["fixtureSha256"] and
         len(actual["physical"])==len(set(actual["physical"]))==PLAN["sessions"] and
         actual["heldCounts"]==[1]*PLAN["sessions"] and actual["beforeWarmWindow"]>=PLAN["sessions"],
         "Exact generated tracked path, loaded DLL, or sessions changed")
    metrics=hard_measurement(checked,recv)
    report={"eligible":checked["eligible"],"counts":checked["counts"],"metrics":metrics,
            "late":checked["lateStarts"],"raw":checked["raw"],"input":out,"heldCounts":actual["heldCounts"],
            "scheduledToAnyTerminalP99Ms":review.all_terminals_p99(raw)}
    return report

def main(guard,binary):
    g=review.check_same_run(guard)
    need(binary.is_absolute() and binary.is_file(),"Need exact built absolute binary path")
    need(g["sources"]=={"baseCommit":PLAN["source"],"baseTree":PLAN["tree"]} and
         PLAN["count"]==driver.PLAN["count"] and PLAN["rate"]==driver.PLAN["rate"] and
         PLAN["sessions"]==driver.PLAN["slots"] and PLAN["maxPercent"]==2.0 and PLAN["maxBytesPerRpc"]==4.0 and
         PLAN["pairOrder"]==[["R","C"],["C","R"],["C","R"],["R","C"]], "Frozen A/A plan changed")
    d=HERE/"aa"
    d.mkdir()
    identity={"guard":g,"plan":PLAN,"planSha256":review.sha(HERE/"aa-plan.json"),
              "driverSha256":review.sha(HERE/"aa-hosted.py"),"fixturePath":str(binary),
              "fixtureSha256":review.sha(binary),"serverSha256":review.sha(binary.parent/"SharpLink.Server.dll"),
              "independentIssuerSha256":review.sha(driver.PROBE), "host":driver.host(),"start":driver.stamp()}
    driver.put(d/"manifest.json",identity)
    pairs=[]
    cells=[]
    def summarize(extra):
        report={**decision(pairs),**extra,"plannedPairs":len(PLAN["pairOrder"]),"completedPairs":len(pairs),
                "formalAB":False,"mergeEvidence":False,"rate":PLAN["rate"],"pairs":pairs,"cells":cells,
                "finished":driver.stamp()}
        driver.put(d/"summary.json",report)
        print(json.dumps(report,indent=2,sort_keys=True))
    cell=None
    try:
        for idx,order in enumerate(PLAN["pairOrder"],1):
            current={}
            for slot in order:
                cell=f"pair-{idx}-{slot}"
                need(review.check_same_run(guard)==g and review.sha(driver.PROBE)==identity["independentIssuerSha256"]
                     and review.sha(binary)==identity["fixtureSha256"] and
                     review.sha(binary.parent/"SharpLink.Server.dll")==identity["serverSha256"],
                     "Changed exact build, boot, or calibrated runner identity")
                result=driver.collective(d,cell,PLAN["count"],False,binary)
                reviewed=validate_cell(d/cell,result,binary,identity)
                record={"pair":idx,"slot":slot,"cell":cell,**reviewed}
                driver.put(d/cell/"reviewed.json",record)
                cells.append(record)
                if not reviewed["eligible"]:
                    summarize({"stop":"HARD_WORKLOAD_INELIGIBLE","failedCell":cell})
                    return
                current[slot]=reviewed["metrics"]
            pairs.append(pair_result(current["R"],current["C"],idx,order))
        summarize({"stop":None})
    except Exception as error:
        summarize({"stop":"HARD_RECEIPT_INVALID","failedCell":cell,"error":repr(error)})
        raise

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--guard",type=Path,required=True)
    parser.add_argument("--binary",type=Path,required=True)
    args=parser.parse_args()
    main(args.guard,args.binary)
