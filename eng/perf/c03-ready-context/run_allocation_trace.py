#!/usr/bin/env python3
"""Separate allocation-stack evidence for explicit-context ready handler. Never use traced QPS or bytes for qualification."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

BASELINE = "7aa4a5953a2c476c97d236092cc5d162bb132de8"
PRODUCT_CANDIDATE = "cf0e0d085676bdc63581c29c5792c4e85c9e50ae"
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
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    if git(root, "status", "--porcelain") or git(root, "diff", "--name-only", PRODUCT_CANDIDATE,
            "--", "src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json"):
        raise RuntimeError("trace requires unchanged candidate product and benchmark")
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    report = {"status": "INCOMPLETE", "baseline": BASELINE,
              "candidate": git(root, "rev-parse", "HEAD"), "productCandidate": PRODUCT_CANDIDATE,
              "traceToolVersion": TRACE_TOOL_VERSION, "traceEventVersion": "4.0.0",
              "harnessSha256": {str(p): digest(root / p) for p in HARNESS},
              "profile": "pending-timed", "concurrency": 8, "repeats": 2,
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

    with tempfile.TemporaryDirectory(prefix="c03-trace-") as temp:
        tmp = Path(temp)
        baseline = tmp / "baseline"
        reader = tmp / "reader"
        tools = tmp / "tools"
        subprocess.run(["git", "worktree", "add", "--detach", str(baseline), BASELINE], cwd=root, check=True)
        try:
            runner, fixture = HARNESS
            expected = (baseline / runner).read_text().replace("perWorker is < 128 or > 8192", "perWorker is < 128 or > 32768").replace("per-worker 128–8192", "per-worker 128–32768")
            if expected != (root / runner).read_text() or digest(root / fixture) != digest(baseline / fixture):
                raise RuntimeError("unexpected measurement fixture or runner change")
            shutil.copy2(root / runner, baseline / runner)
            if git(baseline, "diff", "--name-only").splitlines() != [str(runner)]:
                raise RuntimeError("unexpected baseline source modification")
            (out / "baseline-harness.diff").write_text(
                git(baseline, "diff", "--", *(str(f) for f in HARNESS)) + "\n")
            # Standalone diagnostic reader and tool packages are outside the repo and
            # are never loaded into either measured product or its benchmark process.
            shutil.copytree(root / "eng/perf/c03-ready-context/trace-reader", reader)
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

            for label, directory in (("A", baseline), ("B", root)):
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
                     "--trace-only", "--output", receipt], directory, arm / "collect.log", tool_env)
                if not raw.exists() or not receipt.exists():
                    raise RuntimeError(f"{label} missing trace or correctness receipt")
                arm_record["traceSha256"] = digest(raw)
                arm_record["receiptSha256"] = digest(receipt)
                actual = json.loads(receipt.read_text())
                if actual["receipt"] != "PASS" or not actual["traceOnly"] or not actual["runtimePatch"].startswith("10."):
                    raise RuntimeError(f"{label} trace child did not produce a .NET 10 valid receipt")
                run(["dotnet", reader_dll, raw, receipt, arm], directory, arm / "reader.log", env)
                result = json.loads((arm / "summary.json").read_text())
                if result["status"] != "DIAGNOSTIC_VALID_NOT_EXACT_BYTES":
                    raise RuntimeError(f"{label} trace is incomplete")
                arm_record["status"] = result["status"]
                arm_record["summary"] = result
                save()
                print(label, json.dumps({k: result[k] for k in ("eventsLost", "actualMarkers",
                    "measuredRpcOperations", "rpcTicks", "rpcTicksWithoutStack", "categories")}), flush=True)
            report["status"] = "DIAGNOSTIC_VALID_NOT_EXACT_BYTES"
            save()
            return 0
        finally:
            subprocess.run(["git", "worktree", "remove", "--force", str(baseline)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
