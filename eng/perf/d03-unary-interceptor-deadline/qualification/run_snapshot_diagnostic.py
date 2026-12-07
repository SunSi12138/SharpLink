#!/usr/bin/env python3
"""Fixed full-suite diagnostic; do not turn a later pass into a root-cause claim."""
import argparse
import json
import os
import re
import shutil
from pathlib import Path
import subprocess
import tempfile

PIN = "213a4fce10d20f5b0af06127633b816e22d96bbb"
UNIT = Path("test/SharpLink.UnitTests/SharpLink.UnitTests.csproj")
DLL = Path("test/SharpLink.UnitTests/bin/Release/net10.0/SharpLink.UnitTests.dll")
READER = Path("eng/perf/d03-unary-interceptor-deadline/qualification/read-trace/ReadTrace.csproj")

def run(cmd, cwd, log, env):
    with log.open("w") as stream:
        return subprocess.run([str(x) for x in cmd], cwd=cwd, env=env, stdout=stream,
                              stderr=subprocess.STDOUT, check=False).returncode

EXPECTED_TESTS = 2408

def test_receipt(log):
    # A tracer can return a different exit code from the actual child.
    # Keep the raw child summary independently and fail closed on omissions.
    content = re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", log.read_text(errors="replace"))
    result = {}
    for key in ("total", "failed", "succeeded", "skipped"):
        values = re.findall(r"^\s*" + key + r":\s*(\d+)\s*$", content, re.M)
        if not values:
            return None
        result[key] = int(values[-1])
    return result

def complete(receipt):
    return receipt == dict(total=EXPECTED_TESTS, failed=0, succeeded=EXPECTED_TESTS, skipped=0)

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--tier", choices=("0", "1"), help="Run one fixed tier lane independently")
    args = p.parse_args()
    tiers = (args.tier,) if args.tier is not None else ("1", "0")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    root = Path(subprocess.check_output(["git", "rev-parse", "--show-toplevel"], text=True).strip())
    head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    if subprocess.check_output(["git", "diff", "--name-only", PIN, "HEAD", "--", "src"], cwd=root, text=True).strip():
        raise RuntimeError("qualification must not change R8 product")
    env = dict(os.environ, TESTINGPLATFORM_TELEMETRY_OPTOUT="1", TUNIT_MAX_PARALLEL_TESTS="8",
               SHARPLINK_READ_ALLOCATION_DIAGNOSTIC="1")
    report = {"candidate": head, "product": PIN, "tiers": tiers, "runs": [], "status": "INCOMPLETE"}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    if run(["dotnet", "build", UNIT, "-c", "Release"], root, out / "build.log", env):
        return 1
    if run(["dotnet", "--info"], root, out / "runtime.txt", env):
        return 1
    # Never stop after the first successful repetition. Run both tier modes,
    # keep all raw outcomes, including failed full suites.
    failed = False
    for tier in tiers:
        for index in range(4):
            name = f"full-tier{tier}-{index}"
            log = out / (name + ".log")
            code = run(["dotnet", DLL], root, log, dict(env, DOTNET_TieredCompilation=tier))
            receipt = test_receipt(log)
            row = {"name": name, "exit": code, "tests": receipt}
            report["runs"].append(row)
            failed |= code != 0 or not complete(receipt)
            save()
            print(json.dumps(row), flush=True)
    with tempfile.TemporaryDirectory(prefix="read-alloc-trace-") as tmp:
        tool = Path(tmp) / "dotnet-trace"
        tool_env = dict(env, DOTNET_ROLL_FORWARD="Major")
        if run(["dotnet", "tool", "install", "dotnet-trace", "--tool-path", tmp,
                "--version", "10.0.750501"], root, out / "install.log", env):
            return 1
        reader = Path(tmp) / "reader"
        shutil.copytree(root / READER.parent, reader)
        shutil.copyfile(root / "global.json", reader / "global.json")
        if run(["dotnet", "build", READER.name, "-c", "Release"], reader, out / "reader-build.log", env):
            return 1
        # One trace per tier mode on the actual full suite, not merely a new
        # reduced repro. The exit code of the traced suite is preserved too.
        for tier in tiers:
            trace = out / f"full-tier{tier}.nettrace"
            code = run([tool, "collect", "--profile", "gc-verbose", "--providers",
                        "SharpLink-ReadAllocationDiagnostic:0xffffffffffffffff:5",
                        "--buffersize", "256", "--show-child-io", "--output", trace, "--",
                        "dotnet", DLL], root, out / f"trace-tier{tier}.log",
                       dict(tool_env, DOTNET_TieredCompilation=tier))
            receipt = test_receipt(out / f"trace-tier{tier}.log")
            row = {"name": f"trace-tier{tier}", "exit": code, "tests": receipt}
            report["runs"].append(row)
            failed |= code != 0 or not complete(receipt)
            if trace.is_file():
                summary = out / f"trace-tier{tier}.json"
                reader_code = run(["dotnet", reader / "bin/Release/net10.0/ReadTrace.dll",
                                   trace, summary], root, out / f"reader-tier{tier}.log", env)
                row["readerExit"] = reader_code
                failed |= reader_code != 0
                if summary.is_file():
                    result = json.loads(summary.read_text())
                    row["status"] = result["status"]
                    failed |= result["status"] != "NO_REPRODUCTION_NOT_ROOT_CAUSE"
                else:
                    failed = True
                    row["status"] = "MISSING_TRACE_RECEIPT"
            else:
                failed = True
                row["status"] = "MISSING_TRACE"
            save()
            print(json.dumps(row), flush=True)
    report["status"] = "FAILED_OR_INCONCLUSIVE" if failed else "NO_REPRODUCTION_ROOT_CAUSE_OPEN"
    save()
    return 1 if failed else 0

if __name__ == "__main__":
    raise SystemExit(main())
