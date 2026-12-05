#!/usr/bin/env python3
"""Frozen independent packet-writer retry comparison.

Raw performance is uninstrumented. The separate rare-event census modifies
only temporary worktrees and never supplies the raw performance decision.
"""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
SHARED = Path(__file__).resolve().parents[1] / "c03-callstate-pool-contended-retry"
sys.path.insert(0, str(SHARED))
import run_stability as stable
from run_paired import git, run, digest, edit_once, aa, aa_ok, ab, TIMING_BAND

BASE = "bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077"
PRODUCT = Path("src/SharpLink.Runtime/BufferWriterPool.cs")
WRITER = Path("src/SharpLink.Runtime/PooledByteBufferWriter.cs")
COUNTERS = ("newPositive", "newEmpty", "recoveredPositive", "recoveredEmpty",
            "newShellBytes", "newActivationBytes",
            "newShellAllocatingScopes", "newActivationAllocatingScopes",
            "activationRentCalls", "activationRentAllocatingScopes", "activationRentBytes", "activationRent1048Scopes",
            "growthRentCalls", "growthRentAllocatingScopes", "growthRentBytes", "growthRent1048Scopes")
TOTAL_INCREASE = 0.001
ORDERS = (("AB-A", "A"), ("AB-B", "B"), ("BA-B", "B"), ("BA-A", "A"))


def instrument(root, candidate):
    p = root / PRODUCT
    c = p.read_text()
    c = edit_once(c, "    private int _pooledCount;",
                  """    private int _pooledCount;
    private static long s_newPositive, s_newEmpty;
    // The baseline has no retry branch. Explicit initialization avoids CS0649
    // without suppressing diagnostics or introducing artificial recoveries.
    private static long s_recoveredPositive = 0, s_recoveredEmpty = 0;
    private static long s_newShellBytes, s_newActivationBytes;
    private static long s_newShellAllocatingScopes, s_newActivationAllocatingScopes;

    internal static long[] CaptureWriterCensus()
    {
        long[] values = [
            Volatile.Read(ref s_newPositive), Volatile.Read(ref s_newEmpty),
            Volatile.Read(ref s_recoveredPositive), Volatile.Read(ref s_recoveredEmpty),
            Volatile.Read(ref s_newShellBytes), Volatile.Read(ref s_newActivationBytes),
            Volatile.Read(ref s_newShellAllocatingScopes), Volatile.Read(ref s_newActivationAllocatingScopes),
            0, 0, 0, 0, 0, 0, 0, 0];
        PooledByteBufferWriter.CaptureBufferCensus(values);
        return values;
    }""")
    old = ("""        if (!pool.TryDequeue(out var writer) &&
            (writer = TryDequeueAfterCountedReturn(pool, ref _pooledCount)) is null)
            writer = PooledByteBufferWriter.CreateInactive();""" if candidate else
           """        if (!pool.TryDequeue(out var writer))
            writer = PooledByteBufferWriter.CreateInactive();""")
    old += """
        else
            Interlocked.Decrement(ref _pooledCount);

        writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);
        return writer;"""
    # No atomics or GC queries on successful first dequeue. Capture the count
    # before any diagnostic atomic, then record observations after the attempt.
    retry = """
        writer = TryDequeueAfterCountedReturn(pool, ref _pooledCount);
        if (writer is not null)
        {
            Interlocked.Decrement(ref _pooledCount);
            writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);
            if (positive)
                Interlocked.Increment(ref s_recoveredPositive);
            else
                Interlocked.Increment(ref s_recoveredEmpty);
            return writer;
        }
""" if candidate else ""
    replacement = """        if (pool.TryDequeue(out var writer))
        {
            Interlocked.Decrement(ref _pooledCount);
            writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);
            return writer;
        }

        var positive = Volatile.Read(ref _pooledCount) > 0;
""" + retry + """
        var before = GC.GetAllocatedBytesForCurrentThread();
        writer = PooledByteBufferWriter.CreateInactive();
        var shell = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);
        var activation = GC.GetAllocatedBytesForCurrentThread() - before;
        if (positive)
            Interlocked.Increment(ref s_newPositive);
        else
            Interlocked.Increment(ref s_newEmpty);
        Interlocked.Add(ref s_newShellBytes, shell);
        Interlocked.Add(ref s_newActivationBytes, activation);
        if (shell > 0)
            Interlocked.Increment(ref s_newShellAllocatingScopes);
        if (activation > 0)
            Interlocked.Increment(ref s_newActivationAllocatingScopes);
        return writer;"""
    p.write_text(edit_once(c, old, replacement))
    # Count actual ArrayPool.Rent extents only when a backing array is needed.
    # New-writer Activate extents above include these nested extents; never sum
    # the two as disjoint byte totals. No counter is added to retained-buffer hits.
    p = root / WRITER
    c = p.read_text()
    c = edit_once(c, "    private byte[]? _buffer;", """    private byte[]? _buffer;
    private static long s_activationRentCalls, s_activationRentAllocatingScopes;
    private static long s_activationRentBytes, s_activationRent1048Scopes;
    private static long s_growthRentCalls, s_growthRentAllocatingScopes;
    private static long s_growthRentBytes, s_growthRent1048Scopes;

    internal static void CaptureBufferCensus(long[] values)
    {
        values[8] = Volatile.Read(ref s_activationRentCalls);
        values[9] = Volatile.Read(ref s_activationRentAllocatingScopes);
        values[10] = Volatile.Read(ref s_activationRentBytes);
        values[11] = Volatile.Read(ref s_activationRent1048Scopes);
        values[12] = Volatile.Read(ref s_growthRentCalls);
        values[13] = Volatile.Read(ref s_growthRentAllocatingScopes);
        values[14] = Volatile.Read(ref s_growthRentBytes);
        values[15] = Volatile.Read(ref s_growthRent1048Scopes);
    }""")
    c = edit_once(c, "                _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);",
                  """                var beforeRent = GC.GetAllocatedBytesForCurrentThread();
                _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
                var rentBytes = GC.GetAllocatedBytesForCurrentThread() - beforeRent;
                Interlocked.Increment(ref s_activationRentCalls);
                if (rentBytes > 0)
                {
                    Interlocked.Increment(ref s_activationRentAllocatingScopes);
                    Interlocked.Add(ref s_activationRentBytes, rentBytes);
                    if (rentBytes == 1048)
                        Interlocked.Increment(ref s_activationRent1048Scopes);
                }""")
    c = edit_once(c, "        var replacement = ArrayPool<byte>.Shared.Rent(newCapacity);",
                  """        var beforeRent = GC.GetAllocatedBytesForCurrentThread();
        var replacement = ArrayPool<byte>.Shared.Rent(newCapacity);
        var rentBytes = GC.GetAllocatedBytesForCurrentThread() - beforeRent;
        Interlocked.Increment(ref s_growthRentCalls);
        if (rentBytes > 0)
        {
            Interlocked.Increment(ref s_growthRentAllocatingScopes);
            Interlocked.Add(ref s_growthRentBytes, rentBytes);
            if (rentBytes == 1048)
                Interlocked.Increment(ref s_growthRent1048Scopes);
        }""")
    p.write_text(c)
    runner = root / stable.RUNNER
    c = runner.read_text()
    for old, new in (
        ("    private static int s_sampleOrdinal;",
         """    private static int s_sampleOrdinal;
    private static readonly Func<long[]> CaptureWriterCensus =
        typeof(global::SharpLink.Runtime.SharpLinkBufferWriterPool)
            .GetMethod("CaptureWriterCensus", System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Func<long[]>>();"""),
        ("        var start = GC.GetTotalAllocatedBytes(precise: true);",
         """        var writerBefore = CaptureWriterCensus();
        var start = GC.GetTotalAllocatedBytes(precise: true);"""),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         """        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var writerAfter = CaptureWriterCensus();"""),
        ("cpuTicks, boundaryBefore, boundaryAfter, result.Error?.ToString(),",
         "cpuTicks, boundaryBefore, boundaryAfter, writerBefore, writerAfter, result.Error?.ToString(),"),
        ("DiagnosticBoundary BoundaryBefore, DiagnosticBoundary BoundaryAfter, string? WorkerError,",
         "DiagnosticBoundary BoundaryBefore, DiagnosticBoundary BoundaryAfter, long[] WriterBefore, long[] WriterAfter, string? WorkerError,"),
    ):
        c = edit_once(c, old, new)
    runner.write_text(c)


def counter_delta(sample):
    a, b = sample["writerBefore"], sample["writerAfter"]
    if len(a) != len(COUNTERS) or len(b) != len(COUNTERS):
        raise RuntimeError("invalid writer census size")
    if any(type(v) is not int or v < 0 for v in a + b):
        raise RuntimeError("invalid writer counter")
    d = dict(zip(COUNTERS, (y-x for x, y in zip(a, b))))
    if any(v < 0 for v in d.values()):
        raise RuntimeError("writer counters regressed")
    d["newWriters"] = d["newPositive"] + d["newEmpty"]
    d["recovered"] = d["recoveredPositive"] + d["recoveredEmpty"]
    d["newBytes"] = d["newShellBytes"] + d["newActivationBytes"]
    return d


def census_summary(raw, pending):
    common = stable.collect(raw, pending)
    rows = [{"ordinal": s["ordinal"], "kind": s["kind"], "requested": s["requested"],
             "rawBytes": s["totalBytes"], "delta": counter_delta(s)}
            for s in raw["samples"]]
    warm = [{"ordinal": s["ordinal"], "kind": s["kind"], "delta": counter_delta(s)}
            for s in raw["warmupSamples"]]
    rpc = [r for r in rows if r["kind"] == "rpc"]
    totals = {k: sum(r["delta"][k] for r in rpc) for k in rpc[0]["delta"]}
    count_keys = [k for k in totals if not k.endswith("Bytes")]
    return {"rpcOperations": common["allRpcOperations"], "rawBytes": common["allRpcBytes"],
            "counts": totals,
            "eventsPerMillionRpc": {k: totals[k] * 1_000_000 / common["allRpcOperations"] for k in count_keys},
            "rpcWindowsWithRawAllocation": sum(r["rawBytes"] > 0 for r in rpc),
            "rpcWindowCount": len(rpc),
            "rawStrictZero": common["strictZero"],
            "warmup": warm, "windows": rows,
            "outsideRpcCounts": {k: sum(r["delta"][k] for r in rows if r["kind"] != "rpc")
                                 for k in totals}}


def raw_pair(a, b, aa_result, aa_all_mean_diff):
    result = ab(a, b)
    result["allWindowIncreaseB"] = b["allRpcBytesPerRpc"] - a["allRpcBytesPerRpc"]
    result["allowedLongIncreaseB"] = max(TOTAL_INCREASE, aa_result["meanDifference"])
    result["allowedAllIncreaseB"] = max(TOTAL_INCREASE, aa_all_mean_diff)
    result["passes"] = (
        result["savedBytes"] >= -result["allowedLongIncreaseB"]
        and result["allWindowIncreaseB"] <= result["allowedAllIncreaseB"]
        and result["qpsRatio"] >= 1 - TIMING_BAND
        and result["cpuRatio"] <= 1 + TIMING_BAND)
    return result


def site_pair(a, b):
    a, b = a["counts"], b["counts"]
    return {"baselinePositiveMisses": a["newPositive"], "candidatePositiveMisses": b["newPositive"],
            "candidateRecovered": b["recovered"], "candidateRecoveredAfterPositiveObservation": b["recoveredPositive"],
            "savedPositiveMisses": a["newPositive"] - b["newPositive"],
            "savedNewWriters": a["newWriters"] - b["newWriters"],
            "savedNewBytes": a["newBytes"] - b["newBytes"]}


def site_status(comparisons):
    if any(r["baselinePositiveMisses"] == 0 for r in comparisons.values()):
        return "INCONCLUSIVE_TARGET_NOT_REPRODUCED"
    if not all(r["candidateRecoveredAfterPositiveObservation"] > 0 and r["savedPositiveMisses"] > 0
               and r["savedNewWriters"] > 0 and r["savedNewBytes"] > 0 for r in comparisons.values()):
        return "INCONCLUSIVE_OR_NO_SITE_SAVING"
    return "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY"


def configure_affinity(host):
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    topology = {}
    for cpu in allowed:
        t = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        fields = {name: (t / name).read_text().strip() for name in
                  ("physical_package_id", "core_id", "thread_siblings_list") if (t / name).exists()}
        topology[str(cpu)] = fields
        if "physical_package_id" in fields and "core_id" in fields:
            cores.setdefault((fields["physical_package_id"], fields["core_id"]), cpu)
    if host == "dedicated" and len(cores) < 4:
        raise RuntimeError("dedicated host lacks four distinct physical cores")
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    os.sched_setaffinity(0, chosen)
    return {"available": allowed, "used": sorted(os.sched_getaffinity(0)), "topology": topology,
            "distinctPhysicalCoreSelection": len(cores) >= 4}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", required=True, type=Path)
    p.add_argument("--mode", required=True, choices=("paired", "census"))
    p.add_argument("--profile", required=True, choices=("pending-timed", "sync-timed"))
    p.add_argument("--host", required=True, choices=("hosted", "dedicated"))
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("expected clean candidate based on actual merged #1073")
    if git(root, "diff", "--name-only", BASE, head, "--", "src").splitlines() != [str(PRODUCT)]:
        raise RuntimeError("unexpected product diff")
    if git(root, "diff", "--name-only", BASE, head, "--", "test/SharpLink.Benchmarks",
           "Directory.Build.props", "Directory.Packages.props", "global.json",
           str(SHARED.relative_to(root))):
        raise RuntimeError("benchmark or shared protocol drift")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {"baseline": BASE, "candidate": head, "mode": args.mode, "profile": args.profile,
              "host": args.host, "status": "INCOMPLETE", "builds": {}, "arms": {},
              "affinity": configure_affinity(args.host), "thresholds": {
                  "aaSpread": stable.ALLOCATION_NOISE, "timingBand": TIMING_BAND,
                  "totalIncreaseB": TOTAL_INCREASE,
                  "targetSpecificSiteCensusRequired": True},
              "schedule": stable.SCHEDULE, "perWorker": stable.PER_WORKER,
              "warmupPerWorker": stable.WARMUP,
              "sharedDrivers": {f.name: digest(f) for f in
                                (SHARED / "run_stability.py", SHARED / "run_paired.py")},
              "productBlob": git(root, "rev-parse", f"{head}:{PRODUCT}")}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    run(["lscpu"], root, out / "cpu.txt", env)
    pending = args.profile == "pending-timed"
    repeats = stable.PENDING_REPEATS if pending else stable.SYNC_REPEATS
    with tempfile.TemporaryDirectory(prefix="c03-writer-publication-") as tmp:
        dirs = {a: Path(tmp) / a for a in ("A", "B")}
        try:
            for arm, revision in (("A", BASE), ("B", head)):
                d = dirs[arm]
                subprocess.run(["git", "worktree", "add", "--detach", str(d), revision], cwd=root, check=True)
                stable.overlay(d)
                expected = {str(f) for f in stable.HARNESS_FILES}
                if args.mode == "census":
                    instrument(d, arm == "B")
                    expected.update((str(PRODUCT), str(WRITER)))
                if set(git(d, "diff", "--name-only").splitlines()) != expected:
                    raise RuntimeError("unexpected temporary overlay")
                patch = out / f"{arm}.diff"
                patch.write_text(git(d, "diff") + "\n")
                build_log = out / f"{arm}-build.log"
                try:
                    run(["dotnet", "build", str(stable.PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                        d, build_log, env)
                except subprocess.CalledProcessError:
                    print(build_log.read_text()[-20000:], flush=True)
                    raise
                report["builds"][arm] = {"patchSha256": digest(patch),
                    "harness": {str(f): digest(d / f) for f in stable.HARNESS_FILES},
                    "binaries": {f.name: digest(f) for f in (d / stable.BIN).glob("SharpLink*.dll")}}
                save()
            if report["builds"]["A"]["harness"] != report["builds"]["B"]["harness"]:
                raise RuntimeError("measurement overlays differ")
            order = (("AA1", "A"), ("AA2", "A")) + ORDERS if args.mode == "paired" else ORDERS
            for name, arm in order:
                raw = out / (name + ".json")
                stable.host_receipt(out, name + "-before")
                run(["dotnet", str(stable.DLL), "--rpc-allocation-baseline", "--profile", args.profile,
                     "--concurrency", "8", "--per-worker", str(stable.PER_WORKER),
                     "--repeats", str(repeats), "--meter", "off", "--output", str(raw)],
                    dirs[arm], raw.with_suffix(".log"), env)
                stable.host_receipt(out, name + "-after")
                data = json.loads(raw.read_text())
                summary = (stable.collect(data, pending) if args.mode == "paired"
                           else census_summary(data, pending))
                summary["rawSha256"] = digest(raw)
                report["arms"][name] = summary
                save()
                print(args.profile, name, json.dumps({k: v for k, v in summary.items()
                                                       if k not in ("windows", "allRpcWindows")}), flush=True)
            arms = report["arms"]
            if args.mode == "paired":
                baseline = aa(arms["AA1"], arms["AA2"])
                all_diff = abs(arms["AA1"]["allRpcBytesPerRpc"] - arms["AA2"]["allRpcBytesPerRpc"])
                report["AA"] = baseline
                report["AAAllMeanDifference"] = all_diff
                report["comparisons"] = {order: raw_pair(arms[order + "-A"], arms[order + "-B"],
                                                          baseline, all_diff) for order in ("AB", "BA")}
                if not aa_ok(baseline, args.profile):
                    report["status"] = "INCONCLUSIVE_AA"
                elif not all(r["passes"] for r in report["comparisons"].values()):
                    report["status"] = "STOP_PAIRED"
                else:
                    report["status"] = "RAW_NONREGRESSION_DIRECTIONAL_ONLY"
            else:
                report["comparisons"] = {order: site_pair(arms[order + "-A"], arms[order + "-B"])
                                         for order in ("AB", "BA")}
                report["status"] = site_status(report["comparisons"])
            save()
            print("Decision", json.dumps({k: v for k, v in report.items()
                                          if k not in ("arms", "builds", "affinity")}), flush=True)
            return 0 if report["status"] in ("RAW_NONREGRESSION_DIRECTIONAL_ONLY",
                                              "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY") else 2
        finally:
            for d in dirs.values():
                if d.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(d)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
