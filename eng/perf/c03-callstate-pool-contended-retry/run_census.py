#!/usr/bin/env python3
"""Independent rare-event site census; instrumented bytes are not qualification bytes."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile

from run_paired import BASELINE, DLL, PROJECT, RUNNER, FIXTURE, git, run, digest, overlay, collect, edit_once

STATE = Path("src/SharpLink.Server/ServerCallCancellationState.cs")
READY = Path("src/SharpLink.Server/ServerCallCancellationState.ReadyInvocation.cs")
KEYS = ("newStates", "newBytes", "dropped", "delegateFirst", "delegateLater", "delegateBytes")
REPEATS = 8


def edit(root, path, changes):
    p = root / path
    s = p.read_text()
    for old, new in changes:
        s = edit_once(s, old, new)
    p.write_text(s)


def instrument(root):
    # Identical rare-event counters on the real rent/retain path in both arms.
    # No extra operations under donor gates or on a successful borrow.
    edit(root, STATE, [
        ("    private static long s_nextStreamOwnerId;",
         """    private static long s_nextStreamOwnerId;
    private static long s_censusNew, s_censusBytes, s_censusDropped;
    private static long s_censusDelegateFirst, s_censusDelegateLater, s_censusDelegateBytes;

    internal static long[] CaptureAllocationCensus()
    {
        var result = new long[14];
        result[0] = Volatile.Read(ref s_censusNew);
        result[1] = Volatile.Read(ref s_censusBytes);
        result[2] = Volatile.Read(ref s_censusDropped);
        result[3] = Volatile.Read(ref s_censusDelegateFirst);
        result[4] = Volatile.Read(ref s_censusDelegateLater);
        result[5] = Volatile.Read(ref s_censusDelegateBytes);
        for (var i = 0; i < PoolShards.Length; i++)
            result[6 + i] = Volatile.Read(ref PoolShards[i].Count);
        return result;
    }"""),
        ("        var state = TakeRetained() ?? new ServerCallCancellationState();",
         """        var state = TakeRetained();
        if (state is null)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            state = new ServerCallCancellationState();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Interlocked.Increment(ref s_censusNew);
            Interlocked.Add(ref s_censusBytes, bytes);
        }"""),
    ])
    path = root / STATE
    s = path.read_text()
    anchors = ["    }\n\n    " + access + " sealed class RetainedShard"
               for access in ("private", "internal")]
    matches = [a for a in anchors if s.count(a) == 1]
    if len(matches) != 1:
        raise RuntimeError("unexpected Retain end")
    s = edit_once(s, matches[0], "        Interlocked.Increment(ref s_censusDropped);\n" + matches[0])
    path.write_text(s)
    edit(root, READY, [
        ("        invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(\n            _readyInvocationContinuation ??= ResumeReadyUnderContext);",
         """        var continuation = _readyInvocationContinuation;
        if (continuation is null)
        {
            var firstLease = Volatile.Read(ref _leaseGeneration) == 1;
            var before = GC.GetAllocatedBytesForCurrentThread();
            continuation = _readyInvocationContinuation = ResumeReadyUnderContext;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (firstLease)
                Interlocked.Increment(ref s_censusDelegateFirst);
            else
                Interlocked.Increment(ref s_censusDelegateLater);
            Interlocked.Add(ref s_censusDelegateBytes, bytes);
        }
        invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);"""),
    ])
    edit(root, RUNNER, [
        ("        var start = GC.GetTotalAllocatedBytes(precise: true);",
         """        var poolBefore = global::SharpLink.Server.ServerCallCancellationState.CaptureAllocationCensus();
        var start = GC.GetTotalAllocatedBytes(precise: true);"""),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         """        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var poolAfter = global::SharpLink.Server.ServerCallCancellationState.CaptureAllocationCensus();"""),
        ("start, logical, drained, elapsed.TotalSeconds, cpuTicks, result.Error?.ToString(), meterReceipt, meterValid,",
         "start, logical, drained, elapsed.TotalSeconds, cpuTicks, poolBefore, poolAfter, result.Error?.ToString(), meterReceipt, meterValid,"),
        ("long DrainedAllocatedBytes, double ElapsedSeconds, long ProcessCpuTicks, string? WorkerError,",
         "long DrainedAllocatedBytes, double ElapsedSeconds, long ProcessCpuTicks, long[] PoolBefore, long[] PoolAfter, string? WorkerError,"),
    ])


def snapshot(values):
    if len(values) != 14 or any(type(v) is not int or v < 0 for v in values):
        raise RuntimeError("invalid pool counter receipt")
    counts = dict(zip(KEYS, values[:6]))
    shards = values[6:]
    if any(v > 512 for v in shards):
        raise RuntimeError("shard bound exceeded")
    counts["shards"] = shards
    counts["retained"] = sum(shards)
    counts["unsettled"] = counts["newStates"] - counts["dropped"] - counts["retained"]
    return counts


def summarize(report):
    if (report["warmupOperationsPerWorker"] != 32768 or report["concurrency"] != 8
            or report["profile"] != "pending-timed"):
        raise RuntimeError("census provenance mismatch")
    measured = collect(report, True)
    if len(measured["allocationWindows"]) != REPEATS:
        raise RuntimeError("missing fixed long windows")
    rows = []
    for sample in report["samples"]:
        a, b = snapshot(sample["poolBefore"]), snapshot(sample["poolAfter"])
        delta = {key: b[key] - a[key] for key in KEYS}
        if any(v < 0 for v in delta.values()):
            raise RuntimeError("nonmonotone pool counters")
        rows.append({"kind": sample["kind"], "requested": sample["requested"],
                     "rawBytes": sample["totalBytes"], "logicalBytes": sample["logicalBytes"],
                     "tailBytes": sample["tailBytes"], "before": a, "after": b, "delta": delta})
    rpc = [r for r in rows if r["kind"] == "rpc"]
    if len(rpc) != REPEATS * 2 or sum(r["requested"] for r in rpc) != REPEATS * 1310720:
        raise RuntimeError("unexpected number of measured RPCs")
    counts = {key: sum(row["delta"][key] for row in rpc) for key in KEYS}
    return {"rpcOperations": sum(row["requested"] for row in rpc),
            "rpcBytes": sum(row["rawBytes"] for row in rpc), "counts": counts,
            "initialPool": rpc[0]["before"], "finalPool": rpc[-1]["after"],
            "settled": all(not r["before"]["unsettled"] and not r["after"]["unsettled"] for r in rows),
            "rawStrictZero": report["strictZero"], "windows": rows}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", required=True, type=Path)
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASELINE, head) != BASELINE:
        raise RuntimeError("invalid clean stacked candidate")
    if git(root, "diff", "--name-only", BASELINE, head, "--", "test/SharpLink.Benchmarks",
           "Directory.Build.props", "Directory.Packages.props", "global.json"):
        raise RuntimeError("benchmark or SDK drift")
    if git(root, "diff", "--name-only", BASELINE, head, "--", "src").splitlines() != [str(STATE)]:
        raise RuntimeError("unexpected shipping diff")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    for cpu in allowed:
        t = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        if (t / "physical_package_id").exists() and (t / "core_id").exists():
            key = ((t / "physical_package_id").read_text(), (t / "core_id").read_text())
            cores.setdefault(key, cpu)
    os.sched_setaffinity(0, list(cores.values())[:4] if len(cores) >= 4 else allowed[:4])
    report = {"baseline": BASELINE, "candidate": head, "status": "INCOMPLETE",
              "affinity": sorted(os.sched_getaffinity(0)), "repeats": REPEATS,
              "instrumentedNotPerformanceQualification": True, "builds": {}, "arms": {}}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    run(["lscpu"], root, out / "cpu.txt", env)
    with tempfile.TemporaryDirectory(prefix="c03-callstate-census-") as tmp:
        dirs = {arm: Path(tmp) / arm for arm in ("A", "B")}
        try:
            for arm, revision in (("A", BASELINE), ("B", head)):
                d = dirs[arm]
                subprocess.run(["git", "worktree", "add", "--detach", str(d), revision], cwd=root, check=True)
                overlay(d, review_warmup=True)
                instrument(d)
                if set(git(d, "diff", "--name-only").splitlines()) != {str(f) for f in (RUNNER, FIXTURE, STATE, READY)}:
                    raise RuntimeError("unexpected census overlay")
                patch = out / (arm + ".diff")
                patch.write_text(git(d, "diff") + "\n")
                run(["dotnet", "build", str(PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                    d, out / (arm + "-build.log"), env)
                report["builds"][arm] = {"patchSha256": digest(patch),
                    "binaries": {f.name: digest(f) for f in (d / DLL).parent.glob("SharpLink*.dll")}}
                save()
            for name, arm in (("AB-A", "A"), ("AB-B", "B"), ("BA-B", "B"), ("BA-A", "A")):
                raw = out / (name + ".json")
                run(["dotnet", str(DLL), "--rpc-allocation-baseline", "--profile", "pending-timed",
                     "--concurrency", "8", "--per-worker", "32768", "--repeats", str(REPEATS),
                     "--meter", "off", "--output", str(raw)], dirs[arm], raw.with_suffix(".log"), env)
                summary = summarize(json.loads(raw.read_text()))
                summary["rawSha256"] = digest(raw)
                report["arms"][name] = summary
                save()
                print(name, json.dumps({k: v for k, v in summary.items() if k != "windows"}), flush=True)
            arms = report["arms"]
            report["comparisons"] = {}
            for order in ("AB", "BA"):
                a, b = arms[order + "-A"], arms[order + "-B"]
                report["comparisons"][order] = {
                    "savedNewStates": a["counts"]["newStates"] - b["counts"]["newStates"],
                    "savedConstructorBytes": a["counts"]["newBytes"] - b["counts"]["newBytes"],
                    "nonincreasingDrops": b["counts"]["dropped"] <= a["counts"]["dropped"]}
            if not all(a["settled"] for a in arms.values()):
                report["status"] = "INCONCLUSIVE_BOUNDARY"
            elif not all(r["savedNewStates"] > 0 and r["savedConstructorBytes"] > 0 and r["nonincreasingDrops"]
                         for r in report["comparisons"].values()):
                report["status"] = "INCONCLUSIVE_OR_NO_SITE_SAVING"
            else:
                report["status"] = "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY"
            save()
            print("Decision", json.dumps({"status": report["status"], "comparisons": report["comparisons"]}), flush=True)
            return 0 if report["status"] == "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY" else 2
        finally:
            for d in dirs.values():
                if d.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(d)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
