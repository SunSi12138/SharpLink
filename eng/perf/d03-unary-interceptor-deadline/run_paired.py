#!/usr/bin/env python3
"""D03 unary interceptor deadline wait qualification; independent long-window exact-dev experiment.

This is a directional same-host qualification, not a strict 0GC or release gate.
A/A failure prevents the corresponding A/B. Preserve every receipt, including failures.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

BASELINE = "bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077"
R6_BASELINE = "295fd4ee85b7c027a0b10f6e97366e3cd2cde0c5"
PRODUCT_FILES = sorted([
    "src/SharpLink.Abstractions/SharpLinkTimer.cs",
    "src/SharpLink.Abstractions/UnaryInterceptorDeadlineRace.cs",
    "src/SharpLink.Abstractions/UnaryInterceptorDeadlineScheduler.cs",
    "src/SharpLink.Client/SharpLinkClient.Interceptors.cs",
    "src/SharpLink.Client/SharpLinkClient.Interceptors.Unary.cs",
    "src/SharpLink.Client/SharpLinkClient.Invokers.cs",
    "src/SharpLink.Client/SharpLinkClient.Telemetry.cs",
])
# R8 adds only the bounded donor search to the R7 product; historical R7 receipts
# remain pinned to their original commit. R6-to-R8 retains the original gates.
R6_PRODUCT_FILES = sorted([
    "src/SharpLink.Abstractions/UnaryInterceptorDeadlineScheduler.cs",
    "src/SharpLink.Client/SharpLinkClient.Interceptors.Unary.cs",
])
MODE = "interceptor"
METER = "off"
PENDING_REPEATS = 2
SYNC_REPEATS = 2
PER_WORKER = 32768
RUNNER = Path("test/SharpLink.Benchmarks/RpcAllocationBaselineRunner.cs")
FIXTURE = Path("test/SharpLink.Benchmarks/RpcAllocationBaselineFixture.cs")
HARNESS_FILES = (RUNNER, FIXTURE)
OBSERVABLE_PROBE = Path("test/SharpLink.Benchmarks/ObservableMeterAllocationProbe.cs")
PROJECT = Path("test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj")
BIN = Path("test/SharpLink.Benchmarks/bin/Release/net10.0")
DLL = BIN / "SharpLink.Benchmarks.dll"
ALLOCATION_NOISE = 0.25
MINIMUM_SAVING = 0.25
SYNC_ALLOCATION_INCREASE = 0.05
TIMING_BAND = 0.03


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def run(cmd, cwd, log, env=None):
    with log.open("w") as stream:
        return subprocess.run(cmd, cwd=cwd, stdout=stream, stderr=subprocess.STDOUT,
                              env=env, check=True)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check_benchmark_inputs(root, baseline_sha, head):
    # The only permitted non-product change is the unrelated Observable Meter
    # qualification probe. The M01 driver never invokes that probe. Restore its
    # pinned baseline bytes in B before building either comparison binary.
    changed = set(git(root, "diff", "--name-only", baseline_sha, head, "--",
                      "test/SharpLink.Benchmarks", "global.json",
                      "Directory.Build.props", "Directory.Packages.props").splitlines())
    if changed - {str(OBSERVABLE_PROBE)}:
        raise RuntimeError("unexpected benchmark or SDK input change: " + repr(sorted(changed)))


def normalize_benchmark_inputs(baseline, candidate, out):
    a, b = baseline / OBSERVABLE_PROBE, candidate / OBSERVABLE_PROBE
    receipt = {"path": str(OBSERVABLE_PROBE), "baselineSha256": digest(a),
               "candidateOriginalSha256": digest(b), "restoredInCandidate": digest(a) != digest(b)}
    if receipt["restoredInCandidate"]:
        shutil.copyfile(a, b)
    if digest(a) != digest(b):
        raise RuntimeError("Observable probe normalization failed")
    receipt["measurementSha256"] = digest(b)
    (out / "benchmark-normalization.json").write_text(json.dumps(receipt, indent=2) + "\n")
    # Confirm the complete tracked benchmark and build inputs match, not just
    # the normalized file. This check precedes the common M01 overlays.
    files = git(baseline, "ls-files", "test/SharpLink.Benchmarks", "global.json",
                "Directory.Build.props", "Directory.Packages.props").splitlines()
    if files != git(candidate, "ls-files", "test/SharpLink.Benchmarks", "global.json",
                    "Directory.Build.props", "Directory.Packages.props").splitlines():
        raise RuntimeError("benchmark/build input census differs")
    if any(digest(baseline / f) != digest(candidate / f) for f in files):
        raise RuntimeError("benchmark/build input bytes differ after normalization")
    return receipt


def expected_overlay_paths(label, normalization):
    paths = {str(f) for f in HARNESS_FILES}
    if label == "B" and normalization["restoredInCandidate"]:
        paths.add(str(OBSERVABLE_PROBE))
    return paths


def collect(report, pending):
    if report["receipt"] != "PASS" or report["error"] is not None or report["meterMode"] != METER or report["interceptorExperimentMode"] != MODE:
        raise RuntimeError("M01 correctness/physical drain/positive-control receipt failed")
    samples = report["samples"]
    if not samples or not all(s["valid"] and s["meterValid"] for s in samples):
        raise RuntimeError("invalid or missing raw windows")
    for s in samples:
        expected_hits = s["requested"] if MODE != "plain" and s["kind"] == "rpc" else 0
        if s["interceptorCalls"] != expected_hits:
            raise RuntimeError("actual interceptor entry count mismatch")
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
        "qpsRatio": b["qps"] / a["qps"],
        "cpuRatio": b["cpuUsPerRpc"] / a["cpuUsPerRpc"],
    }


def aa_ok(r):
    return (r["allocationSpread"] <= ALLOCATION_NOISE and
            abs(r["qpsRatio"] - 1) <= TIMING_BAND and
            abs(r["cpuRatio"] - 1) <= TIMING_BAND)


def ab(a, b):
    return {
        "savedBytes": a["bytesPerRpc"] - b["bytesPerRpc"],
        "qpsRatio": b["qps"] / a["qps"],
        "cpuRatio": b["cpuUsPerRpc"] / a["cpuUsPerRpc"],
    }


def ab_ok(r, target):
    return ((r["savedBytes"] > MINIMUM_SAVING if target else r["savedBytes"] >= -SYNC_ALLOCATION_INCREASE)
            and r["qpsRatio"] >= 1 - TIMING_BAND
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
    # The direct passthrough interceptor is identical in both arms; count actual
    # entry per measured RPC and retain the original physical drain witness.
    c = edit_once(c, "    private readonly RpcAllocationBaselineService _service;", "    private readonly RpcAllocationBaselineService _service;\n    private readonly DeadlineProbeInterceptor? _interceptor;")
    c = edit_once(c, "        RpcAllocationBaselineService service)\n    {", "        RpcAllocationBaselineService service, DeadlineProbeInterceptor? interceptor)\n    {")
    c = edit_once(c, "        (_client, _server, Rpc, _service) = (client, server, rpc, service);", "        (_client, _server, Rpc, _service) = (client, server, rpc, service);\n        _interceptor = interceptor;")
    c = edit_once(c, "        if (timed)\n            clientBuilder.UseRequestTimeout();",
                  "        DeadlineProbeInterceptor? interceptor = " +
                  ("new DeadlineProbeInterceptor();\n" if MODE != "plain" else "null;\n") +
                  "        if (interceptor is not null)\n            clientBuilder.AddInterceptor(interceptor);\n" +
                  "        if (timed)\n            clientBuilder.UseRequestTimeout();")
    c = edit_once(c, "            return new(client, server, rpc, service);", "            return new(client, server, rpc, service, interceptor);")
    c = edit_once(c, "    internal HandlerCounts CaptureHandlerCounts() => _service.GetCounts();", "    internal HandlerCounts CaptureHandlerCounts() => _service.GetCounts();\n\n    internal int CaptureInterceptorCalls() => _interceptor?.Calls ?? 0;\n\n    private sealed class DeadlineProbeInterceptor : ISharpLinkClientInterceptor\n    {\n        private int _calls;\n        internal int Calls => Volatile.Read(ref _calls);\n\n        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(\n            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)\n        {\n            Interlocked.Increment(ref _calls);\n            return next(context);\n        }\n    }")
    if MODE == "source-interceptor":
        # The same real next(context) pipeline, wrapped in a private source-backed
        # ValueTask on suspension. Both worktrees receive the identical overlay.
        c = edit_once(c,
                      "            return next(context);\n        }\n    }",
                      "            return AwaitNextAsync(next(context));\n        }\n\n"
                      "        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]\n"
                      "        private static async ValueTask<SharpLinkClientInvocationResult> AwaitNextAsync(\n"
                      "            ValueTask<SharpLinkClientInvocationResult> invocation) => await invocation.ConfigureAwait(false);\n"
                      "    }")
    fixture.write_text(c)
    c = runner.read_text()
    c = edit_once(c, "        var counts = fixture.CaptureHandlerCounts();", "        var counts = fixture.CaptureHandlerCounts();\n        var interceptorBefore = fixture.CaptureInterceptorCalls();")
    c = edit_once(c, "        var expectedCalls = rpc ? requested : 0;", "        var expectedCalls = rpc ? requested : 0;\n        var interceptorCalls = fixture.CaptureInterceptorCalls() - interceptorBefore;")
    c = edit_once(c, "        return new(kind, requested, result.Completed, result.ClientPendingObserved, actual, before, tail,", "        return new(kind, requested, result.Completed, result.ClientPendingObserved, interceptorCalls, actual, before, tail,")
    c = edit_once(c, "            actual.Calls == expectedCalls && actual.Registered == expectedPending &&",
                  "            interceptorCalls == " + ("expectedCalls" if MODE != "plain" else "0") + " &&\n" +
                  "            actual.Calls == expectedCalls && actual.Registered == expectedPending &&")
    c = edit_once(c, "    private sealed record Sample(string Kind, int Requested, int Completed, int ClientPendingObserved,", "    private sealed record Sample(string Kind, int Requested, int Completed, int ClientPendingObserved, int InterceptorCalls,")
    c = edit_once(c, "        public string Features => \"static registration; no caller cancellation, retry policy, compression, \" +\n            \"custom admission, interceptors, Activity listeners, or exporters\";",
                  '        public string InterceptorExperimentMode => "' + MODE + '";\n'
                  '        public string Features => "prepared static generated Unary; ' +
                  ('one counted pooled source-backed client interceptor; ' if MODE == "source-interceptor" else
                   'one counted direct client interceptor; ' if MODE == "interceptor" else 'no interceptors; ') +
                  'no caller cancellation, retry, compression, custom admission, Activity listeners or exporters";')
    runner.write_text(c)


def main():
    global MODE, METER, ALLOCATION_NOISE, MINIMUM_SAVING, SYNC_ALLOCATION_INCREASE
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--concurrency", type=int, choices=(1, 8), default=8)
    parser.add_argument("--baseline", required=True, help="Explicit pinned comparison commit SHA")
    parser.add_argument("--review-host", choices=("hosted", "dedicated"),
                        help="New review protocol; hosted receipts are directional only")
    parser.add_argument("--mode", choices=("interceptor", "source-interceptor", "plain"), required=True)
    parser.add_argument("--meter", choices=("off", "on"), default="off")
    args = parser.parse_args()
    MODE, METER = args.mode, args.meter
    if MODE != "plain":
        ALLOCATION_NOISE, MINIMUM_SAVING, SYNC_ALLOCATION_INCREASE = 8.0, 24.0, 8.0
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    import re
    if not re.fullmatch(r"[0-9a-f]{40}", args.baseline):
        raise RuntimeError("baseline must be an explicit full SHA")
    baseline_sha = git(root, "rev-parse", args.baseline)
    if baseline_sha not in (BASELINE, R6_BASELINE):
        raise RuntimeError("D03 R8 requires exact merged #1073 dev or exact repaired R6")
    expected_product_files = PRODUCT_FILES if baseline_sha == BASELINE else R6_PRODUCT_FILES
    if not git(root, "merge-base", baseline_sha, "HEAD") == baseline_sha:
        raise RuntimeError("baseline must be an ancestor of the candidate")
    if git(root, "diff", "--name-only", baseline_sha, "HEAD", "--", "src").splitlines() != expected_product_files:
        raise RuntimeError("unexpected product change")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain"):
        raise RuntimeError("candidate checkout must be clean")
    check_benchmark_inputs(root, baseline_sha, head)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    report = {"baseline": baseline_sha, "candidate": head, "runnerSha256": digest(root / RUNNER), "fixtureSha256": digest(root / FIXTURE),
              "mode": MODE, "meter": METER, "concurrency": args.concurrency, "perWorker": PER_WORKER, "pendingRepeats": PENDING_REPEATS, "syncRepeats": SYNC_REPEATS,
              "thresholds": {"aaSpreadB": ALLOCATION_NOISE, "minSavingB": MINIMUM_SAVING,
                             "timingBand": TIMING_BAND, "syncAllocationIncreaseB": SYNC_ALLOCATION_INCREASE},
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
    with tempfile.TemporaryDirectory(prefix="sharplink-d03-") as temp:
        baseline = Path(temp) / "baseline"
        candidate = Path(temp) / "candidate"
        subprocess.run(["git", "worktree", "add", "--detach", str(baseline), baseline_sha], cwd=root, check=True)
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(candidate), head], cwd=root, check=True)
            normalization = normalize_benchmark_inputs(baseline, candidate, out)
            report["benchmarkNormalization"] = normalization
            if any(digest(baseline / f) != digest(candidate / f) for f in HARNESS_FILES):
                raise RuntimeError("benchmark inputs must be identical before overlay")
            roots = {"A": baseline, "B": candidate}
            for label, directory in roots.items():
                overlay(directory, review_warmup=bool(args.review_host))
                expected_paths = expected_overlay_paths(label, normalization)
                if set(git(directory, "diff", "--name-only").splitlines()) != expected_paths:
                    raise RuntimeError("unexpected harness overlay files")
                (out / f"harness-{label}.diff").write_text(git(directory, "diff", "--", *sorted(expected_paths)) + "\n")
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

            profiles = ("pending-timed", "sync-timed", "sync-untimed") if MODE != "plain" else ("pending-timed", "sync-timed")
            for profile in profiles:
                pending = profile == "pending-timed"
                target = MODE != "plain" and profile != "sync-untimed"
                repeats = PENDING_REPEATS if pending else SYNC_REPEATS
                record = {"profile": profile, "status": "INCOMPLETE", "windows": {}}
                report["profiles"].append(record)
                save()

                def window(name, arm):
                    raw = out / f"{profile}-{name}-{arm}.json"
                    run(["dotnet", str(DLL), "--rpc-allocation-baseline", "--profile", profile,
                         "--concurrency", str(args.concurrency), "--per-worker", str(PER_WORKER),
                         "--repeats", str(repeats), "--meter", METER, "--output", str(raw)],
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
                if not aa_ok(aa_result):
                    record["status"] = report["status"] = "INCONCLUSIVE_AA"
                    save()
                    return 2
                ab_result = ab(window("AB-A", "A"), window("AB-B", "B"))
                record["AB"] = ab_result
                if not ab_ok(ab_result, target):
                    record["status"] = report["status"] = "STOP_AB"
                    save()
                    return 3
                b, a = window("BA-B", "B"), window("BA-A", "A")
                record["BA"] = ab(a, b)
                if not ab_ok(record["BA"], target):
                    record["status"] = report["status"] = "STOP_BA"
                    save()
                    return 3
                record["status"] = "DIRECTIONAL_PASS"
                save()
            report["status"] = "DIRECTIONAL_PASS_NOT_MERGE_QUALIFICATION" if args.review_host != "dedicated" else "DEDICATED_PAIRED_PASS_REVIEW_REQUIRED"
            save()
            return 0
        finally:
            for directory in (candidate, baseline):
                subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
