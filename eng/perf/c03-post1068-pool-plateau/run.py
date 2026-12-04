#!/usr/bin/env python3
"""Diagnostic-only plateau and allocation-boundary controls on exact merged #1068.
No production checkout is modified; overlays live in disposable worktrees.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

BASE = "1b9d9fe838ba38bae776023f658f135186ef8c93"
RUNNER = "test/SharpLink.Benchmarks/RpcAllocationBaselineRunner.cs"
FIXTURE = "test/SharpLink.Benchmarks/RpcAllocationBaselineFixture.cs"
PROJECT = "test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj"
DLL = "test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll"
POOL_NAMES = ["enabled", "newStates", "newBytes", "missBusy", "missRacedEmpty",
              "missObservedEmpty", "dropped", "dropBusy", "dropNoSpace",
              "delegateFirstLease", "delegateLaterLease", "delegateBytes",
              *[f"shard{i}" for i in range(8)]]

def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()

def run(root, command, log, env=None):
    with log.open("w") as f:
        p = subprocess.run([str(x) for x in command], cwd=root, env=env,
                           stdout=f, stderr=subprocess.STDOUT)
    if p.returncode:
        print(log.read_text()[-16000:], flush=True)
        raise subprocess.CalledProcessError(p.returncode, command)

def digest(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()

def edit(root, path, changes):
    p = root / path
    s = p.read_text()
    for old, new in changes:
        if s.count(old) != 1:
            raise RuntimeError("unexpected exact source anchor: " + path + ": " + old)
        s = s.replace(old, new)
    p.write_text(s)

def common(root):
    edit(root, FIXTURE, [
        ("            _serverConnection.CallCancellations.Count,",
         "            _serverConnection.CallCancellations.Count,\n            _serverConnection.NStudyBindings.Snapshot().Users,"),
        ("int ServerConnectionCalls, int ServerCancellations, long ServerSendBytes, bool ServerSendIdle)",
         "int ServerConnectionCalls, int ServerCancellations, int ServerBindingUsers, long ServerSendBytes, bool ServerSendIdle)"),
        ("ServerCancellations == 0 && ServerSendBytes == 0 && ServerSendIdle;",
         "ServerCancellations == 0 && ServerBindingUsers == 0 && ServerSendBytes == 0 && ServerSendIdle;"),
    ])
    edit(root, RUNNER, [
        ("using System.Diagnostics.Tracing;", "using System.Diagnostics;\nusing System.Diagnostics.Tracing;"),
        ("private const int WarmupPerWorker = 4096;",
         """private static readonly int WarmupPerWorker = int.Parse(
        Environment.GetEnvironmentVariable("C03_WARMUP") ?? "32768", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string CensusSchedule = Environment.GetEnvironmentVariable("C03_SCHEDULE") ?? "interleaved";
    private static readonly Action<long[]>? CapturePoolMethod =
        typeof(global::SharpLink.Server.ServerCallCancellationState)
            .GetMethod("CaptureAllocationCensus", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?.CreateDelegate<Action<long[]>>();

    // Identical cold receipt buffers in all arms. Never allocate these inside the raw interval.
    private static long[] CapturePool()
    {
        var values = new long[20];
        values[0] = -1; // no counter overlay
        CapturePoolMethod?.Invoke(values);
        return values;
    }

    private readonly record struct Boundary(int CoordinatorThread, int Gen0, int Gen1, int Gen2,
        int ThreadPoolThreads, long ThreadPoolCompleted, long ThreadPoolPending)
    {
        internal static Boundary Capture() => new(Environment.CurrentManagedThreadId,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            System.Threading.ThreadPool.ThreadCount, System.Threading.ThreadPool.CompletedWorkItemCount,
            System.Threading.ThreadPool.PendingWorkItemCount);
    }"""),
        ("perWorker is < 128 or > 8192", "perWorker is < 128 or > 32768"),
        ("per-worker 128–8192", "per-worker 128–32768"),
        ("""        if (!options.TraceOnly)
        {
            var warmInjection = MeasureWindow(fixture, workers, 128, "injected-tail", options, meter);
            if (!warmInjection.Valid)
                throw new InvalidOperationException($"Allocation control did not work in warm-up: {warmInjection}");
        }""",
         """        if (options.TraceOnly || CensusSchedule is not ("interleaved" or "deferred" or "quiet" or "plateau"))
            throw new InvalidOperationException("Invalid diagnostic schedule.");
        report.WarmupSamples.Add(warmRpc);
        report.WarmupSamples.Add(warmControl);
        if (CensusSchedule == "interleaved")
            WarmInjection();"""),
        ("""        for (var i = 0; i < options.Repeats; i++)
        {
            // Both sizes independently have repeated observations to reveal fixed window overhead.
            foreach (var size in new[] { options.PerWorker, checked(options.PerWorker * 4) })
            {
                Add("harness", size);
                Add("rpc", size);
                if (!options.TraceOnly)
                    Add("injected-tail", size);
            }
        }""",
         """        var large = checked(options.PerWorker * 4);
        var sizes = CensusSchedule == "plateau"
            ? new[] { large, large } : new[] { options.PerWorker, large };
        var controls = new List<(int Size, int Delay)>();
        // Exercise the quiet control's actual wait before recording any RPC window.
        if (CensusSchedule == "quiet")
            report.WarmupSamples.Add(MeasureWindow(fixture, workers, 128, "quiet", options, meter, 1));
        for (var i = 0; i < options.Repeats; i++)
        {
            foreach (var size in sizes)
            {
                Add("harness", size);
                var rpcSample = Add("rpc", size);
                var delay = Math.Max(1, checked((int)Math.Ceiling(rpcSample.ElapsedMilliseconds)));
                if (CensusSchedule == "interleaved")
                    Add("injected-tail", size);
                else
                    controls.Add((size, delay));
                if (CensusSchedule == "quiet")
                    Add("quiet-after-rpc", size, delay);
            }
        }
        // Independent diagnostic schedule, not a replacement for the original
        // strict-zero qualification: no positive-control allocation precedes an RPC.
        if (CensusSchedule != "interleaved")
        {
            WarmInjection();
            foreach (var control in controls)
            {
                Add("injected-tail", control.Size);
                if (CensusSchedule == "quiet")
                    Add("quiet-after-injection", control.Size, control.Delay);
            }
        }"""),
        ("""        void Add(string kind, int perWorker)
        {
            var sample = MeasureWindow(fixture, workers, perWorker, kind, options, meter);
            report.Samples.Add(sample);
            if (!sample.Valid)
                throw new InvalidOperationException($"Invalid {kind} window. See raw samples for counters and errors.");
        }""",
         """        Sample Add(string kind, int perWorker, int idleMilliseconds = 0)
        {
            var sample = MeasureWindow(fixture, workers, perWorker, kind, options, meter, idleMilliseconds);
            report.Samples.Add(sample);
            if (!sample.Valid)
                throw new InvalidOperationException($"Invalid {kind} window. See raw samples for counters and errors.");
            return sample;
        }

        void WarmInjection()
        {
            var sample = MeasureWindow(fixture, workers, 128, "injected-tail", options, meter);
            report.WarmupSamples.Add(sample);
            if (!sample.Valid)
                throw new InvalidOperationException($"Allocation control did not work in warm-up: {sample}");
        }"""),
        ("int perWorker, string kind, Options options, RpcAllocationMeterWitness meter)\n    {",
         "int perWorker, string kind, Options options, RpcAllocationMeterWitness meter, int idleMilliseconds = 0)\n    {"),
        ("        var start = GC.GetTotalAllocatedBytes(precise: true);",
         """        var poolBefore = CapturePool();
        var boundaryBefore = Boundary.Capture();
        var clock = Stopwatch.GetTimestamp();
        var coordinatorStart = GC.GetAllocatedBytesForCurrentThread();
        var start = GC.GetTotalAllocatedBytes(precise: true);"""),
        ("        var logical = GC.GetTotalAllocatedBytes(precise: true);",
         """        if (idleMilliseconds > 0)
            System.Threading.Thread.Sleep(idleMilliseconds);
        var logical = GC.GetTotalAllocatedBytes(precise: true);
        var coordinatorLogical = GC.GetAllocatedBytesForCurrentThread();"""),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         """        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var coordinatorDrained = GC.GetAllocatedBytesForCurrentThread();
        var elapsed = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
        var boundaryAfter = Boundary.Capture();
        var poolAfter = CapturePool();"""),
        ("start, logical, drained, result.Error?.ToString(), meterReceipt, meterValid,",
         """start, logical, drained, coordinatorStart, coordinatorLogical, coordinatorDrained,
            elapsed, idleMilliseconds, boundaryBefore, boundaryAfter, poolBefore, poolAfter,
            result.Error?.ToString(), meterReceipt, meterValid,"""),
        ("        public List<Sample> Samples { get; } = [];",
         """        public string DiagnosticSchedule => CensusSchedule;
        public List<Sample> WarmupSamples { get; } = [];
        public List<Sample> Samples { get; } = [];"""),
        ("long DrainedAllocatedBytes, string? WorkerError, RpcMeterReceipt MeterReceipt,",
         """long DrainedAllocatedBytes, long CoordinatorStart, long CoordinatorLogical, long CoordinatorDrained,
        double ElapsedMilliseconds, int IdleMilliseconds, Boundary BoundaryBefore, Boundary BoundaryAfter,
        long[] PoolBefore, long[] PoolAfter, string? WorkerError, RpcMeterReceipt MeterReceipt,"""),
    ])

def pool_overlay(root):
    # No probe entry/exit, atomics, GC queries, or inventory snapshots inside
    # the successful lock-held paths. Counters update only on rare events.
    state = "src/SharpLink.Server/ServerCallCancellationState.cs"
    edit(root, state, [
        ("    private static long s_nextStreamOwnerId;",
         """    private static long s_nextStreamOwnerId;
    private static readonly bool CensusEnabled = Environment.GetEnvironmentVariable("C03_POOL_COUNTERS") == "1";
    private static long s_newStates, s_newBytes, s_missBusy, s_missRacedEmpty, s_missObservedEmpty;
    private static long s_dropped, s_dropBusy, s_dropNoSpace, s_delegateFirst, s_delegateLater, s_delegateBytes;

    internal static void CaptureAllocationCensus(long[] values)
    {
        values[0] = CensusEnabled ? 1 : 0;
        values[1] = Volatile.Read(ref s_newStates);
        values[2] = Volatile.Read(ref s_newBytes);
        values[3] = Volatile.Read(ref s_missBusy);
        values[4] = Volatile.Read(ref s_missRacedEmpty);
        values[5] = Volatile.Read(ref s_missObservedEmpty);
        values[6] = Volatile.Read(ref s_dropped);
        values[7] = Volatile.Read(ref s_dropBusy);
        values[8] = Volatile.Read(ref s_dropNoSpace);
        values[9] = Volatile.Read(ref s_delegateFirst);
        values[10] = Volatile.Read(ref s_delegateLater);
        values[11] = Volatile.Read(ref s_delegateBytes);
        for (var i = 0; i < PoolShards.Length; i++)
            values[12 + i] = Volatile.Read(ref PoolShards[i].Count);
    }

    private static void RecordNewState(int reason, long bytes)
    {
        Interlocked.Increment(ref s_newStates);
        Interlocked.Add(ref s_newBytes, bytes);
        if (reason == 1)
            Interlocked.Increment(ref s_missBusy);
        else if (reason == 2)
            Interlocked.Increment(ref s_missRacedEmpty);
        else
            Interlocked.Increment(ref s_missObservedEmpty);
    }"""),
        ("        var state = TakeRetained() ?? new ServerCallCancellationState();",
         """        var state = TakeRetained(out var missReason);
        if (state is null)
        {
            if (CensusEnabled)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                state = new ServerCallCancellationState();
                var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                RecordNewState(missReason, bytes);
            }
            else
                state = new ServerCallCancellationState();
        }"""),
        ("    private static ServerCallCancellationState? TakeRetained()\n    {",
         "    private static ServerCallCancellationState? TakeRetained(out int missReason)\n    {\n        missReason = 0;"),
        ("        // Observe every other stripe at most once.",
         "        var sawBusy = false;\n        var sawRacedEmpty = false;\n        // Observe every other stripe at most once."),
        ("            if (Volatile.Read(ref donor.Count) == 0 || !donor.Gate.TryEnter())\n                continue;",
         """            if (Volatile.Read(ref donor.Count) == 0)
                continue;
            if (!donor.Gate.TryEnter())
            {
                sawBusy = true;
                continue;
            }"""),
        ("                if (donor.Count != 0)\n                    return donor.PopUnderGate();",
         """                if (donor.Count != 0)
                    return donor.PopUnderGate();
                sawRacedEmpty = true;"""),
        ("        return null;\n    }\n\n    private static void Retain(ServerCallCancellationState state)",
         """        missReason = sawBusy ? 1 : sawRacedEmpty ? 2 : 3;
        return null;
    }

    private static void Retain(ServerCallCancellationState state)"""),
        ("        // Each stripe caps independently:",
         "        var sawBusy = false;\n        // Each stripe caps independently:"),
        ("            if (Volatile.Read(ref spare.Count) >= ShardCapacity || !spare.Gate.TryEnter())\n                continue;",
         """            if (Volatile.Read(ref spare.Count) >= ShardCapacity)
                continue;
            if (!spare.Gate.TryEnter())
            {
                sawBusy = true;
                continue;
            }"""),
        ("    }\n\n    private sealed class RetainedShard",
         """        if (CensusEnabled)
        {
            Interlocked.Increment(ref s_dropped);
            if (sawBusy)
                Interlocked.Increment(ref s_dropBusy);
            else
                Interlocked.Increment(ref s_dropNoSpace);
        }
    }

    private sealed class RetainedShard"""),
    ])
    edit(root, "src/SharpLink.Server/ServerCallCancellationState.ReadyInvocation.cs", [
        ("        invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(\n            _readyInvocationContinuation ??= ResumeReadyUnderContext);",
         """        var continuation = _readyInvocationContinuation;
        if (continuation is null)
        {
            if (CensusEnabled)
            {
                var first = Volatile.Read(ref _leaseGeneration) == 1;
                var before = GC.GetAllocatedBytesForCurrentThread();
                continuation = _readyInvocationContinuation = ResumeReadyUnderContext;
                var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (first)
                    Interlocked.Increment(ref s_delegateFirst);
                else
                    Interlocked.Increment(ref s_delegateLater);
                Interlocked.Add(ref s_delegateBytes, bytes);
            }
            else
                continuation = _readyInvocationContinuation = ResumeReadyUnderContext;
        }
        invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);"""),
    ])

def pool_row(values):
    if len(values) != len(POOL_NAMES):
        raise RuntimeError("pool snapshot schema mismatch")
    p = dict(zip(POOL_NAMES, values))
    if p["enabled"] == 1:
        p["retained"] = sum(p[f"shard{i}"] for i in range(8))
        p["createdLessDropped"] = p["newStates"] - p["dropped"]
        p["notInObservedShards"] = p["createdLessDropped"] - p["retained"]
        p["counterConsistent"] = (
            p["newStates"] == p["missBusy"] + p["missRacedEmpty"] + p["missObservedEmpty"]
            and p["dropped"] == p["dropBusy"] + p["dropNoSpace"]
            and all(0 <= p[f"shard{i}"] <= 512 for i in range(8)))
    return p

def sample_row(s, profile):
    n = s["requested"]
    rpc = s["kind"] == "rpc"
    pending = n if rpc and profile == "pending-timed" else 0
    h = s["handlerCounts"]
    if (not s["valid"] or not s["meterValid"] or s["completed"] != n or
        s["initial"]["serverBindingUsers"] or s["final"]["serverBindingUsers"] or
        h["calls"] != (n if rpc else 0) or
        any(h[k] != pending for k in ("registered", "published", "consumed"))):
        raise RuntimeError("invalid handler/drain receipt")
    if s["kind"] == "injected-tail" and s["tailBytes"] < n * 512:
        raise RuntimeError("positive allocation control failed")
    a, b = s["boundaryBefore"], s["boundaryAfter"]
    if a["coordinatorThread"] != b["coordinatorThread"]:
        raise RuntimeError("coordinator migrated during synchronous measurement")
    p, q = pool_row(s["poolBefore"]), pool_row(s["poolAfter"])
    row = {"kind": s["kind"], "requested": n, "raw": s["totalBytes"],
           "logical": s["logicalBytes"], "tail": s["tailBytes"],
           "elapsedMs": s["elapsedMilliseconds"], "idleMs": s["idleMilliseconds"],
           "coordinatorLogical": s["coordinatorLogical"] - s["coordinatorStart"],
           "coordinatorTail": s["coordinatorDrained"] - s["coordinatorLogical"],
           "gc": [b[f"gen{i}"] - a[f"gen{i}"] for i in range(3)],
           "threadPoolThreads": [a["threadPoolThreads"], b["threadPoolThreads"]],
           "workCompleted": b["threadPoolCompleted"] - a["threadPoolCompleted"],
           "poolBefore": p, "poolAfter": q}
    if q["enabled"] == 1:
        row["poolDelta"] = {k: q[k] - p[k] for k in POOL_NAMES[1:12]}
        row["poolDeltaConsistent"] = p["counterConsistent"] and q["counterConsistent"] and all(
            v >= 0 for v in row["poolDelta"].values())
    return row

def summarize(data, profile, concurrency, schedule, repeats, warmup, counter_mode):
    if (data["receipt"] != "PASS" or data["error"] is not None or data["traceOnly"] or
        data["meterMode"] != "off" or data["profile"] != profile or data["concurrency"] != concurrency or
        data["diagnosticSchedule"] != schedule or data["warmupOperationsPerWorker"] != warmup):
        raise RuntimeError("invalid measurement provenance")
    rows = [sample_row(s, profile) for s in data["samples"]]
    warm = [sample_row(s, profile) for s in data["warmupSamples"]]
    sizes = [131072, 131072] if schedule == "plateau" else [32768, 131072]
    expected = []
    deferred = []
    for _ in range(repeats):
        for size in sizes:
            n = size * concurrency
            expected.extend([("harness", n), ("rpc", n)])
            if schedule == "interleaved":
                expected.append(("injected-tail", n))
            else:
                deferred.append(("injected-tail", n))
                if schedule == "quiet":
                    expected.append(("quiet-after-rpc", n))
                    deferred.append(("quiet-after-injection", n))
    if [(r["kind"], r["requested"]) for r in rows] != expected + deferred:
        raise RuntimeError("window order or size differs from frozen design")
    if any(r["poolBefore"]["enabled"] != counter_mode or r["poolAfter"]["enabled"] != counter_mode for r in rows + warm):
        raise RuntimeError("counter mode mismatch")
    if schedule != "interleaved" and not all(r["kind"] != "injected-tail" for r in rows[:2 * repeats * len(sizes)]):
        raise RuntimeError("injected control preceded RPC")
    rpc = [r for r in rows if r["kind"] == "rpc"]
    return {"schedule": schedule, "profile": profile, "concurrency": concurrency,
            "warmup": warmup, "counterMode": counter_mode, "strictZeroRaw": data["strictZero"],
            "qualification": "DIAGNOSTIC_ONLY_NOT_A_ZERO_GATE",
            "rpcBytes": sum(r["raw"] for r in rpc), "rpcOperations": sum(r["requested"] for r in rpc),
            "warmupSamples": warm, "windows": rows}

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--job", choices=("pool-plateau", "boundary-pending-c8", "boundary-pending-c1", "boundary-sync-c8"), required=True)
    a = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("requires clean evidence branch on exact merged dev")
    if git(root, "diff", "--name-only", BASE, head, "--", "src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json"):
        raise RuntimeError("shipping inputs changed")
    out = a.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    topology = {}
    for cpu in allowed:
        t = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        row = {n: (t / n).read_text().strip() for n in ("physical_package_id", "core_id", "thread_siblings_list") if (t / n).exists()}
        topology[str(cpu)] = row
        if "physical_package_id" in row and "core_id" in row:
            cores.setdefault((row["physical_package_id"], row["core_id"]), cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    os.sched_setaffinity(0, chosen)
    report = {"baseline": BASE, "evidenceHead": head, "job": a.job, "status": "INCOMPLETE",
              "affinity": sorted(os.sched_getaffinity(0)), "topology": topology, "builds": {}, "runs": []}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    run(root, ["dotnet", "--info"], out / "dotnet-info.txt", env)
    run(root, ["lscpu"], out / "cpu.txt", env)
    with tempfile.TemporaryDirectory(prefix="c03-pool-plateau-") as tmp:
        dirs = {"raw": Path(tmp) / "raw"}
        if a.job == "pool-plateau":
            dirs["counter"] = Path(tmp) / "counter"
        try:
            for label, d in dirs.items():
                subprocess.run(["git", "worktree", "add", "--detach", str(d), BASE], cwd=root, check=True)
                common(d)
                if label == "counter":
                    pool_overlay(d)
                patch = out / f"{label}.diff"
                patch.write_text(git(d, "diff") + "\n")
                run(d, ["dotnet", "build", PROJECT, "-c", "Release", "-m:1", "/nodeReuse:false"],
                    out / f"{label}-build.log", env)
                report["builds"][label] = {"patchSha256": digest(patch),
                    "binaries": {f.name: digest(f) for f in (d / DLL).parent.glob("SharpLink*.dll")}}
                save()
            if a.job == "pool-plateau":
                profile, concurrency, repeats = "pending-timed", 8, 10
                matrix = [("raw", -1, "plateau", 32768), ("counter", 0, "plateau", 32768),
                          ("counter", 1, "plateau", 32768), ("counter", 1, "plateau", 131072)]
            else:
                profile, concurrency = {"boundary-pending-c8": ("pending-timed", 8),
                                        "boundary-pending-c1": ("pending-timed", 1),
                                        "boundary-sync-c8": ("sync-timed", 8)}[a.job]
                repeats = 4
                matrix = [("raw", -1, s, 32768) for s in ("interleaved", "deferred", "quiet")]
            for label, counters, schedule, warmup in matrix:
                name = f"{profile}-c{concurrency}-{label}-{counters}-{schedule}-w{warmup}"
                raw = out / (name + ".json")
                run(dirs[label], ["dotnet", DLL, "--rpc-allocation-baseline", "--profile", profile,
                                 "--concurrency", str(concurrency), "--per-worker", "32768",
                                 "--repeats", str(repeats), "--meter", "off", "--output", raw],
                    out / (name + ".log"), dict(env, C03_POOL_COUNTERS=str(counters), C03_SCHEDULE=schedule,
                                                C03_WARMUP=str(warmup)))
                result = summarize(json.loads(raw.read_text()), profile, concurrency, schedule, repeats, warmup, counters)
                result["rawSha256"] = digest(raw)
                report["runs"].append(result)
                save()
                print(name, "receipt", json.dumps({k:v for k,v in result.items() if k not in ("windows", "warmupSamples")}), flush=True)
                for index, w in enumerate(result["warmupSamples"] + result["windows"]):
                    print(name, "window", index, json.dumps(w), flush=True)
            report["status"] = "DIAGNOSTIC_COMPLETE_REVIEW_REQUIRED"
            save()
        finally:
            for d in dirs.values():
                if d.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(d)], cwd=root, check=False)

if __name__ == "__main__":
    main()
