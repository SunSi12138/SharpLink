#!/usr/bin/env python3
"""Independent R8 first-window allocation diagnosis, not a replacement for qualification."""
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
import run_matrix as matrix
import run_paired as paired

PIN = "c1461cc1579130ddbacdf32506d831a3f12f7ac0"
HISTORICAL_TOTAL = {"off": 11_403_264, "on": 9_961_472}
TRACE_VERSION = "10.0.750501"
ORDER = (("standard-1", "standard", False), ("long-1", "long", False),
         ("long-2", "long", False), ("standard-2", "standard", False),
         ("trace-standard", "standard", True), ("trace-long", "long", True))
RUNTIME_FIELDS = ("threads", "pendingWork", "completedWork", "gen0", "gen1", "gen2", "pauseTicks")
MONOTONIC_FIELDS = RUNTIME_FIELDS[2:]


def collect(raw, args, total, warmup, post, path, traced):
    summary = duration.collect(raw, args, PIN, "pending-timed", total, warmup, path)
    if raw["postHeapWarmupTotal"] != post or raw["traceRequested"] is not traced:
        raise RuntimeError("warmup condition or trace identity mismatch")
    warmups = raw["warmups"]
    if len(warmups) != 3:
        raise RuntimeError("warmup census mismatch")
    for window, count in zip(warmups, (warmup, post, warmup)):
        if (window["completed"] != count or any(window[k] != count for k in
                ("handlerCalls", "interceptorCalls", "registered", "published", "consumed")) or
                window["seconds"] <= 0 or window["cpuTicks"] <= 0 or
                window["bytes"] < 0 or window["logicalBytes"] < 0 or window["tailBytes"] < 0 or
                window["logicalBytes"] + window["tailBytes"] != window["bytes"]):
            raise RuntimeError("invalid warmup receipt")
    rows = {}
    for kind in ("warmups", "measurements", "latencyMeasurements", "controls", "injections"):
        rows[kind] = []
        for window in raw[kind]:
            before, after = window["runtimeBefore"], window["runtimeAfter"]
            if (any(set(x) != set(RUNTIME_FIELDS) or any(type(v) is not int or v < 0 for v in x.values())
                    for x in (before, after)) or any(after[k] < before[k] for k in MONOTONIC_FIELDS)):
                raise RuntimeError("invalid runtime snapshot")
            rows[kind].append({
                "rpc": window["completed"], "seconds": window["seconds"],
                "rawBPerOperation": window["bytes"] / window["completed"],
                "runtimeBefore": before, "runtimeAfter": after,
                "runtimeDelta": {k: after[k] - before[k] for k in RUNTIME_FIELDS}})
    summary["runtimeWindows"] = rows
    summary["postHeapWarmupTotal"] = post
    summary["firstMinusSecondB"] = summary["allocationWindows"][0] - summary["allocationWindows"][1]
    summary["durationValid"] = min(summary["windowSeconds"] + summary["latencyWindowSeconds"]) >= duration.MIN_SECONDS
    return summary


def describe(arms):
    result = {}
    for name in ("standard", "long"):
        rows = [arms[f"{name}-{i}"] for i in (1, 2)]
        windows = [v for r in rows for v in r["allocationWindows"]]
        result[name] = {
            "allocationWindows": [r["allocationWindows"] for r in rows],
            "firstMinusSecondB": [r["firstMinusSecondB"] for r in rows],
            "rawSpread": max(windows) - min(windows),
            "allDurationsValid": all(r["durationValid"] for r in rows)}
    result["longMinusStandardSpread"] = result["long"]["rawSpread"] - result["standard"]["rawSpread"]
    result["note"] = ("Descriptive comparison of fixed independent processes. "
                      "Do not discard first windows or reinterpret original A/A failures.")
    return result


def summarize_trace(report):
    if (report["status"] != "VALID_SAMPLED_DIAGNOSTIC" or report["eventsLost"] != 0 or
            not report["calibration"] or not report["markerComplete"]):
        raise RuntimeError("trace not valid")
    rows = report["windows"]
    if [row["index"] for row in rows] != [-1, 0, 1, 2, 3]:
        raise RuntimeError("trace window census mismatch")
    counts = {}
    for g in report["groups"]:
        if g["window"] in (2, 3):
            pair = counts.setdefault(g["category"], [0, 0])
            pair[g["window"] - 2] += g["ticks"]
    if sum(v[0] for v in counts.values()) != rows[3]["ticks"] or sum(v[1] for v in counts.values()) != rows[4]["ticks"]:
        raise RuntimeError("trace group census mismatch")
    return {"sampledWindowTicks": [r["ticks"] for r in rows],
            "unresolvedWindowTicks": [r["unresolvedStack"] for r in rows],
            "categoryTicks": counts,
            "largestSiteDifferences": report["rawWindowDifferences"][:20],
            "note": "GCAllocationTick samples, not object counts or byte attribution."}


def self_test():
    duration.self_test()
    def arm(a, b):
        return {"allocationWindows": [a, b], "firstMinusSecondB": a - b, "durationValid": True}
    rows = describe({"standard-1": arm(410, 398), "standard-2": arm(406, 397),
                     "long-1": arm(398, 397), "long-2": arm(399, 398)})
    if (rows["standard"]["rawSpread"] != 13 or rows["long"]["rawSpread"] != 2 or
            rows["longMinusStandardSpread"] != -11):
        raise RuntimeError("warmup summary self-test failed")
    print("residual protocol self-tests passed", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--meter", choices=("off", "on"), required=True)
    parser.add_argument("--host", choices=("hosted", "dedicated"), required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.transport, args.concurrency, args.runtime = "tcp", 128, "jit"
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    frozen = ["src", "test", "global.json", "Directory.Build.props", "Directory.Packages.props",
              *[str(HERE.parent.relative_to(root) / p) for p in (
                  "qualification", "duration-window", "long-window", "baseline-attribution",
                  "trace-reader", "run_paired.py", "run_trace.py")]]
    if (paired.git(root, "status", "--porcelain") or
            paired.git(root, "merge-base", PIN, head) != PIN or
            paired.git(root, "diff", "--name-only", PIN, head, "--", *frozen)):
        raise RuntimeError("residual diagnosis requires frozen production and previous protocols")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {"protocol": "r8-residual-allocation-v1", "driver": head, "revision": PIN,
              "meter": args.meter, "host": args.host, "profile": "pending-timed",
              "transport": "tcp", "concurrency": 128, "framework": "net10.0",
              "traceToolVersion": TRACE_VERSION, "order": ORDER, "status": "INCOMPLETE",
              "arms": {}, "traces": {},
              "note": "Independent diagnosis, never a performance gate or exact sampled-byte subtraction."}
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
    env.pop("SHARPLINK_R8_RESIDUAL_TRACE", None)
    paired.run(["dotnet", "--info"], root, out / "runtime.txt", env)
    paired.run(["lscpu"], root, out / "cpu.txt", env)
    save()

    with tempfile.TemporaryDirectory(prefix="r8-residual-") as temp:
        temp = Path(temp)
        work, reader, tools = temp / "work", temp / "reader", temp / "tools"
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(work), PIN], cwd=root, check=True)
            report["originalHarnessSha256"] = duration.overlay(work)
            harness = work / matrix.HARNESS
            shutil.copyfile(HERE / "ResidualProgram.cs", harness / "QualificationProgram.cs")
            shutil.copyfile(HERE / "ResidualTraceBoundary.cs", harness / "ResidualTraceBoundary.cs")
            if paired.git(work, "diff", "--name-only", "HEAD", "--", "src"):
                raise RuntimeError("diagnostic harness modified production")
            report["diagnosticHarnessSha256"] = {p.name: paired.digest(p) for p in sorted(harness.iterdir())}
            publish = work / "qualification-published"
            paired.run(["dotnet", "build", harness / "Qualification.csproj", "-c", "Release",
                        "-p:QualificationFramework=net10.0", "-o", publish, "-m:1", "/nodeReuse:false"],
                       work, out / "build.log", env)
            binary = publish / "SharpLink.Benchmarks.dll"
            if not binary.is_file():
                raise RuntimeError("missing diagnostic executable")
            report["binarySha256"] = {p.name: paired.digest(p) for p in sorted(publish.iterdir()) if p.is_file()}
            save()

            # Reader and collector remain completely outside the benchmark process.
            shutil.copytree(HERE / "reader", reader)
            shutil.copyfile(root / "global.json", reader / "global.json")
            paired.run(["dotnet", "build", "ResidualTrace.csproj", "-c", "Release"],
                       reader, out / "reader-build.log", env)
            reader_dll = reader / "bin/Release/net10.0/ResidualTrace.dll"
            report["readerSha256"] = paired.digest(reader_dll)
            paired.run(["dotnet", "tool", "install", "dotnet-trace", "--tool-path", tools,
                        "--version", TRACE_VERSION], root, out / "trace-install.log", env)
            tool = tools / "dotnet-trace"
            tool_env = dict(env, DOTNET_ROLL_FORWARD="Major")
            paired.run([tool, "--version"], root, out / "trace-version.txt", tool_env)
            save()

            def run_arm(name, total, warmup, post, traced):
                arm = out / name
                arm.mkdir()
                raw = arm / "receipt.json"
                command = ["dotnet", str(binary), "tcp", "128", args.meter, "pending-timed",
                           PIN, str(raw), str(total), str(warmup), str(post)]
                child_env = dict(env)
                trace = arm / "allocation.nettrace"
                if traced:
                    child_env = dict(tool_env, SHARPLINK_R8_RESIDUAL_TRACE="1")
                    command = [tool, "collect", "--profile", "gc-verbose", "--providers",
                               "SharpLink-R8-ResidualAllocation:0xffffffffffffffff:5",
                               "--buffersize", "256", "--show-child-io", "--output", trace, "--"] + command
                duration.host_snapshot(arm, "before")
                try:
                    paired.run(command, work, arm / "run.log", child_env)
                except subprocess.CalledProcessError:
                    print((arm / "run.log").read_text(errors="replace")[-12000:], flush=True)
                    raise
                finally:
                    duration.host_snapshot(arm, "after")
                summary = collect(json.loads(raw.read_text()), args, total, warmup, post, raw, traced)
                if name == "pilot":
                    report["pilot"] = summary
                else:
                    report["arms"][name] = summary
                save()
                print(name, json.dumps({k: summary[k] for k in (
                    "allocationWindows", "firstMinusSecondB", "windowSeconds", "latencyWindowSeconds",
                    "postHeapWarmupTotal", "durationValid", "runtimeWindows")}), flush=True)
                if traced:
                    trace_error = None
                    try:
                        paired.run(["dotnet", reader_dll, trace, raw, arm], work, arm / "reader.log", env)
                    except subprocess.CalledProcessError as error:
                        trace_error = error
                    if not (arm / "summary.json").is_file():
                        raise RuntimeError("missing trace summary") from trace_error
                    trace_report = json.loads((arm / "summary.json").read_text())
                    report["traces"][name] = {"status": trace_report["status"],
                                              "traceSha256": paired.digest(trace)}
                    save()
                    if trace_error is not None:
                        raise RuntimeError("trace reader failed; preserve trace and summary") from trace_error
                    report["traces"][name].update(summarize_trace(trace_report))
                    save()
                    print(name, "sampled-diagnosis", json.dumps(report["traces"][name]), flush=True)
                    # ETLX is derived from retained original nettrace, not unique evidence.
                    (arm / "trace.etlx").unlink(missing_ok=True)
                return summary

            pilot = run_arm("pilot", duration.PILOT_TOTAL, duration.PILOT_WARMUP,
                            duration.PILOT_WARMUP, False)
            total, _, fastest = duration.choose_count([pilot])
            total = max(total, HISTORICAL_TOTAL[args.meter])
            warmup = max(duration.PILOT_WARMUP,
                         math.ceil(total / (8 * duration.ALIGNMENT)) * duration.ALIGNMENT)
            report["plan"] = {"rpcPerWindow": total, "initialWarmup": warmup,
                              "standardPostHeapWarmup": warmup, "longPostHeapWarmup": total,
                              "latencyWarmup": warmup, "fastestPilotQps": fastest,
                              "minimumSeconds": duration.MIN_SECONDS, "targetSeconds": 45,
                              "historicalMinRpc": HISTORICAL_TOTAL[args.meter]}
            save()
            print("frozen-plan", json.dumps(report["plan"]), flush=True)
            errors = {}
            for name, condition, traced in ORDER:
                try:
                    run_arm(name, total, warmup, total if condition == "long" else warmup, traced)
                except Exception as error:
                    errors[name] = repr(error)
                    report["errors"] = errors
                    save()
                    print(name, errors[name], flush=True)
            if all(name in report["arms"] for name in ("standard-1", "standard-2", "long-1", "long-2")):
                report["warmupComparison"] = describe(report["arms"])
                print("warmup-comparison", json.dumps(report["warmupComparison"]), flush=True)
            report["status"] = ("INCOMPLETE_ERROR" if errors else
                                "INCONCLUSIVE_DURATION" if any(not a["durationValid"] for a in report["arms"].values())
                                else "VALID_DIAGNOSTIC_REVIEW_REQUIRED")
            save()
            return 0 if report["status"] == "VALID_DIAGNOSTIC_REVIEW_REQUIRED" else 1
        except Exception as error:
            report["status"], report["error"] = "FAILED_OR_INCOMPLETE", repr(error)
            save()
            raise
        finally:
            if work.exists():
                subprocess.run(["git", "worktree", "remove", "--force", str(work)], cwd=root, check=False)


if __name__ == "__main__":
    self_test()
    if sys.argv[1:] != ["--self-test"]:
        raise SystemExit(main())
