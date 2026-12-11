import argparse
import json
import os
import pathlib
import platform
import subprocess

parser = argparse.ArgumentParser()
for arg in ("stock", "candidate", "output"):
    parser.add_argument(f"--{arg}", required=True, type=pathlib.Path)
args = parser.parse_args()
args.output.mkdir(parents=True, exist_ok=True)
cpus = sorted(os.sched_getaffinity(0))
if len(cpus) < 4:
    raise RuntimeError(f"Four separate logical CPUs required: {cpus}")
masks = {"server": cpus[:2], "client": cpus[2:4]}
all_processes = []

def receive(proc, prefix):
    while True:
        line = proc.stdout.readline()
        if not line:
            raise RuntimeError(f"Exited before {prefix!r}; code={proc.poll()}")
        if line.startswith(prefix):
            return line[len(prefix):].strip()

def send(proc, message):
    proc.stdin.write(message + "\n")
    proc.stdin.flush()

def start(dll, label, role, *argv):
    log = (args.output / f"{label}-{role}.log").open("w")
    proc = subprocess.Popen(
        ["taskset", "-c", ",".join(map(str, masks[role])), "dotnet", str(dll),
         "--validate-endpoint-observer", role, *argv],
        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=log, text=True, bufsize=1)
    all_processes.append((proc, log))
    return proc

def prepared(dll, label):
    server = start(dll, label, "server")
    port = receive(server, "BENCH_PORT ")
    client = start(dll, label, "client", port, "64")
    receive(client, "BENCH_READY")
    return {"server": server, "client": client}

def mark(proc):
    send(proc, "mark")
    return json.loads(receive(proc, "BENCH_MARK "))

def metrics(pairs, arm, label, seconds, sample):
    pair = pairs[arm]
    parked = pairs["B" if arm == "A" else "A"]
    park0 = {k: mark(v) for k, v in parked.items()} if sample else {}
    start_server = mark(pair["server"])
    send(pair["client"], f"run {seconds} " + ("sample" if sample else "warm"))
    c = json.loads(receive(pair["client"], "BENCH_RESULT "))
    end_server = mark(pair["server"])
    park1 = {k: mark(v) for k, v in parked.items()} if sample else {}
    n = c["Count"]
    elapsed = c["WallMs"]
    scpu = end_server["CpuMs"] - start_server["CpuMs"]
    sallocated = end_server["Allocated"] - start_server["Allocated"]
    sleeping = {k: (park1[k]["CpuMs"] - v["CpuMs"]) / elapsed for k, v in park0.items()}
    row = {
        "arm": label, "schema": "same pair and session retained", "pids": {k: v.pid for k, v in pair.items()},
        "n": n, "qps": 1000*n/elapsed, "client_cpu_us": 1000*c["CpuMs"]/n,
        "server_cpu_us": 1000*scpu/n, "total_cpu_us": 1000*(c["CpuMs"]+scpu)/n,
        "client_b": c["Allocated"]/n, "server_b": sallocated/n,
        "client_active_cores": c["CpuMs"]/elapsed, "server_active_cores": scpu/elapsed,
        "parked_cores": sleeping, "acquired": c["Acquired"], "reported": c["Reported"],
        "peak_active": c["PeakActive"], "errors": c["Errors"],
        "samples": c["Samples"], "p50_us": c["P50Us"], "p90_us": c["P90Us"],
        "p99_us": c["P99Us"], "p999_us": c["P999Us"], "overflow": c["Overflow"],
    }
    (args.output/f"{label}.json").write_text(json.dumps(row, indent=2)+"\n")
    print("BITMAP "+json.dumps(row), flush=True)
    if n != c["Acquired"] or n != c["Reported"] or c["Errors"] or c["PeakActive"] != 64:
        raise RuntimeError(f"Physical same-policy/64 pressure witness failed: {label}")
    if sample and (c["Samples"] < 10_000 or c["P999Us"] >= 16_384 or max(sleeping.values()) > 0.075):
        raise RuntimeError(f"Percentile or standby isolation check failed: {label}")
    return row

def drift(before, after, key):
    return 100*(after[key]/before[key]-1)

def occupied(r):
    c,s = r["client_active_cores"],r["server_active_cores"]
    return min(c,s)>=1.50 and c+s>=3.20

def settle(pairs, version, label):
    previous = None
    for i in range(6):
        r = metrics(pairs, version, f"{label}-warm{i}", 6, False)
        if previous and occupied(previous) and occupied(r) and abs(drift(previous,r,"qps")) <= 8 and abs(drift(previous,r,"total_cpu_us")) <= 5:
            return
        previous = r
    raise RuntimeError(f"Predeclared warm occupancy did not stabilize: {label}; no qualified timed arm")

def delta(a, b):
    keys = ["qps", "client_cpu_us", "server_cpu_us", "total_cpu_us", "p50_us", "p90_us", "p99_us", "p999_us"]
    return {**{k: drift(a, b, k) for k in keys},
            "client_bytes_saved": a["client_b"]-b["client_b"], "server_bytes_saved": a["server_b"]-b["server_b"]}

try:
    paired = {"A": prepared(args.stock, "stock"), "B": prepared(args.candidate, "candidate")}
    print("BITMAP_HOST "+json.dumps({"machine": platform.platform(), "masks": masks}), flush=True)
    rows = {}
    for label in ("A0", "A1", "B0", "B1", "A2"):
        settle(paired, label[0], label)
        rows[label] = metrics(paired, label[0], label, 20, True)
    aa0 = delta(rows["A0"], rows["A1"])
    aa1 = delta(rows["A1"], rows["A2"])
    occupancy = all(occupied(x) for x in rows.values())
    aa = occupancy and all(abs(x[k])<=3 for x in (aa0,aa1) for k in ("qps","total_cpu_us"))
    result = {"rows": rows, "initial_stock_anchor": aa0, "final_stock_anchor": aa1,
              "ab": delta(rows["A1"], rows["B0"]), "ba": delta(rows["A2"], rows["B1"]),
              "stock_timing_qualified": aa, "occupied_in_all_measurements": occupancy}
    (args.output/"summary.json").write_text(json.dumps(result,indent=2)+"\n")
    print("BITMAP_SUMMARY "+json.dumps({k:v for k,v in result.items() if k != "rows"}), flush=True)
    for p,_ in reversed(all_processes):
        send(p,"exit")
    for p,_ in reversed(all_processes):
        if p.wait(timeout=15) != 0:
            raise RuntimeError("Persistent participant did not exit normally")
finally:
    for p,log in reversed(all_processes):
        if p.poll() is None:
            p.kill()
            p.wait()
        log.close()
