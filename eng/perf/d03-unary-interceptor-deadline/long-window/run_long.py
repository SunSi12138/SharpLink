#!/usr/bin/env python3
"""Fixed, independent long-window R8 protocol. Original short-matrix evidence is immutable."""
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

EVIDENCE = "b72b1003051623d99d8a743aa2d3aab2838acb3c"
TOTAL = 1_048_576
WARMUP = 262_144
PROFILES = ("pending-timed", "sync-timed", "sync-untimed")
TAIL_BAND = 0.10


def overlay(root):
    qualification = Path(__file__).resolve().parent.parent / "qualification"
    matrix.overlay(root, qualification)
    harness = root / matrix.HARNESS
    program = harness / "QualificationProgram.cs"
    text = paired.edit_once(program.read_text(),
                            "private const int TotalMeasured = 65_536;",
                            "private const int TotalMeasured = 1_048_576;")
    text = paired.edit_once(text, "private const int TotalWarmup = 32_768;",
                            "private const int TotalWarmup = 262_144;")
    program.write_text(text)
    worker = harness / matrix.INPUTS[1]
    # Preserve the original short protocol's timeout. Only the fixed long
    # overlay gets a larger bound, without retrying or dropping slow samples.
    worker.write_text(paired.edit_once(worker.read_text(),
                                      "s_windowTimeout = TimeSpan.FromMinutes(2);",
                                      "s_windowTimeout = TimeSpan.FromMinutes(10);"))
    return {p.name: paired.digest(p) for p in sorted(harness.iterdir())}


def collect(raw, args, revision, profile):
    if (raw["status"] != "VALID" or raw["revision"] != revision or
            raw["profile"] != profile or raw["transport"] != args.transport or
            raw["concurrency"] != args.concurrency or raw["meter"] != args.meter or
            raw["jit"] != (args.runtime == "jit") or
            not raw["runtimePatch"].startswith("10.") or raw["warmupTotal"] != WARMUP):
        raise RuntimeError("long-window cell identity or warmup mismatch")
    windows = raw["measurements"]
    if len(windows) != 2 or any(
            w["completed"] != TOTAL or w["handlerCalls"] != TOTAL or
            w["interceptorCalls"] != TOTAL or not math.isfinite(w["seconds"]) or
            w["seconds"] <= 0 or w["cpuTicks"] <= 0 or
            w["bytes"] < 0 or w["logicalBytes"] < 0 or
            w["tailBytes"] < 0 or w["logicalBytes"] + w["tailBytes"] != w["bytes"]
            for w in windows):
        raise RuntimeError("incomplete raw measurement")
    expected = TOTAL if profile == "pending-timed" else 0
    if any(w[k] != expected for w in windows for k in ("registered", "published", "consumed")):
        raise RuntimeError("handler suspension proof missing")
    if len(raw["controls"]) != 2 or len(raw["injections"]) != 2:
        raise RuntimeError("control census mismatch")
    for kind, count in (("controls", TOTAL), ("injections", 128 * args.concurrency)):
        for w in raw[kind]:
            if w["completed"] != count or any(w[k] != 0 for k in
                    ("handlerCalls", "interceptorCalls", "registered", "published", "consumed")):
                raise RuntimeError("no-RPC control census mismatch")
    if any(w["tailBytes"] < w["completed"] * 512 for w in raw["injections"]):
        raise RuntimeError("positive allocation injection invisible")
    if len(raw["latency"]) != 2 or any(w["count"] != TOTAL or not all(
            math.isfinite(w[k]) and w[k] > 0 for k in ("p50Us", "p95Us", "p99Us", "p999Us"))
            for w in raw["latency"]):
        raise RuntimeError("latency sample census mismatch")
    if len(raw["heap"]) != 4:
        raise RuntimeError("retained heap census mismatch")
    count = 2 * TOTAL
    return {
        "bytesPerRpc": sum(w["bytes"] for w in windows) / count,
        "allocationWindows": [w["bytes"] / TOTAL for w in windows],
        "qps": count / sum(w["seconds"] for w in windows),
        "cpuUsPerRpc": sum(w["cpuTicks"] for w in windows) / (10 * count),
        "qpsWindows": [TOTAL / w["seconds"] for w in windows],
        "cpuUsWindows": [w["cpuTicks"] / (10 * TOTAL) for w in windows],
        "windowSeconds": [w["seconds"] for w in windows],
        # Same conservative worst-window gate as the original short matrix.
        "p99Us": max(w["p99Us"] for w in raw["latency"]),
        "p999Us": max(w["p999Us"] for w in raw["latency"]),
        "latencyWindows": raw["latency"],
        "heap": raw["heap"],
        "strictZero": ("INCONCLUSIVE" if any(w["bytes"] != 0 for w in raw["controls"])
                       else "PASS" if all(w["bytes"] == 0 for w in windows) else "FAIL"),
    }


def check_latency(path, raw):
    frequency = raw["stopwatchFrequency"]
    if frequency <= 0:
        raise RuntimeError("invalid stopwatch frequency")
    for i, expected in enumerate(raw["latency"]):
        source = Path(str(path) + f".latency-{i}.bin")
        ticks = array.array("q")
        with source.open("rb") as stream:
            ticks.fromfile(stream, TOTAL)
            if stream.read(1):
                raise RuntimeError("extra latency samples")
        if sys.byteorder != "little":
            ticks.byteswap()
        if len(ticks) != TOTAL or min(ticks) <= 0:
            raise RuntimeError("invalid raw latency samples")
        ordered = sorted(ticks)
        for field, q in (("p50Us", .5), ("p95Us", .95), ("p99Us", .99), ("p999Us", .999)):
            actual = ordered[math.ceil(q * TOTAL) - 1] * (1_000_000.0 / frequency)
            if not math.isclose(actual, expected[field], rel_tol=1e-12):
                raise RuntimeError("latency quantile recomputation mismatch")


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
        parser.error("fixed long protocol: R7 c128 JIT or dev c8 JIT/AOT")
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    baseline = paired.BASELINE if args.comparison == "dev" else matrix.R7_PIN
    if (paired.git(root, "status", "--porcelain") or
            paired.git(root, "merge-base", EVIDENCE, head) != EVIDENCE or
            paired.git(root, "diff", "--name-only", EVIDENCE, head, "--", "src", "test",
                       "global.json", "Directory.Build.props", "Directory.Packages.props",
                       "eng/perf/d03-unary-interceptor-deadline/qualification",
                       "eng/perf/d03-unary-interceptor-deadline/run_paired.py")):
        raise RuntimeError("long protocol requires clean frozen R8 product and common harness")
    if paired.git(root, "merge-base", baseline, head) != baseline:
        raise RuntimeError("exact baseline is not an ancestor")
    paired.check_benchmark_inputs(root, baseline, head)
    paired.ALLOCATION_NOISE, paired.MINIMUM_SAVING, paired.SYNC_ALLOCATION_INCREASE = 8.0, 24.0, 8.0
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    env.pop("SHARPLINK_R7_HEAP_CENSUS", None)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {
        "protocol": "r8-independent-long-v1", "candidate": head, "product": matrix.PIN,
        "baseline": baseline, "comparison": args.comparison, "host": args.host,
        "runtime": args.runtime, "framework": "net10.0", "transport": args.transport,
        "concurrency": args.concurrency, "meter": args.meter,
        "rawPerWindow": TOTAL, "latencyPerWindow": TOTAL, "warmupPerPass": WARMUP,
        "rawWindows": 2, "latencyWindows": 2, "order": ["AA1", "AA2", "AB-A", "AB-B", "BA-B", "BA-A"],
        "thresholds": {"aaAllocationSpreadB": 8, "minSavingB": 24, "nonRegressionB": 8,
                       "timingBand": 0.03, "tailBand": TAIL_BAND},
        "status": "INCOMPLETE", "cells": [],
        "note": "New fixed protocol, not a rerun-to-select or waiver of earlier failures. Hosted directional only.",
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
    with tempfile.TemporaryDirectory(prefix="r8-long-") as temp:
        roots = {label: Path(temp) / label for label in ("A", "B")}
        revisions = {"A": baseline, "B": head}
        try:
            for label, directory in roots.items():
                subprocess.run(["git", "worktree", "add", "--detach", str(directory), revisions[label]],
                               cwd=root, check=True)
            report["normalization"] = paired.normalize_benchmark_inputs(roots["A"], roots["B"], out)
            hashes = {label: overlay(directory) for label, directory in roots.items()}
            if hashes["A"] != hashes["B"]:
                raise RuntimeError("long qualification harness differs")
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
                cell = {"profile": profile, "status": "INCOMPLETE", "arms": {}}
                report["cells"].append(cell)
                save()

                def arm(name, label):
                    stem = f"{args.meter}-{profile}-{name}"
                    raw = out / (stem + ".json")
                    host_snapshot(out, stem + ".before")
                    try:
                        paired.run(commands[label] + [args.transport, str(args.concurrency), args.meter,
                                   profile, revisions[label], str(raw)], roots[label], raw.with_suffix(".log"), env)
                    except subprocess.CalledProcessError:
                        print(raw.with_suffix(".log").read_text(errors="replace")[-8000:], flush=True)
                        raise
                    finally:
                        host_snapshot(out, stem + ".after")
                    raw_data = json.loads(raw.read_text())
                    data = collect(raw_data, args, revisions[label], profile)
                    check_latency(raw, raw_data)
                    cell["arms"][name] = data
                    save()
                    print(profile, name, json.dumps(data), flush=True)
                    return data

                try:
                    a1, a2 = arm("AA1", "A"), arm("AA2", "A")
                    cell["aa"] = paired.aa(a1, a2)
                    cell["aaTail"] = matrix.tail(a1, a2)
                    if not paired.aa_ok(cell["aa"]) or any(abs(v - 1) > TAIL_BAND for v in cell["aaTail"].values()):
                        cell["status"] = "INCONCLUSIVE_AA"
                        failed = True
                        continue
                    target = args.comparison == "dev" and profile != "sync-untimed"
                    a, b = arm("AB-A", "A"), arm("AB-B", "B")
                    cell["ab"] = paired.ab(a, b)
                    cell["abTail"] = matrix.tail(a, b)
                    if not paired.ab_ok(cell["ab"], target) or any(v > 1 + TAIL_BAND for v in cell["abTail"].values()):
                        cell["status"] = "STOP_AB"
                        failed = True
                        continue
                    b, a = arm("BA-B", "B"), arm("BA-A", "A")
                    cell["ba"] = paired.ab(a, b)
                    cell["baTail"] = matrix.tail(a, b)
                    if not paired.ab_ok(cell["ba"], target) or any(v > 1 + TAIL_BAND for v in cell["baTail"].values()):
                        cell["status"] = "STOP_BA"
                        failed = True
                        continue
                    cell["status"] = "PAIRED_PASS_RETAINED_REVIEW_REQUIRED"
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
    raise SystemExit(main())
