#!/usr/bin/env python3
"""Reconcile Release Gate's independent MTP discovery with native TUnit reports."""

import argparse
from collections import Counter
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess

SUITES = {"SharpLink.UnitTests": "Unit Tests", "SharpLink.Generator.Tests": "Generator Tests",
          "SharpLink.LoadTest.Tests": "Load Test Tests", "SharpLink.StreamLoadTest.Tests": "Stream Load Test Tests",
          "SharpLink.IntegrationTests": "Integration Tests"}
PLATFORMS = {"Linux": ("ubuntu-latest", ("Ubuntu ", "Debian GNU/Linux ")),
             "Windows": ("windows-latest", ("Microsoft Windows ",)),
             "macOS": ("macos-latest", ("Darwin ", "macOS "))}
# TUnit lists these [Explicit] probes, but does not run them in an unfiltered
# process. They require dedicated drivers or process-wide GC isolation. They
# must still be discovered. A skipped result is never accepted, even for them.
EXPLICIT = {
    "SharpLink.UnitTests": {
        "Validation.AdmissionDiagnosticsValidationProbe.1.1.Run.1.1.0": "eng/validate-pending-lifecycle.py",
        "Validation.PendingLifecycleValidationProbe.1.1.Run.1.1.0": "eng/validate-pending-lifecycle.py",
        "Validation.CodecValidationProbe.1.1.DateTimeCrossZone.1.1.0": "eng/validate-codec-semantics.py",
        "Validation.CodecValidationProbe.1.1.DateTimeOffsetFragmentation.1.1.0": "eng/validate-codec-semantics.py",
        "Validation.DateTimeOffsetPerformanceValidationProbe.1.1.Run.1.1.0": "eng/validate-datetimeoffset-performance.py",
    },
    "SharpLink.IntegrationTests": {
        "RuntimeAssemblyIntegrationTests.1.1.CollectibleSnapshotPoolShouldReleaseBudgetWhileHostStaysAlive.1.1.0":
            "isolated snapshot budget probe",
        "RuntimeAssemblyIntegrationTests.1.1.GeneratedDtoSnapshotPoolsReturnToIdleAndReleaseTheirOwners.1.1.0":
            "isolated forced-GC probe",
    },
}
INVENTORY = Path(__file__).with_name("release-tests.json")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "Duplicate JSON key")
    return result


def read(path):
    require(path.is_file() and not path.is_symlink(), f"Missing regular file {path}")
    return json.loads(path.read_bytes(), object_pairs_hook=unique)


def discover(directory):
    # A stale sidecar must never stand in for a test process that failed to run.
    directory.mkdir(parents=True, exist_ok=False)
    for suite in SUITES:
        dll = Path("test") / suite / "bin/Release/net10.0" / f"{suite}.dll"
        with (directory / f"{suite}.json").open("xb") as output:
            subprocess.run(["dotnet", str(dll), "--list-tests", "json"], stdout=output, check=True)


def discovered(path, suite):
    listing = read(path)
    require(listing["schemaVersion"] == 1 and listing["tests"], f"Invalid discovery for {suite}")
    cases = {}
    for row in listing["tests"]:
        uid = row["uid"]
        require(row["type"]["assemblyFullName"].split(",")[0] == suite and uid.startswith(suite + ".")
                and uid not in cases and row["displayName"], f"Wrong or duplicate discovery {uid}")
        cases[uid] = row["displayName"]
    return cases


def fingerprint(cases):
    # UIDs carry the full method signature and row index. Also pin the display
    # name to catch changing an argument without changing the number of rows.
    data = json.dumps(cases, sort_keys=True, separators=(",", ":")).encode()
    return dict(total=len(cases), sha256=hashlib.sha256(data).hexdigest())


def summary(observed, count, name):
    expected = dict(total=count, passed=count, failed=0, skipped=0, cancelled=0, timedOut=0, flaky=0)
    require(count > 0 and observed == expected and all(type(n) is int for n in observed.values()),
            f"{name} requires {count} passes, got {observed}")


def check_cases(report, expected):
    suite = report["assemblyName"]
    spans = {}
    sessions = set()
    bodies = Counter()
    for span in report["spans"]:
        if span["source"] != "TUnit":
            continue
        if span["spanType"] in ("test body", "test case"):
            require(span["status"] in ("Unset", "Ok") and span["durationMs"] > 0,
                    f"Invalid execution span in {suite}")
        if span["spanType"] == "test body":
            bodies[span["traceId"], span["parentSpanId"]] += 1
        if span["spanType"] == "test case":
            key = span["traceId"], span["spanId"]
            require(key not in spans, f"Duplicate test span in {suite}")
            spans[key] = unique([(tag["key"], tag["value"]) for tag in span["tags"]])
    remaining = expected.copy()
    for group in report["groups"]:
        name = group["namespace"] + "." + group["className"]
        for test in group["tests"]:
            uid = test["id"]
            require(uid in remaining and remaining.pop(uid) == test["displayName"],
                    f"Unexpected, duplicate or mismatched test {uid}")
            require(test["status"] == "passed" and not test.get("exception"),
                    f"{uid} was {test['status']}")
            key = test["traceId"], test["spanId"]
            require(key in spans and bodies.pop(key, 0) == 1, f"Missing unique execution for {uid}")
            tags = spans.pop(key)
            require(tags["tunit.test.node_uid"] == uid and tags["test.case.result.status"] == "pass"
                    and tags["tunit.assembly.name"] == suite and tags["tunit.test.class"] == name
                    and tags["tunit.test.method"] == test["methodName"] and test["className"] == group["className"],
                    f"Inconsistent TUnit trace for {uid}")
            sessions.add(tags["tunit.session.id"])
        summary(group["summary"], len(group["tests"]), name)
    require(not remaining and not bodies and not spans and len(sessions) == 1 and all(sessions),
            f"Missing tests or inconsistent traces in {suite}: {list(remaining)[:5]}")
    summary(report["summary"], len(expected), suite)


def receipt(directory, platform, commit, run, attempt, generations):
    reviewed = read(INVENTORY)
    require(set(reviewed) == set(SUITES), "Incomplete suite inventory")
    listings = {p.name for p in directory.glob("*.json")
                if p.name != "receipt.json" and not p.name.endswith(".tunit-report.json")}
    require(listings == {s + ".json" for s in SUITES}, f"Wrong discovery files for {platform}")
    files = list(directory.rglob("*.tunit-report.json"))
    require(len(files) == len(SUITES), f"Expected one TUnit report per suite for {platform}")
    results = {}
    for path in files:
        report = read(path)
        suite = report["assemblyName"]
        require(suite in SUITES and suite not in results, f"Unexpected or duplicate suite {suite}")
        generation = report["publicationGeneration"]
        require(re.fullmatch("[0-9a-f]{32}", generation) and generation not in generations,
                f"Missing or reused publication for {suite}")
        generations.add(generation)
        require(report["schemaVersion"] == 1 and report["commitSha"] == commit
                and report["operatingSystem"].startswith(PLATFORMS[platform][1])
                and report["runtimeVersion"].startswith(".NET 10.0.") and "-net10.0." in path.name,
                f"Wrong commit, target or schema for {suite}")
        cases = discovered(directory / f"{suite}.json", suite)
        observed = fingerprint(cases)
        require(reviewed[suite] == observed, f"Review {suite} discovery changes: {observed}")
        explicit = {f"{suite}.{key}": reason for key, reason in EXPLICIT.get(suite, {}).items()}
        for uid in explicit:
            require(uid in cases, f"Missing explicit probe {uid}")
            del cases[uid]
        check_cases(report, cases)
        starts = [s["startTimeMs"] for s in report["spans"] if s["source"] == "TUnit" and s["spanType"] == "test body"]
        results[suite] = dict(**observed, publication=generation, summary=report["summary"],
                              firstMs=min(starts), lastMs=max(starts), explicitNotRun=explicit,
                              discoverySha256=hashlib.sha256((directory / f"{suite}.json").read_bytes()).hexdigest(),
                              reportSha256=hashlib.sha256(path.read_bytes()).hexdigest())
    return dict(run=str(run), attempt=str(attempt), commit=commit, platform=platform, framework="net10.0", suites=results)


def replay(root, commit, run, attempt, jobs):
    generations = set()
    for platform, (axis, _) in PLATFORMS.items():
        selected = [j for j in jobs if j["name"] == f"matrix-build-test ({axis})"]
        require(len(selected) == 1 and selected[0]["conclusion"] == "success", f"Missing test job on {platform}")
        job = selected[0]
        for step in SUITES.values():
            conclusions = [s["conclusion"] for s in job["steps"] if s["name"] == step]
            require(conclusions == ["success"], f"Missing or unsuccessful {step} on {platform}")
        directory = root / platform
        observed = receipt(directory, platform, commit, run, attempt, generations)
        require(observed == read(directory / "receipt.json"), f"Mismatched TUnit receipt for {platform}")
        # A copied successful report for an older job on the same commit is stale.
        start, end = [datetime.fromisoformat(job[key].replace("Z", "+00:00")).timestamp() * 1000
                      for key in ("started_at", "completed_at")]
        for suite, row in observed["suites"].items():
            require(start <= row["firstMs"] <= row["lastMs"] < end + 1000,
                    f"Stale {suite} execution on {platform}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("discover", "check"))
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    directory = args.directory
    if args.command == "discover":
        discover(directory)
        data = {s: fingerprint(discovered(directory / f"{s}.json", s)) for s in SUITES}
    else:
        env = os.environ
        data = receipt(directory, env["RUNNER_OS"], env["GITHUB_SHA"], env["GITHUB_RUN_ID"],
                       env["GITHUB_RUN_ATTEMPT"], set())
        path = directory / "receipt.json"
        if path.exists():
            require(read(path) == data, "TUnit receipt differs from the original")
        else:
            with path.open("x", encoding="utf-8") as stream:
                json.dump(data, stream, indent=2)
    print(json.dumps(data, indent=2))


if __name__ == "__main__":
    main()
