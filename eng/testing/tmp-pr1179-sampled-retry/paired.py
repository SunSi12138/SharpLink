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

def execute(name, dll, cpus, output, arm, probe_mode):
    probe = probe_mode is not None
    env = dict(os.environ)
    if probe:
        env['SHARPLINK_1179_PROBE_MODE'] = probe_mode
    procs = []
    with (output / f"{name}-server.err").open("w") as slog, (output / f"{name}-client.err").open("w") as clog:
        def start(args, mask, log):
            proc = subprocess.Popen(["taskset", "--cpu-list", ",".join(map(str, mask)),
                "dotnet", str(dll), "--sampled-retry-observer", *args], stdin=subprocess.PIPE,
                stdout=subprocess.PIPE, stderr=log, text=True, bufsize=1, env=env)
            procs.append(proc)
            return proc
        try:
            server = start(["server", "probe" if probe else "exact"], cpus[:2], slog)
            port = wait_prefix(server, "BENCH_PORT ")
            client = start(["client", port, ("3" if probe else "18"), ("5" if probe else "52")], cpus[2:4], clog)
            wait_prefix(client, "BENCH_READY")
            send(server, "start")
            wait_prefix(server, "BENCH_STARTED")
            send(client, "start")
            cr = json.loads(wait_prefix(client, "BENCH_RESULT "))
            send(server, "stop")
            sr = json.loads(wait_prefix(server, "BENCH_RESULT "))
            send(client, "exit")
            if server.wait(timeout=15) or client.wait(timeout=15):
                raise RuntimeError("peer exit failure")
            n = cr["Count"]
            row = {"arm": arm, "client": cr, "server": sr, "qps": 1000*n/cr["WallMs"],
                "client_cpu_us": 1000*cr["CpuMs"]/n, "server_cpu_us": 1000*sr["CpuMs"]/n,
                "total_cpu_us": 1000*(cr["CpuMs"]+sr["CpuMs"])/n,
                "client_b": cr["Allocated"]/n, "server_b": sr["Allocated"]/n,
                "p50": cr["P50"], "p90": cr["P90"], "p99": cr["P99"], "p999": cr["P999"]}
            (output/(name+".json")).write_text(json.dumps(row, indent=2)+"\n")
            print(json.dumps({"case": name, "instrumented": probe, **row}), flush=True)
            if (n < (5000 if probe else 100000) or sr["Success"] != n or cr["Logical"] != n or
                    cr["Attempt"] != n or cr["Invalid"]):
                raise RuntimeError(f"Lost successful sampled single-attempt parity: {row}")
            if probe:
                expected = n if probe_mode == "full" else 0
                requested = "AllDataAndRecorded" if probe_mode == "full" else "PropagationData"
                if cr["PreexistingListener"] or cr["ProbeHits"] != expected or cr["RequestedSampling"] != requested:
                    raise RuntimeError(f"Incorrect standalone sampling route: {row}")
            return row
        except Exception:
            for label, handle in (("server", slog), ("client", clog)):
                handle.flush()
                print(f"{name} {label} stderr: " +
                      (output/f"{name}-{label}.err").read_text(errors="replace")[-10000:], flush=True)
            raise
        finally:
            for proc in reversed(procs):
                if proc.poll() is None:
                    proc.kill()
                    proc.wait()

parser = argparse.ArgumentParser()
parser.add_argument("--stock", required=True, type=pathlib.Path)
parser.add_argument("--candidate", required=True, type=pathlib.Path)
parser.add_argument("--output", required=True, type=pathlib.Path)
parser.add_argument("--probe-mode", choices=("full", "propagation"))
args = parser.parse_args()
args.output.mkdir(parents=True, exist_ok=True)
cpus = sorted(os.sched_getaffinity(0))
if len(cpus) < 4:
    raise RuntimeError(f"need four runner CPUs, got {cpus}")
dlls = {"A": args.stock, "B": args.candidate}
names = ("B",) if args.probe_mode else ("A0", "A1", "B0", "B1", "A2")
rows = {}
for case in names:
    rows[case] = execute((("probe-"+args.probe_mode+"-") if args.probe_mode else "exact-")+case, dlls[case[0]], cpus,
        args.output, case[0], args.probe_mode)
    time.sleep(1)
result = {"machine": platform.platform(), "server_cpus": cpus[:2], "client_cpus": cpus[2:4],
    "scope": "actual TCP c24, prepared static direct idempotent client with Retry enabled, exactly one attempt per call, full client Activity, no server Activity/interceptors/Meter",
    "rows": rows}
if not args.probe_mode:
    fields = ("qps", "client_cpu_us", "server_cpu_us", "total_cpu_us", "client_b", "server_b", "p50","p90","p99","p999")
    pct = lambda a,b: {f: {"delta": rows[b][f]-rows[a][f], "pct": (100*(rows[b][f]/rows[a][f]-1)) if rows[a][f] else None} for f in fields}
    result["AA-first"] = pct("A0","A1")
    result["AA-last"] = pct("A1","A2")
    result["AB"] = pct("A1","B0")
    result["BA"] = pct("A2","B1")
    result["BB"] = pct("B0","B1")
(args.output/(f"observer-proof-{args.probe_mode}.json" if args.probe_mode else "summary.json")).write_text(json.dumps(result, indent=2)+"\n")
print(json.dumps(result), flush=True)
