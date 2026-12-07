#!/usr/bin/env python3
"""Pilot-calibrated fixed-count R8 duration protocol. Original evidence is immutable."""
import argparse
import array
import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "qualification"))
import run_matrix as matrix
import run_paired as paired

EVIDENCE = "e5d9e6f51ff19f3d617f86b6e353cc2f7f4bf7da"
PILOT_TOTAL = 1_048_576
PILOT_WARMUP = 262_144
TARGET_SECONDS = 45
MIN_SECONDS = 30
ALIGNMENT = 65_536
MAX_TOTAL = 67_108_864
BUCKET_COUNT = 56 * 256
QUANTILES = (("p50", 50, 100), ("p95", 95, 100), ("p99", 99, 100), ("p999", 999, 1000))
PROFILES = ("pending-timed", "sync-timed", "sync-untimed")
TAIL_BAND = 0.10


def overlay(root):
    here = Path(__file__).resolve().parent
    matrix.overlay(root, here.parent / "qualification")
    harness = root / matrix.HARNESS
    shutil.copyfile(here / "DurationProgram.cs", harness / "QualificationProgram.cs")
    shutil.copyfile(here / "LatencyHistogram.cs", harness / "LatencyHistogram.cs")
    worker = harness / matrix.INPUTS[1]
    code = worker.read_text()
    for old, new in (
        ("s_windowTimeout = TimeSpan.FromMinutes(2);", "s_windowTimeout = TimeSpan.FromMinutes(10);"),
        ("RpcAllocationBaselineWorkers(IRpcAllocationBaseline rpc, int concurrency, int latencyCapacity)",
         "RpcAllocationBaselineWorkers(IRpcAllocationBaseline rpc, int concurrency)"),
        ("new Worker(rpc, index, _parked, latencyCapacity)", "new Worker(rpc, index, _parked)"),
        ("Worker(IRpcAllocationBaseline rpc, int slot, CountdownEvent parked, int latencyCapacity)",
         "Worker(IRpcAllocationBaseline rpc, int slot, CountdownEvent parked)"),
        ("internal long[] LatencyTicks { get; }", "internal int[] LatencyCounts { get; }"),
        ("LatencyTicks = new long[latencyCapacity];", "LatencyCounts = new int[LatencyHistogram.BucketCount];"),
        ("            (_iterations, _invokeRpc, _recordLatency) = (iterations, invokeRpc, recordLatency);",
         "            if (recordLatency) Array.Clear(LatencyCounts);\n"
         "            (_iterations, _invokeRpc, _recordLatency) = (iterations, invokeRpc, recordLatency);"),
        ("if (_recordLatency) LatencyTicks[i] = Stopwatch.GetTimestamp() - start;",
         "if (_recordLatency) LatencyCounts[LatencyHistogram.Index(Stopwatch.GetTimestamp() - start)]++;"),
        ("""    internal long[] CopyLatencyTicks(int perWorker)
    {
        if (!_atBoundary) throw new InvalidOperationException("workers not parked");
        var samples = new long[checked(_workers.Length * perWorker)];
        for (var i = 0; i < _workers.Length; i++)
            Array.Copy(_workers[i].LatencyTicks, 0, samples, i * perWorker, perWorker);
        return samples;
    }""",
         """    internal int[] CopyLatencyHistogram()
    {
        if (!_atBoundary) throw new InvalidOperationException("workers not parked");
        var counts = new int[LatencyHistogram.BucketCount];
        foreach (var worker in _workers)
            for (var i = 0; i < counts.Length; i++)
                counts[i] = checked(counts[i] + worker.LatencyCounts[i]);
        return counts;
    }"""),
    ):
        code = paired.edit_once(code, old, new)
    worker.write_text(code)
    return {p.name: paired.digest(p) for p in sorted(harness.iterdir())}


def bucket(index):
    if not 0 < index < BUCKET_COUNT:
        raise ValueError("invalid histogram bucket")
    if index < 512:
        return index, index
    shift = index // 256 - 1
    low = (index - shift * 256) << shift
    return low, low + (1 << shift) - 1


def quantile(counts, total, numerator, denominator):
    rank = (total * numerator + denominator - 1) // denominator
    seen = 0
    for i, count in enumerate(counts):
        seen += count
        if seen >= rank:
            return bucket(i)
    raise RuntimeError("histogram quantile outside census")


def check_latency(path, raw, total):
    frequency = raw["stopwatchFrequency"]
    if (not isinstance(frequency, int) or frequency <= 0 or
            raw["histogramBucketCount"] != BUCKET_COUNT or len(raw["latency"]) != 2):
        raise RuntimeError("invalid histogram metadata")
    windows = []
    for i, expected in enumerate(raw["latency"]):
        source = Path(str(path) + f".histogram-{i}.bin")
        counts = array.array("i")
        if counts.itemsize != 4:
            raise RuntimeError("histogram requires 32-bit integers")
        with source.open("rb") as stream:
            counts.fromfile(stream, BUCKET_COUNT)
            if stream.read(1):
                raise RuntimeError("extra histogram bytes")
        if sys.byteorder != "little":
            counts.byteswap()
        if counts[0] or min(counts) < 0 or sum(counts) != total or expected["count"] != total:
            raise RuntimeError("incomplete histogram census")
        bounds = {}
        for name, numerator, denominator in QUANTILES:
            low, high = quantile(counts, total, numerator, denominator)
            if (low, high) != (expected[name + "LowTicks"], expected[name + "HighTicks"]):
                raise RuntimeError("independent histogram quantile mismatch")
            bounds[name] = {"lowerUs": low * (1_000_000.0 / frequency),
                            "upperUs": high * (1_000_000.0 / frequency)}
        windows.append(bounds)
    return windows


def collect(raw, args, revision, profile, total, warmup, path):
    if (raw["status"] != "VALID" or raw["revision"] != revision or
            raw["profile"] != profile or raw["transport"] != args.transport or
            raw["concurrency"] != args.concurrency or raw["meter"] != args.meter or
            raw["jit"] != (args.runtime == "jit") or
            not raw["runtimePatch"].startswith("10.") or raw["warmupTotal"] != warmup or
            raw["measuredTotal"] != total):
        raise RuntimeError("duration cell identity or fixed-count mismatch")
    windows, latency = raw["measurements"], raw["latencyMeasurements"]
    if len(windows) != 2 or len(latency) != 2 or any(
            w["completed"] != total or w["handlerCalls"] != total or
            w["interceptorCalls"] != total or not math.isfinite(w["seconds"]) or
            w["seconds"] <= 0 or w["cpuTicks"] <= 0 or
            w["bytes"] < 0 or w["logicalBytes"] < 0 or
            w["tailBytes"] < 0 or w["logicalBytes"] + w["tailBytes"] != w["bytes"]
            for w in windows + latency):
        raise RuntimeError("incomplete raw or latency measurement")
    expected = total if profile == "pending-timed" else 0
    if any(w[k] != expected for w in windows + latency for k in ("registered", "published", "consumed")):
        raise RuntimeError("handler suspension proof missing")
    if len(raw["controls"]) != 2 or len(raw["injections"]) != 2:
        raise RuntimeError("control census mismatch")
    for kind, count in (("controls", total), ("injections", 128 * args.concurrency)):
        for w in raw[kind]:
            if w["completed"] != count or any(w[k] != 0 for k in
                    ("handlerCalls", "interceptorCalls", "registered", "published", "consumed")):
                raise RuntimeError("no-RPC control census mismatch")
    if any(w["tailBytes"] < w["completed"] * 512 for w in raw["injections"]):
        raise RuntimeError("positive allocation injection invisible")
    if len(raw["heap"]) != 4:
        raise RuntimeError("retained heap census mismatch")
    bounds = check_latency(path, raw, total)
    count = 2 * total
    return {
        "bytesPerRpc": sum(w["bytes"] for w in windows) / count,
        "allocationWindows": [w["bytes"] / total for w in windows],
        "qps": count / sum(w["seconds"] for w in windows),
        "cpuUsPerRpc": sum(w["cpuTicks"] for w in windows) / (10 * count),
        "qpsWindows": [total / w["seconds"] for w in windows],
        "cpuUsWindows": [w["cpuTicks"] / (10 * total) for w in windows],
        "windowSeconds": [w["seconds"] for w in windows],
        "latencyWindowSeconds": [w["seconds"] for w in latency],
        "latencyQpsWindows": [total / w["seconds"] for w in latency],
        "tailBoundsUs": {name: {"lowerUs": max(w[name]["lowerUs"] for w in bounds),
                               "upperUs": max(w[name]["upperUs"] for w in bounds)}
                         for name in ("p99", "p999")},
        "latencyWindows": bounds,
        "heap": raw["heap"],
        "strictZero": ("INCONCLUSIVE" if any(w["bytes"] != 0 for w in raw["controls"])
                       else "PASS" if all(w["bytes"] == 0 for w in windows) else "FAIL"),
    }


class DurationInsufficient(RuntimeError):
    pass


def choose_count(pilots):
    fastest = max(qps for data in pilots for field in ("qpsWindows", "latencyQpsWindows")
                  for qps in data[field])
    if not math.isfinite(fastest) or fastest <= 0:
        raise RuntimeError("invalid pilot throughput")
    total = max(PILOT_TOTAL, math.ceil(TARGET_SECONDS * fastest / ALIGNMENT) * ALIGNMENT)
    if total > MAX_TOTAL:
        raise DurationInsufficient(f"pilot requires {total} RPCs, above predeclared cap {MAX_TOTAL}")
    warmup = max(PILOT_WARMUP, math.ceil(total / (8 * ALIGNMENT)) * ALIGNMENT)
    return total, warmup, fastest


def tail_bounds(a, b):
    return {name: {"lower": b["tailBoundsUs"][name]["lowerUs"] / a["tailBoundsUs"][name]["upperUs"],
                   "upper": b["tailBoundsUs"][name]["upperUs"] / a["tailBoundsUs"][name]["lowerUs"]}
            for name in ("p99", "p999")}


def tail_ok(bounds, symmetric):
    # Conservative intervals: possible histogram rounding cannot turn a failed
    # exact 10% gate into a pass. In AA both directions must be within the band.
    return all(v["upper"] <= 1 + TAIL_BAND and
               (not symmetric or v["lower"] >= 1 - TAIL_BAND) for v in bounds.values())


def self_test():
    previous = 0
    for i in range(1, BUCKET_COUNT):
        low, high = bucket(i)
        if low != previous + 1 or 256 * (high - low) >= low:
            raise RuntimeError("histogram coverage or precision self-test failed")
        previous = high
    if previous != 2**63 - 1:
        raise RuntimeError("histogram domain self-test failed")
    example = [0] * BUCKET_COUNT
    example[1], example[512], example[-1] = 50, 49, 1
    if [quantile(example, 100, n, d) for _, n, d in QUANTILES] != [
            (1, 1), (512, 513), (512, 513), bucket(BUCKET_COUNT - 1)]:
        raise RuntimeError("quantile self-test failed")
    pilot = {"qpsWindows": [100_000, 200_000], "latencyQpsWindows": [150_000, 180_000]}
    total, warmup, fastest = choose_count([pilot, pilot])
    if not (9_000_000 <= total < 9_000_000 + ALIGNMENT and total % ALIGNMENT == 0 and
            warmup >= total / 8 and fastest == 200_000):
        raise RuntimeError("calibration self-test failed")
    a = {"tailBoundsUs": {k: {"lowerUs": 100, "upperUs": 100.3} for k in ("p99", "p999")}}
    b = {"tailBoundsUs": {k: {"lowerUs": 109.9, "upperUs": 110.2} for k in ("p99", "p999")}}
    if tail_ok(tail_bounds(a, b), False):
        raise RuntimeError("conservative gate self-test failed")
    print("duration protocol self-tests passed", flush=True)


def host_snapshot(out, name):
    # Outside measured RPC windows. Do not discard arms based on these data.
    for label, path in (
        ("proc-stat", "/proc/stat"), ("load", "/proc/loadavg"),
        ("cpu-stat", "/sys/fs/cgroup/cpu.stat"), ("cpu-max", "/sys/fs/cgroup/cpu.max"),
        ("cpu-pressure", "/proc/pressure/cpu"), ("memory-pressure", "/proc/pressure/memory"),
        ("memory-events", "/sys/fs/cgroup/memory.events"),
    ):
        file = Path(path)
        if file.is_file():
            (out / f"{name}.{label}.txt").write_text(file.read_text())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--transport", choices=("tcp", "sharedmemory"), required=True)
    parser.add_argument("--comparison", choices=("dev", "r7"), required=True)
    parser.add_argument("--concurrency", type=int, choices=(8, 128), required=True)
    parser.add_argument("--runtime", choices=("jit", "aot"), required=True)
    parser.add_argument("--meter", choices=("off", "on"), required=True)
    parser.add_argument("--host", choices=("hosted", "dedicated"), required=True)
    args = parser.parse_args()
    if (args.comparison == "r7" and (args.concurrency != 128 or args.runtime != "jit")) or (
            args.comparison == "dev" and args.concurrency != 8):
        parser.error("fixed duration protocol: R7 c128 JIT or dev c8 JIT/AOT")
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    baseline = paired.BASELINE if args.comparison == "dev" else matrix.R7_PIN
    if (paired.git(root, "status", "--porcelain") or
            paired.git(root, "merge-base", EVIDENCE, head) != EVIDENCE or
            paired.git(root, "diff", "--name-only", EVIDENCE, head, "--", "src", "test",
                       "global.json", "Directory.Build.props", "Directory.Packages.props",
                       "eng/perf/d03-unary-interceptor-deadline/qualification",
                       "eng/perf/d03-unary-interceptor-deadline/run_paired.py",
                       "eng/perf/d03-unary-interceptor-deadline/long-window")):
        raise RuntimeError("duration protocol requires clean frozen R8 product and prior harnesses")
    if paired.git(root, "merge-base", baseline, head) != baseline:
        raise RuntimeError("exact baseline is not an ancestor")
    paired.check_benchmark_inputs(root, baseline, head)
    paired.ALLOCATION_NOISE, paired.MINIMUM_SAVING, paired.SYNC_ALLOCATION_INCREASE = 8.0, 24.0, 8.0
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    env.pop("SHARPLINK_R7_HEAP_CENSUS", None)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {
        "protocol": "r8-independent-duration-v1", "candidate": head, "product": matrix.PIN,
        "baseline": baseline, "comparison": args.comparison, "host": args.host,
        "runtime": args.runtime, "framework": "net10.0", "transport": args.transport,
        "concurrency": args.concurrency, "meter": args.meter,
        "pilotPerWindow": PILOT_TOTAL, "pilotWarmup": PILOT_WARMUP,
        "targetSeconds": TARGET_SECONDS, "minimumSeconds": MIN_SECONDS, "maxTotal": MAX_TOTAL,
        "alignment": ALIGNMENT, "histogramBuckets": BUCKET_COUNT,
        "rawWindows": 2, "latencyWindows": 2,
        "order": ["PILOT-A", "PILOT-B", "AA1", "AA2", "AB-A", "AB-B", "BA-B", "BA-A"],
        "thresholds": {"aaAllocationSpreadB": 8, "minSavingB": 24, "nonRegressionB": 8,
                       "timingBand": 0.03, "tailBand": TAIL_BAND},
        "status": "INCOMPLETE", "cells": [],
        "note": "Pilot selects fixed count, never a gate arm. No resampling or duration extension after qualification starts. Hosted directional only.",
    }

    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")

    save()
    if args.host == "dedicated" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted":
        raise RuntimeError("hosted runner cannot be labeled dedicated")
    if hasattr(os, "sched_getaffinity"):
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
        save()
    paired.run(["dotnet", "--info"], root, out / "runtime.txt", env)
    if shutil.which("lscpu"):
        paired.run(["lscpu"], root, out / "cpu.txt", env)

    failed = False
    with tempfile.TemporaryDirectory(prefix="r8-duration-") as temp:
        roots = {label: Path(temp) / label for label in ("A", "B")}
        revisions = {"A": baseline, "B": head}
        try:
            for label, directory in roots.items():
                subprocess.run(["git", "worktree", "add", "--detach", str(directory), revisions[label]],
                               cwd=root, check=True)
            report["normalization"] = paired.normalize_benchmark_inputs(roots["A"], roots["B"], out)
            hashes = {label: overlay(directory) for label, directory in roots.items()}
            if hashes["A"] != hashes["B"]:
                raise RuntimeError("duration qualification harness differs")
            report["harnessSha256"] = hashes["A"]
            report["binarySha256"] = {}
            commands = {}
            for label, directory in roots.items():
                project = directory / matrix.HARNESS / "Qualification.csproj"
                publish = directory / "qualification-published"
                if args.runtime == "aot":
                    command = ["dotnet", "publish", project, "-c", "Release",
                               "-p:QualificationFramework=net10.0", "-r", "linux-x64",
                               "-p:PublishAot=true", "-o", publish, "-m:1", "/nodeReuse:false"]
                    executable = publish / "SharpLink.Benchmarks"
                    commands[label] = [str(executable)]
                else:
                    command = ["dotnet", "build", project, "-c", "Release",
                               "-p:QualificationFramework=net10.0", "-o", publish, "-m:1", "/nodeReuse:false"]
                    executable = publish / "SharpLink.Benchmarks.dll"
                    commands[label] = ["dotnet", str(executable)]
                try:
                    paired.run(command, directory, out / f"build-{label}.log", env)
                except subprocess.CalledProcessError:
                    report["status"] = "INCOMPLETE_BUILD"
                    report["failedBuildArm"] = label
                    save()
                    print((out / f"build-{label}.log").read_text(errors="replace")[-16000:], flush=True)
                    raise
                if not executable.is_file():
                    raise RuntimeError("expected executable missing")
                report["binarySha256"][label] = {
                    p.name: paired.digest(p) for p in sorted(publish.iterdir()) if p.is_file()}
                save()

            for profile in PROFILES:
                cell = {"profile": profile, "status": "INCOMPLETE", "pilots": {}, "arms": {}}
                report["cells"].append(cell)
                save()

                def arm(name, label, total, warmup, pilot=False):
                    stem = f"{args.meter}-{profile}-{name}"
                    raw = out / (stem + ".json")
                    host_snapshot(out, stem + ".before")
                    try:
                        paired.run(commands[label] + [args.transport, str(args.concurrency), args.meter,
                                   profile, revisions[label], str(raw), str(total), str(warmup)],
                                   roots[label], raw.with_suffix(".log"), env)
                    except subprocess.CalledProcessError:
                        print(raw.with_suffix(".log").read_text(errors="replace")[-8000:], flush=True)
                        raise
                    finally:
                        host_snapshot(out, stem + ".after")
                    raw_data = json.loads(raw.read_text())
                    data = collect(raw_data, args, revisions[label], profile, total, warmup, raw)
                    cell["pilots" if pilot else "arms"][name] = data
                    save()
                    print(profile, name, json.dumps(data), flush=True)
                    if not pilot and min(data["windowSeconds"] + data["latencyWindowSeconds"]) < MIN_SECONDS:
                        raise DurationInsufficient(f"{name}: formal raw/latency window below {MIN_SECONDS}s")
                    return data

                try:
                    pilot_a = arm("PILOT-A", "A", PILOT_TOTAL, PILOT_WARMUP, pilot=True)
                    pilot_b = arm("PILOT-B", "B", PILOT_TOTAL, PILOT_WARMUP, pilot=True)
                    total, warmup, fastest = choose_count([pilot_a, pilot_b])
                    cell["plan"] = {"rpcPerWindow": total, "warmupPerPass": warmup, "fastestPilotQps": fastest,
                                    "targetSeconds": TARGET_SECONDS, "minimumSeconds": MIN_SECONDS}
                    save()
                    print(profile, "frozen-plan", json.dumps(cell["plan"]), flush=True)
                    a1, a2 = arm("AA1", "A", total, warmup), arm("AA2", "A", total, warmup)
                    cell["aa"] = paired.aa(a1, a2)
                    cell["aaTail"] = tail_bounds(a1, a2)
                    if not paired.aa_ok(cell["aa"]) or not tail_ok(cell["aaTail"], symmetric=True):
                        cell["status"] = "INCONCLUSIVE_AA"
                        failed = True
                        continue
                    target = args.comparison == "dev" and profile != "sync-untimed"
                    a, b = arm("AB-A", "A", total, warmup), arm("AB-B", "B", total, warmup)
                    cell["ab"] = paired.ab(a, b)
                    cell["abTail"] = tail_bounds(a, b)
                    if not paired.ab_ok(cell["ab"], target) or not tail_ok(cell["abTail"], symmetric=False):
                        cell["status"] = "STOP_AB"
                        failed = True
                        continue
                    b, a = arm("BA-B", "B", total, warmup), arm("BA-A", "A", total, warmup)
                    cell["ba"] = paired.ab(a, b)
                    cell["baTail"] = tail_bounds(a, b)
                    if not paired.ab_ok(cell["ba"], target) or not tail_ok(cell["baTail"], symmetric=False):
                        cell["status"] = "STOP_BA"
                        failed = True
                        continue
                    cell["status"] = "PAIRED_PASS_RETAINED_REVIEW_REQUIRED"
                except DurationInsufficient as error:
                    cell["status"] = "INCONCLUSIVE_DURATION"
                    cell["error"] = str(error)
                    failed = True
                except Exception as error:
                    cell["status"] = "INCOMPLETE_ERROR"
                    cell["error"] = repr(error)
                    failed = True
                finally:
                    save()
                    print(profile, "decision", json.dumps({k: v for k, v in cell.items() if k != "arms"}), flush=True)
            report["status"] = "FAILED_OR_INCONCLUSIVE" if failed else "PAIRED_PASS_REVIEW_REQUIRED"
            save()
            return 1 if failed else 0
        finally:
            for directory in roots.values():
                if directory.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)


if __name__ == "__main__":
    self_test()
    if sys.argv[1:] != ["--self-test"]:
        raise SystemExit(main())
