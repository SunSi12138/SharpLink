#!/usr/bin/env bash
set -euo pipefail

target=rpc-add-sharedmemory-c1
injection=2048
export SHARPLINK_ALLOCATION_BUDGETS=eng/perf/allocation-budgets.json
export SHARPLINK_ALLOCATION_OUTPUT="${SHARPLINK_ALLOCATION_OUTPUT:-artifacts/perf/allocation-gate/negative-control.json}"
mkdir -p "$(dirname "$SHARPLINK_ALLOCATION_OUTPUT")"
: > "$SHARPLINK_ALLOCATION_OUTPUT" # Never accept evidence left by an earlier run.
status=0
./eng/run-allocation-gate.sh --filter "$target" --inject-bytes-per-operation "$injection" || status=$?

python3 - "$status" "$SHARPLINK_ALLOCATION_OUTPUT" "$SHARPLINK_ALLOCATION_BUDGETS" "$target" "$injection" <<'PY'
import json
import math
import sys

status, report_path, budget_path, target, injection = sys.argv[1:]
try:
    with open(budget_path, encoding="utf-8") as stream:
        budget = json.load(stream)["cases"][target]
    with open(report_path, encoding="utf-8") as stream:
        report = json.load(stream)
    case, = report["cases"]
    median, spread = case["medianBytesPerOperation"], case["spreadBytesPerOperation"]
    cap = budget["maxBytesPerOperation"]
    if not (
        status == "1" and report["mode"] == "gate" and report["passed"] is False
        and report["filter"] == case["name"] == target and case["passed"] is False
        and report["injectedBytesPerOperation"] == int(injection) > cap
        and report["errors"] == ["One or more allocation cases failed their budget or stability check."]
        and case["sampleCount"] == len(case["samples"]) == budget["samples"]
        and case["operationsPerSample"] > 0
        and all(s["completedOperations"] == case["operationsPerSample"] for s in case["samples"])
        and case["maxBytesPerOperation"] == cap < median and math.isfinite(median)
        and 0 <= spread <= case["maxSpreadBytesPerOperation"] == budget["maxSpreadBytesPerOperation"]
    ):
        raise ValueError(f"status {status}; expected one stable over-budget case, got {target}: "
                         f"median {median} B/op (budget {cap}), spread {spread} B/op")
except (OSError, ValueError, KeyError, TypeError) as exc:
    sys.exit(f"::error::Allocation negative control did not prove a budget breach (status {status}): {exc}")

print(f"Injected allocation was rejected as expected: {target} median {median:.3f} B/op > {cap:.3f} B/op.")
PY
