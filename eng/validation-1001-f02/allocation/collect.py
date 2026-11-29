#!/usr/bin/env python3
"""Allocation-only F02 attribution, not a timing or full RPC qualification."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parent
PLAN = json.loads((ROOT / "plan.json").read_text())


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", type=Path, required=True)
    parser.add_argument("--work", type=Path, required=True)
    parser.add_argument("--base", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--cpu", type=int, required=True)
    args = parser.parse_args()
    if os.getenv("F02_QUIET_WINDOW_CONFIRMED") != "1":
        raise RuntimeError("An owner-confirmed quiet window is required.")
    if args.cpu not in os.sched_getaffinity(0):
        raise RuntimeError("Pinned CPU not available.")
    modes, pairs, iterations = PLAN["modes"], PLAN["pairs"], PLAN["iterations"]
    work = args.work.resolve()
    binaries = {}
    for arm in ("base", "candidate"):
        tree = getattr(args, arm)
        revision = subprocess.check_output(
            ["git", "-C", tree, "rev-parse", "HEAD"], text=True).strip()
        if revision != PLAN[arm]:
            raise RuntimeError(f"Unexpected source revision: {arm} {revision}")
        if subprocess.check_output(["git", "-C", tree, "status", "--porcelain"], text=True).strip():
            raise RuntimeError(f"Dirty source tree: {arm}")
        for source in ("MetricStatus.csproj", "Program.cs"):
            if sha(work / arm / source) != sha(ROOT / source):
                raise RuntimeError(f"Different fixture for {arm}: {source}")
        binaries[arm] = {
            name: sha(work / arm / "bin" / name)
            for name in ("SharpLink.Abstractions.dll", "SharpLink.Benchmarks.dll", "SharpLink.Benchmarks.runtimeconfig.json")
        }

    manifest = {
        "plan": PLAN, "planSha256": sha(ROOT / "plan.json"), "probeSha256": sha(ROOT / "Program.cs"),
        "runnerSha256": sha(ROOT / "collect.py"), "binaries": binaries, "pinCpu": args.cpu,
        "dotnetSha256": sha(args.dotnet), "kernel": tuple(os.uname()), "jitOverrides": [],
    }
    with (work / "manifest.json").open("x") as output:
        json.dump(manifest, output, indent=2)
    env = {
        k: v for k, v in os.environ.items()
        if not k.lower().startswith(("complus_", "coreclr_", "dotnet_"))
    }
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    inputs = {arm: {mode: [] for mode in modes} for arm in binaries}
    with (work / "raw.jsonl").open("x") as raw:
        for pair in range(pairs):
            for mode in modes if pair % 2 == 0 else list(reversed(modes)):
                order = ("base", "candidate") if pair % 2 == 0 else ("candidate", "base")
                for position, arm in enumerate(order):
                    sample = json.loads(subprocess.check_output([
                        "taskset", "-c", str(args.cpu), args.dotnet, work / arm / "bin" / "SharpLink.Benchmarks.dll",
                        mode, str(iterations)
                    ], text=True, env=env))
                    record = dict(sample, arm=arm, pair=pair, position=position)
                    raw.write(json.dumps(record, sort_keys=True) + "\n")
                    raw.flush()
                    if (sample["runtime"], sample["mode"], sample["iterations"]) != (
                        PLAN["runtime"], mode, iterations
                    ) or sample["threadBytes"] < 0 or sample["processBytes"] < sample["threadBytes"]:
                        raise RuntimeError("Wrong fixture identity or invalid counters.")
                    inputs[arm][mode].append(sample)

    def summarize(column):
        return {arm: {mode: sorted({sample[column] for sample in samples})
                     for mode, samples in cells.items()}
                for arm, cells in inputs.items()}

    thread = summarize("threadBytes")
    process = summarize("processBytes")
    deterministic = all(len(samples) == 1 for arm in thread.values() for samples in arm.values())
    raw_matches_process = thread == process
    changed = False
    formatter_saved = None
    if deterministic:
        base = {mode: samples[0] for mode, samples in thread["base"].items()}
        candidate = {mode: samples[0] for mode, samples in thread["candidate"].items()}
        formatter_saved = base["format-old"] - base["format-new"]
        changed = (
            formatter_saved > 0 and
            all(candidate[m] == base[m] for m in ("format-old", "format-new", "off")) and
            base["off"] == 0 and
            base["failed"] - candidate["failed"] == formatter_saved and
            base["duration"] - candidate["duration"] == formatter_saved and
            base["both"] - candidate["both"] == 2 * formatter_saved and
            all(d["both-inject"] > d["both"] for d in (base, candidate))
        )
    result = {
        "allocationAttributionPass": changed and raw_matches_process,
        "perRunThreadBytes": thread, "perRunProcessBytes": process,
        "threadProcessMatched": raw_matches_process, "deterministic": deterministic,
        "isolatedFormatterSavedBytesPerStatus": None if formatter_saved is None else formatter_saved / iterations,
        "benchmarkTiming": "NOT_RUN",
        "rawSha256": sha(work / "raw.jsonl"),
    }
    with (work / "summary.json").open("x") as digest:
        json.dump(result, digest, indent=2)
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
