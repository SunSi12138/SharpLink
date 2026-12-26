"""Replay recorded windows, then print per-case medians as CSV."""
import csv
import json
import math
from pathlib import Path
from statistics import median
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from feature_latency import describe_ticks


def plan(filters):
    sizes = (8, 64, 256, 1024)
    shapes = ("list", "order", "ascii", "unicode", "bytes", "random")
    inputs = {f"{shape}-{k}k": k * 1024 for k in sizes for shape in shapes}
    inputs["int"] = 4
    prefixes = ["sharppack/encode", "sharppack/decode"]
    prefixes += [f"rpc/{t}/{p}" for t in ("tcp", "sharedmemory", "namedpipe") for p in ("off", "zstd")]
    cases = {f"{prefix}/{name}": size for prefix in prefixes for name, size in inputs.items()}
    for t in ("sharedmemory", "namedpipe", "sharedmemory-64k"):
        cases.update({f"transport/{t}/bytes-{k}k": k * 1024 for k in sizes})
    if not filters:
        return cases
    selected = {}
    for prefix in filters:
        subset = {key: size for key, size in cases.items() if key == prefix or key.startswith(prefix + "/")}
        if not subset:
            raise ValueError(f"unknown prefix {prefix}")
        selected.update(subset)
    return selected


def counter(value):
    return type(value) is int and 0 <= value < 1 << 63


def validate_witness(label, size, count, witness):
    if label.startswith("sharppack/"):
        if witness is not None:
            raise ValueError(f"{label} unexpected witness")
        return
    if not isinstance(witness, dict):
        raise ValueError(f"{label} missing witness")
    if label.startswith("transport/"):
        partial = witness.get("partialReads")
        small_ring = label.startswith("transport/sharedmemory-64k/") and size > 64 * 1024
        if not counter(partial) or (small_ring and partial < count):
            raise ValueError(f"{label} invalid partial reads")
        return

    _, _, policy, shape = label.split("/")
    attempts = count if policy == "zstd" and shape != "int" else 0
    decoded = 0 if shape.startswith("random-") else attempts
    client, server = witness.get("client"), witness.get("server")
    for side, sent, received in ((client, attempts, 0), (server, 0, decoded)):
        fields = ("attempts", "inputBytes", "decoded", "decodedInputBytes")
        if (not isinstance(side, dict) or not all(counter(side.get(k)) for k in fields)
                or side["attempts"] != sent or side["decoded"] != received
                or (side["inputBytes"] == 0) != (sent == 0)
                or (side["decodedInputBytes"] == 0) != (received == 0)):
            raise ValueError(f"{label} invalid compression counts")
    if (client["inputBytes"] < attempts * 256
            or (decoded and server["decodedInputBytes"] >= client["inputBytes"])):
        raise ValueError(f"{label} inconsistent compression sizes")


def summarize(report):
    if report["schemaVersion"] != 1 or report["mode"] not in ("smoke", "full"):
        raise ValueError("unsupported report")
    if (report["runtimeProfile"] != "Balanced" or report["concurrency"] != 1
            or report["allocationScope"] != "process-managed"
            or report["compressionProfile"] != "zstd-rfc8878-w23-checksum/v1"):
        raise ValueError("unexpected workload configuration")
    full = report["mode"] == "full"
    frequency = report["frequency"]
    cases = report["cases"]
    inputs = {case["id"]: case["logicalBytes"] for case in cases}
    if len(inputs) != len(cases) or inputs != plan(report["filters"]):
        raise ValueError("missing or duplicate cases")
    for case in cases:
        label, size = case["id"], case["logicalBytes"]
        count = max(128, min(4096, (8 << 20) // size)) if full else 4
        warmup = max(16, min(128, count // 8)) if full else 2
        encoded = case["sharpPackBytes"]
        if label.startswith("sharppack/"):
            if not counter(encoded) or encoded == 0 or ("/order-" in label and encoded != size):
                raise ValueError(f"{label} invalid SharpPack size")
        elif encoded is not None:
            raise ValueError(f"{label} unexpected SharpPack size")
        if case["warmup"] != warmup or len(case["samples"]) != (5 if full else 1):
            raise ValueError(f"{label} missing samples")
        rows = []
        for i, sample in enumerate(case["samples"]):
            ticks, elapsed = sample["latencyTicks"], sample["elapsedTicks"]
            collections = sample["collections"]
            if (not all(counter(sample[k]) for k in ("elapsedTicks", "allocatedBefore", "allocatedAfter"))
                    or len(collections) != 3 or not all(counter(v) for v in collections)):
                raise ValueError(f"{label} invalid counters in window {i}")
            validate_witness(label, size, count, sample["witness"])
            allocated = sample["allocatedAfter"] - sample["allocatedBefore"]
            if (sample["sample"] != i or sample["operations"] != count or allocated < 0
                    or elapsed <= 0 or sum(ticks) > elapsed):
                raise ValueError(f"{label} invalid window {i}")
            latency = describe_ticks(ticks, expected_count=count, frequency=frequency)["latencyMicroseconds"]
            ops = count * frequency / elapsed
            metrics = dict(operationsPerSecond=ops, logicalMiBPerSecond=ops * size / (1 << 20),
                           p50Us=latency["p50"], p99Us=latency["p99"], allocatedBytesPerOperation=allocated / count)
            if not all(math.isclose(sample[key], value, rel_tol=1e-12) for key, value in metrics.items()):
                raise ValueError(f"{label} inconsistent metrics in window {i}")
            rows.append(metrics.values())
        yield [label, *(format(median(column), ".8g") for column in zip(*rows))]


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: summarize.py report.json")
    rows = list(summarize(json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))))
    writer = csv.writer(sys.stdout)
    writer.writerow(["case", "ops/s", "logical MiB/s", "p50 us", "p99 us", "managed B/op"])
    writer.writerows(rows)
