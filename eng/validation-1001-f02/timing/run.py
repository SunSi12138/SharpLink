#!/usr/bin/env python3
"""Paired elapsed and local-thread CPU checks of actual metrics publication only."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import random
import statistics
import subprocess

HERE = Path(__file__).resolve().parent
PLAN = json.loads((HERE / "plan.json").read_text())


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write(path, value):
    with path.open("x") as output:
        json.dump(value, output, indent=2)
        output.write("\n")


def bootstrap(log_ratios):
    rng = random.Random(PLAN["bootstrapSeed"])
    bootstrap = sorted(statistics.median(rng.choices(log_ratios, k=len(log_ratios)))
                       for _ in range(PLAN["bootstrapResamples"]))
    return {
        "medianPercent": math.expm1(statistics.median(log_ratios)) * 100,
        "lowerOneSided95Percent": math.expm1(bootstrap[int(len(bootstrap) * 0.05)]) * 100,
        "upperOneSided95Percent": math.expm1(bootstrap[int(len(bootstrap) * 0.95)]) * 100,
    }


def measure(args, phase, manifest):
    modes = PLAN["iterations"]
    paths = {arm: args.work / arm / "bin" / "SharpLink.Benchmarks.dll" for arm in ("base", "candidate")}
    if phase == "ab":
        previous = json.loads((args.work / "aa-summary.json").read_text())
        if not previous["pass"] or previous["manifestSha256"] != sha(manifest) or (
            previous["rawSha256"] != sha(args.work / "aa-raw.jsonl")
        ):
            raise RuntimeError("Candidate timing requires qualified and unchanged A/A.")
    env = {k: v for k, v in os.environ.items()
           if not k.lower().startswith(("dotnet_", "coreclr_", "complus_"))}
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    records = {mode: [] for mode in modes}
    raw = args.work / f"{phase}-raw.jsonl"
    with raw.open("x") as log:
        for pair in range(PLAN["pairs"]):
            for mode in modes if pair % 2 == 0 else list(reversed(modes)):
                iteration_count = modes[mode]
                order = ("reference", "comparison") if pair % 2 == 0 else ("comparison", "reference")
                block = {}
                for index, slot in enumerate(order):
                    arm = "base" if phase == "aa" or slot == "reference" else "candidate"
                    row = json.loads(subprocess.check_output([
                        "taskset", "-c", str(args.cpu), args.dotnet, paths[arm], mode, str(iteration_count)
                    ], text=True, env=env))
                    record = dict(row, phase=phase, pair=pair, position=index, slot=slot, arm=arm)
                    log.write(json.dumps(record, sort_keys=True) + "\n")
                    log.flush()
                    if (row["mode"], row["iterations"], row["runtime"], row["arch"], row["gcServer"]) != (
                        mode, iteration_count, PLAN["runtime"], "X64", False
                    ) or row["threadCpuNs"] <= 0 or row["wallTicks"] <= 0 or row["frequency"] <= 0:
                        raise RuntimeError("Wrong measurement identity or clock.")
                    block[slot] = {
                        "elapsed": row["wallTicks"] * 1e9 / row["frequency"],
                        "threadCpu": row["threadCpuNs"],
                    }
                records[mode].append(block)
    report = {}
    for mode, blocks in records.items():
        report[mode] = {}
        for clock in ("elapsed", "threadCpu"):
            ratios = [math.log(p["comparison"][clock] / p["reference"][clock]) for p in blocks]
            result = bootstrap(ratios)
            result["allDurationEnough"] = all(
                min(p["reference"][clock], p["comparison"][clock]) >=
                PLAN["minMillisecondsPerClockAndSample"] * 1e6 for p in blocks
            )
            result["pass"] = result["upperOneSided95Percent"] <= PLAN["limitPercent"] and result["allDurationEnough"]
            if phase == "aa":
                result["pass"] = result["pass"] and result["lowerOneSided95Percent"] >= -PLAN["limitPercent"]
            report[mode][clock] = result
    summary = {
        "phase": phase, "pass": all(r["pass"] for clocks in report.values() for r in clocks.values()),
        "manifestSha256": sha(manifest), "rawSha256": sha(raw), "cells": report,
    }
    write(args.work / f"{phase}-summary.json", summary)
    print(json.dumps(summary, indent=2), flush=True)
    return summary["pass"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("dotnet", "work", "base", "candidate"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    parser.add_argument("--cpu", type=int, required=True)
    args = parser.parse_args()
    if os.getenv("F02_QUIET_WINDOW_CONFIRMED") != "1" or args.cpu not in os.sched_getaffinity(0):
        raise RuntimeError("Require confirmed quiet window and permitted pin CPU.")
    manifest = {"kernel": tuple(os.uname()), "plan": PLAN, "planSha256": sha(HERE / "plan.json"),
                "sources": {name: sha(HERE / name) for name in ("Program.cs", "MetricStatus.csproj", "run.py")},
                "dotnetSha256": sha(args.dotnet), "binaries": {}, "cpu": args.cpu, "jitOverrides": []}
    mask = Path("/proc/cpuinfo").read_text()
    manifest["cpuModel"] = next((line for line in mask.splitlines() if line.startswith("model name")), None)
    for arm in ("base", "candidate"):
        tree = getattr(args, arm)
        rev = subprocess.check_output(["git", "-C", tree, "rev-parse", "HEAD"], text=True).strip()
        clean = not subprocess.check_output(["git", "-C", tree, "status", "--porcelain"], text=True).strip()
        sdk = subprocess.check_output([args.dotnet, "--version"], cwd=tree, text=True).strip()
        if not clean or rev != PLAN[arm] or sdk != PLAN["sdk"]:
            raise RuntimeError("Wrong SDK, exact source revision or worktree cleanliness.")
        for name in ("Program.cs", "MetricStatus.csproj"):
            if sha(args.work / arm / name) != manifest["sources"][name]:
                raise RuntimeError(f"Fixture source mismatch: {name}")
        manifest["binaries"][arm] = {name: sha(args.work / arm / "bin" / name) for name in (
            "SharpLink.Benchmarks.dll", "SharpLink.Abstractions.dll", "SharpLink.Benchmarks.runtimeconfig.json"
        )}
    path = args.work / "manifest.json"
    write(path, manifest)
    if not measure(args, "aa", path):
        raise SystemExit("Same-binary timing A/A unqualified. No candidate timing collected.")
    if not measure(args, "ab", path):
        raise SystemExit("The A/B profile did not qualify.")


if __name__ == "__main__":
    main()
