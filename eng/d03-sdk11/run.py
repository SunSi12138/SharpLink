#!/usr/bin/env python3
"""Controlled D03 generated-only experiment. No benchmark runs during prepare."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import random
import shutil
import statistics
import subprocess

HOME = Path(__file__).resolve().parent
FILES = ["D03Decode.csproj", "Program.cs"]
PLAN = json.loads((HOME / "plan.json").read_text())
PROFILES = PLAN["profiles"]


def run(args, **kwargs):
    return subprocess.run([str(a) for a in args], check=True, **kwargs)


def get(args, **kwargs):
    return subprocess.check_output([str(a) for a in args], text=True, **kwargs).strip()


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def identities():
    return {name: sha(HOME / name) for name in [*FILES, "run.py", "plan.json"]}


def read(path):
    return json.loads(path.read_text())


def write(path, value):
    with path.open("x") as stream:
        json.dump(value, stream, indent=2, sort_keys=True)
        stream.write("\n")


def append(path, value):
    with path.open("a") as stream:
        stream.write(json.dumps(value, sort_keys=True) + "\n")


def sdk_metadata(dotnet, directory):
    sdk = get([dotnet, "--version"], cwd=directory)
    if sdk != PLAN["sdk"]:
        raise RuntimeError(f"Expected SDK {PLAN['sdk']}, got {sdk}.")
    return get([dotnet, "--info"], cwd=directory)


def arm_path(work, arm):
    return work / arm / "bin" / "D03Decode.dll"


def execute(dotnet, work, arm, *params, cpu=None):
    env = dict(os.environ)
    for key in tuple(env):
        folded = key.casefold()
        if folded.startswith("complus_") or folded.startswith("coreclr_") or folded.startswith("dotnet_"):
            if folded not in {"dotnet_cli_home", "dotnet_cli_telemetry_optout"}:
                del env[key]
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    prefix = [] if cpu is None else ["taskset", "-c", cpu]
    return get([*prefix, dotnet, "--fx-version", PLAN["runtimePatch"], arm_path(work, arm), *params], env=env, cwd=work)


def prepare(repo, work, dotnet):
    if work.exists():
        raise ValueError("Preparation requires a new work directory.")
    work.mkdir(parents=True)
    artifacts = {}
    sdk = {}
    runtime = {}
    for arm in ("base", "candidate"):
        ref = PLAN[arm]
        if get(["git", "-C", repo, "rev-parse", f"{ref}^{{commit}}"]) != ref:
            raise RuntimeError(f"Unexpected source commit for {arm}.")
        if get(["git", "-C", repo, "rev-parse", f"{ref}^{{tree}}"]) != PLAN["trees"][arm]:
            raise RuntimeError(f"Unexpected source tree for {arm}.")
        side = work / arm
        source = side / "source"
        source.mkdir(parents=True)
        archive = side / "source.tar"
        run(["git", "-C", repo, "archive", "--format=tar", "-o", archive, ref])
        run(["tar", "-xf", archive, "-C", source])
        sdk[arm] = sdk_metadata(dotnet, source)
        harness = side / "harness"
        harness.mkdir()
        for name in FILES:
            shutil.copy2(HOME / name, harness / name)
        log = side / "build.log"
        with log.open("w") as stream:
            run([dotnet, "build", harness / FILES[0], "-c", "Release", "-m:1", "-nodeReuse:false",
                 "-p:NuGetAudit=true", "-p:NuGetAuditMode=all", "-p:UseSharedCompilation=false",
                 f"-p:SharpLinkTree={source}", "-o", side / "bin"], cwd=source,
                stdout=stream, stderr=subprocess.STDOUT)
        execute(dotnet, work, arm, "emit", side / "wire")
        meta = json.loads(execute(dotnet, work, arm, "check", side / "wire"))
        if meta["runtime"] != PLAN["runtime"]:
            raise RuntimeError(f"Wrong runtime: {meta['runtime']}")
        runtime[arm] = meta
        artifacts[arm] = {
            path.name: sha(path)
            for path in sorted((side / "bin").iterdir())
            if path.is_file() and path.name.endswith((".dll", ".runtimeconfig.json", ".deps.json"))
        }
    if runtime["base"] != runtime["candidate"]:
        raise RuntimeError(f"Runtime/fixture mismatch: {runtime}")
    directory = work / "wire"
    directory.mkdir()
    for name in PROFILES:
        filename = name + ".bin"
        baseline = work / "base" / "wire" / filename
        candidate = work / "candidate" / "wire" / filename
        if baseline.read_bytes() != candidate.read_bytes():
            raise RuntimeError(f"Wire fixture differs: {name}")
        shutil.copy2(baseline, directory / filename)
    for arm in ("base", "candidate"):
        execute(dotnet, work, arm, "check", directory)
    write(work / "manifest.json", {
        "sourceCommits": {arm: PLAN[arm] for arm in artifacts},
        "sourceTrees": PLAN["trees"],
        "binaries": artifacts,
        "payloads": {p.name: sha(p) for p in directory.iterdir()},
        "harness": identities(), "sdk": sdk, "runtime": runtime,
        "dotnet": {"path": str(dotnet), "sha256": sha(dotnet)},
    })


def validate_prepared(work, dotnet):
    manifest = read(work / "manifest.json")
    if manifest["harness"] != identities() or manifest["dotnet"] != {
        "path": str(dotnet), "sha256": sha(dotnet)
    }:
        raise RuntimeError("Harness, frozen plan, or dotnet executable has changed since prepare.")
    for arm in ("base", "candidate"):
        if manifest["sourceCommits"][arm] != PLAN[arm]:
            raise RuntimeError(f"Source identity changed for {arm}.")
        for name, digest in manifest["binaries"][arm].items():
            if sha(work / arm / "bin" / name) != digest:
                raise RuntimeError(f"Binary identity changed: {name}")
    for name, digest in manifest["payloads"].items():
        if sha(work / "wire" / name) != digest:
            raise RuntimeError(f"Input bytes changed: {name}")
    return manifest


def measure_one(dotnet, work, arm, name, mode, iterations, cpu, manifest, **info):
    command = ["measure", work / "wire", name, mode, iterations]
    row = json.loads(execute(dotnet, work, arm, *command, cpu=cpu))
    if (row["cell"], row["mode"], row["iterations"]) != (name, mode, iterations) or (
        row["payloadSha256"] != manifest["payloads"][name + ".bin"]
    ):
        raise RuntimeError("Wrong sample or fixture.")
    if mode == "time":
        if row["stopwatchTicks"] <= 0 or row["stopwatchFrequency"] <= 0:
            raise RuntimeError("Missing timing counters.")
        row["elapsedMs"] = row["stopwatchTicks"] * 1000 / row["stopwatchFrequency"]
        row["nsPerDecode"] = row["elapsedMs"] * 1_000_000 / iterations
    else:
        if row["threadBytes"] < 0 or row["processBytes"] < row["threadBytes"]:
            raise RuntimeError("Missing or inconsistent allocation counters.")
        row["threadBytesPerDecode"] = row["threadBytes"] / iterations
    return dict(row, arm=arm, cpu=cpu, **info)


def bootstrap(values):
    """Paired median ratio, and the two one-sided 95% bounds (5th and 95th percentiles)."""
    rng = random.Random(PLAN["bootstrapSeed"])
    resamples = sorted(
        statistics.median(rng.choices(values, k=len(values)))
        for _ in range(PLAN["bootstrapResamples"])
    )
    percent = lambda log_ratio: math.expm1(log_ratio) * 100
    return {
        "medianPercent": percent(statistics.median(values)),
        "lowerOneSided95Percent": percent(resamples[int(len(resamples) * 0.05)]),
        "upperOneSided95Percent": percent(resamples[int(len(resamples) * 0.95)]),
    }


def paired_summary(work, phase, controls, samples):
    report = {}
    for profile, config in PROFILES.items():
        by_mode = {
            mode: {
                pair: {r["slot"]: r for r in samples if r["cell"] == profile and
                       r["mode"] == mode and r["pair"] == pair}
                for pair in range(PLAN["pairs"])
            }
            for mode in ("time", "alloc")
        }
        ratios, process_delta, thread_delta = [], [], []
        valid_timing = True
        for pair in range(PLAN["pairs"]):
            timed = by_mode["time"][pair]
            allocated = by_mode["alloc"][pair]
            for block in (timed, allocated):
                if block["reference"]["checksum"] != block["comparison"]["checksum"]:
                    raise RuntimeError(f"Checksum mismatch: {phase}/{profile}/{pair}.")
            if min(r["elapsedMs"] for r in timed.values()) < PLAN["minTimingMilliseconds"]:
                valid_timing = False
            ratios.append(math.log(timed["comparison"]["nsPerDecode"] / timed["reference"]["nsPerDecode"]))
            thread_delta.append(allocated["reference"]["threadBytes"] - allocated["comparison"]["threadBytes"])
            process_delta.append(allocated["reference"]["processBytes"] - allocated["comparison"]["processBytes"])
        timing = bootstrap(ratios)
        threshold = PLAN["timingMaxRegressionPercent"]
        timing_pass = valid_timing and timing["upperOneSided95Percent"] <= threshold
        if phase == "aa":
            timing_pass = timing_pass and timing["lowerOneSided95Percent"] >= -threshold
            alloc_pass = all(
                abs(delta) <= PLAN["aaAbsoluteAllocationToleranceBytesPerDecode"] * config["allocIterations"]
                for delta in thread_delta
            )
        elif config["itemCount"] == 0:
            alloc_pass = all(delta >= 0 for delta in thread_delta)
        else:
            expected_removed_array_bytes = controls[profile]["array"]["threadBytes"]
            alloc_pass = expected_removed_array_bytes > 0 and all(
                delta == expected_removed_array_bytes for delta in thread_delta
            )
        report[profile] = {
            "timing": timing, "timingPass": timing_pass,
            "minDurationPass": valid_timing, "allocationPass": alloc_pass,
            "threadBytesSavedPerBatch": thread_delta,
            "processBytesSavedPerBatch": process_delta,
            "allocIterationsPerBatch": config["allocIterations"],
            "oneExclusiveArrayBytesPerBatch": controls[profile]["array"]["threadBytes"],
            "positiveControl": controls[profile]["inject"]["threadBytes"] >
            controls[profile]["base-alloc"]["threadBytes"],
        }
    return report


def sample(dotnet, work, phase, cpu):
    if os.environ.get("GITHUB_ACTIONS") != "true" and os.environ.get("D03_MEASUREMENT_APPROVED") != "1":
        raise RuntimeError("A quiet measurement window must be approved before any non-Actions collection.")
    manifest = validate_prepared(work, dotnet)
    if cpu not in os.sched_getaffinity(0):
        raise RuntimeError(f"CPU {cpu} not in available affinity.")
    if get(["git", "--version"]) == "":
        raise RuntimeError("Missing environment identity.")
    model = next((line for line in Path("/proc/cpuinfo").read_text().splitlines()
                  if line.startswith("model name")), "cpu model unavailable")
    experiment = dict(
        manifestSha256=sha(work / "manifest.json"), cpu=cpu, uname=platform.uname()._asdict(),
        cpuModel=model, githubActions=os.environ.get("GITHUB_ACTIONS", ""),
        runnerImage=os.environ.get("ImageVersion", ""), runnerName=os.environ.get("RUNNER_NAME", ""),
    )
    if phase == "ab":
        aa = read(work / "aa-summary.json")
        if not aa["pass"] or aa["experiment"] != experiment or sha(work / "aa-raw.jsonl") != aa["rawSha256"]:
            raise RuntimeError("A/B requires a passing A/A on the identical work/host/CPU.")
    raw = work / f"{phase}-raw.jsonl"
    raw.touch(exist_ok=False)
    controls, samples = {}, []
    for name, config in PROFILES.items():
        controls[name] = {}
        for label, mode in [("base-alloc", "alloc"), ("inject", "inject"), ("array", "array")]:
            row = measure_one(dotnet, work, "base", name, mode, config["allocIterations"], cpu, manifest,
                              stage=phase, role=label)
            controls[name][label] = row
            append(raw, row)
        if controls[name]["inject"]["threadBytes"] <= controls[name]["base-alloc"]["threadBytes"]:
            raise RuntimeError(f"Allocation injection was not detected in {name}.")
    comparison = "base" if phase == "aa" else "candidate"
    for pair in range(PLAN["pairs"]):
        for mode in ("time", "alloc"):
            profile_names = list(PROFILES)
            offset = pair % len(profile_names)
            profile_names = profile_names[offset:] + profile_names[:offset]
            if (pair // len(profile_names)) % 2:
                profile_names = [profile_names[0], *reversed(profile_names[1:])]
            for name in profile_names:
                config = PROFILES[name]
                iterations = config["iterations" if mode == "time" else "allocIterations"]
                order = [("reference", "base"), ("comparison", comparison)]
                if pair % 2:
                    order.reverse()
                for position, (slot, arm) in enumerate(order):
                    row = measure_one(dotnet, work, arm, name, mode, iterations, cpu, manifest,
                                      stage=phase, pair=pair, position=position, slot=slot)
                    samples.append(row)
                    append(raw, row)
    report = paired_summary(work, phase, controls, samples)
    passed = all(row["timingPass"] and row["allocationPass"] and row["positiveControl"] for row in report.values())
    result = {
        "stage": phase, "pass": passed, "experiment": experiment,
        "rawSha256": sha(raw), "profiles": report,
    }
    write(work / f"{phase}-summary.json", result)
    print(json.dumps(result, indent=2))
    if not passed:
        raise SystemExit("No qualifying comparison. Do not infer a PASS or widen the frozen bound.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("phase", choices=["prepare", "aa", "ab"])
    parser.add_argument("--dotnet", required=True, type=Path)
    parser.add_argument("--work", required=True, type=Path)
    parser.add_argument("--repo", type=Path)
    parser.add_argument("--cpu", type=int)
    args = parser.parse_args()
    work, dotnet = args.work.resolve(), args.dotnet.resolve(strict=True)
    if args.phase == "prepare":
        if args.repo is None:
            parser.error("--repo is required with prepare")
        prepare(args.repo.resolve(), work, dotnet)
    else:
        if args.cpu is None:
            parser.error("--cpu is required with measurement phases")
        sample(dotnet, work, args.phase, args.cpu)


if __name__ == "__main__":
    main()
