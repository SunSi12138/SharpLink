import argparse
import json
import os
import pathlib
import platform
import subprocess
import time

def wait_prefix(proc, prefix):
    while True:
        line = proc.stdout.readline()
        if not line:
            raise RuntimeError(f"Exited before {prefix!r}; code={proc.poll()}")
        if line.startswith(prefix):
            return line[len(prefix):].strip()

def send(proc, message):
    proc.stdin.write(message + "\n")
    proc.stdin.flush()

def meas(name, dll, workers, cpus, out):
    processes = []
    with (out / f"{name}-server.log").open("w") as slog, (out / f"{name}-client.log").open("w") as clog:
        def start(args, mask, log):
            p = subprocess.Popen(["dotnet", str(dll), "--validate-endpoint-observer", *args], stdin=subprocess.PIPE,
                                 stdout=subprocess.PIPE, stderr=log, text=True, bufsize=1)
            processes.append(p)
            os.sched_setaffinity(p.pid, mask)
            return p
        try:
            s = start(["server"], cpus[:2], slog)
            port = wait_prefix(s, "BENCH_PORT ")
            c = start(["client", port, str(workers), "5", "12"], cpus[2:4], clog)
            wait_prefix(c, "BENCH_READY")
            send(s, "start")
            wait_prefix(s, "BENCH_STARTED")
            send(c, "start")
            cr = json.loads(wait_prefix(c, "BENCH_RESULT "))
            send(s, "stop")
            sr = json.loads(wait_prefix(s, "BENCH_RESULT "))
            send(c, "exit")
            if s.wait(timeout=15) != 0 or c.wait(timeout=15) != 0:
                raise RuntimeError("process exit failure")
            n = cr["Count"]
            row = {
                "arm": name, "client": cr, "server": sr,
                "qps": 1000 * n / cr["WallMs"],
                "client_cpu_us": 1000 * cr["CpuMs"] / n, "server_cpu_us": 1000 * sr["CpuMs"] / n,
                "total_cpu_us": 1000 * (cr["CpuMs"] + sr["CpuMs"]) / n,
                "client_b": cr["Allocated"] / n, "server_b": sr["Allocated"] / n,
                "total_b": (cr["Allocated"] + sr["Allocated"]) / n,
            }
            (out / (name + ".json")).write_text(json.dumps(row, indent=2) + "\n")
            if n < 1000 or n != cr["Acquired"] or n != cr["Reported"] or cr["Errors"]:
                raise RuntimeError(f"not exactly one approved and reported physical attempt per RPC: {row}")
            if workers > 32 and cr["PeakActive"] <= 32:
                raise RuntimeError(f"never exceeded the 32-slot observer pool: {row}")
            print(json.dumps(row), flush=True)
            return row
        finally:
            for p in reversed(processes):
                if p.poll() is None:
                    p.kill()
                    p.wait()

parser = argparse.ArgumentParser()
for k in ("stock", "candidate", "output"):
    parser.add_argument(f"--{k}", required=True, type=pathlib.Path)
args = parser.parse_args()
args.output.mkdir(parents=True, exist_ok=True)
cpus = sorted(os.sched_getaffinity(0))
if len(cpus) < 4:
    raise RuntimeError(f"Need at least 4 logical CPUs for isolated masks, found {cpus}")
raw = {"machine": platform.platform(), "server_cpus": cpus[:2], "client_cpus": cpus[2:4], "concurrency": {}}
keys = ("qps", "client_cpu_us", "server_cpu_us", "total_cpu_us", "client_b", "server_b", "total_b")
def delta(old, new):
    return {k: {"change": new[k]-old[k], "pct": None if old[k] <= 0 else 100*(new[k]/old[k]-1)}
            for k in keys}

for workers in (24, 64):
    rows = {}
    sequence = (("A0", args.stock), ("A1", args.stock), ("B0", args.candidate),
                ("B1", args.candidate), ("A2", args.stock))
    for arm, dll in sequence:
        rows[arm] = meas(f"c{workers}-{arm}", dll, workers, cpus, args.output)
        time.sleep(1)
    raw["concurrency"][workers] = {
        "rows": rows,
        "stock_anchor_initial": delta(rows["A0"], rows["A1"]),
        "stock_anchor_after": delta(rows["A1"], rows["A2"]),
        "ab_candidate_minus_stock": delta(rows["A1"], rows["B0"]),
        "ba_candidate_minus_stock": delta(rows["A2"], rows["B1"]),
        "candidate_anchor": delta(rows["B0"], rows["B1"]),
    }
    (args.output / "summary.json").write_text(json.dumps(raw, indent=2) + "\n")
    print(json.dumps({workers: raw["concurrency"][workers]}, indent=2), flush=True)
