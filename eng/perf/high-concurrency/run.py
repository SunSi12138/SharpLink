#!/usr/bin/env python3
"""Paired single-session Unary and SendPump evidence, using two local Git revisions."""
import argparse
import csv
from datetime import datetime, timezone
import hashlib
import itertools
import json
import os
from pathlib import Path
import platform
import statistics
import struct
import subprocess
import tempfile
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
BENCH = Path("test/SharpLink.Benchmarks")
DLL = BENCH / "bin/Release/net10.0/SharpLink.Benchmarks.dll"
LEVELS = (1, 8, 16, 32, 64)
CASES = ("unary", "pump")
METRICS = ("opsPerSec", "p50Us", "p99Us", "p999Us", "bytesPerOp", "cpuUsPerOp", "avgCores")
SCHEDULING_METRICS = ("voluntarySwitchesPerKOp", "involuntarySwitchesPerKOp", "completedWorkItemsPerKOp",
                      "cpuUsPerOp", "avgCores", "poolThreadsStart", "poolThreadsEnd", "poolThreadsDelta")
DEFAULT_COUNTERS = ("cpuTicks", "allocatedBytes", "collections", "contentions")
ENV = {**os.environ, "DOTNET_TieredCompilation": "0", "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
       "DOTNET_NOLOGO": "1"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def output(cmd, cwd=ROOT):
    return subprocess.check_output(cmd, cwd=cwd, env=ENV, text=True).strip()


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def save(path, data):
    path.write_text(json.dumps(data, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def machine():
    info = dict(utc=datetime.now(timezone.utc).isoformat(), platform=platform.platform(),
                arch=platform.machine(), cpu=platform.processor(), hostLogical=os.cpu_count(),
                run=os.getenv("GITHUB_RUN_ID"), attempt=os.getenv("GITHUB_RUN_ATTEMPT"),
                settings={key: ENV.get(key) for key in (
                    "DOTNET_PROCESSOR_COUNT", "DOTNET_TieredCompilation", "DOTNET_gcServer",
                    "DOTNET_GCHeapCount", "DOTNET_ReadyToRun")})
    if platform.system() == "Linux":
        cpus = sorted(os.sched_getaffinity(0))
        info["affinity"] = cpus
        info["cpu"] = next((line.split(":", 1)[1].strip()
                            for line in Path("/proc/cpuinfo").read_text().splitlines()
                            if line.startswith("model name")), info["cpu"])
        paths = [Path(f"/sys/devices/system/cpu/cpu{i}/topology") for i in cpus]
        try:
            info["guestCoresInAffinity"] = len({tuple((p / s).read_text().strip()
                for s in ("physical_package_id", "core_id")) for p in paths})
        except OSError:
            info["guestCoresInAffinity"] = None
        quota = Path("/sys/fs/cgroup/cpu.max")
        info["rootCpuMax"] = quota.read_text().strip() if quota.exists() else None
    elif platform.system() == "Windows":
        import winreg
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,
                            r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
            info["cpu"] = winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
    return info


def build(work, out, label, commit, scheduling=False):
    archive = work.parent / "source.zip"
    subprocess.run(["git", "archive", "--format=zip", "-o", archive, commit, "src", "test", "assets",
                    "global.json", "Directory.Build.props", "Directory.Packages.props", ".editorconfig", "README.md"],
                   cwd=ROOT, check=True)
    with zipfile.ZipFile(archive) as package:
        package.extractall(work)
    fixtures = ["Program.cs", "RpcAllocationBaselineFixture.cs", "IRpcAllocationBaseline.cs",
                "SendPumpIsolationEvidenceRunner.cs"]
    source = (HERE / "Program.cs").read_bytes()
    if scheduling:
        source = b"#define SHARPLINK_SCHEDULING\n" + source
        fixtures.append("SchedulingSnapshot.cs")
        (work / BENCH / "SchedulingSnapshot.cs").write_bytes((HERE / "SchedulingSnapshot.cs").read_bytes())
    (work / BENCH / "Program.cs").write_bytes(source)
    cmd = ["dotnet", "build", BENCH / "SharpLink.Benchmarks.csproj", "-c", "Release", "-f", "net10.0",
           "--disable-build-servers", "-p:SharpLinkBuildRoot=", "-p:EnableSourceLink=false",
           "-p:EnableSourceControlManagerQueries=false", "-p:ContinuousIntegrationBuild=false"]
    print(f"Build {label} {commit}", flush=True)
    with (out / f"build-{label}.log").open("wb") as log:
        subprocess.run(cmd, cwd=work, env=ENV, stdout=log, stderr=subprocess.STDOUT, check=True, timeout=600)
    return dict(commit=commit, sdk=output(["dotnet", "--version"], work),
                fixtures={name: sha256(work / BENCH / name) for name in fixtures},
                binaries={p.name: sha256(p) for p in sorted((work / DLL).parent.glob("SharpLink*.dll"))})


def check_counters(row, names):
    require(isinstance(row, dict) and all(type(row.get(k)) is int and row[k] >= 0 for k in names),
            "invalid counters")


def scheduling_metrics(snapshot, n, seconds):
    counts = ("voluntarySwitches", "involuntarySwitches", "completedWorkItems")
    check_counters(snapshot, (*counts, "userUs", "systemUs", "poolThreadsStart", "poolThreadsEnd"))
    cpu_us = snapshot["userUs"] + snapshot["systemUs"]
    start, end = snapshot["poolThreadsStart"], snapshot["poolThreadsEnd"]
    return dict(cpuUsPerOp=cpu_us / n, avgCores=cpu_us / (1e6 * seconds),
                poolThreadsStart=start, poolThreadsEnd=end, poolThreadsDelta=end - start,
                **{f"{k}PerKOp": snapshot[k] * 1000 / n for k in counts})


def metrics(row, ticks, hz, n, case, scheduling=False):
    check_counters(row, ("n", "elapsedTicks", "calls", "received", "reads", "frameBytes"))
    require(("scheduling" in row) == scheduling, "wrong probe mode")
    require(0 < n == row["n"] == len(ticks) and row["elapsedTicks"] > 0 and hz > 0, "invalid window")
    if case == "unary":
        require(row["calls"] == n and row["received"] == row["reads"] == 0, "invalid RPC count")
    else:
        require(row["calls"] == 0 and row["received"] == n * row["frameBytes"] > 0
                and 0 < row["reads"] <= n, "invalid pump drain")
    seconds = row["elapsedTicks"] / hz
    require(all(0 <= t <= row["elapsedTicks"] for t in ticks), "invalid durations")
    if scheduling:
        require(not any(k in row for k in DEFAULT_COUNTERS), "mixed probe modes")
        return scheduling_metrics(row["scheduling"], n, seconds)
    check_counters(row, DEFAULT_COUNTERS)
    ordered = sorted(ticks)

    def us(per_mille):
        return ordered[(n * per_mille - 1) // 1000] * 1e6 / hz

    return dict(opsPerSec=n / seconds, p50Us=us(500), p99Us=us(990), p999Us=us(999),
                bytesPerOp=row["allocatedBytes"] / n, cpuUsPerOp=row["cpuTicks"] / (10 * n),
                avgCores=row["cpuTicks"] / (1e7 * seconds))


def measure(work, out, name, case, c, args):
    path = out / f"{name}.bin"
    cmd = ["dotnet", DLL, case, str(c), str(args.warmup), str(args.samples), path]
    log = out / f"{name}.log"
    with log.open("wb") as stream:
        subprocess.run(cmd, cwd=work, env=ENV, stdout=stream, stderr=subprocess.STDOUT, check=True, timeout=180)
    report, = [json.loads(s) for s in log.read_bytes().splitlines() if s.startswith(b"{")]
    require((report["workload"], report["concurrency"]) == (case, c), "wrong workload")
    require(report["runtime"].startswith("10.") and report["logicalProcessors"] > 0, "wrong runtime")
    ticks = struct.unpack(f"<{args.warmup + args.samples}q", path.read_bytes())
    for phase, values in (("warmup", ticks[:args.warmup]), ("steady", ticks[args.warmup:])):
        row = report[phase]
        row.update(metrics(row, values, report["tickHz"], len(values), case, args.scheduling))
    return dict(name=name, ticksSha256=sha256(path), **report)


def compare(a, b, columns=METRICS):
    result = {}
    for k in columns:
        result[f"A_{k}"] = a[k]
        result[f"B_{k}"] = b[k]
        result[f"delta_{k}"] = b[k] - a[k]
        result[f"pct_{k}"] = 100 * (b[k] / a[k] - 1) if a[k] and k != "poolThreadsDelta" else None
    return result


def orders(index):
    return ("AB", "BA") if index % 2 else ("BA", "AB")


def summarize(cell, pairs, columns=METRICS):
    for tag in ("AB", "BA", "all"):
        subset = [p for p in pairs if tag == "all" or p["order"] == tag]
        medians = {}
        for metric, prefix in itertools.product(columns, ("A", "B", "delta", "pct")):
            k = f"{prefix}_{metric}"
            values = [p[k] for p in subset]
            medians[k] = None if None in values else statistics.median(values)
        yield dict(**cell, order=tag, pairs=len(subset), **medians)


def write_table(path, rows):
    with path.open("w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(f, fieldnames=rows[0])
        writer.writeheader()
        writer.writerows(rows)


def run(args):
    out = args.output.resolve()
    commits = {label: output(["git", "rev-parse", "--verify", "--end-of-options", ref + "^{commit}"])
               for label, ref in (("A", args.baseline), ("B", args.candidate))}
    out.mkdir(parents=True, exist_ok=False)
    manifest = machine()
    columns = SCHEDULING_METRICS if args.scheduling else METRICS
    if args.scheduling:
        manifest["mode"] = "scheduling"
    manifest.update(revisions=commits, runnerSha256=sha256(Path(__file__)), warmup=args.warmup,
                    samples=args.samples, cases=args.cases, concurrency=args.concurrency, rounds=args.rounds)
    save(out / "machine.json", manifest)
    with tempfile.TemporaryDirectory(prefix="sl-") as tmp:
        work = {label: Path(tmp) / label for label in commits}
        builds = {k: build(work[k], out, k, sha, args.scheduling) for k, sha in commits.items()}
        manifest["builds"] = builds
        save(out / "machine.json", manifest)
        for key in ("fixtures", "sdk"):
            require(builds["A"][key] == builds["B"][key], f"different {key}")
        pairs = []
        summary = []
        runtime = None
        with (out / "raw.jsonl").open("w", encoding="utf-8") as raw:
            for case, c in itertools.product(args.cases, args.concurrency):
                cell = dict(workload=case, concurrency=c)
                current = []
                for i in range(1, args.rounds + 1):
                    for order in orders(i):
                        pair = {}
                        for label in order:
                            name = f"{case}-c{c}-r{i}-{order}-{label}"
                            print(name, flush=True)
                            report = measure(work[label], out, name, case, c, args)
                            print(json.dumps(dict(round=i, order=order, label=label, commit=commits[label],
                                                  **report)), file=raw, flush=True)
                            env = tuple(report[k] for k in ("runtime", "logicalProcessors", "serverGc", "tickHz"))
                            if runtime is None:
                                runtime = env
                            require(runtime == env, "runtime environment changed")
                            pair[label] = report["steady"]
                        current.append(dict(**cell, round=i, order=order, **compare(pair["A"], pair["B"], columns)))
                pairs.extend(current)
                summary.extend(summarize(cell, current, columns))
        write_table(out / "pairs.csv", pairs)
        write_table(out / "summary.csv", summary)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--baseline", required=True)
    parser.add_argument("--candidate", default="HEAD")
    parser.add_argument("--rounds", type=int, default=1)
    parser.add_argument("--concurrency", type=int, choices=LEVELS, nargs="+", default=LEVELS)
    parser.add_argument("--cases", choices=CASES, nargs="+", default=CASES)
    parser.add_argument("--warmup", type=int, default=16384)
    parser.add_argument("--samples", type=int, default=65536)
    parser.add_argument("--scheduling", action="store_true",
                        help="separate process scheduling counters on Linux x64, without allocation or latency summaries")
    args = parser.parse_args()
    if args.scheduling and (platform.system() != "Linux" or platform.machine() != "x86_64"):
        parser.error("--scheduling requires Linux x64")
    if args.rounds <= 0 or min(args.warmup, args.samples) <= 0:
        parser.error("positive counts required")
    if any(args.samples % c or args.warmup % c for c in args.concurrency):
        parser.error("counts must be divisible by every selected concurrency")
    if any(len(set(xs)) != len(xs) for xs in (args.concurrency, args.cases)):
        parser.error("duplicate selection")
    run(args)


if __name__ == "__main__":
    main()
