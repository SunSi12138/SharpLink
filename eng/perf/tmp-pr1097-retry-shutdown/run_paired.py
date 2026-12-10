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
            p = subprocess.Popen(["dotnet", str(dll), "--validate-retry-shared-stop", *args], stdin=subprocess.PIPE,
                                 stdout=subprocess.PIPE, stderr=log, text=True, bufsize=1)
            processes.append(p)
            os.sched_setaffinity(p.pid, mask)
            return p
        try:
            s = start(["server"], cpus[:2], slog)
            port = wait_prefix(s, "BENCH_PORT ")
            c = start(["client", port, str(workers), "18", "52"], cpus[2:4], clog)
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
                "p50": cr["P50"], "p90": cr["P90"], "p99": cr["P99"], "p999": cr["P999"],
            }
            (out / (name + ".json")).write_text(json.dumps(row, indent=2) + "\n")
            if (n < 100000 or cr["WallMs"] < 51000 or cr["PolicyCalls"] != n or cr["InvalidPolicy"]
                    or cr["Acquired"] != 2*n or cr["Reported"] != 2*n or cr["Failed"] != n
                    or cr["InvalidAdmission"] or cr["Overflow"]
                    or sr["Failed"] != n or sr["Succeeded"] != n or sr["BackedOff"] < 0.99*n
                    or cr["CpuMs"] + sr["CpuMs"] < 3000):
                raise RuntimeError(f"invalid real timed Retry witness: {row}")
            print(json.dumps(row), flush=True)
            return row
        except Exception:
            for kind, log in (("server", slog), ("client", clog)):
                log.flush()
                pth = out / f"{name}-{kind}.log"
                print(f"{kind} stderr for {name}: {pth.read_text(errors='replace')[-8000:]}", flush=True)
            raise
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
raw = {"machine": platform.platform(), "server_cpus": cpus[:2], "client_cpus": cpus[2:4],
       "case": "real named TCP, c24, one Unavailable+5ms delay+success, 30-second deadline, caller token None"}
keys = ("qps", "client_cpu_us", "server_cpu_us", "total_cpu_us", "client_b", "server_b", "total_b",
        "p50", "p90", "p99", "p999")
def delta(old, new):
    return {k: {"change": new[k]-old[k], "pct": None if old[k] <= 0 else 100*(new[k]/old[k]-1)}
            for k in keys}

rows = {}
sequence = (("A0", args.stock), ("A1", args.stock), ("B0", args.candidate),
            ("B1", args.candidate), ("A2", args.stock))
for arm, dll in sequence:
    rows[arm] = meas(f"timed-retry-c24-{arm}", dll, 24, cpus, args.output)
    time.sleep(1)
raw.update({
    "rows": rows,
    "stock_anchor_initial": delta(rows["A0"], rows["A1"]),
    "stock_anchor_after": delta(rows["A1"], rows["A2"]),
    "ab_candidate_minus_stock": delta(rows["A1"], rows["B0"]),
    "ba_candidate_minus_stock": delta(rows["A2"], rows["B1"]),
    "candidate_anchor": delta(rows["B0"], rows["B1"]),
})
(args.output / "summary.json").write_text(json.dumps(raw, indent=2) + "\n")
print(json.dumps(raw), flush=True)
