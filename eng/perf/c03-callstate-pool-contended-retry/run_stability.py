#!/usr/bin/env python3
"""Predeclared stability protocol for unchanged #1073 after two inconclusive AA runs.

Only temporary benchmark overlays change; original paired driver, raw zero
predicate, threshold functions, product and historical receipts remain intact.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
from run_paired import (
    BASELINE, RUNNER, FIXTURE, HARNESS_FILES, PROJECT, BIN, DLL,
    PENDING_REPEATS, SYNC_REPEATS, ALLOCATION_NOISE, SYNC_ALLOCATION_INCREASE,
    MINIMUM_SAVING, TIMING_BAND, git, run, digest, aa, aa_ok, ab, ab_ok,
    collect as collect_original, overlay as overlay_original, edit_once,
)

PREVIOUS_CANDIDATE = "4f5dff3432b7824bc8959ce21807f1e7a1689000"
SCHEDULE = "deferred-injected-tail-v1"
PER_WORKER = 65536
WARMUP = 32768


def overlay(directory, review_warmup=True):
    if not review_warmup:
        raise RuntimeError("stability experiment requires the original fixed review warmup")
    overlay_original(directory, review_warmup=True)
    runner = directory / RUNNER
    c = runner.read_text()
    start = c.index("    private static string ClassifyStrictZero(")
    end = c.index("    private sealed record Options(", start)
    predicate = c[start:end]
    changes = (
        ("        // Warm each control mode before recording. Do not subtract warm-up or idle values.",
         "        // Warm RPC and harness before recording; defer injection warmup until all RPC windows finish."),
        ("perWorker is < 128 or > 32768", "perWorker is < 128 or > 65536"),
        ("per-worker 128–32768", "per-worker 128–65536"),
        ("    private const int InjectedBytesPerControlOperation = 512;",
         """    private const int InjectedBytesPerControlOperation = 512;
    private static int s_sampleOrdinal;

    private readonly record struct DiagnosticBoundary(int Gen0, int Gen1, int Gen2,
        int ThreadPoolThreads, long ThreadPoolCompleted, long ThreadPoolPending)
    {
        internal static DiagnosticBoundary Capture() => new(
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            System.Threading.ThreadPool.ThreadCount, System.Threading.ThreadPool.CompletedWorkItemCount,
            System.Threading.ThreadPool.PendingWorkItemCount);
    }"""),
        ("""        if (!options.TraceOnly)
        {
            var warmInjection = MeasureWindow(fixture, workers, 128, "injected-tail", options, meter);
            if (!warmInjection.Valid)
                throw new InvalidOperationException($"Allocation control did not work in warm-up: {warmInjection}");
        }""",
         """        if (options.TraceOnly)
            throw new InvalidOperationException("The stability protocol requires the positive controls.");
        report.WarmupSamples.Add(warmRpc);
        report.WarmupSamples.Add(warmControl);"""),
        ("""                if (!options.TraceOnly)
                    Add("injected-tail", size);""",
         """                // Every RPC and harness window precedes every injection.
                // Do not condition this order on GC, timing or allocation values."""),
        ("""        if (options.TraceOnly)
        {
            report.Receipt = Pass;
            report.StrictZero = "NOT_QUALIFYING_TRACE";
            return;
        }""",
         """        var warmInjection = MeasureWindow(fixture, workers, 128, "injected-tail", options, meter);
        report.WarmupSamples.Add(warmInjection);
        if (!warmInjection.Valid)
            throw new InvalidOperationException($"Allocation control did not work: {warmInjection}");
        for (var i = 0; i < options.Repeats; i++)
            foreach (var size in new[] { options.PerWorker, checked(options.PerWorker * 4) })
                Add("injected-tail", size);"""),
        ("        using var process = Process.GetCurrentProcess();",
         """        var boundaryBefore = DiagnosticBoundary.Capture();
        using var process = Process.GetCurrentProcess();"""),
        ("        var cpuTicks = process.TotalProcessorTime.Ticks - cpuStart;",
         """        var cpuTicks = process.TotalProcessorTime.Ticks - cpuStart;
        var boundaryAfter = DiagnosticBoundary.Capture();"""),
        ("        return new(kind, requested, result.Completed, result.ClientPendingObserved, actual, before, tail,",
         "        return new(++s_sampleOrdinal, kind, requested, result.Completed, result.ClientPendingObserved, actual, before, tail,"),
        ("start, logical, drained, elapsed.TotalSeconds, cpuTicks, result.Error?.ToString(), meterReceipt, meterValid,",
         "start, logical, drained, elapsed.TotalSeconds, cpuTicks, boundaryBefore, boundaryAfter, result.Error?.ToString(), meterReceipt, meterValid,"),
        ("        public List<Sample> Samples { get; } = [];",
         """        public string MeasurementSchedule => "deferred-injected-tail-v1";
        public List<Sample> WarmupSamples { get; } = [];
        public List<Sample> Samples { get; } = [];"""),
        ("    private sealed record Sample(string Kind, int Requested, int Completed, int ClientPendingObserved,",
         "    private sealed record Sample(int Ordinal, string Kind, int Requested, int Completed, int ClientPendingObserved,"),
        ("long DrainedAllocatedBytes, double ElapsedSeconds, long ProcessCpuTicks, string? WorkerError,",
         "long DrainedAllocatedBytes, double ElapsedSeconds, long ProcessCpuTicks, DiagnosticBoundary BoundaryBefore, DiagnosticBoundary BoundaryAfter, string? WorkerError,"),
    )
    for old, new in changes:
        c = edit_once(c, old, new)
    start = c.index("    private static string ClassifyStrictZero(")
    end = c.index("    private sealed record Options(", start)
    if c[start:end] != predicate:
        raise RuntimeError("original strict-zero predicate changed")
    runner.write_text(c)


def is_drained(d):
    return (d["sameConnection"] and d["clientSendIdle"] and d["serverSendIdle"]
            and all(d[key] == 0 for key in (
                "logicalCalls", "pendingCalls", "clientReservations", "clientSendBytes",
                "globalServerCalls", "pendingServerAdmissions", "serverConnectionCalls",
                "serverCancellations", "serverBindingUsers", "serverSendBytes")))


def validate_window(s, pending):
    n = s["requested"]
    rpc = s["kind"] == "rpc"
    expected = n if rpc else 0
    suspended = expected if pending else 0
    counts = s["handlerCounts"]
    if (not s["valid"] or not s["meterValid"] or s["completed"] != n
            or s["workerError"] is not None or counts["calls"] != expected
            or any(counts[key] != suspended for key in ("registered", "published", "consumed"))
            or s["initial"]["serverBindingUsers"] or s["final"]["serverBindingUsers"]
            or not is_drained(s["initial"]) or not is_drained(s["final"])):
        raise RuntimeError("invalid exact physical/handler receipt")
    a, b, c = (s[key] for key in ("startAllocatedBytes", "logicalAllocatedBytes", "drainedAllocatedBytes"))
    if not 0 <= a <= b <= c or (b-a, c-b, c-a) != (s["logicalBytes"], s["tailBytes"], s["totalBytes"]):
        raise RuntimeError("raw allocation counter inconsistency")
    if s["strictZeroCandidate"] != (s["totalBytes"] == 0):
        raise RuntimeError("strict-zero sample inconsistency")
    if s["kind"] == "injected-tail" and s["tailBytes"] < n * 512:
        raise RuntimeError("missing positive allocation control")
    before, after = s["boundaryBefore"], s["boundaryAfter"]
    if any(after[f"gen{i}"] < before[f"gen{i}"] for i in range(3)):
        raise RuntimeError("GC counter regressed")
    if s["elapsedSeconds"] < 0 or s["processCpuTicks"] < 0:
        raise RuntimeError("invalid timing receipt")


def collect(report, pending):
    profile = "pending-timed" if pending else "sync-timed"
    repeats = PENDING_REPEATS if pending else SYNC_REPEATS
    if (report["profile"] != profile or report["concurrency"] != 8 or report["traceOnly"]
            or report["repetitionsPerWindowSize"] != repeats
            or report["operationsPerWorker"] != [PER_WORKER, PER_WORKER * 4]
            or report["measurementSchedule"] != SCHEDULE
            or report["warmupOperationsPerWorker"] != WARMUP
            or report["injectedBytesPerOperation"] != 512):
        raise RuntimeError("stability protocol provenance mismatch")
    rows = report["samples"]
    warm = report["warmupSamples"]
    sizes = (PER_WORKER * 8, PER_WORKER * 4 * 8)
    expected_rows = [(kind, n) for _ in range(repeats) for n in sizes for kind in ("harness", "rpc")]
    injection_rows = [("injected-tail", n) for _ in range(repeats) for n in sizes]
    if [(s["kind"], s["requested"]) for s in rows] != expected_rows + injection_rows:
        raise RuntimeError("missing or reordered measured windows")
    if [(s["kind"], s["requested"]) for s in warm] != [("rpc", WARMUP * 8), ("harness", 128 * 8), ("injected-tail", 128 * 8)]:
        raise RuntimeError("missing or reordered warmup windows")
    ordered = warm[:2] + rows[:len(expected_rows)] + warm[2:] + rows[len(expected_rows):]
    if [s["ordinal"] for s in ordered] != list(range(1, len(ordered) + 1)):
        raise RuntimeError("an injection preceded a measured RPC or the sequence is incomplete")
    for s in ordered:
        validate_window(s, pending)

    # Recompute the original exact predicate; do not subtract a control or
    # exempt a noisy RPC/harness window. The warmup remains separately reported.
    harness = [s for s in rows if s["kind"] == "harness"]
    rpc = [s for s in rows if s["kind"] == "rpc"]
    inject = [s for s in rows if s["kind"] == "injected-tail"]
    decision = ("INCONCLUSIVE" if not inject or not harness or not rpc
                or any(s["strictZeroCandidate"] for s in inject)
                or any(not s["strictZeroCandidate"] for s in harness)
                else "PASS" if all(s["strictZeroCandidate"] for s in rpc) else "FAIL")
    if report["strictZero"] != decision:
        raise RuntimeError("raw strict-zero result changed")
    data = collect_original(report, pending)
    total = sum(s["requested"] for s in rpc)
    data.update({
        "allRpcOperations": total,
        "allRpcBytes": sum(s["totalBytes"] for s in rpc),
        "allRpcBytesPerRpc": sum(s["totalBytes"] for s in rpc) / total,
        "allRpcWindows": [{"ordinal": s["ordinal"], "requested": s["requested"],
                           "rawBytes": s["totalBytes"], "logicalBytes": s["logicalBytes"],
                           "tailBytes": s["tailBytes"],
                           "gc": [s["boundaryAfter"][f"gen{i}"] - s["boundaryBefore"][f"gen{i}"] for i in range(3)],
                           "threadPoolThreads": [s["boundaryBefore"]["threadPoolThreads"], s["boundaryAfter"]["threadPoolThreads"]]}
                          for s in rpc],
        "warmRpcBytes": warm[0]["totalBytes"],
        "warmRpcOperations": warm[0]["requested"],
        "harnessBytes": [s["totalBytes"] for s in harness],
    })
    return data


def host_receipt(out, name):
    for label, path in (("proc-stat", "/proc/stat"), ("load", "/proc/loadavg"),
                        ("cpu-stat", "/sys/fs/cgroup/cpu.stat"), ("cpu-max", "/sys/fs/cgroup/cpu.max"),
                        ("cpu-pressure", "/proc/pressure/cpu")):
        p = Path(path)
        if p.exists():
            (out / f"{name}-{label}.txt").write_text(p.read_text())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--concurrency", type=int, choices=(8,), default=8)
    parser.add_argument("--baseline", required=True, help="Explicit pinned comparison commit SHA")
    parser.add_argument("--review-host", required=True, choices=("hosted", "dedicated"),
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
    for tree in ("src", "test"):
        if git(root, "rev-parse", f"{head}:{tree}") != git(root, "rev-parse", f"{PREVIOUS_CANDIDATE}:{tree}"):
            raise RuntimeError("stability comparison must use unchanged product and tests")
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
              "warmupPerWorker": WARMUP, "measurementSchedule": SCHEDULE,
              "previousCandidate": PREVIOUS_CANDIDATE,
              "productTree": git(root, "rev-parse", f"{head}:src"),
              "priorProtocolRuns": [47277108642, 47280861149],
              "driverSha256": digest(Path(__file__)),
              "sharedOriginalDriverSha256": digest(Path(__file__).with_name("run_paired.py"))}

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
                    host_receipt(out, f"{profile}-{name}-before")
                    run(["dotnet", str(DLL), "--rpc-allocation-baseline", "--profile", profile,
                         "--concurrency", str(args.concurrency), "--per-worker", str(PER_WORKER),
                         "--repeats", str(repeats), "--meter", "off", "--output", str(raw)],
                        roots[arm], raw.with_suffix(".log"), env)
                    host_receipt(out, f"{profile}-{name}-after")
                    raw_data = json.loads(raw.read_text())
                    if raw_data["warmupOperationsPerWorker"] != report["warmupPerWorker"]:
                        raise RuntimeError("warmup provenance mismatch")
                    data = collect(raw_data, pending)
                    data["rawSha256"] = digest(raw)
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
            report["status"] = "STABILITY_DIRECTIONAL_PASS_NOT_MERGE_QUALIFICATION" if args.review_host != "dedicated" else "STABILITY_DEDICATED_PAIRED_PASS_REVIEW_REQUIRED"
            save()
            return 0
        finally:
            for directory in (candidate, baseline):
                subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
