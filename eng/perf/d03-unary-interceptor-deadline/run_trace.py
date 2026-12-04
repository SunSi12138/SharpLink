#!/usr/bin/env python3
"""D03 separate marked allocation-stack evidence; traced bytes and timing never qualify performance."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

import run_paired as paired
BASELINE = paired.R4_BASELINE
paired.MODE = "interceptor"
from run_paired import overlay
TRACE_TOOL_VERSION = "10.0.750501"
HARNESS = (
    Path("test/SharpLink.Benchmarks/RpcAllocationBaselineRunner.cs"),
    Path("test/SharpLink.Benchmarks/RpcAllocationBaselineFixture.cs"),
)
PROJECT = Path("test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj")
BIN = Path("test/SharpLink.Benchmarks/bin/Release/net10.0")
DLL = BIN / "SharpLink.Benchmarks.dll"


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def run(cmd, cwd, log, env):
    with log.open("w") as stream:
        subprocess.run([str(x) for x in cmd], cwd=cwd, env=env, stdout=stream,
                       stderr=subprocess.STDOUT, check=True)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", required=True, type=Path)
    p.add_argument("--meter", choices=("off", "on"), required=True)
    p.add_argument("--mode", choices=("interceptor", "source-interceptor"), default="interceptor")
    args = p.parse_args()
    paired.METER = args.meter
    paired.MODE = args.mode
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASELINE, head) != BASELINE:
        raise RuntimeError("trace requires clean stacked candidate")
    if git(root, "diff", "--name-only", BASELINE, "--", "src").splitlines() != paired.R4_PRODUCT_FILES:
        raise RuntimeError("unexpected stacked product change")
    paired.check_benchmark_inputs(root, BASELINE, head)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    report = {"status": "INCOMPLETE", "baseline": BASELINE,
              "candidate": head, "productCandidate": head,
              "traceToolVersion": TRACE_TOOL_VERSION, "traceEventVersion": "4.0.0",
              "harnessSha256": {str(p): digest(root / p) for p in HARNESS},
              "profile": "pending-timed", "meter": args.meter, "concurrency": 8, "repeats": 2,
              "perWorker": 8192, "arms": {}}

    def save():
        (out / "comparison.json").write_text(json.dumps(report, indent=2) + "\n")

    save()
    if hasattr(os, "sched_getaffinity"):
        cpus = sorted(os.sched_getaffinity(0))[:4]
        os.sched_setaffinity(0, cpus)
        report["affinity"] = cpus
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    if shutil.which("lscpu"):
        run(["lscpu"], root, out / "cpu.txt", env)

    with tempfile.TemporaryDirectory(prefix="d03-trace-") as temp:
        tmp = Path(temp)
        baseline = tmp / "baseline"
        candidate = tmp / "candidate"
        reader = tmp / "reader"
        tools = tmp / "tools"
        subprocess.run(["git", "worktree", "add", "--detach", str(baseline), BASELINE], cwd=root, check=True)
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(candidate), head], cwd=root, check=True)
            normalization = paired.normalize_benchmark_inputs(baseline, candidate, out)
            report["benchmarkNormalization"] = normalization
            if any(digest(baseline / f) != digest(candidate / f) for f in HARNESS):
                raise RuntimeError("measurement input differs")
            for label, directory in (("A", baseline), ("B", candidate)):
                overlay(directory, review_warmup=True)
                expected_paths = paired.expected_overlay_paths(label, normalization)
                if set(git(directory, "diff", "--name-only").splitlines()) != expected_paths:
                    raise RuntimeError("unexpected source modification")
                (out / f"harness-{label}.diff").write_text(
                    git(directory, "diff", "--", *sorted(expected_paths)) + "\n")
            if any(digest(baseline / f) != digest(candidate / f) for f in HARNESS):
                raise RuntimeError("measurement overlay differs")
            report["overlaySha256"] = {str(f): digest(candidate / f) for f in HARNESS}
            # Standalone diagnostic reader and tool packages are outside the repo and
            # are never loaded into either measured product or its benchmark process.
            shutil.copytree(root / "eng/perf/d03-unary-interceptor-deadline/trace-reader", reader)
            shutil.copy2(root / "global.json", reader / "global.json")
            run(["dotnet", "tool", "install", "dotnet-trace", "--tool-path", tools,
                 "--version", TRACE_TOOL_VERSION], root, out / "install-trace.log", env)
            tool = tools / "dotnet-trace"
            tool_env = dict(env, DOTNET_ROLL_FORWARD="Major")
            run([tool, "--version"], root, out / "dotnet-trace-version.txt", tool_env)
            run(["dotnet", "build", "TraceReader.csproj", "-c", "Release"], reader,
                out / "build-trace-reader.log", env)
            reader_dll = reader / "bin/Release/net10.0/TraceReader.dll"
            report["readerSha256"] = digest(reader_dll)

            for label, directory in (("A", baseline), ("B", candidate)):
                arm = out / label
                arm.mkdir()
                run(["dotnet", "build", PROJECT, "-c", "Release", "-m:1", "/nodeReuse:false"],
                    directory, arm / "build.log", env)
                binary_hashes = {p.name: digest(p) for p in (directory / BIN).glob("SharpLink*.dll")}
                if "SharpLink.Server.dll" not in binary_hashes:
                    raise RuntimeError("missing server binary")
                arm_record = {"binarySha256": binary_hashes, "status": "INCOMPLETE"}
                report["arms"][label] = arm_record
                save()
                raw = arm / "pending-timed.nettrace"
                receipt = arm / "trace-receipt.json"
                run([tool, "collect", "--profile", "gc-verbose", "--providers",
                     "SharpLink-M01-Allocation:0xffffffffffffffff:5", "--buffersize", "256",
                     "--show-child-io", "--output", raw, "--", "dotnet", DLL,
                     "--rpc-allocation-baseline", "--profile", "pending-timed",
                     "--concurrency", "8", "--per-worker", "8192", "--repeats", "2",
                     "--meter", args.meter, "--trace-only", "--output", receipt], directory, arm / "collect.log", tool_env)
                if not raw.exists() or not receipt.exists():
                    raise RuntimeError(f"{label} missing trace or correctness receipt")
                arm_record["traceSha256"] = digest(raw)
                arm_record["receiptSha256"] = digest(receipt)
                actual = json.loads(receipt.read_text())
                if (actual["receipt"] != "PASS" or not actual["traceOnly"] or not actual["runtimePatch"].startswith("10.")
                        or actual["interceptorExperimentMode"] != args.mode or actual["meterMode"] != args.meter):
                    raise RuntimeError(f"{label} trace child did not produce a .NET 10 valid receipt")
                reader_error = None
                try:
                    run(["dotnet", reader_dll, raw, receipt, arm], directory, arm / "reader.log", env)
                except subprocess.CalledProcessError as exc:
                    reader_error = exc
                # Preserve and print the actual summary even on an invalid receipt.
                summary_path = arm / "summary.json"
                if not summary_path.exists():
                    raise RuntimeError(f"{label} trace reader did not write a summary; see reader.log") from reader_error
                result = json.loads(summary_path.read_text())
                arm_record["status"] = result["status"]
                arm_record["summary"] = result
                save()
                print(label, json.dumps({k: result[k] for k in ("status", "eventsLost", "actualMarkers",
                    "markerComplete", "warmupAllocationTicks", "measuredRpcOperations", "rpcTicks",
                    "rpcTicksWithoutStack", "categories", "types")}), flush=True)
                if reader_error is not None or result["rpcTicksWithoutStack"] != 0 or result["status"] not in (
                        "DIAGNOSTIC_VALID_NOT_EXACT_BYTES", "DIAGNOSTIC_VALID_NO_RPC_TICKS"):
                    raise RuntimeError(f"{label} trace is incomplete; see persisted summary") from reader_error
                if label == "A" and not any(
                        t["category"] == "ordinary-system-deadline-observer" for t in result["types"]):
                    raise RuntimeError("R4 baseline did not observe the targeted ordinary observer box")
                if any(t["category"] in ("value-task-as-task", "deadline-wait-proxy",
                                         "deadline-when-any", "absolute-deadline-signal")
                       for t in result["types"]):
                    raise RuntimeError("the System clock direct rendezvous regressed to the older wait path")
            report["status"] = "DIAGNOSTIC_VALID_NOT_EXACT_BYTES"
            save()
            return 0
        finally:
            for directory in (candidate, baseline):
                subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
