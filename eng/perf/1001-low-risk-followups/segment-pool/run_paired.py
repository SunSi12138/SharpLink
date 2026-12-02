#!/usr/bin/env python3
"""Keep all first-run samples: A/A/A, then ABBA and BAAB, for each pool/workers case."""

import argparse
import datetime
import hashlib
import json
from pathlib import Path
import statistics
import subprocess
import sys
import time


def parse_args():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--probe", required=True, type=Path)
    parser.add_argument("--base", required=True, type=Path)
    parser.add_argument("--head", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--base-label", default="base")
    parser.add_argument("--head-label", default="head")
    parser.add_argument("--workers", default="1,4,8,16")
    parser.add_argument("--pools", default="staging,spill")
    parser.add_argument("--operations", default=2_000_000, type=int)
    parser.add_argument("--warmup", default=100_000, type=int)
    parser.add_argument("--buffer-bytes", default=256, type=int)
    parser.add_argument("--latency-stride", default=1024, type=int)
    parser.add_argument("--timeout", default=120, type=int)
    parser.add_argument("--dependency-dir", action="append", default=[])
    return parser.parse_args()


def write_json(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n")


def main():
    args = parse_args()
    # Refuse to replace prior evidence. This also prevents silent retries.
    args.output.mkdir(parents=True, exist_ok=False)
    cases = [(pool, int(workers)) for pool in args.pools.split(",") for workers in args.workers.split(",")]
    plan = [("AA", index, "A") for index in range(1, 4)]
    plan += [("ABBA", index, variant) for index, variant in enumerate("ABBA", 1)]
    plan += [("BAAB", index, variant) for index, variant in enumerate("BAAB", 1)]
    manifest = {
        "startedUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "configuration": {key: str(value) if isinstance(value, Path) else value for key, value in vars(args).items()},
        "sequence": plan,
        "cases": cases,
        "probeSha256": hashlib.sha256(args.probe.read_bytes()).hexdigest(),
        "runnerSha256": hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
        "samples": [],
        "status": "RUNNING",
        "scope": "Narrow warmed SHM segment pool probe; includes harness work without subtraction. No acceptance threshold is implied.",
    }
    manifest_path = args.output / "manifest.json"
    write_json(manifest_path, manifest)
    sdk_info = subprocess.run([args.dotnet, "--info"], capture_output=True, text=True, check=False)
    (args.output / "dotnet-info.txt").write_text(sdk_info.stdout)
    (args.output / "dotnet-info.stderr.txt").write_text(sdk_info.stderr)
    manifest["dotnetInfoExitCode"] = sdk_info.returncode
    write_json(manifest_path, manifest)
    summaries = []
    for pool, workers in cases:
        case_samples = []
        for phase, sequence, variant in plan:
            prefix = f"{pool}-c{workers}-{phase}-{sequence}-{variant}"
            assembly = args.base if variant == "A" else args.head
            label = args.base_label if variant == "A" else args.head_label
            command = [args.dotnet, str(args.probe.resolve()), "--assembly", str(assembly.resolve()),
                       "--pool", pool, "--workers", str(workers), "--operations", str(args.operations),
                       "--warmup", str(args.warmup), "--buffer-bytes", str(args.buffer_bytes),
                       "--latency-stride", str(args.latency_stride), "--label", label]
            for directory in args.dependency_dir:
                command.extend(["--dependency-dir", str(Path(directory).resolve())])
            started = time.monotonic()
            entry = {"prefix": prefix, "phase": phase, "sequence": sequence, "variant": variant,
                     "pool": pool, "workers": workers, "command": command}
            try:
                run = subprocess.run(command, capture_output=True, text=True, timeout=args.timeout, check=False)
                stdout, stderr, code = run.stdout, run.stderr, run.returncode
            except subprocess.TimeoutExpired as error:
                stdout = error.stdout or ""
                stderr = error.stderr or ""
                if isinstance(stdout, bytes):
                    stdout = stdout.decode(errors="replace")
                if isinstance(stderr, bytes):
                    stderr = stderr.decode(errors="replace")
                stderr += f"\nRunner timeout after {args.timeout} seconds; no retry.\n"
                code = 124
                entry["timedOut"] = True
            (args.output / f"{prefix}.stdout.json").write_text(stdout)
            (args.output / f"{prefix}.stderr.txt").write_text(stderr)
            # 124 is our timeout convention, not a fabricated process exit code.
            entry["exitCode"] = None if entry.get("timedOut") else code
            entry["runnerStatusCode"] = code
            entry["processWallSeconds"] = time.monotonic() - started
            manifest["samples"].append(entry)
            if code == 0:
                try:
                    sample = json.loads(stdout)
                except json.JSONDecodeError as error:
                    entry["parseError"] = str(error)
                    code = entry["runnerStatusCode"] = 125
            if code != 0:
                manifest["status"] = "FAILED"
                write_json(manifest_path, manifest)
                print(f"FAILED {prefix}: exit {code}; all output retained in {args.output}", flush=True)
                return code
            sample.update({"phase": phase, "sequence": sequence, "variant": variant, "prefix": prefix})
            case_samples.append(sample)
            write_json(manifest_path, manifest)
            print(f"{prefix}: {sample['throughputOperationsPerSecond']:.0f} ops/s, "
                  f"{sample['totalAllocatedBytes']} B total, "
                  f"sampled p99 {sample['latencySampling']['p99Nanoseconds']:.0f} ns", flush=True)

        aa = [sample["throughputOperationsPerSecond"] for sample in case_samples if sample["phase"] == "AA"]
        paired = [sample for sample in case_samples if sample["phase"] != "AA"]
        metrics = ["throughputOperationsPerSecond", "allocatedBytesPerOperation", "processCpuNanosecondsPerOperation"]
        summary = {"pool": pool, "workers": workers,
                   "aaThroughputSamples": aa,
                   "aaThroughputRelativeRange": (max(aa) - min(aa)) / statistics.median(aa),
                   "pairedSamples": [sample["prefix"] for sample in paired], "metrics": {}}
        for metric in metrics:
            a_values = [sample[metric] for sample in paired if sample["variant"] == "A"]
            b_values = [sample[metric] for sample in paired if sample["variant"] == "B"]
            a_median, b_median = statistics.median(a_values), statistics.median(b_values)
            summary["metrics"][metric] = {
                "baseSamples": a_values, "headSamples": b_values,
                "baseMedian": a_median, "headMedian": b_median,
                "headVsBaseRelativeChange": (b_median / a_median - 1) if a_median else None,
            }
        for phase in ("ABBA", "BAAB"):
            phase_samples = [sample for sample in paired if sample["phase"] == phase]
            a_mean = statistics.mean(sample["throughputOperationsPerSecond"] for sample in phase_samples if sample["variant"] == "A")
            b_mean = statistics.mean(sample["throughputOperationsPerSecond"] for sample in phase_samples if sample["variant"] == "B")
            summary[phase] = {"baseMeanThroughput": a_mean, "headMeanThroughput": b_mean,
                              "headVsBaseRelativeChange": b_mean / a_mean - 1}
        summaries.append(summary)
        write_json(args.output / "summary.json", summaries)
    manifest["status"] = "COMPLETED"
    manifest["completedUtc"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
    write_json(manifest_path, manifest)
    return 0


if __name__ == "__main__":
    sys.exit(main())
