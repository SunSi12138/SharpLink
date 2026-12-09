import argparse
import json
import struct
from pathlib import Path

BUCKETS = 56 * 256
BLOCKS = 12
DIAGNOSTIC = 4
COUNT = 32768
LAYOUT = struct.Struct(f"<{BUCKETS}i")
QUANTILES = {"P50": (50, 100), "P95": (95, 100), "P99": (99, 100), "P999": (999, 1000)}


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def raw_blocks(path):
    raw = path.read_bytes()
    if len(raw) != BLOCKS * LAYOUT.size:
        raise ValueError(f"{path}: incomplete raw block file")
    for row in LAYOUT.iter_unpack(raw):
        count = sum(row)
        if row[0] or min(row) < 0 or count != COUNT:
            raise ValueError(f"{path}: invalid bin or block count {count}")
        yield row


def bounds(index):
    if index < 512:
        return {"Low": index, "High": index}
    shift = (index >> 8) - 1
    low = (index - (shift << 8)) << shift
    return {"Low": low, "High": low + (1 << shift) - 1}


def bucket_quantiles(counts, expected):
    result = {"Count": expected}
    for name, (numerator, denominator) in QUANTILES.items():
        needed = (expected * numerator + denominator - 1) // denominator
        seen = 0
        for i, n in enumerate(counts):
            seen += n
            if seen >= needed:
                result[name] = bounds(i)
                break
        else:
            raise ValueError("quantile outside original bins")
    return result


def merge(rows):
    return [sum(items) for items in zip(*rows)]


def verify_control(path):
    rows = list(raw_blocks(path))
    modes = [bucket_quantiles(row, COUNT)["P99"]["Low"] for row in rows]
    if modes != [2048] * 4 + [128] + [32] * 7:
        raise ValueError(f"block rollover does not match controls: {modes}")
    merged = bucket_quantiles(merge(rows[DIAGNOSTIC:]), COUNT * (BLOCKS - DIAGNOSTIC))
    if merged["P99"]["High"] != 128 or merged["P999"]["High"] != 128 or merged["P50"]["High"] != 32:
        raise ValueError(f"merge-after-exclusion does not match control: {merged}")
    print(f"Raw proof: {[sum(row) for row in rows]} -> eight-block Count={merged['Count']}")


def verify_cell(root, cell):
    directory = root / cell["Cell"]
    rows = list(raw_blocks(directory / "latency.blocks.bin"))
    client = read_json(directory / "client.json")
    server = read_json(directory / "server.json")
    record = client["Windows"][-1]
    same = client["Meta"]["PhysicalSession"] == server["Meta"]["PhysicalSession"]
    frequency = client["Meta"]["Frequency"]
    if not same or server["Meta"]["Frequency"] != frequency or len(record["Blocks"]) != BLOCKS:
        raise ValueError(f"{directory}: session or block mismatch")
    trace = []
    for i, (counts, item) in enumerate(zip(rows, record["Blocks"])):
        sample = bucket_quantiles(counts, COUNT)
        if item != {"Block": i + 1, "Scored": i >= DIAGNOSTIC, "Tail": sample}:
            raise ValueError(f"{directory}: JSON summary disagrees with raw block {i + 1}")
        trace.append({
            "Block": i + 1, "Scored": i >= DIAGNOSTIC, "Count": COUNT,
            "P99Us": sample["P99"]["High"] * 1e6 / frequency,
            "P999Us": sample["P999"]["High"] * 1e6 / frequency,
        })
    expected = (BLOCKS - DIAGNOSTIC) * COUNT
    scored = bucket_quantiles(merge(rows[DIAGNOSTIC:]), expected)
    tail = cell["Tail"]
    if record["Latency"] != scored or tail["ScoredRpcCount"] != expected or tail["Completed"] != BLOCKS * COUNT:
        raise ValueError(f"{directory}: scored aggregate is not exactly the last eight raw blocks")
    for name in ("P99", "P999"):
        if abs(cell[name + "Us"] - scored[name]["High"] * 1e6 / frequency) > 1e-6:
            raise ValueError(f"{directory}: batch scored {name} does not match exact buckets")
    return {"Blocks": trace, "ScoredRpcCount": expected, "ScoredTicks": scored}


def main():
    parser = argparse.ArgumentParser(description="Check all consecutive raw tail blocks and the exact scored merge.")
    commands = parser.add_mutually_exclusive_group(required=True)
    commands.add_argument("--self-check", type=Path)
    commands.add_argument("--receipts", type=Path)
    args = parser.parse_args()
    if args.self_check:
        verify_control(args.self_check)
        return
    batch = read_json(args.receipts / "batch.json")
    traces = {c["Cell"]: verify_cell(args.receipts, c) for c in batch["Cells"]}
    print(json.dumps({"Decision": batch["Decision"], "Cells": traces}, indent=2))


if __name__ == "__main__":
    main()
