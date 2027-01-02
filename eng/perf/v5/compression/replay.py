"""Check the RFC-529 unary probe and summarize absolute measurements for one checkout."""
import argparse
import hashlib
import json
import math
from pathlib import Path
import re
from statistics import median

TRANSPORTS = ("tcp", "named-pipe")
MODES = ("raw", "requests", "responses", "both", "random", "small")
ROUNDS, WARMUP, SAMPLES = 5, 16, 128
HEADER = {"commit", "runtime", "cores", "serverGc", "profile", "warmupPerRow", "samplesPerRow", "rows"}
PROVENANCE = {"serverCommit", "providerCommit", "serverSha256", "providerSha256",
              "run", "attempt", "startedMs", "completedMs"}
METRICS = ("requestBytes", "responseBytes", "cpuMilliseconds", "allocatedBytes", "p50Us", "p99Us", "maxUs")
ROW = {"transport", "round", "position", "callback", "mode", "payloadBytes", "validated",
       "encodedRequests", "encodedResponses", "sortedUs", *METRICS}


def require(ok, where):
    if not ok:
        raise ValueError(f"invalid compression evidence: {where}")


def unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"duplicate JSON key {key}")
        result[key] = value
    return result


def integer(value, minimum=0):
    return type(value) is int and minimum <= value < 2**63


def nonnegative(value):
    return type(value) in (int, float) and 0 <= value < 2**63 and math.isfinite(value)


def check_row(row, transport, r, position, callback, mode):
    where = f"{transport} round {r}, position {position}, callback {callback}"
    require(type(row) is dict and set(row) == ROW, where + " fields")
    require(row["transport"] == transport and row["callback"] is callback and row["mode"] == mode,
            where + " rotation")
    payload = 512 if mode == "small" else 8192
    expected = dict(round=r, position=position, payloadBytes=payload, validated=SAMPLES,
                    encodedRequests=SAMPLES if mode in ("requests", "both") else 0,
                    encodedResponses=SAMPLES if mode in ("responses", "both") else 0)
    for key, count in expected.items():
        require(integer(row[key]) and row[key] == count, where + " " + key)
    # Compare each writer with unframed payload bytes, as in Program.cs.
    for key, encoded in (("requestBytes", "encodedRequests"), ("responseBytes", "encodedResponses")):
        size = row[key]
        require(integer(size, 1) and (size < payload * SAMPLES) == (expected[encoded] > 0), where + " " + key)
    require(nonnegative(row["cpuMilliseconds"]) and integer(row["allocatedBytes"], 1), where + " process totals")

    samples = row["sortedUs"]
    require(type(samples) is list and len(samples) == SAMPLES
            and all(nonnegative(v) and v > 0 for v in samples)
            and samples == sorted(samples), where + " sortedUs")
    # The probe uses the lower middle sample, not the mean of the middle pair.
    for key, index in (("p50Us", (SAMPLES - 1) // 2), ("p99Us", math.ceil(SAMPLES * .99) - 1), ("maxUs", -1)):
        require(nonnegative(row[key]) and row[key] == samples[index], where + " " + key)


def replay(raw, sha, *, framework="net10.0"):
    data = json.loads(raw, object_pairs_hook=unique)
    require(type(data) is dict and set(data) in (HEADER, HEADER | PROVENANCE), "header")
    if "serverCommit" in data:
        require(data["serverCommit"] == data["providerCommit"] == sha, "assembly revisions")
        require(all(type(data[key]) is str and re.fullmatch("[0-9a-f]{64}", data[key])
                    for key in ("serverSha256", "providerSha256")), "assembly digests")
        require(integer(data["startedMs"], 1) and integer(data["completedMs"], data["startedMs"] + 1),
                "process window")
        ids = data["run"], data["attempt"]
        require(ids == (None, None) or all(type(v) is str and re.fullmatch("[1-9][0-9]*", v) for v in ids),
                "run and attempt")
    require(re.fullmatch("[0-9a-f]{40}", sha) and sha != "0" * 40 and data["commit"] == sha, "commit")
    require(framework in ("net10.0", "net11.0") and type(data["runtime"]) is str
            and re.fullmatch(re.escape(framework[3:]) + r"\.[0-9]+", data["runtime"])
            and integer(data["cores"], 1) and type(data["serverGc"]) is bool, "runtime")
    require(data["profile"] == "zstd-rfc8878-w23-checksum/v1"
            and integer(data["warmupPerRow"]) and data["warmupPerRow"] == WARMUP
            and integer(data["samplesPerRow"]) and data["samplesPerRow"] == SAMPLES, "workload")

    rows = data["rows"]
    require(type(rows) is list and len(rows) == len(TRANSPORTS) * ROUNDS * len(MODES) * 2, "row count")
    groups = {}
    for i, row in enumerate(rows):
        pair, direction = divmod(i, 2)
        rotation, position = divmod(pair, len(MODES))
        transport_index, r = divmod(rotation, ROUNDS)
        transport = TRANSPORTS[transport_index]
        mode = MODES[(position + r) % len(MODES)]
        callback = (direction + r) % 2 != 0
        check_row(row, transport, r + 1, position + 1, callback, mode)
        groups.setdefault((transport, callback, mode), []).append(row)

    medians = []
    for (transport, callback, mode), group in groups.items():
        medians.append(dict(transport=transport, callback=callback, mode=mode,
                            **{key: median(row[key] for row in group) for key in METRICS}))
    return dict(commit=sha, rawSha256=hashlib.sha256(raw).hexdigest(), rounds=ROUNDS,
                validated=sum(row["validated"] for row in rows), medians=medians)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", type=Path)
    parser.add_argument("--sha", required=True, help="expected full commit from the measured checkout")
    parser.add_argument("--framework", choices=("net10.0", "net11.0"), default="net10.0")
    args = parser.parse_args()
    try:
        result = replay(args.input.read_bytes(), args.sha, framework=args.framework)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(json.dumps(result, indent=2, allow_nan=False))
