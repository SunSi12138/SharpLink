#!/usr/bin/env python3
"""Frozen R7/R8 baseline diagnosis; never a performance qualification or subtraction gate."""
import argparse
import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "duration-window"))
import run_duration as duration
import run_paired as paired
import run_matrix as matrix

EVIDENCE = "8dd3b04f8b9a02067d9c454d2c55fb5cc8b49314"
RACE = Path("src/SharpLink.Abstractions/UnaryInterceptorDeadlineRace.cs")
SCHEDULER = RACE.with_name("UnaryInterceptorDeadlineScheduler.cs")
PROBE = RACE.with_name("BaselineAllocationCensus.cs")
SITES = ("Hit", "OwnerNew", "DelegateNew", "Returned", "FullDrop", "NonReusable",
         "PrivateTimer", "PrivateArm", "TimerDispose", "DeferredObserve", "SharedRegistered",
         "ShardRejected", "ShardNew", "DonorRegistered", "HomeAttempt", "HomeRejected")
BYTE_SITES = ("OwnerNew", "DelegateNew", "PrivateTimer", "PrivateArm", "TimerDispose",
              "DeferredObserve", "ShardNew")
HISTORICAL_TOTAL = {"off": 7_929_856, "on": 6_619_136}
ORDER = ("r7-clean-1", "r8-clean-1", "r8-clean-2", "r7-clean-2",
         "r8-probe-1", "r7-probe-1", "r7-probe-2", "r8-probe-2")


def record(site, indent, bytes=None):
    arg = f", {bytes}" if bytes else ""
    return indent + f"BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.{site}{arg});"


def instrument(root, revision):
    race = root / RACE
    code = race.read_text()
    edits = (
        ("    private RpcDeadline _deadline;",
         """    internal static (int Retained, int Occupied, int Shards) BaselineStock()
    {
        var stock = SharedPool.Scheduler!.BaselineStock();
        return (SharedPool.BaselineRetained(), stock.Occupied, stock.Shards);
    }

    private RpcDeadline _deadline;"""),
        ("        else\n            source.UnsafeOnCompleted(_sourceContinuation ??= OnSourceCompleted);",
         """        else
        {
            if (_sourceContinuation is null)
            {
                var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
                _sourceContinuation = OnSourceCompleted;
                BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.DelegateNew,
                    GC.GetAllocatedBytesForCurrentThread() - bytesBefore);
            }
            source.UnsafeOnCompleted(_sourceContinuation);
        }"""),
        ("""                    _timer = _timeProvider.CreateTimer(
                        static state => ((UnaryInterceptorDeadlineRace)state!).OnTimer(),
                        this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    ArmUnderGate();""",
         """                    var createBefore = GC.GetAllocatedBytesForCurrentThread();
                    _timer = _timeProvider.CreateTimer(
                        static state => ((UnaryInterceptorDeadlineRace)state!).OnTimer(),
                        this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.PrivateTimer,
                        GC.GetAllocatedBytesForCurrentThread() - createBefore);
                    var armBefore = GC.GetAllocatedBytesForCurrentThread();
                    ArmUnderGate();
                    BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.PrivateArm,
                        GC.GetAllocatedBytesForCurrentThread() - armBefore);"""),
        ("            timer?.Dispose();\n            return;",
         record("NonReusable", "            ") + "\n            timer?.Dispose();\n            return;"),
        ("            var disposal = timer.DisposeAsync();",
         """            var disposeBefore = GC.GetAllocatedBytesForCurrentThread();
            var disposal = timer.DisposeAsync();
            BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.TimerDispose,
                GC.GetAllocatedBytesForCurrentThread() - disposeBefore);"""),
        ("                _ = ObserveTimerDisposalAsync(disposal);",
         """                var observeBefore = GC.GetAllocatedBytesForCurrentThread();
                _ = ObserveTimerDisposalAsync(disposal);
                BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.DeferredObserve,
                    GC.GetAllocatedBytesForCurrentThread() - observeBefore);"""),
        ("                    race.Initialize(invocation, deadline);",
         record("Hit", "                    ") + "\n                    race.Initialize(invocation, deadline);"),
        ("            var created = new UnaryInterceptorDeadlineRace(timeProvider, this);",
         """            var ownerBefore = GC.GetAllocatedBytesForCurrentThread();
            var created = new UnaryInterceptorDeadlineRace(timeProvider, this);
            BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.OwnerNew,
                GC.GetAllocatedBytesForCurrentThread() - ownerBefore);"""),
        ("        internal void Return(UnaryInterceptorDeadlineRace race)",
         """        internal int BaselineRetained()
        {
            var count = 0;
            for (var i = 0; i < Capacity; i++)
                if (Volatile.Read(ref _items[i]) is not null) count++;
            return count;
        }

        internal void Return(UnaryInterceptorDeadlineRace race)"""),
        ("""                    Interlocked.CompareExchange(ref slot, race, null) is null)
                    return;""",
         """                    Interlocked.CompareExchange(ref slot, race, null) is null)
                {
                    BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.Returned);
                    return;
                }"""),
        ("            // Full: allow the extra owner to be collected.",
         record("FullDrop", "            ") + "\n            // Full: allow the extra owner to be collected."),
    )
    for old, new in edits:
        code = paired.edit_once(code, old, new)
    race.write_text(code)

    scheduler = root / SCHEDULER
    code = scheduler.read_text()
    code = paired.edit_once(code, "        var home = Environment.CurrentManagedThreadId & (_shards.Length - 1);",
        "        var home = Environment.CurrentManagedThreadId & (_shards.Length - 1);\n"
        "        BaselineAllocationCensus.Home(home, rejected: false);")
    if revision == "r7":
        code = paired.edit_once(code, "        return shard.TryRegister(race, deadline, lease, out registration);",
            """        var registered = shard.TryRegister(race, deadline, lease, out registration);
        if (!registered) BaselineAllocationCensus.Home(home, rejected: true);
        return registered;""")
    else:
        code = paired.edit_once(code, "        if (shard.TryRegister(race, deadline, lease, out registration))\n            return true;",
            "        if (shard.TryRegister(race, deadline, lease, out registration))\n"
            "            return true;\n        BaselineAllocationCensus.Home(home, rejected: true);")
        old = """            if (shard is not null && shard.TryRegister(race, deadline, lease, out registration))
                return true;"""
        new = """            if (shard is not null && shard.TryRegister(race, deadline, lease, out registration))
            {
                BaselineAllocationCensus.Record(BaselineAllocationCensus.Site.DonorRegistered);
                return true;
            }"""
        if code.count(old) != 2:
            raise RuntimeError("R8 donor anchor drift")
        code = code.replace(old, new)
    indent = "                    " if revision == "r7" else "                "
    code = paired.edit_once(code, indent + "shard = new Shard(this);",
        indent + "var shardBefore = GC.GetAllocatedBytesForCurrentThread();\n" +
        indent + "shard = new Shard(this);\n" +
        record("ShardNew", indent, "GC.GetAllocatedBytesForCurrentThread() - shardBefore"))
    code = paired.edit_once(code, "    public void Dispose()\n    {\n        lock (_initializationGate)",
        """    internal (int Occupied, int Shards) BaselineStock()
    {
        var occupied = 0;
        var initialized = 0;
        for (var i = 0; i < _shards.Length; i++)
        {
            var shard = Volatile.Read(ref _shards[i]);
            if (shard is null) continue;
            occupied += shard.BaselineOccupied();
            initialized++;
        }
        return (occupied, initialized);
    }

    public void Dispose()
    {
        lock (_initializationGate)""")
    code = paired.edit_once(code, "        internal bool TryRegister(UnaryInterceptorDeadlineRace race, RpcDeadline deadline,",
        """        internal int BaselineOccupied()
        {
            lock (_gate) return BitOperations.PopCount(_occupied);
        }

        internal bool TryRegister(UnaryInterceptorDeadlineRace race, RpcDeadline deadline,""")
    code = paired.edit_once(code, "                if (_disposed || _occupied == ulong.MaxValue)\n                {",
        "                if (_disposed || _occupied == ulong.MaxValue)\n                {\n" + record("ShardRejected", "                    "))
    code = paired.edit_once(code, "                registration = new Registration(this, index, lease);",
        record("SharedRegistered", "                ") + "\n                registration = new Registration(this, index, lease);")
    scheduler.write_text(code)
    shutil.copyfile(HERE / "AllocationCensus.cs", root / PROBE)

    program = root / matrix.HARNESS / "QualificationProgram.cs"
    code = program.read_text()
    q = "global::SharpLink.Abstractions.BaselineAllocationCensus"
    for old, new in (
        ("        LatencyHistogram.ValidateLayout();",
         f"        LatencyHistogram.ValidateLayout();\n        {q}.ValidateCounter();"),
        ("        var before = GC.GetTotalAllocatedBytes(precise: true);",
         f"        var censusBefore = {q}.Capture();\n        var before = GC.GetTotalAllocatedBytes(precise: true);"),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         f"        var drained = GC.GetTotalAllocatedBytes(precise: true);\n        var censusAfter = {q}.Capture();"),
        ("            delta.Registered, delta.Published, delta.Consumed);",
         "            delta.Registered, delta.Published, delta.Consumed, censusBefore, censusAfter);"),
        ('            writer.WriteNumber("consumed", w.Consumed);',
         """            writer.WriteNumber("consumed", w.Consumed);
            writer.WriteStartArray("censusBefore");
            foreach (var value in w.CensusBefore) writer.WriteNumberValue(value);
            writer.WriteEndArray();
            writer.WriteStartArray("censusAfter");
            foreach (var value in w.CensusAfter) writer.WriteNumberValue(value);
            writer.WriteEndArray();"""),
        ("        int Registered, int Published, int Consumed);",
         "        int Registered, int Published, int Consumed, long[] CensusBefore, long[] CensusAfter);"),
    ):
        code = paired.edit_once(code, old, new)
    program.write_text(code)


def validate_window(window, rpc, revision):
    start, end = window["censusBefore"], window["censusAfter"]
    n = 2 * len(SITES)
    if any(len(a) != n + 19 or any(type(x) is not int or x < 0 for x in a) for a in (start, end)):
        raise RuntimeError("invalid census snapshot")
    delta = [b - a for a, b in zip(start[:n + 16], end[:n + 16])]
    if min(delta) < 0:
        raise RuntimeError("nonmonotonic census")
    counts = {site: delta[2 * i] for i, site in enumerate(SITES)}
    sizes = {site: delta[2 * i + 1] for i, site in enumerate(SITES)}
    if any(sizes[s] for s in SITES if s not in BYTE_SITES):
        raise RuntimeError("count-only site recorded bytes")
    if any(sizes[s] and not counts[s] for s in BYTE_SITES):
        raise RuntimeError("bytes without a site invocation")
    homes, rejected = delta[n:n + 8], delta[n + 8:n + 16]
    stock0, stock1 = start[-3:], end[-3:]
    if any(s[0] > 64 or s[1] != 0 or s[2] > 8 for s in (stock0, stock1)):
        raise RuntimeError("census not physically drained or stock exceeded")
    rent = counts["Hit"] + counts["OwnerNew"]
    if rent != sum(counts[s] for s in ("Returned", "FullDrop", "NonReusable", "DeferredObserve")):
        raise RuntimeError("owner conservation failed")
    if stock1[0] != stock0[0] + counts["Returned"] - counts["Hit"] or stock1[2] != stock0[2] + counts["ShardNew"]:
        raise RuntimeError("stock conservation failed")
    if (counts["PrivateTimer"] != counts["PrivateArm"] or counts["NonReusable"] != 0 or
            counts["TimerDispose"] != counts["PrivateTimer"] or counts["DelegateNew"] > rent or
            counts["DeferredObserve"] > counts["TimerDispose"] or counts["HomeAttempt"] > rent or
            counts["HomeAttempt"] != counts["SharedRegistered"] + counts["PrivateTimer"] or
            sum(homes) != counts["HomeAttempt"] or sum(rejected) != counts["HomeRejected"] or
            any(a < b for a, b in zip(homes, rejected)) or
            counts["ShardRejected"] < counts["HomeRejected"] or
            counts["HomeRejected"] != counts["DonorRegistered"] + counts["PrivateTimer"] or
            (revision == "r7" and (counts["DonorRegistered"] != 0 or counts["ShardRejected"] != counts["HomeRejected"]))):
        raise RuntimeError("timer registration/disposal conservation failed")
    if rpc and not 0 < rent <= window["completed"]:
        raise RuntimeError("missing timed owner census")
    if not rpc and any(delta):
        raise RuntimeError("no-RPC control changed census")
    attributed = sum(sizes[s] for s in BYTE_SITES)
    if attributed > window["bytes"]:
        raise RuntimeError("synchronous site bytes exceed enclosing raw process window")
    total = window["completed"]
    return {"counts": counts, "siteBytes": sizes, "homeAttempts": homes, "homeRejected": rejected,
            "stockBefore": stock0, "stockAfter": stock1, "completed": total,
            "rawBytes": window["bytes"], "rawBPerRpc": window["bytes"] / total,
            "siteBPerRpc": {s: sizes[s] / total for s in BYTE_SITES},
            "privateTimerRate": counts["PrivateTimer"] / total,
            "unassignedBPerRpc": (window["bytes"] - attributed) / total,
            "seconds": window["seconds"]}


def spread(values):
    return max(values) - min(values)


def describe(rows):
    ordered = sorted(rows, key=lambda r: r["rawBPerRpc"])
    lo, hi = ordered[0], ordered[-1]
    deltas = {s: hi["siteBPerRpc"][s] - lo["siteBPerRpc"][s] for s in BYTE_SITES}
    raw_delta = hi["rawBPerRpc"] - lo["rawBPerRpc"]
    timer_sites = ("PrivateTimer", "PrivateArm", "TimerDispose", "DeferredObserve")
    timer_delta = sum(deltas[s] for s in timer_sites)
    owner_delta = deltas["OwnerNew"] + deltas["DelegateNew"]
    unassigned_delta = hi["unassignedBPerRpc"] - lo["unassignedBPerRpc"]
    if not math.isclose(raw_delta, sum(deltas.values()) + unassigned_delta, abs_tol=1e-8):
        raise RuntimeError("decomposition does not reconcile")
    return {"rawSpread": raw_delta, "rawExtrema": [lo["identity"], hi["identity"]],
            "timerRateMinMax": [min(r["privateTimerRate"] for r in rows), max(r["privateTimerRate"] for r in rows)],
            "siteDeltaAtRawExtrema": deltas, "timerFamilyDelta": timer_delta, "ownerFamilyDelta": owner_delta,
            "unassignedDelta": unassigned_delta,
            "unassignedSpread": spread([r["unassignedBPerRpc"] for r in rows]),
            "timerDirectionAtExtrema": ("ALIGNED" if timer_delta > 0 else "NOT_ALIGNED"),
            "note": "Within instrumented processes only. Unassigned bytes are descriptive; never replace raw gate input."}


def self_test():
    # Exact conservation examples: one R7 pooled hit and one fallback, with
    # known site deltas. Also prove invalid snapshots are rejected.
    n = 2 * len(SITES)
    start = [0] * (n + 19)
    start[-3:] = [1, 0, 1]
    end = start[:]
    for site, count, size in (("Hit", 1, 0), ("Returned", 1, 0), ("PrivateTimer", 1, 120),
                              ("PrivateArm", 1, 0), ("TimerDispose", 1, 0), ("HomeAttempt", 1, 0),
                              ("HomeRejected", 1, 0), ("ShardRejected", 1, 0)):
        i = 2 * SITES.index(site)
        end[i:i+2] = [count, size]
    end[n] = end[n + 8] = 1
    row = {"censusBefore": start, "censusAfter": end, "completed": 1, "bytes": 500, "seconds": 45}
    result = validate_window(row, True, "r7")
    if result["unassignedBPerRpc"] != 380 or result["privateTimerRate"] != 1:
        raise RuntimeError("census self-test failed")
    bad = end[:]
    bad[-2] = 1
    try:
        validate_window(dict(row, censusAfter=bad), True, "r7")
    except RuntimeError:
        pass
    else:
        raise RuntimeError("census accepted an occupied scheduler")
    print("baseline census self-tests passed", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--meter", choices=("off", "on"), required=True)
    parser.add_argument("--host", choices=("hosted", "dedicated"), required=True)
    args = parser.parse_args()
    args.transport, args.concurrency, args.runtime = "tcp", 128, "jit"
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    if (paired.git(root, "status", "--porcelain") or
            paired.git(root, "merge-base", EVIDENCE, head) != EVIDENCE or
            paired.git(root, "diff", "--name-only", EVIDENCE, head, "--", "src", "test",
                       "global.json", "Directory.Build.props", "Directory.Packages.props",
                       str(HERE.parent.relative_to(root) / "qualification"),
                       str(HERE.parent.relative_to(root) / "duration-window"),
                       str(HERE.parent.relative_to(root) / "long-window"),
                       str(HERE.parent.relative_to(root) / "run_paired.py"))):
        raise RuntimeError("diagnosis requires frozen product and original protocols")
    paired.check_benchmark_inputs(root, matrix.R7_PIN, EVIDENCE)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {"protocol": "r8-baseline-attribution-v1", "driver": head,
              "revisions": {"r7": matrix.R7_PIN, "r8": EVIDENCE}, "meter": args.meter,
              "host": args.host, "transport": args.transport, "concurrency": args.concurrency,
              "profile": "pending-timed", "order": ORDER, "sites": SITES,
              "status": "INCOMPLETE", "pilots": {}, "arms": {},
              "note": "Diagnostic only. No performance gate or root-cause waiver."}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    if args.host == "dedicated" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted":
        raise RuntimeError("hosted runner cannot be labeled dedicated")
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    for cpu in allowed:
        topology = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        if (topology / "physical_package_id").exists() and (topology / "core_id").exists():
            key = ((topology / "physical_package_id").read_text().strip(),
                   (topology / "core_id").read_text().strip())
            cores.setdefault(key, cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    report["affinity"] = {"available": allowed, "used": chosen, "physicalCores": len(cores)}
    if args.host == "dedicated" and len(cores) < 4:
        report["status"] = "INCONCLUSIVE_HOST_TOPOLOGY"
        save()
        return 2
    os.sched_setaffinity(0, chosen)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    env.pop("SHARPLINK_R7_HEAP_CENSUS", None)
    paired.run(["dotnet", "--info"], root, out / "runtime.txt", env)
    paired.run(["lscpu"], root, out / "cpu.txt", env)
    save()
    with tempfile.TemporaryDirectory(prefix="r8-baseline-attribution-") as temp:
        roots = {f"{rev}-{mode}": Path(temp) / f"{rev}-{mode}"
                 for rev in ("r7", "r8") for mode in ("clean", "probe")}
        commands, hashes = {}, {}
        try:
            # Separate fresh worktrees and binaries; neither clean build sees
            # the instrumentation file or an instrumented project-reference output.
            for label, work in roots.items():
                subprocess.run(["git", "worktree", "add", "--detach", str(work),
                                report["revisions"][label.split("-")[0]]], cwd=root, check=True)
            for label, work in roots.items():
                if label != "r7-clean":
                    receipt = out / ("normalize-" + label)
                    receipt.mkdir()
                    paired.normalize_benchmark_inputs(roots["r7-clean"], work, receipt)
            for label, work in roots.items():
                hashes[label] = duration.overlay(work)
            if any(v != hashes["r7-clean"] for v in hashes.values()):
                raise RuntimeError("common clean duration harness differs")
            report["commonHarnessSha256"] = hashes["r7-clean"]
            report["binarySha256"] = {}
            report["probeSourceSha256"] = {}
            for label, work in roots.items():
                if label.endswith("-probe"):
                    instrument(work, label.split("-")[0])
                    (out / (label + ".source.diff")).write_text(paired.git(work, "diff", "--", "src") + "\n")
                    shutil.copyfile(work / PROBE, out / (label + ".AllocationCensus.cs"))
                    shutil.copyfile(work / matrix.HARNESS / "QualificationProgram.cs",
                                    out / (label + ".QualificationProgram.cs"))
                    report["probeSourceSha256"][label] = {str(p): paired.digest(work / p)
                        for p in (RACE, SCHEDULER, PROBE, matrix.HARNESS / "QualificationProgram.cs")}
                elif paired.git(work, "diff", "--name-only", "HEAD", "--", "src"):
                    raise RuntimeError("clean arm changed product")
                publish = work / "qualification-published"
                try:
                    paired.run(["dotnet", "build", work / matrix.HARNESS / "Qualification.csproj", "-c", "Release",
                                "-p:QualificationFramework=net10.0", "-o", publish, "-m:1", "/nodeReuse:false"],
                               work, out / (label + ".build.log"), env)
                except subprocess.CalledProcessError:
                    print((out / (label + ".build.log")).read_text(errors="replace")[-12000:], flush=True)
                    raise
                binary = publish / "SharpLink.Benchmarks.dll"
                if not binary.is_file():
                    raise RuntimeError("missing executable")
                commands[label] = ["dotnet", str(binary)]
                report["binarySha256"][label] = {p.name: paired.digest(p) for p in sorted(publish.iterdir()) if p.is_file()}
                save()

            def run_arm(name, label, total, warmup, pilot=False):
                revision = label.split("-")[0]
                raw = out / (name + ".json")
                duration.host_snapshot(out, name + ".before")
                try:
                    paired.run(commands[label] + ["tcp", "128", args.meter, "pending-timed",
                               report["revisions"][revision], str(raw), str(total), str(warmup)],
                               roots[label], raw.with_suffix(".log"), env)
                except subprocess.CalledProcessError:
                    print(raw.with_suffix(".log").read_text(errors="replace")[-12000:], flush=True)
                    raise
                finally:
                    duration.host_snapshot(out, name + ".after")
                data = json.loads(raw.read_text())
                summary = duration.collect(data, args, report["revisions"][revision], "pending-timed", total, warmup, raw)
                summary["durationValid"] = min(summary["windowSeconds"] + summary["latencyWindowSeconds"]) >= duration.MIN_SECONDS
                if label.endswith("-probe"):
                    summary["census"] = {}
                    for kind in ("measurements", "controls", "injections", "latencyMeasurements"):
                        summary["census"][kind] = [dict(validate_window(w, kind in ("measurements", "latencyMeasurements"),
                            revision), identity=f"{name}/{kind}/{i}") for i, w in enumerate(data[kind])]
                elif any("censusBefore" in w for w in data["measurements"]):
                    raise RuntimeError("instrumentation leaked into clean arm")
                report["pilots" if pilot else "arms"][name] = summary
                save()
                print(name, json.dumps(summary), flush=True)
                return summary

            a = run_arm("PILOT-R7", "r7-clean", duration.PILOT_TOTAL, duration.PILOT_WARMUP, True)
            b = run_arm("PILOT-R8", "r8-clean", duration.PILOT_TOTAL, duration.PILOT_WARMUP, True)
            total, _, fastest = duration.choose_count([a, b])
            total = max(total, HISTORICAL_TOTAL[args.meter])
            warmup = max(duration.PILOT_WARMUP,
                         math.ceil(total / (8 * duration.ALIGNMENT)) * duration.ALIGNMENT)
            report["plan"] = {"rpcPerWindow": total, "warmupPerPass": warmup, "fastestPilotQps": fastest,
                              "historicalMinRpc": HISTORICAL_TOTAL[args.meter], "targetSeconds": 45,
                              "minimumSeconds": duration.MIN_SECONDS}
            save()
            print("fixed-plan", json.dumps(report["plan"]), flush=True)
            errors = {}
            for name in ORDER:
                try:
                    run_arm(name, name.rsplit("-", 1)[0], total, warmup)
                except Exception as error:
                    errors[name] = repr(error)
                    report["errors"] = errors
                    save()
                    print(name, errors[name], flush=True)
            if errors:
                report["status"] = "INCOMPLETE_ERROR"
                save()
                return 1
            report["analysis"] = {}
            for revision in ("r7", "r8"):
                clean = [report["arms"][f"{revision}-clean-{i}"] for i in (1, 2)]
                probes = [report["arms"][f"{revision}-probe-{i}"] for i in (1, 2)]
                rows = [w for p in probes for w in p["census"]["measurements"]]
                report["analysis"][revision] = {
                    "cleanAA": paired.aa(*clean), "cleanAATail": duration.tail_bounds(*clean),
                    "instrumented": describe(rows),
                    "cleanAllocationWindows": [p["allocationWindows"] for p in clean],
                    "instrumentedAllocationWindows": [p["allocationWindows"] for p in probes],
                    "allFormalDurationsValid": all(p["durationValid"] for p in clean + probes)}
            report["status"] = ("VALID_DIAGNOSTIC_REVIEW_REQUIRED" if
                all(v["allFormalDurationsValid"] for v in report["analysis"].values()) else "INCONCLUSIVE_DURATION")
            save()
            print("diagnosis", json.dumps(report["analysis"]), flush=True)
            return 0 if report["status"] == "VALID_DIAGNOSTIC_REVIEW_REQUIRED" else 1
        except Exception as error:
            report["status"], report["error"] = "FAILED_OR_INCOMPLETE", repr(error)
            save()
            raise
        finally:
            for work in roots.values():
                if work.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(work)], cwd=root, check=False)


if __name__ == "__main__":
    self_test()
    if sys.argv[1:] != ["--self-test"]:
        raise SystemExit(main())
