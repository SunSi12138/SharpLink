#!/usr/bin/env python3
"""Run the seven explicit Release tests in separate Linux workers and reconcile their native traces."""
import argparse
from datetime import datetime
import hashlib
import json
import math
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys

HERE = Path(__file__).resolve().parent
RULES = runpy.run_path(str(HERE / "release_tests.py"))
PENDING = runpy.run_path(str(HERE / "validate-pending-lifecycle.py"))
CODEC = runpy.run_path(str(HERE / "validate-codec-semantics.py"))
STEP = "Run isolated Release probes"
UNIT = "SharpLink.UnitTests"
INTEGRATION = "SharpLink.IntegrationTests"
require, read = RULES["require"], RULES["read"]


def date_cases():
    for source in CODEC["ZONES"]:
        for kind in ("Utc", "Local", "Unspecified"):
            base = source.replace("/", "-") + "-" + kind
            yield base + "-write", source, kind, "normal", None
            for target in CODEC["ZONES"]:
                yield base + "-to-" + target.replace("/", "-"), target, kind, "normal", base + "-write"
    yield "boundary-max-local-write", "Etc/UTC", "Local", "max-local", None
    yield "boundary-max-local-to-Asia-Tokyo", "Asia/Tokyo", "Local", "max-local", "boundary-max-local-write"


def plan():
    # Map every process to exactly one discovered UID, including repeated
    # invocations with distinct time zones or failure scenarios.
    processes = {}
    for name in PENDING["SCENARIOS"]:
        probe = "AdmissionDiagnostics" if name.startswith("logger-") else "PendingLifecycle"
        processes["pending/" + name] = UNIT, f"Validation.{probe}ValidationProbe.1.1.Run.1.1.0"
    for name, *_ in date_cases():
        processes["codec/" + name] = UNIT, "Validation.CodecValidationProbe.1.1.DateTimeCrossZone.1.1.0"
    processes["codec/datetimeoffset-fragmentation"] = UNIT, "Validation.CodecValidationProbe.1.1.DateTimeOffsetFragmentation.1.1.0"
    processes["offset/performance"] = UNIT, "Validation.DateTimeOffsetPerformanceValidationProbe.1.1.Run.1.1.0"
    for key in RULES["EXPLICIT"][INTEGRATION]:
        processes["integration/" + key.split(".")[3]] = INTEGRATION, key
    expected = {(s, k) for s, keys in RULES["EXPLICIT"].items() for k in keys}
    require(set(processes.values()) == expected and len(expected) == 7 and len(processes) == 33,
            "Review explicit discovery or the process matrix")
    return processes


def run(directory):
    directory.mkdir(parents=True, exist_ok=False)
    for name, driver in (("pending", "pending-lifecycle"), ("codec", "codec-semantics"),
                         ("offset", "datetimeoffset-performance")):
        subprocess.run([sys.executable, "-B", str(HERE / f"validate-{driver}.py"),
                        "--output", str(directory / name)], check=True)
    for folder, (suite, key) in plan().items():
        if suite == INTEGRATION:
            parts = key.split(".")
            subprocess.run(["dotnet", f"test/{suite}/bin/Release/net10.0/{suite}.dll",
                            "--treenode-filter", f"/*/*/{parts[0]}/{parts[3]}", "--maximum-parallel-tests", "1",
                            "--timeout", "360s", "--fail-on-unobserved-task-exceptions",
                            "--results-directory", str(directory / folder)], check=True)


def check_measurements(rows, implementation=None):
    cells = {}
    expected = {(kind, count, width) for kind in ("array", "list") for count in (64, 256, 1024)
                for width in (4 + 16 * count, 64, 7, 1)}
    for row in rows:
        item = RULES["unique"]([(k[0].lower() + k[1:], v) for k, v in row.items()])
        key = item["collection"], item["count"], item["fragmentSize"]
        elapsed = item["medianNanoseconds"]
        require(key in expected and all(type(n) is int for n in key[1:]) and item["exactRoundtrip"] is True
                and type(elapsed) in (int, float) and math.isfinite(elapsed) and elapsed > 0,
                f"Missing or invalid DateTimeOffset cell {key}")
        if implementation:
            size = item.get("allocatedBytesPerOperation")
            require(item.get("implementation") == implementation and type(size) in (int, float)
                    and math.isfinite(size) and size >= 0, f"Invalid {implementation} measurement {key}")
            cells[key] = elapsed, size
        expected.remove(key)
    require(not expected, f"Incomplete DateTimeOffset grid {expected}")
    return cells


def check_outputs(root):
    def load(path):
        item = read(root / (path + ".json"))
        require(item["phase"] == "complete" and item["invariant"] is True, f"Failed isolated check {path}")
        return item

    pending = read(root / "pending/summary.json")
    require(pending["mode"] == "regression" and tuple(pending["scenarios"]) == PENDING["SCENARIOS"]
            and len(pending["reports"]) == len(PENDING["SCENARIOS"]), "Incomplete pending regression")
    for name, report in zip(PENDING["SCENARIOS"], pending["reports"]):
        raw = load("pending/" + name)
        require(PENDING["regression_matches"](name, raw) and report["selectedModePassed"] is True
                and all(k in report and type(report[k]) is type(v) and report[k] == v for k, v in raw.items()),
                f"Unverified pending scenario {name}")
    codec = read(root / "codec/summary.json")
    require(codec["mode"] == "regression" and codec["infrastructureErrors"] == []
            and len(codec["dateTime"]) == 12 and len(codec["dateTimeBoundary"]) == 1, "Incomplete time zone grid")
    writes = {}
    readers = {(r["dateCase"], r["sourceZone"], r["source"]["kind"], r["zone"]): r
               for r in codec["dateTime"] + codec["dateTimeBoundary"]}
    for name, zone, kind, case, origin in date_cases():
        raw = load("codec/" + name)
        require(raw["zone"] == zone and raw["offsetTicks"] == CODEC["ZONES"][zone] and raw["dateCase"] == case
                and raw["source"]["kind"] == kind, f"Incorrect time zone control {name}")
        if origin is None:
            require(raw["operation"] == "write", f"Missing writer {name}")
            writes[name] = raw
        else:
            src = writes[origin]
            match = readers.pop((case, src["zone"], kind, zone))
            require(raw["operation"] == "read" and raw["source"] == src["source"]
                    and raw["sourceZone"] == src["zone"] and CODEC["matches_raw_contract"](raw)
                    and match["selectedModePassed"] is True and all(match[k] == v for k, v in raw.items()),
                    f"DateTime round trip mismatch {name}")
    fragments = load("codec/datetimeoffset-fragmentation")
    require(not readers and fragments == codec["performance"], "Wrong fragmentation evidence")
    check_measurements(fragments["measurements"])
    result, summary = load("offset/report"), load("offset/summary")
    cells = {}
    for key in ("candidate", "baseline"):
        cells[key] = check_measurements(result[key + "Measurements"], key)
        require(summary[key + "Cells"] == 24, f"Wrong {key} count")
    require(len(result["comparisons"]) == summary["comparisonCells"] == 24, "Incomplete codec algorithm checks")
    # Reconcile the probe's Compare() output. The ratio itself has no performance threshold.
    for row in result["comparisons"]:
        key = row.get("collection"), row.get("count"), row.get("fragmentSize")
        require(key in cells["baseline"] and all(type(n) is int for n in key[1:]),
                f"Missing or duplicate DateTimeOffset comparison {key}")
        baseline, before = cells["baseline"].pop(key)
        candidate, after = cells["candidate"].pop(key)
        _, count, width = key
        expected = dict(segmentCount=(4 + 16 * count + width - 1) // width,
                        baselineNanoseconds=baseline, candidateNanoseconds=candidate,
                        speedupRatio=baseline / candidate, baselineAllocatedBytes=before,
                        candidateAllocatedBytes=after, allocationDeltaBytes=after - before)
        require(all(type(row.get(k)) in (int, float) and row[k] == v for k, v in expected.items()),
                f"Inconsistent DateTimeOffset comparison {key}")


def receipt(root, discovery, commit, run_id, attempt):
    # Local TUnit does not identify a GitHub run. It can validate raw traces
    # independently, but it cannot produce a CI or promotion receipt.
    require((commit is None and run_id is None and attempt is None) or
            (re.fullmatch("[0-9a-f]{40}", commit or "") and all(re.fullmatch("[1-9][0-9]*", str(v))
                                                              for v in (run_id, attempt))),
            "Invalid isolated run identity")
    check_outputs(root)
    listings = {}
    inventory = read(RULES["INVENTORY"])
    for suite in RULES["EXPLICIT"]:
        cases = RULES["discovered"](discovery / (suite + ".json"), suite)
        require(RULES["fingerprint"](cases) == inventory[suite], f"Review {suite} discovery changes")
        listings[suite] = cases
    traces = list(root.rglob("*.tunit-report.json"))
    matrix = plan()
    order = list(matrix)
    require(len(traces) == len(matrix), "Wrong number of isolated worker reports")
    seen, executions = set(), {}
    for path in traces:
        folder = path.parent.relative_to(root).as_posix()
        require(folder in matrix, f"Duplicate or unexpected worker {folder}")
        suite, key = matrix.pop(folder)
        uid = suite + "." + key
        report = read(path)
        require(report["assemblyName"] == suite and report["schemaVersion"] == 1 and report.get("commitSha") == commit
                and report["operatingSystem"].startswith(RULES["PLATFORMS"]["Linux"][1])
                and report["runtimeVersion"].startswith(".NET 10.0.") and "-net10.0." in path.name,
                f"Wrong isolated assembly, platform or commit for {folder}")
        RULES["check_cases"](report, {uid: listings[suite][uid]})
        (body,) = (s for s in report["spans"] if s["source"] == "TUnit" and s["spanType"] == "test body")
        gen = report["publicationGeneration"]
        require(re.fullmatch("[0-9a-f]{32}", gen) and gen not in seen, "Reused isolated publication")
        seen.add(gen)
        executions[folder] = dict(uid=uid, publication=gen, startMs=body["startTimeMs"])
    # The drivers wait for each worker before launching the next. A UID alone
    # cannot distinguish the different scenarios or time zones of the same test.
    for prior, current in zip(order, order[1:]):
        require(executions[prior]["startMs"] < executions[current]["startMs"],
                f"Unexpected isolated worker order: {prior}, {current}")
    files = [p for p in root.rglob("*.json") if p != root / "receipt.json"]
    # Each process has one native report. Every unit worker adds a sidecar
    # and each of the three unit drivers adds its own summary.
    require(len(files) == 33 + 31 + 3, "Unexpected isolated evidence files")
    hashes = {p.relative_to(root).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest() for p in files}
    return dict(commit=commit, run=str(run_id), attempt=str(attempt), platform="Linux",
                executions=executions, sha256=hashes)


def replay(root, discovery, commit, run_id, attempt, jobs):
    require(commit is not None, "A local result cannot satisfy the release gate")
    (job,) = (j for j in jobs if j["name"] == "matrix-build-test (ubuntu-latest)")
    (step,) = (s for s in job["steps"] if s["name"] == STEP)
    require(job["conclusion"] == step["conclusion"] == "success", "Missing isolated Release probes")
    actual = receipt(root, discovery, commit, run_id, attempt)
    require(actual == read(root / "receipt.json"), "Mismatched isolated probe receipt")
    start, end = [datetime.fromisoformat(step[k].replace("Z", "+00:00")).timestamp() * 1000
                  for k in ("started_at", "completed_at")]
    for name, item in actual["executions"].items():
        require(start <= item["startMs"] < end + 1000, f"Stale isolated trace {name}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("discovery", type=Path)
    args = parser.parse_args()
    root = args.directory.resolve()
    require(os.environ["RUNNER_OS"] == "Linux", "Isolated validation requires Linux")
    run(root)
    report = receipt(root, args.discovery, os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ID"],
                     os.environ["GITHUB_RUN_ATTEMPT"])
    with (root / "receipt.json").open("x", encoding="utf-8") as stream:
        json.dump(report, stream, sort_keys=True, indent=2, allow_nan=False)
    print(f"Verified {len(report['executions'])} isolated processes across seven explicit Release tests.")


if __name__ == "__main__":
    main()
