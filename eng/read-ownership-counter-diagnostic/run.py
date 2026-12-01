#!/usr/bin/env python3
"""Bounded diagnostic; preserve every failed observation and never retry until green.

Build the original 1bf57e7b unit project once, then use the failing gate's
dotnet test --project ... -c Release --no-build entrypoint under default GC and
nonconcurrent GC. No runtime/test source overlay is applied.
An ordered direct-method probe is supplemental and does not replace TUnit runs.
"""

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import signal
import subprocess
import sys
import time
import traceback

PINNED_SOURCE = "1bf57e7bead3c4c3d102d39fc75786b3dc0cbc5f"
SOURCE_DIR = Path("eng/read-ownership-counter-diagnostic")
WORKFLOW = Path(".github/workflows/read-ownership-counter-diagnostic.yml")
UNIT_PROJECT = Path("test/SharpLink.UnitTests/SharpLink.UnitTests.csproj")
UNIT_BIN = UNIT_PROJECT.parent / "bin/Release/net10.0"
FOCUSED = "/*/*/ReadOwnershipPipeReaderLifetimeTests/*SuspensionsShouldNotAllocateAfterWarmup"
ALLOWED_CHANGES = {
    str(WORKFLOW), *(str(SOURCE_DIR / name) for name in
                    ("run.py", "CounterProbe.csproj", "Program.cs"))
}
ENV_KEYS = (
    "DOTNET_gcConcurrent", "COMPlus_gcConcurrent", "DOTNET_gcServer", "COMPlus_gcServer",
    "DOTNET_TieredCompilation", "DOTNET_ReadyToRun", "CORECLR_ENABLE_PROFILING",
    "TUNIT_MAX_PARALLEL_TESTS", "TESTINGPLATFORM_TELEMETRY_OPTOUT",
)


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def binary_identity(directory):
    return {str(path.relative_to(directory)): sha256(path)
            for path in sorted(directory.rglob("*"))
            if path.is_file() and path.suffix in (".dll", ".pdb", ".json")
            and "TestResults" not in path.relative_to(directory).parts}


def tunit_counts(text):
    clean = re.sub(r"\x1b\[[0-9;]*m", "", text)
    result = {}
    for key in ("total", "failed", "succeeded", "skipped"):
        matches = re.findall(r"\b" + key + r":\s*(\d+)\b", clean)
        result[key] = int(matches[-1]) if matches else (0 if key == "failed" else None)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--budget-seconds", type=int, default=720)
    args = parser.parse_args()
    repo, out = Path.cwd(), args.out.resolve()
    out.mkdir(parents=True, exist_ok=False)
    started = time.monotonic()
    deadline = started + args.budget_seconds
    manifest = {
        "status": "collecting", "diagnosticOnly": True,
        "diagnosticRevision": 2,
        "pinnedSourceSha": PINNED_SOURCE,
        "sourceAndAssertionsModified": False,
        "host": {"platform": platform.platform(), "python": sys.version},
        "inheritedEnvironment": {key: os.environ.get(key) for key in ENV_KEYS},
        "plannedTUnitObservations": 8,
        "plannedGcModes": ["default", "nonconcurrent"],
        "tunitEntrypoint": ["dotnet", "test", "--project", str(UNIT_PROJECT), "-c", "Release", "--no-build"],
        "entrypointDifferenceFromFirstRun": {
            "previousRunId": 46550025856,
            "previous": "dotnet exec <unit DLL> --results-directory <per-observation directory>",
            "current": "dotnet test --project <unit project> -c Release --no-build; no results-directory argument",
            "reportHandling": "Archive default TestResults after each run, then remove the archived directory before the next TUnit run.",
            "unchanged": "One unit build, fixed original source/assertions, same-DLL identity checks, GC arms, repetitions, controls and ordered helper."
        },
        "runs": [], "harnessErrors": [],
        "limitations": [
            "Fixed diagnostic executions, not retries of failed product gates.",
            "Nonconcurrent GC is a diagnostic arm; production GC configuration is unchanged.",
            "Direct public-method sequence bypasses TUnit hooks and does not replace the full suite.",
            "Ordered-probe envelope counters are broader than the unchanged inner allocation assertion.",
            "Passing these runs does not retrospectively identify the cause of prior 98,352-byte failures.",
        ],
    }
    rows = manifest["runs"]
    last_default_archive = None

    def save():
        manifest["elapsedSeconds"] = round(time.monotonic() - started, 3)
        (out / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")

    def execute(name, command, mode=None, expected_count=None, timeout=150, kind="observation"):
        nonlocal last_default_archive
        folder = out / name
        folder.mkdir(parents=True)
        environment = dict(os.environ)
        if mode is not None:
            environment.pop("DOTNET_gcConcurrent", None)
            environment.pop("COMPlus_gcConcurrent", None)
            if mode == "nonconcurrent":
                environment["DOTNET_gcConcurrent"] = "0"
        row = {
            "name": name, "kind": kind, "command": command,
            "gcMode": mode, "environment": {key: environment.get(key) for key in ENV_KEYS},
            "expectedCount": expected_count, "exitCode": None,
            "timedOut": False, "status": "planned", "startEpochSeconds": time.time(),
        }
        rows.append(row)
        save()
        remaining = deadline - time.monotonic()
        if remaining <= 1:
            row["status"] = "not-run-budget-exhausted"
            save()
            return row
        default_reports = repo / UNIT_BIN / "TestResults"
        if kind == "tunit":
            row["entrypoint"] = "dotnet test --project -c Release --no-build"
            if default_reports.exists():
                # Every previous TUnit run was copied below before it returned.
                # Preserve any first-run preexisting reports before removing them too.
                if last_default_archive is None:
                    last_default_archive = out / "preexisting-default-path-reports"
                    shutil.copytree(default_reports, last_default_archive)
                row["previousDefaultReportsArchive"] = str(last_default_archive.relative_to(out))
                shutil.rmtree(default_reports)
            row["defaultResultsAbsentBeforeRun"] = not default_reports.exists()
        row["status"] = "running"
        save()
        began = time.monotonic()
        with (folder / "stdout-stderr.log").open("w") as log:
            process = subprocess.Popen(command, cwd=repo, env=environment,
                                       stdout=log, stderr=subprocess.STDOUT,
                                       start_new_session=True)
            try:
                row["exitCode"] = process.wait(timeout=min(timeout, remaining))
            except subprocess.TimeoutExpired:
                row["timedOut"] = True
                os.killpg(process.pid, signal.SIGKILL)
                process.wait()
                row["exitCode"] = 124
        row["elapsedSeconds"] = round(time.monotonic() - began, 3)
        row["status"] = "finished"
        row["logSha256"] = sha256(folder / "stdout-stderr.log")
        content = (folder / "stdout-stderr.log").read_text(errors="replace")
        if expected_count is not None:
            counts = tunit_counts(content)
            row["tunitCounts"] = counts
            row["censusMatches"] = (
                counts["total"] == expected_count and counts["skipped"] == 0
                and isinstance(counts["succeeded"], int)
                and counts["succeeded"] + counts["failed"] == expected_count
            )
            if not row["censusMatches"]:
                manifest["harnessErrors"].append(name + ": incomplete or unexpected TUnit census")
        # Each archive contains only this execution's newly produced default reports.
        if kind == "tunit" and default_reports.exists():
            last_default_archive = folder / "default-path-reports"
            shutil.copytree(default_reports, last_default_archive)
            row["defaultReportsArchive"] = str(last_default_archive.relative_to(out))
        save()
        print(json.dumps({key: row[key] for key in
                          ("name", "gcMode", "exitCode", "timedOut", "elapsedSeconds")}), flush=True)
        return row

    def require(name, command, timeout=150):
        row = execute(name, command, timeout=timeout, kind="preparation")
        if row["exitCode"] != 0:
            raise RuntimeError("Preparation failed; evidence retained: " + name)

    try:
        save()
        manifest["checkoutSha"] = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], text=True).strip()
        changes = subprocess.check_output(
            ["git", "diff", "--name-only", PINNED_SOURCE, "--"], text=True).splitlines()
        manifest["changedPathsFromPinnedSource"] = changes
        if set(changes) - ALLOWED_CHANGES:
            raise RuntimeError("Diagnostic checkout differs from pinned product/test source: "
                               + repr(sorted(set(changes) - ALLOWED_CHANGES)))
        dirty = subprocess.check_output(
            ["git", "status", "--porcelain", "--untracked-files=no"], text=True)
        if dirty:
            raise RuntimeError("Tracked checkout must be clean before building the fixed diagnostic.")
        manifest["sourceSha256"] = {
            str(path): sha256(repo / path)
            for path in [WORKFLOW, *(SOURCE_DIR / name for name in
                                    ("run.py", "CounterProbe.csproj", "Program.cs")),
                         Path("global.json"), Path("Directory.Build.props"),
                         Path("Directory.Packages.props"), UNIT_PROJECT,
                         Path("test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs"),
                         Path("test/SharpLink.UnitTests/Runtime/PooledAsyncStreamDispatcherSharedSegmentCacheTests.cs")]
        }
        (out / "diagnostic.patch").write_text(subprocess.check_output(
            ["git", "diff", PINNED_SOURCE, "--"], text=True))
        save()
        require("dotnet-info", ["dotnet", "--info"], timeout=30)
        require("build-unit-once", ["dotnet", "build", str(UNIT_PROJECT), "-c", "Release", "-v", "minimal"], timeout=240)
        unit_directory = repo / UNIT_BIN
        unit_dll = unit_directory / "SharpLink.UnitTests.dll"
        unit_config = unit_directory / "SharpLink.UnitTests.runtimeconfig.json"
        unit_deps = unit_directory / "SharpLink.UnitTests.deps.json"
        manifest["unitBinariesBefore"] = binary_identity(unit_directory)
        (out / "unit.runtimeconfig.json").write_bytes(unit_config.read_bytes())
        (out / "unit.deps.json").write_bytes(unit_deps.read_bytes())
        require("build-control-probe", ["dotnet", "build", str(SOURCE_DIR / "CounterProbe.csproj"),
                                       "-c", "Release", "-v", "minimal"], timeout=120)
        probe = repo / SOURCE_DIR / "bin/Release/net10.0/CounterProbe.dll"
        manifest["probeBinaries"] = binary_identity(probe.parent)
        save()
        # Use the unit application's exact runtime configuration for the helper too.
        probe_command = ["dotnet", "exec", "--runtimeconfig", str(unit_config),
                         "--depsfile", str(unit_deps), str(probe)]
        for mode in ("default", "nonconcurrent"):
            execute("controls-" + mode, probe_command + ["controls"], mode, timeout=30)
            execute("ordered-" + mode, probe_command + ["ordered", str(unit_dll)], mode, timeout=60)
        # Two observations of each scope/mode; reverse the mode order in round 2.
        for repetition, modes in enumerate((("default", "nonconcurrent"), ("nonconcurrent", "default"))):
            for mode in modes:
                for scope, count in (("focused", 2), ("full", 2312)):
                    name = f"{scope}-{mode}-r{repetition}"
                    command = ["dotnet", "test", "--project", str(UNIT_PROJECT), "-c", "Release", "--no-build"]
                    if scope == "focused":
                        command.extend(("--treenode-filter", FOCUSED))
                    execute(name, command, mode, expected_count=count,
                            timeout=60 if scope == "focused" else 150, kind="tunit")
        manifest["unitBinariesAfter"] = binary_identity(unit_directory)
        manifest["sameUnitBinariesThroughout"] = manifest["unitBinariesBefore"] == manifest["unitBinariesAfter"]
        if not manifest["sameUnitBinariesThroughout"]:
            manifest["harnessErrors"].append("Unit application binaries changed after the single build")
        unfinished = [row["name"] for row in rows if row["status"] != "finished" or row["timedOut"]]
        manifest["unfinishedObservations"] = unfinished
        failed = [row["name"] for row in rows if row["kind"] != "preparation" and
                  (row["exitCode"] not in (None, 0) or row.get("tunitCounts", {}).get("failed", 0) != 0)]
        manifest["failedObservations"] = failed
        manifest["status"] = ("incomplete" if unfinished or manifest["harnessErrors"] else
                              "completed-with-observed-failures" if failed else "completed-no-failures-observed")
    except Exception as exception:
        manifest["status"] = "incomplete"
        manifest["harnessErrors"].append(str(exception))
        (out / "collector-error.txt").write_text(traceback.format_exc())
    finally:
        save()
        manifest["artifactFileSha256"] = {
            str(path.relative_to(out)): sha256(path)
            for path in sorted(out.rglob("*")) if path.is_file() and path.name != "manifest.json"
        }
        save()
        summary = ["# Read ownership counter diagnostic", "", "Status: **" + manifest["status"] + "**", "",
                   "All executions are diagnostic observations. Failed runs are retained and cause a nonzero collector exit.",
                   "No assertion thresholds, production GC settings, or fixture source were changed.", "",
                   "| Observation | GC mode | Exit | TUnit counts |", "| --- | --- | ---: | --- |"]
        for row in rows:
            summary.append(f"| {row['name']} | {row['gcMode'] or 'inherited'} | {row['exitCode']} | {json.dumps(row.get('tunitCounts', {}))} |")
        summary.extend(("", "No retry-until-pass selection or noise subtraction was used.", ""))
        summary_text = "\n".join(summary)
        (out / "summary.md").write_text(summary_text)
        if os.environ.get("GITHUB_STEP_SUMMARY"):
            with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as handle:
                handle.write(summary_text)
    return 0 if manifest["status"] == "completed-no-failures-observed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
