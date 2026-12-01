#!/usr/bin/env python3
"""Fail closed on incomplete ref-decode logs; report observed ranges without subtraction."""
from collections import defaultdict
import json
from pathlib import Path
import statistics
import sys

CASES = {
    "primitive", "small-list-16", "medium-list-256", "segmented-list-256",
    "list-with-tag-256", "oversized-list-2048", "alternating-v1-v2-list-16",
}
MODES = {"Stock", "SameFormatterFresh", "Reused", "Empty", "Positive"}


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def main(paths):
    require(bool(paths), "provide at least one JSONL receipt")
    combined = defaultdict(list)
    configurations = set()
    for path in paths:
        rows = [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]
        require(len(rows) == 1 + 7 * 14 + 4, f"{path}: incomplete receipt")
        header = rows[0]
        require(header["kind"] == "functional" and header["status"] == "passed"
                and header["sharpPack"] == "2.0.0.0", f"{path}: functional or version failure")
        require(header["sidecarFormatter"].startswith("SharpLink.Generated.__SharpLinkSharpPackFormatter_"),
                f"{path}: generated sidecar not exercised")
        configurations.add((header["runtime"], header["arch"], str(header["tiered"]), header["concurrentGc"]))
        grouped = defaultdict(list)
        for row in rows[1:-4]:
            require(row["kind"] == "allocation" and row["ops"] > 0, f"{path}: invalid receipt")
            grouped[row["name"], row["mode"]].append(row)
        require(set(grouped) == {(cell, mode) for cell in CASES for mode in MODES}, f"{path}: missing cell")
        for cell in CASES:
            require(len({r["ops"] for mode in MODES for r in grouped[cell, mode]}) == 1,
                    f"{path}: inconsistent operation count in {cell}")
            require(len({r["checksum"] for mode in MODES for r in grouped[cell, mode]}) == 1,
                    f"{path}: checksum mismatch in {cell}")
        for (cell, mode), records in grouped.items():
            is_guard = mode in ("Empty", "Positive")
            require(sorted(r["round"] for r in records) == ([5] if is_guard else [1, 2, 3, 4]),
                    f"{path}: incomplete {cell}/{mode}")
            for r in records:
                require(r["threadBytes"] >= 0 and r["processBytes"] >= 0, f"{path}: broken counters")
                if is_guard:
                    require(r["threadBytes"] == (64 * r["ops"] if mode == "Positive" else 0),
                            f"{path}: missing allocation sensitivity")
                metric = (r["threadBytes"] / r["ops"], r["processBytes"] / r["ops"])
                combined[(str(header["tiered"]), cell, mode)].append(metric)

        values = rows[-4:]
        require([r["byRef"] for r in values] == [False, True, True, False], f"{path}: invalid value control order")
        for row in values:
            require(row["kind"] == "value-shape" and row["count"] > 0, f"{path}: invalid value control")
            mode = "DirectRef" if row["byRef"] else "Stock"
            combined[(str(header["tiered"]), "unmanaged-value-shape", mode)].append(
                (row["threadBytes"] / row["count"], row["processBytes"] / row["count"]))

    def summarize(values):
        return {"min": min(values), "median": statistics.median(values), "max": max(values)}

    print(json.dumps({
        "configurations": sorted(configurations),
        "rows": [
            {"tiered": tiered, "cell": cell, "mode": mode, "samples": len(m),
             "thread": summarize([r[0] for r in m]), "process": summarize([r[1] for r in m])}
            for (tiered, cell, mode), m in sorted(combined.items())
        ],
    }, indent=2))


if __name__ == "__main__":
    main([Path(arg) for arg in sys.argv[1:]])
