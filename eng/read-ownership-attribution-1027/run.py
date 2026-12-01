#!/usr/bin/env python3
"""Bounded source-pinned attribution run; original failures remain failures."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import time

SUBJECT = "2b903b533a70012b1bf25521798b026b863d025f"
SAMPLES = "3810558800760fc39282cc939bac645735514209"
TEST = "test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs"
PROJECT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
METHODS = [
    "SuccessfulSuspensionsShouldNotAllocateAfterWarmup",
    "RegisteredConsumerSuspensionsShouldNotAllocateAfterWarmup",
]

def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", required=True)
    parser.add_argument("--profile-only", action="store_true",
                        help="Follow-up capture of both windows; baseline remains run 46595706386")
    parser.add_argument("--product", help="Existing exact-SHA local product checkout")
    parser.add_argument("--direct-local", action="store_true",
                        help="Local helper validation only; cannot establish normal dotnet test equivalence")
    args = parser.parse_args()
    tools = Path(__file__).resolve().parent
    repo = Path.cwd()
    out = Path(args.out).resolve()
    out.mkdir(parents=True, exist_ok=True)
    temp = Path(os.environ.get("RUNNER_TEMP", out / "temp")) / "sharplink-1027-attribution"
    temp.mkdir(parents=True, exist_ok=True)
    calls = []
    env = os.environ.copy()
    if any(key in env for key in ("DOTNET_gcConcurrent", "COMPlus_gcConcurrent",
                                  "DOTNET_gcServer", "COMPlus_gcServer",
                                  "DOTNET_TieredCompilation", "COMPlus_TieredCompilation")):
        raise RuntimeError("Refusing an inherited GC/JIT override in this attribution run")

    def run(name, command, cwd, overrides=None, timeout=600):
        run_env = env.copy()
        if overrides:
            run_env.update(overrides)
        stdout = out / (name + ".log")
        start = time.time()
        with stdout.open("w") as log:
            process = subprocess.Popen(command, cwd=cwd, env=run_env, stdout=log,
                                       stderr=subprocess.STDOUT, start_new_session=True)
            try:
                code, timed_out = process.wait(timeout=timeout), False
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait()
                code, timed_out = 124, True
        calls.append({"name": name, "command": list(map(str, command)), "cwd": str(cwd),
                      "startEpochSeconds": start, "elapsedSeconds": time.time()-start,
                      "exitCode": code, "timedOut": timed_out,
                      "logSha256": digest(stdout)})
        (out / "exits.json").write_text(json.dumps(calls, indent=2))
        print(name, "exit", code, flush=True)
        if timed_out:
            raise RuntimeError(name + " timed out; process group stopped and failure retained")
        return code

    def require(name, command, cwd, **kw):
        if run(name, command, cwd, **kw):
            raise RuntimeError(name + " failed; original log retained")

    def report_copy(binary, label):
        results = binary / "TestResults"
        if results.exists():
            shutil.copytree(results, out / label, dirs_exist_ok=True)
            shutil.rmtree(results)  # Already archived; prevent this run from overwriting another.
        hashes = {path.name: digest(path) for path in binary.iterdir()
                  if path.is_file() and path.suffix in (".dll", ".pdb", ".json")}
        (out / (label + "-binaries.json")).write_text(json.dumps(hashes, indent=2))
        reports = list((out / label).glob("*.tunit-report.json")) if (out / label).exists() else []
        if len(reports) != 1:
            raise RuntimeError(label + " missing unambiguous TUnit report")
        summary = json.loads(reports[0].read_text())["summary"]
        expected = 2 if args.direct_local else 2311
        if summary["total"] != expected or any(summary.get(k, 0) for k in ("skipped", "cancelled", "timedOut")):
            raise RuntimeError(label + " unexpected complete-suite census: " + repr(summary))
        (out / (label + "-summary.json")).write_text(json.dumps(summary, indent=2))

    original = None
    diagnostic = None
    valid = None
    try:
        require("dotnet-info", ["dotnet", "--info"], repo)
        if args.product:
            product = Path(args.product).resolve()
        else:
            require("fetch-subject", ["git", "fetch", "--no-tags", "--depth=1", "origin", SUBJECT], repo)
            product = temp / "product"
            require("worktree-subject", ["git", "worktree", "add", "--detach", str(product), SUBJECT], repo)
        actual = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=product, text=True).strip()
        if actual != SUBJECT:
            raise RuntimeError("Unexpected subject SHA")
        pristine_test = (product / TEST).read_bytes()
        if pristine_test != subprocess.check_output(["git", "show", SUBJECT + ":" + TEST], cwd=product):
            raise RuntimeError("Existing product checkout does not contain the pristine original test")
        (out / "original-test.cs").write_bytes(pristine_test)
        src_before = subprocess.check_output(["git", "ls-tree", "-r", "HEAD", "src"], cwd=product)
        (out / "product-tree.txt").write_bytes(src_before)
        (out / "provenance.json").write_text(json.dumps({
            "subjectSha": SUBJECT,
            "toolSourceSha": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip(),
            "originalTestSha256": digest(product / TEST),
            "testParallelism": env.get("TUNIT_MAX_PARALLEL_TESTS"),
            "diagnosticOnly": True,
            "directLocal": args.direct_local,
            "originalGcAssertionsIterationsUnchanged": True,
            "fixedBudget": {"originalFull": 0 if args.profile_only else 1, "profiledFull": 1},
            "previousOriginalFullRun": 46595706386 if args.profile_only else None,
            "profiledWindows": 2,
            "gcAndJitOverrides": {},
            "samplesSha": SAMPLES
        }, indent=2))
        require("build-original", ["dotnet", "build", PROJECT, "-c", "Release", "-v", "minimal"], product)
        binary = product / "test/SharpLink.UnitTests/bin/Release/net10.0"
        command = ["dotnet", "test", "--project", PROJECT, "-c", "Release", "--no-build"]
        if args.direct_local:
            command = ["dotnet", str(binary / "SharpLink.UnitTests.dll"), "--treenode-filter",
                       "/*/*/ReadOwnershipPipeReaderLifetimeTests/*ShouldNotAllocateAfterWarmup"]
        if not args.profile_only:
            original = run("original-full" if not args.direct_local else "original-focused-direct",
                           command, product, timeout=600)
            report_copy(binary, "original-TestResults")

        samples = temp / "dotnet-samples"
        require("samples-init", ["git", "init", str(samples)], repo)
        require("samples-remote", ["git", "remote", "add", "origin", "https://github.com/dotnet/samples.git"], samples)
        require("samples-fetch", ["git", "fetch", "--no-tags", "--depth=1", "origin", SAMPLES], samples)
        require("samples-checkout", ["git", "checkout", "--detach", "FETCH_HEAD"], samples)
        native = temp / "native"
        native.mkdir(exist_ok=True)
        common = samples / "core/profiling/common"
        require("generate-callbacks", ["python3", str(tools/"generate_callbacks.py"),
                                     str(samples/"core/profiling/eventpipe/src/EventPipeProfiler.h"),
                                     str(native/"Callbacks.h")], repo)
        so = native / "libSharpLinkAllocationProfiler.so"
        require("build-profiler", ["g++", "-std=c++17", "-O2", "-shared", "-fPIC", "-pthread",
                                  "-DBIT64", "-DPAL_STDCPP_COMPAT", "-DPLATFORM_UNIX", "-DHOST_64BIT",
                                  "-D__cdecl=", "-I"+str(native), "-I"+str(common),
                                  "-I"+str(common/"sdk"), "-I"+str(common/"unix"),
                                  str(tools/"Profiler.cpp"), str(common/"guids.cpp"), "-o", str(so)], repo)
        shutil.copyfile(so, out / so.name)
        text = pristine_test.decode()
        for method in METHODS:
            old = "    public void " + method + "()\n    {"
            new = old + "\n        AllocationAttribution.Prepare();"
            if text.count(old) != 1:
                raise RuntimeError("Original method anchor mismatch: " + method)
            text = text.replace(old, new, 1)
        counter_anchor = "        var before = GC.GetAllocatedBytesForCurrentThread();"
        if text.count(counter_anchor) != 2:
            raise RuntimeError("Counter anchors changed")
        for method in METHODS:
            start = text.index("    public void " + method + "()")
            index = text.index(counter_anchor, start)
            text = text[:index] + '        var captureAllocation = AllocationAttribution.Begin(nameof(' + method + '));\n' + text[index:]
        after = "        var gen2After = GC.CollectionCount(2);"
        if text.count(after) != 2:
            raise RuntimeError("Gen2 anchors changed")
        text = text.replace(after, after + "\n        AllocationAttribution.Finish(captureAllocation, allocated, gen2Before, gen2After);")
        (product / TEST).write_text(text)
        helper_target = product / "test/SharpLink.UnitTests/Runtime/AllocationAttribution.cs"
        shutil.copyfile(tools/"AllocationAttribution.cs", helper_target)
        (out / "test-marker-overlay.patch").write_bytes(subprocess.check_output(["git", "diff", "--", TEST], cwd=product))
        shutil.copyfile(helper_target, out / "AllocationAttribution.cs")
        if subprocess.check_output(["git", "diff", "--", "src"], cwd=product):
            raise RuntimeError("Production sources unexpectedly changed")
        for line in pristine_test.decode().splitlines():
            if "Ensure(" in line or "GC.Collect(" in line or "GC.WaitForPendingFinalizers(" in line:
                if text.count(line) != pristine_test.decode().count(line):
                    raise RuntimeError("An original assertion or GC call changed")
        require("build-profiled-tests", ["dotnet", "build", PROJECT, "-c", "Release", "-v", "minimal"], product)
        profiler_env = {
            "CORECLR_ENABLE_PROFILING": "1",
            "CORECLR_PROFILER": "{32B7EF07-25E8-4AC7-B011-9A4321D702C8}",
            "CORECLR_PROFILER_PATH": str(so),
            "RELAYER_ALLOCATION_PROFILER": str(so),
            "RELAYER_ALLOCATION_OUTPUT": str(out/"objects.jsonl"),
            "RELAYER_ALLOCATION_STACKS": str(out/"stacks.jsonl"),
            "RELAYER_ALLOCATION_MULTI_REGION": "1",
            "SHARPLINK_ATTRIBUTION_WINDOW": str(out/"window.json")
        }
        diagnostic = run("profiled-full" if not args.direct_local else "profiled-focused-direct",
                         command, product, overrides=profiler_env, timeout=600)
        report_copy(binary, "profiled-TestResults")
        validations = []
        for region in (1, 2):
            suffix = ".region" + str(region)
            validations.append(run("verify-profile-region" + str(region),
                                   ["python3", str(tools/"verify_report.py"),
                                    str(out/("objects.jsonl"+suffix)), str(out/("stacks.jsonl"+suffix)),
                                    "--windows", "3", "--window-metadata", str(out/("window.json"+suffix))], repo))
        valid = max(validations)
        status = "completed-with-observed-failures" if original or diagnostic else "completed-without-observed-test-failure"
        if valid:
            status = "profile-invalid"
        (out/"result.json").write_text(json.dumps({"status":status,"originalExit":original,
              "profiledExit":diagnostic,"validationExit":valid,"noRetries":True},indent=2))
    except Exception as error:
        (out/"result.json").write_text(json.dumps({"status":"collector-failed","error":repr(error),
              "originalExit":original,"profiledExit":diagnostic,"validationExit":valid,"noRetries":True},indent=2))
        raise
    return 1 if original or diagnostic or valid else 0

if __name__ == "__main__":
    sys.exit(main())

