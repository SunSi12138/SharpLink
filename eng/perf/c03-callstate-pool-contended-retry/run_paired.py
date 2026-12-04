#!/usr/bin/env python3
"""C03 contended call-state donor retry qualification on exact merged #1070 dev.
All fixed-order arms are preserved, including noisy/inconclusive comparisons.
Hosted evidence is directional, never strict-zero or release qualification.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

BASELINE = "06c83d9e34a377cb9bf6572cdf484b1c036fba44"
PENDING_REPEATS = 4
SYNC_REPEATS = 4
PER_WORKER = 32768
RUNNER = Path("test/SharpLink.Benchmarks/RpcAllocationBaselineRunner.cs")
FIXTURE = Path("test/SharpLink.Benchmarks/RpcAllocationBaselineFixture.cs")
HARNESS_FILES = (RUNNER, FIXTURE)
PROJECT = Path("test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj")
BIN = Path("test/SharpLink.Benchmarks/bin/Release/net10.0")
DLL = BIN / "SharpLink.Benchmarks.dll"
ALLOCATION_NOISE = {"pending-timed": 0.040, "sync-timed": 0.004}
SYNC_ALLOCATION_INCREASE = 0.001
MINIMUM_SAVING = 0.001
TIMING_BAND = 0.03


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def run(cmd, cwd, log, env=None):
    with log.open("w") as stream:
        return subprocess.run(cmd, cwd=cwd, stdout=stream, stderr=subprocess.STDOUT,
                              env=env, check=True)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def collect(report, pending):
    if report["receipt"] != "PASS" or report["error"] is not None or report["meterMode"] != "off":
        raise RuntimeError("M01 correctness/physical drain/positive-control receipt failed")
    samples = report["samples"]
    if not samples or not all(s["valid"] and s["meterValid"] for s in samples):
        raise RuntimeError("invalid or missing raw windows")
    rpc = [s for s in samples if s["kind"] == "rpc"]
    if not rpc:
        raise RuntimeError("no RPC windows")
    longest = max(s["requested"] for s in rpc)
    windows = [s for s in rpc if s["requested"] == longest]
    if len(windows) < 2:
        raise RuntimeError("missing independent long-window measurements")
    for s in windows:
        if s["initial"]["serverBindingUsers"] != 0 or s["final"]["serverBindingUsers"] != 0:
            raise RuntimeError("original server binding borrower did not drain")
        if s["completed"] != s["requested"] or s["elapsedSeconds"] <= 0 or s["processCpuTicks"] <= 0:
            raise RuntimeError("bad completed count or timing")
        h = s["handlerCounts"]
        expected = s["completed"] if pending else 0
        if h["calls"] != s["completed"] or any(h[k] != expected for k in ("registered", "published", "consumed")):
            raise RuntimeError("handler suspension proof mismatch")
    count = sum(s["completed"] for s in windows)
    return {
        "completed": count,
        "bytesPerRpc": sum(s["totalBytes"] for s in windows) / count,
        "qps": count / sum(s["elapsedSeconds"] for s in windows),
        "cpuUsPerRpc": sum(s["processCpuTicks"] for s in windows) / (10 * count),
        "allocationWindows": [s["totalBytes"] / s["completed"] for s in windows],
        "clientPendingObserved": sum(s["clientPendingObserved"] for s in windows),
        "strictZero": report["strictZero"],
    }


def aa(a, b):
    windows = a["allocationWindows"] + b["allocationWindows"]
    return {
        "allocationSpread": max(windows) - min(windows),
        "meanDifference": abs(a["bytesPerRpc"] - b["bytesPerRpc"]),
        "qpsRatio": b["qps"] / a["qps"],
        "cpuRatio": b["cpuUsPerRpc"] / a["cpuUsPerRpc"],
    }


def aa_ok(r, profile):
    return (r["allocationSpread"] <= ALLOCATION_NOISE[profile] and
            abs(r["qpsRatio"] - 1) <= TIMING_BAND and
            abs(r["cpuRatio"] - 1) <= TIMING_BAND)


def ab(a, b):
    return {
        "savedBytes": a["bytesPerRpc"] - b["bytesPerRpc"],
        "qpsRatio": b["qps"] / a["qps"],
        "cpuRatio": b["cpuUsPerRpc"] / a["cpuUsPerRpc"],
    }


def ab_ok(r, aa_result, pending):
    allocation_ok = (r["savedBytes"] > max(MINIMUM_SAVING, aa_result["meanDifference"]) if pending
                     else r["savedBytes"] >= -max(SYNC_ALLOCATION_INCREASE, aa_result["meanDifference"]))
    return (allocation_ok and r["qpsRatio"] >= 1 - TIMING_BAND
            and r["cpuRatio"] <= 1 + TIMING_BAND)


def edit_once(content, old, new):
    if content.count(old) != 1:
        raise RuntimeError("unexpected M01 source: " + old)
    return content.replace(old, new)


def overlay(directory, review_warmup=False):
    # Preserve dev's schema-v2 meter witness and exact raw-zero predicate.
    # Add timing outside the byte interval and include the existing binding users.
    runner = directory / RUNNER
    c = runner.read_text()
    for old, new in (
        ("using System.Diagnostics.Tracing;", "using System.Diagnostics;\nusing System.Diagnostics.Tracing;"),
        ("        var start = GC.GetTotalAllocatedBytes(precise: true);",
         "        using var process = Process.GetCurrentProcess();\n        var cpuStart = process.TotalProcessorTime.Ticks;\n        var wallStart = Stopwatch.GetTimestamp();\n        var start = GC.GetTotalAllocatedBytes(precise: true);"),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         "        var drained = GC.GetTotalAllocatedBytes(precise: true);\n        var elapsed = Stopwatch.GetElapsedTime(wallStart);\n        process.Refresh();\n        var cpuTicks = process.TotalProcessorTime.Ticks - cpuStart;"),
        ("start, logical, drained, result.Error?.ToString(), meterReceipt, meterValid,",
         "start, logical, drained, elapsed.TotalSeconds, cpuTicks, result.Error?.ToString(), meterReceipt, meterValid,"),
        ("long DrainedAllocatedBytes, string? WorkerError, RpcMeterReceipt MeterReceipt,",
         "long DrainedAllocatedBytes, double ElapsedSeconds, long ProcessCpuTicks, string? WorkerError, RpcMeterReceipt MeterReceipt,"),
        ("perWorker is < 128 or > 8192", "perWorker is < 128 or > 32768"),
        ("per-worker 128–8192", "per-worker 128–32768"),
    ):
        c = edit_once(c, old, new)
    if review_warmup:
        c = edit_once(c, "private const int WarmupPerWorker = 4096;",
                      "private const int WarmupPerWorker = 32768;")
    runner.write_text(c)
    fixture = directory / FIXTURE
    c = fixture.read_text()
    for old, new in (
        ("            _serverConnection.CallCancellations.Count,",
         "            _serverConnection.CallCancellations.Count,\n            _serverConnection.NStudyBindings.Snapshot().Users,"),
        ("int ServerConnectionCalls, int ServerCancellations, long ServerSendBytes, bool ServerSendIdle)",
         "int ServerConnectionCalls, int ServerCancellations, int ServerBindingUsers, long ServerSendBytes, bool ServerSendIdle)"),
        ("ServerCancellations == 0 && ServerSendBytes == 0 && ServerSendIdle;",
         "ServerCancellations == 0 && ServerBindingUsers == 0 && ServerSendBytes == 0 && ServerSendIdle;"),
    ):
        c = edit_once(c, old, new)
    fixture.write_text(c)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--concurrency", type=int, choices=(1, 8), default=8)
    parser.add_argument("--baseline", required=True, help="Explicit pinned comparison commit SHA")
    parser.add_argument("--review-host", choices=("hosted", "dedicated"),
                        help="New review protocol; hosted receipts are directional only")
    parser.add_argument("--profile", required=True, choices=("pending-timed", "sync-timed"))
    args = parser.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    import re
    if not re.fullmatch(r"[0-9a-f]{40}", args.baseline):
        raise RuntimeError("baseline must be an explicit full SHA")
    baseline_sha = git(root, "rev-parse", args.baseline)
    if baseline_sha != BASELINE:
        raise RuntimeError("experiment requires the exact frozen merged #1070 dev")
    if not git(root, "merge-base", baseline_sha, "HEAD") == baseline_sha:
        raise RuntimeError("baseline must be an ancestor of the candidate")
    if set(git(root, "diff", "--name-only", baseline_sha, "HEAD", "--", "src").splitlines()) != {
            "src/SharpLink.Server/ServerCallCancellationState.cs"}:
        raise RuntimeError("unexpected product change")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain"):
        raise RuntimeError("candidate checkout must be clean")
    if args.review_host and git(root, "diff", "--name-only", baseline_sha, head, "--",
            "test/SharpLink.Benchmarks", "global.json", "Directory.Build.props", "Directory.Packages.props"):
        raise RuntimeError("review requires identical baseline/candidate benchmark and SDK inputs")
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    report = {"baseline": baseline_sha, "candidate": head, "runnerSha256": digest(root / RUNNER), "fixtureSha256": digest(root / FIXTURE),
              "concurrency": args.concurrency, "perWorker": PER_WORKER, "pendingRepeats": PENDING_REPEATS, "syncRepeats": SYNC_REPEATS,
              "thresholds": {"aaSpreadB": ALLOCATION_NOISE, "minSavingB": MINIMUM_SAVING,
                             "timingBand": TIMING_BAND, "savingMustExceedAAMeanDifference": True,
                             "syncIncreaseB": SYNC_ALLOCATION_INCREASE},
              "timingBoundary": "M01 start to enumerated drained including original binding borrowers; process-wide CPU",
              "status": "INCOMPLETE", "profiles": [], "hostClass": args.review_host or "stacked-directional",
              "warmupPerWorker": 32768 if args.review_host else 4096}

    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")

    save()
    if hasattr(os, "sched_getaffinity"):
        allowed = sorted(os.sched_getaffinity(0))
        chosen = allowed[:4]
        if args.review_host:
            # Predeclared physical-core selection, not chosen from measured performance.
            cores = {}
            for cpu in allowed:
                topology = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
                if (topology / "physical_package_id").exists() and (topology / "core_id").exists():
                    key = ((topology / "physical_package_id").read_text().strip(),
                           (topology / "core_id").read_text().strip())
                    cores.setdefault(key, cpu)
            if len(cores) >= 4:
                chosen = list(cores.values())[:4]
            elif args.review_host == "dedicated":
                report["status"] = "INCONCLUSIVE_HOST_TOPOLOGY"
                report["availablePhysicalCoreCount"] = len(cores)
                save()
                return 2
            report["availablePhysicalCoreCount"] = len(cores)
            report["distinctPhysicalCoreSelection"] = len(cores) >= 4
        os.sched_setaffinity(0, chosen)
        report["affinity"] = {"available": allowed, "used": chosen}
        report["cpuTopology"] = {str(cpu): {name: (Path(f"/sys/devices/system/cpu/cpu{cpu}/topology") / name).read_text().strip()
                                            for name in ("physical_package_id", "core_id", "thread_siblings_list")
                                            if (Path(f"/sys/devices/system/cpu/cpu{cpu}/topology") / name).exists()}
                                 for cpu in chosen}
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    if args.review_host:
        for name, path in (("proc-stat-start", "/proc/stat"), ("cpu-max", "/sys/fs/cgroup/cpu.max"),
                           ("load-start", "/proc/loadavg")):
            if Path(path).exists():
                (out / (name + ".txt")).write_text(Path(path).read_text())
    if shutil.which("lscpu"):
        run(["lscpu"], root, out / "cpu.txt")
    with tempfile.TemporaryDirectory(prefix="sharplink-c03-") as temp:
        baseline = Path(temp) / "baseline"
        candidate = Path(temp) / "candidate"
        subprocess.run(["git", "worktree", "add", "--detach", str(baseline), baseline_sha], cwd=root, check=True)
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(candidate), head], cwd=root, check=True)
            if any(digest(baseline / f) != digest(candidate / f) for f in HARNESS_FILES):
                raise RuntimeError("benchmark inputs must be identical before overlay")
            roots = {"A": baseline, "B": candidate}
            for label, directory in roots.items():
                overlay(directory, review_warmup=bool(args.review_host))
                if set(git(directory, "diff", "--name-only").splitlines()) != {str(f) for f in HARNESS_FILES}:
                    raise RuntimeError("unexpected harness overlay files")
                (out / f"harness-{label}.diff").write_text(git(directory, "diff", "--", *(str(f) for f in HARNESS_FILES)) + "\n")
            if any(digest(baseline / f) != digest(candidate / f) for f in HARNESS_FILES):
                raise RuntimeError("measurement overlays differ")
            report["overlaySha256"] = {str(f): digest(candidate / f) for f in HARNESS_FILES}
            report["binarySha256"] = {}
            for label, directory in roots.items():
                run(["dotnet", "build", str(PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                    directory, out / f"build-{label}.log", env)
                report["binarySha256"][label] = {
                    dll.name: digest(dll) for dll in (directory / BIN).glob("SharpLink*.dll")}
                if "SharpLink.Server.dll" not in report["binarySha256"][label]:
                    raise RuntimeError("server binary missing")
            save()

            for profile in (args.profile,):
                pending = profile == "pending-timed"
                repeats = PENDING_REPEATS if pending else SYNC_REPEATS
                record = {"profile": profile, "status": "INCOMPLETE", "windows": {}}
                report["profiles"].append(record)
                save()

                def window(name, arm):
                    raw = out / f"{profile}-{name}-{arm}.json"
                    run(["dotnet", str(DLL), "--rpc-allocation-baseline", "--profile", profile,
                         "--concurrency", str(args.concurrency), "--per-worker", str(PER_WORKER),
                         "--repeats", str(repeats), "--meter", "off", "--output", str(raw)],
                        roots[arm], raw.with_suffix(".log"), env)
                    raw_data = json.loads(raw.read_text())
                    if raw_data["warmupOperationsPerWorker"] != report["warmupPerWorker"]:
                        raise RuntimeError("warmup provenance mismatch")
                    data = collect(raw_data, pending)
                    if args.review_host:
                        (out / f"{profile}-{name}-proc-stat.txt").write_text(Path("/proc/stat").read_text())
                    if len(data["allocationWindows"]) != repeats:
                        raise RuntimeError("missing fixed long windows")
                    record["windows"][name] = data
                    save()
                    print(profile, name, data, flush=True)
                    return data

                aa_result = aa(window("AA1", "A"), window("AA2", "A"))
                record["AA"] = aa_result
                ab_result = ab(window("AB-A", "A"), window("AB-B", "B"))
                record["AB"] = ab_result
                b, a = window("BA-B", "B"), window("BA-A", "A")
                record["BA"] = ab(a, b)
                if not aa_ok(aa_result, profile):
                    record["status"] = report["status"] = "INCONCLUSIVE_AA"
                    save()
                    print("Decision", json.dumps(record), flush=True)
                    return 2
                if not ab_ok(ab_result, aa_result, pending) or not ab_ok(record["BA"], aa_result, pending):
                    record["status"] = report["status"] = "STOP_PAIRED"
                    save()
                    print("Decision", json.dumps(record), flush=True)
                    return 3
                record["status"] = "DIRECTIONAL_PASS"
                save()
                print("Decision", json.dumps(record), flush=True)
            report["status"] = "DIRECTIONAL_PASS_NOT_MERGE_QUALIFICATION" if args.review_host != "dedicated" else "DEDICATED_PAIRED_PASS_REVIEW_REQUIRED"
            save()
            return 0
        finally:
            for directory in (candidate, baseline):
                subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
