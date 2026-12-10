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

def meas(name, dll, mode, cpus, out):
    processes = []
    with (out / f"{name}-server.log").open("w") as slog, (out / f"{name}-client.log").open("w") as clog:
        def start(args, mask, log):
            p = subprocess.Popen(["dotnet", str(dll), "--validate-rate-owner", *args], stdin=subprocess.PIPE,
                                 stdout=subprocess.PIPE, stderr=log, text=True, bufsize=1)
            processes.append(p)
            os.sched_setaffinity(p.pid, mask)
            return p
        try:
            s = start(["server", mode], cpus[:2], slog)
            port = wait_prefix(s, "BENCH_PORT ")
            c = start(["client", port, "16", "5", "12"], cpus[2:4], clog)
            wait_prefix(c, "BENCH_READY")
            send(s, "start")
            wait_prefix(s, "BENCH_STARTED")
            send(c, "start")
            wait_prefix(c, "BENCH_MEASURE_COMPLETE")
            send(s, "stop")
            sr = json.loads(wait_prefix(s, "BENCH_RESULT "))
            cr = json.loads(wait_prefix(c, "BENCH_RESULT "))
            send(c, "exit")
            if s.wait(timeout=15) != 0 or c.wait(timeout=15) != 0:
                raise RuntimeError("process exit failure")
            n = cr["Count"]
            if n < 1000 or sr["InitialOutstanding"] or sr["FinalOutstanding"]:
                raise RuntimeError(f"insufficient samples or unfinished queue: {cr} {sr}")
            ratio = sr["Queued"] / n
            row = {
                "arm": name, "mode": mode, "client": cr, "server": sr,
                "qps": 1000 * n / cr["WallMs"],
                "client_cpu_us": 1000 * cr["CpuMs"] / n, "server_cpu_us": 1000 * sr["CpuMs"] / n,
                "client_b": cr["Allocated"] / n, "server_b": sr["Allocated"] / n,
                "p50_us": cr["P50Us"], "p90_us": cr["P90Us"], "p99_us": cr["P99Us"],
                "queued_fraction": ratio,
            }
            (out / (name + ".json")).write_text(json.dumps(row, indent=2) + "\n")
            if (mode == "queued" and ratio < 0.85) or (mode == "immediate" and ratio != 0):
                raise RuntimeError(f"incorrect transport shape: {row}")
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
    raise RuntimeError(f"Need at least 4 logical CPUs for isolated client/server masks, found {cpus}")
raw = {"machine": platform.platform(), "server_cpus": cpus[:2], "client_cpus": cpus[2:4], "modes": {}}
keys = ("qps", "client_cpu_us", "server_cpu_us", "client_b", "server_b", "p50_us", "p90_us", "p99_us")
def delta(old, new):
    return {k: {"change": new[k]-old[k], "pct": None if old[k] <= 0 else 100*(new[k]/old[k]-1)}
            for k in keys}

for mode in ("queued", "immediate"):
    rows = {}
    sequence = (("A0", args.stock), ("A1", args.stock), ("B0", args.candidate),
                ("B1", args.candidate), ("A2", args.stock))
    for arm, dll in sequence:
        rows[arm] = meas(mode + "-" + arm, dll, mode, cpus, args.output)
        time.sleep(1)
    raw["modes"][mode] = {
        "rows": rows,
        "stock_anchor_initial": delta(rows["A0"], rows["A1"]),
        "stock_anchor_after": delta(rows["A1"], rows["A2"]),
        "ab_candidate_minus_stock": delta(rows["A1"], rows["B0"]),
        "ba_candidate_minus_stock": delta(rows["A2"], rows["B1"]),
        "candidate_anchor": delta(rows["B0"], rows["B1"]),
    }
    (args.output / "summary.json").write_text(json.dumps(raw, indent=2) + "\n")
    print(json.dumps({mode: raw["modes"][mode]}, indent=2), flush=True)
