"""Replay one RFC-526 diagnostic from raw rows. Historical files lack listener evidence."""
import argparse
from datetime import datetime
import hashlib
import json
import math
from pathlib import Path
import re
from statistics import median

MODES = ("disabled", "meter", "meter-and-all-activities")
INSTRUMENTS = sorted(("rpc.calls", "rpc.attempts", "rpc.duration", "rpc.queue.duration",
                      "rpc.active.leases", "rpc.retirement.duration", "rpc.retirement.grace_exceeded"))
WARMUP, MEASURED = 1024, 8192
STEP = "Measure node telemetry on Linux"
HEADER = {"commit", "runtime", "cores", "serverGc", "transport", "workers", "warmupPerRow",
          "countsIncludeWarmup", "rows"}
ROW = {"round", "position", "mode", "validated", "elapsedSeconds", "throughput", "allocatedBytes",
       "allocatedBytesPerCall", "Calls", "Attempts", "Activities", "Acquired", "Returned", "Active"}


def require(ok, where):
    if not ok:
        raise ValueError(f"invalid telemetry evidence: {where}")


def unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"duplicate JSON key {key}")
        result[key] = value
    return result


def integer(value, minimum=0):
    return type(value) is int and minimum <= value < 2**63


def positive(value):
    return type(value) in (int, float) and 0 < value < 2**63 and math.isfinite(value)


def counters(mode, count):
    n = 0 if mode == "disabled" else count
    return dict(Calls=2*n, Attempts=n, Acquired=n, Returned=n, Active=0,
                Activities=3*n if mode == MODES[2] else 0)


def replay(raw, sha, *, historical=False):
    data = json.loads(raw, object_pairs_hook=unique)
    require(type(data) is dict and set(data) == (HEADER if historical else HEADER | {
        "instruments", "frequency", "serverCommit", "run", "attempt", "startedMs", "completedMs"}), "header")
    require(re.fullmatch("[0-9a-f]{40}", sha) and sha != "0" * 40 and data["commit"] == sha, "commit")
    require(isinstance(data["runtime"], str) and re.fullmatch(r"10\.0\.\d+", data["runtime"])
            and integer(data["cores"], 1) and type(data["serverGc"]) is bool, "runtime")
    require(data["transport"] == "TCP loopback" and integer(data["workers"]) and data["workers"] == 8
            and integer(data["warmupPerRow"]) and data["warmupPerRow"] == WARMUP
            and data["countsIncludeWarmup"] is True, "workload")
    rows = data["rows"]
    require(type(rows) is list and len(rows) == 15, "five rotations")
    if not historical:
        require(data["serverCommit"] == sha and data["instruments"] == INSTRUMENTS
                and integer(data["frequency"], 1), "node build or instrument inventory")
        ids = data["run"], data["attempt"]
        require(ids == (None, None) or all(type(v) is str and re.fullmatch("[1-9][0-9]*", v) for v in ids),
                "run and attempt")
        require(integer(data["startedMs"], 1) and integer(data["completedMs"], data["startedMs"] + 1),
                "process times")
    previous_end = previous_bytes = 0
    samples = {name: [] for name in MODES}
    for i, row in enumerate(rows):
        r, p = divmod(i, 3)
        mode = MODES[(r + p) % 3]
        where = f"round {r + 1}, position {p + 1}"
        require(type(row) is dict and set(row) == (ROW if historical else ROW | {
            "warmupValidated", "warmupCounters", "startTimestamp", "endTimestamp", "startBytes", "endBytes", "observers"}), where)
        expected = dict(round=r + 1, position=p + 1, validated=MEASURED, **counters(mode, WARMUP + MEASURED))
        if not historical:
            expected["warmupValidated"] = WARMUP
            warmup = row["warmupCounters"]
            require(type(warmup) is dict and warmup == counters(mode, WARMUP)
                    and all(integer(value) for value in warmup.values()), where + " warmup counts")
        require(row["mode"] == mode, where + " mode")
        for key, count in expected.items():
            require(integer(row[key]) and row[key] == count, where + " " + key)
        seconds, allocated = row["elapsedSeconds"], row["allocatedBytes"]
        require(positive(seconds) and seconds < 180 and integer(allocated, 1), where + " interval")
        if not historical:
            observers = row["observers"]
            phases = {"before", "warmup", "measured", "drained", "after"}
            require(type(observers) is dict and set(observers) == phases, where + " observer checkpoints")
            for phase in phases:
                state = observers[phase]
                active = phase not in ("before", "after")
                require(type(state) is dict and set(state) == {"enabledInstruments", "activityListener"}
                        and integer(state["enabledInstruments"])
                        and state["enabledInstruments"] == (len(INSTRUMENTS) if active and mode != "disabled" else 0)
                        and state["activityListener"] is (active and mode == MODES[2]), where + " " + phase)
            start, end = row["startTimestamp"], row["endTimestamp"]
            first, last = row["startBytes"], row["endBytes"]
            require(integer(start, previous_end + 1) and integer(end, start + 1)
                    and integer(first, previous_bytes) and integer(last, first + 1)
                    and last - first == allocated, where + " raw window")
            # Stopwatch.GetElapsedTime truncates the scaled difference to TimeSpan ticks.
            ticks = int((end - start) * (10_000_000 / data["frequency"]))
            require(ticks > 0 and seconds == ticks / 10_000_000, where + " clock")
            if not i:
                origin = start
            require(end - origin < 180 * data["frequency"], where + " process deadline")
            previous_end, previous_bytes = end, last
        throughput = MEASURED / seconds
        per_call = allocated / MEASURED
        require(positive(row["throughput"]) and row["throughput"] == throughput
                and positive(row["allocatedBytesPerCall"]) and row["allocatedBytesPerCall"] == per_call,
                where + " derived values")
        samples[mode].append((throughput, per_call))
    if not historical:
        # Only the aggregate wall clock window may include the gaps between RPC rows.
        wall_ms = data["completedMs"] - data["startedMs"]
        require((previous_end - origin) * 1000 <= (wall_ms + 1) * data["frequency"], "process window")
    return dict(commit=sha, rawSha256=hashlib.sha256(raw).hexdigest(),
                evidence="historical-counts-only" if historical else "listener-checkpoints",
                medians={key: dict(throughput=median(t for t, _ in values),
                                   allocatedBytesPerCall=median(b for _, b in values))
                         for key, values in samples.items()})


def verify_release(directory, sha, run_id, attempt, jobs):
    """Replay the exact Linux artifact from the selected validation attempt."""
    (job,) = (j for j in jobs if j["name"] == "matrix-build-test (ubuntu-latest)")
    (step,) = (s for s in job["steps"] if s["name"] == STEP)
    require(job["conclusion"] == step["conclusion"] == "success", "Linux measurement step")
    raw = (directory / "telemetry.json").read_bytes()
    result = replay(raw, sha)
    data = json.loads(raw, object_pairs_hook=unique)
    require(data["run"] == str(run_id) and data["attempt"] == str(attempt), "different validation attempt")
    start, end = (datetime.fromisoformat(step[k].replace("Z", "+00:00")).timestamp() * 1000
                  for k in ("started_at", "completed_at"))
    require(start <= data["startedMs"] < data["completedMs"] < end + 1000, "stale measurement")
    summary = json.loads((directory / "telemetry-replay.json").read_bytes(), object_pairs_hook=unique)
    require(json.dumps(summary, sort_keys=True) == json.dumps(result, sort_keys=True), "archived replay")
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", type=Path)
    parser.add_argument("--sha", required=True, help="expected full source revision from the checkout")
    parser.add_argument("--historical", action="store_true", help="inspect legacy counts only, never for promotion")
    args = parser.parse_args()
    try:
        result = replay(args.input.read_bytes(), args.sha, historical=args.historical)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2, allow_nan=False))
