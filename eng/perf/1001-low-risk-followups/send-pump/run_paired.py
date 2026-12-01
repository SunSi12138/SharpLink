#!/usr/bin/env python3
"""Run the fixed A/A, ABBA, BAAB send-pump comparison without retries or scoring."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import statistics
import subprocess
import sys
import time
from datetime import datetime, timezone


CASES = [("normal", "sync"), ("normal", "pending"),
         ("progress", "sync"), ("progress", "pending")]
ORDER = [("aa", "base"), ("aa", "base"), ("aa", "base"),
         ("abba", "base"), ("abba", "head"), ("abba", "head"), ("abba", "base"),
         ("baab", "head"), ("baab", "base"), ("baab", "base"), ("baab", "head")]
METRICS = ["totalAllocatedBytes", "bytesPerOperation", "elapsedSeconds", "cpuSeconds",
           "p50Nanoseconds", "p95Nanoseconds", "p99Nanoseconds", "operationsPerSecond"]
ENVIRONMENT_FIELDS = ["runtime", "runtimeVersion", "os", "architecture", "processorCount",
                      "processorModel", "workerMaximum", "serverGc", "gcLatencyMode",
                      "tieredCompilation", "tieredPgo", "sdk", "targetFramework",
                      "stopwatchFrequency", "scope", "pendingOracle"]
RECORDED_ENVIRONMENT = ["DOTNET_TieredCompilation", "DOTNET_TieredPGO", "DOTNET_gcServer",
                        "DOTNET_GCServer", "DOTNET_PROCESSOR_COUNT", "COMPlus_TieredCompilation",
                        "COMPlus_TieredPGO", "COMPlus_gcServer"]


def utc_now() -> str:
    return datetime.now(timezone.utc).isoformat()


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest().upper()


def write_json(path: Path, value: object) -> None:
    path.write_text(json.dumps(value, indent=2, ensure_ascii=False, allow_nan=False) + "\n",
                    encoding="utf-8")


def positive_int(value: str) -> int:
    result = int(value)
    if result <= 0:
        raise argparse.ArgumentTypeError("must be a positive integer")
    return result


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", type=Path, required=True, help="base SharpLink.Benchmarks.dll")
    parser.add_argument("--head", type=Path, required=True, help="head SharpLink.Benchmarks.dll")
    parser.add_argument("--output", type=Path, required=True, help="new output directory; must not exist")
    parser.add_argument("--dotnet", default="dotnet", help="dotnet host executable or absolute path")
    parser.add_argument("--base-revision", default="unspecified")
    parser.add_argument("--head-revision", default="unspecified")
    parser.add_argument("--warmup", type=positive_int, default=4096)
    parser.add_argument("--operations", type=positive_int, default=20000)
    parser.add_argument("--samples", type=positive_int, default=1)
    parser.add_argument("--timeout-seconds", type=positive_int, default=120)
    parser.add_argument("--policy", type=Path,
                        help="existing frozen policy to copy verbatim; never evaluated or modified")
    return parser.parse_args()


def metric_stats(values: list[float | int]) -> dict:
    if not values:
        return {"count": 0, "values": [], "median": None, "minimum": None,
                "maximum": None, "absoluteRange": None, "relativeRangePercent": None}
    middle = statistics.median(values)
    low, high = min(values), max(values)
    return {"count": len(values), "values": values, "median": middle,
            "minimum": low, "maximum": high, "absoluteRange": high - low,
            "relativeRangePercent": 100.0 * (high - low) / middle if middle != 0 else None}


def summarize(runs: list[dict], complete: bool, failure: str | None) -> dict:
    cases = []
    for kind, mode in CASES:
        relevant = [run for run in runs if run["kind"] == kind and run["mode"] == mode
                    and run.get("valid")]
        groups = {"aa": [], "base": [], "head": []}
        references = {"aa": [], "base": [], "head": []}
        for run in relevant:
            group = "aa" if run["phase"] == "aa" else run["variant"]
            for index, sample in enumerate(run["report"]["samples"]):
                groups[group].append(sample)
                references[group].append({"runId": run["runId"], "sampleIndex": index})
        group_stats = {
            group: {metric: metric_stats([sample[metric] for sample in samples])
                    for metric in METRICS}
            for group, samples in groups.items()
        }
        comparison = {}
        for metric in METRICS:
            base = group_stats["base"][metric]["median"]
            head = group_stats["head"][metric]["median"]
            difference = None if base is None or head is None else head - base
            comparison[metric] = {
                "baseMedian": base, "headMedian": head, "headMinusBase": difference,
                "relativeChangePercent": 100.0 * difference / base
                if difference is not None and base != 0 else None,
                "aaAbsoluteRange": group_stats["aa"][metric]["absoluteRange"],
                "aaRelativeRangePercent": group_stats["aa"][metric]["relativeRangePercent"],
            }
        cases.append({"kind": kind, "mode": mode, "validProcessCount": len(relevant),
                      "sampleReferences": references, "groups": group_stats,
                      "comparison": comparison})
    return {
        "schema": "sharplink-send-pump-paired-summary-v1",
        "executionState": "COMPLETED" if complete else "STOPPED_ON_FIRST_FAILURE",
        "failure": failure,
        "executedProcessCount": len(runs),
        "plannedProcessCount": len(CASES) * len(ORDER),
        "aggregation": "Median of raw samples within each group; A/A excluded from paired base median.",
        "aaRangeDefinition": "(maximum - minimum) / median * 100; null when median is zero.",
        "comparisonOnly": True,
        "interpretation": "No harness subtraction or threshold scoring. Apply the premeasurement policy separately; completion is not a performance PASS.",
        "cases": cases,
        "runs": [{key: value for key, value in run.items() if key != "report"} for run in runs],
    }


def validate_report(report: dict, planned: dict, args: argparse.Namespace) -> None:
    if not isinstance(report, dict):
        raise ValueError("Probe report must be a JSON object")
    if report.get("schema") != "sharplink-send-pump-paired-evidence-v1":
        raise ValueError("Unexpected probe report schema")
    for field, expected in [("kind", planned["kind"]), ("mode", planned["mode"]),
                            ("warmup", args.warmup), ("injectBytes", 0),
                            ("label", planned["runId"]), ("revision", planned["revision"])]:
        if report.get(field) != expected:
            raise ValueError(f"Report {field}={report.get(field)!r}, expected {expected!r}")
    samples = report.get("samples")
    if not isinstance(samples, list) or len(samples) != args.samples:
        raise ValueError("Probe report has an unexpected sample count")
    for field in ENVIRONMENT_FIELDS + ["runtimeAssemblySha256", "helperBuilders"]:
        if field not in report:
            raise ValueError(f"Missing report metadata: {field}")
    for index, sample in enumerate(samples):
        if not isinstance(sample, dict) or sample.get("lifecycleReceipt") != "PASS":
            raise ValueError(f"Sample {index} has no successful lifecycle receipt")
        if sample.get("operations") != args.operations:
            raise ValueError(f"Sample {index} operation count does not match the command")
        for metric in METRICS:
            value = sample.get(metric)
            if not isinstance(value, (int, float)) or isinstance(value, bool) or not math.isfinite(value) or value < 0:
                raise ValueError(f"Sample {index} has invalid {metric}: {value!r}")
        if sample["elapsedSeconds"] <= 0:
            raise ValueError(f"Sample {index} has a nonpositive elapsed duration")
        for endpoint in ["allocationStart", "allocationEnd"]:
            if not isinstance(sample.get(endpoint), int) or isinstance(sample[endpoint], bool) or sample[endpoint] < 0:
                raise ValueError(f"Sample {index} is missing a valid {endpoint}")
        raw_bytes = sample["allocationEnd"] - sample["allocationStart"]
        if raw_bytes != sample["totalAllocatedBytes"] or not math.isclose(
                sample["bytesPerOperation"], raw_bytes / args.operations, rel_tol=1e-12, abs_tol=1e-12):
            raise ValueError(f"Sample {index} allocation endpoints or B/op do not match raw totals")
        expected_pending = args.operations if planned["mode"] == "pending" else 0
        expected_counts = {"flushes": args.operations, "returns": args.operations,
                           "registrations": expected_pending, "consumptions": expected_pending,
                           "completionCallbacks": expected_pending}
        delta = sample.get("delta", {})
        for field, expected in expected_counts.items():
            if delta.get(field) != expected:
                raise ValueError(f"Sample {index} lifecycle delta {field} does not match {expected}")


def run_one(planned: dict, args: argparse.Namespace, environment: dict | None,
            runtime_hashes: dict[str, str]) -> tuple[dict, dict | None]:
    directory = Path(planned["directory"])
    directory.mkdir()
    command = planned["command"]
    write_json(directory / "command.json", {"argv": command, "cwd": str(Path.cwd()),
                                            "startedUtc": utc_now()})
    result = {key: value for key, value in planned.items() if key != "command"}
    result.update({"startedUtc": utc_now(), "exitCode": None, "valid": False})
    process_start = time.monotonic()
    try:
        with (directory / "stdout.txt").open("wb") as stdout, (directory / "stderr.txt").open("wb") as stderr:
            with subprocess.Popen(command, stdout=stdout, stderr=stderr) as process:
                try:
                    result["exitCode"] = process.wait(timeout=args.timeout_seconds)
                except subprocess.TimeoutExpired:
                    process.kill()
                    result["exitCode"] = process.wait()
                    raise
        if result["exitCode"] != 0:
            raise RuntimeError(f"Probe exited with code {result['exitCode']}")
        measurement_path = directory / "measurement.json"
        report = json.loads(measurement_path.read_text(encoding="utf-8"))
        result["report"] = report
        validate_report(report, planned, args)
        observed_environment = {field: report[field] for field in ENVIRONMENT_FIELDS}
        if environment is not None and observed_environment != environment:
            changed = [field for field in ENVIRONMENT_FIELDS
                       if observed_environment[field] != environment[field]]
            raise ValueError(f"Measured environment changed: {changed}")
        expected_hash = runtime_hashes[planned["variant"]]
        if report["runtimeAssemblySha256"].upper() != expected_hash:
            raise ValueError("Loaded Runtime DLL hash differs from the binary frozen before the run")
        result["valid"] = True
        environment = observed_environment
    except subprocess.TimeoutExpired as error:
        result["failure"] = f"Probe timed out after {error.timeout} seconds; process killed; no retry"
        result["timedOut"] = True
    except (OSError, ValueError, TypeError, KeyError, RuntimeError) as error:
        result["failure"] = f"{type(error).__name__}: {error}"
    result["finishedUtc"] = utc_now()
    result["processWallSeconds"] = time.monotonic() - process_start
    result["measurementFilePresent"] = (directory / "measurement.json").is_file()
    write_json(directory / "result.json", {key: value for key, value in result.items() if key != "report"})
    return result, environment


def main() -> int:
    args = parse_args()
    base, head = args.base.resolve(), args.head.resolve()
    output = args.output.resolve()
    dotnet_found = shutil.which(args.dotnet)
    if dotnet_found is None:
        raise ValueError(f"Cannot find dotnet host: {args.dotnet}")
    dotnet = str(Path(dotnet_found).resolve())
    binaries = {"base": base, "head": head}
    identities = {}
    runtime_hashes = {}
    for variant, binary in binaries.items():
        runtime = binary.with_name("SharpLink.Runtime.dll")
        if not binary.is_file() or not runtime.is_file():
            raise ValueError(f"{variant} must provide the probe and adjacent SharpLink.Runtime.dll: {binary}")
        runtime_hashes[variant] = sha256(runtime)
        identities[variant] = {"probePath": str(binary), "probeSha256": sha256(binary),
                               "runtimePath": str(runtime), "runtimeSha256": runtime_hashes[variant]}
    policy = args.policy.resolve() if args.policy else None
    if policy is not None and not policy.is_file():
        raise ValueError(f"Frozen policy does not exist: {policy}")
    # Refuse existing directories, even empty ones. No previous measurement is replaced.
    output.mkdir(parents=True, exist_ok=False)
    if policy is not None:
        shutil.copyfile(policy, output / "premeasurement-policy.json")
    revisions = {"base": args.base_revision, "head": args.head_revision}
    plans = []
    for kind, mode in CASES:
        for case_index, (phase, variant) in enumerate(ORDER, start=1):
            run_id = f"{len(plans) + 1:02d}-{kind}-{mode}-{case_index:02d}-{phase}-{variant}"
            directory = output / run_id
            command = [dotnet, str(binaries[variant]), "--kind", kind, "--mode", mode,
                       "--warmup", str(args.warmup), "--operations", str(args.operations),
                       "--samples", str(args.samples), "--label", run_id,
                       "--revision", revisions[variant], "--output", str(directory / "measurement.json")]
            plans.append({"runId": run_id, "kind": kind, "mode": mode, "phase": phase,
                          "variant": variant, "revision": revisions[variant],
                          "directory": str(directory), "command": command})
    write_json(output / "plan.json", {
        "schema": "sharplink-send-pump-paired-plan-v1", "createdUtc": utc_now(),
        "runnerPath": str(Path(__file__).resolve()), "runnerSha256": sha256(Path(__file__)),
        "dotnetPath": dotnet, "binaries": identities,
        "warmup": args.warmup, "operations": args.operations, "samplesPerProcess": args.samples,
        "timeoutSeconds": args.timeout_seconds,
        "environmentOverrides": {key: os.environ.get(key) for key in RECORDED_ENVIRONMENT},
        "policySource": str(policy) if policy else None,
        "policySha256": sha256(policy) if policy else None,
        "rule": "Three base A/A processes, then ABBA, then BAAB, separately for each case; no retries or scoring.",
        "runs": plans,
    })
    runs = []
    environment = None
    for index, planned in enumerate(plans, start=1):
        result, environment = run_one(planned, args, environment, runtime_hashes)
        runs.append(result)
        print(f"[{index}/{len(plans)}] {planned['runId']} exit={result['exitCode']} valid={result['valid']}", flush=True)
        if not result["valid"]:
            failure = f"{planned['runId']}: {result.get('failure', 'invalid report')}"
            write_json(output / "summary.json", summarize(runs, complete=False, failure=failure))
            print(f"Stopped on first failure: {failure}", file=sys.stderr)
            return 1
        write_json(output / "observed-environment.json", environment)
    write_json(output / "summary.json", summarize(runs, complete=True, failure=None))
    print(f"Recorded all {len(runs)} processes. Comparison only: {output / 'summary.json'}", flush=True)
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (OSError, ValueError) as error:
        print(f"Runner setup failed: {type(error).__name__}: {error}", file=sys.stderr)
        raise SystemExit(2) from error
