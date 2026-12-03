from pathlib import Path
import json
import statistics
import sys

root = Path(sys.argv[1])
rows = []
for path in sorted(root.glob("*.jsonl")):
    for line in path.read_text().splitlines():
        if line.startswith("{"):
            rows.append(json.loads(line))

result = []
for cardinality in (32, 256):
    for mode in ("off", "listener", "full", "rollup"):
        subset = [row for row in rows if row["kind"] == "record" and row["mode"] == mode
                  and row["cardinality"] == cardinality and row["sample"] >= 0]
        assert len(subset) == 10, (cardinality, mode, len(subset))
        collect = [row for row in rows if row["kind"] == "collect" and row["mode"] == mode
                   and row["cardinality"] == cardinality and row["sample"] >= 0]
        if mode in ("full", "rollup"):
            assert len(collect) == 10
        else:
            assert not collect
        item = {
            "cardinality": cardinality, "mode": mode, "samples": len(subset),
            "producerMedianBytesPerPair": statistics.median(r["threadBytesPerPair"] for r in subset),
            "producerMaxBytesPerPair": max(r["threadBytesPerPair"] for r in subset),
            "producerStrictZero": all(r["threadBytes"] == 0 for r in subset),
            "processMedianBytesPerPair": statistics.median(r["processBytesPerPair"] for r in subset),
            "medianNsPerPair": statistics.median(r["nsPerPair"] for r in subset),
        }
        if collect:
            item["collectMedianThreadBytes"] = statistics.median(r["threadBytes"] for r in collect)
            item["collectMedianProcessBytes"] = statistics.median(r["processBytes"] for r in collect)
            item["collectMedianNs"] = statistics.median(r["ns"] for r in collect)
            item["durationSeries"] = collect[-1]["receipt"]["DurationPoints"]
        print(json.dumps(item), flush=True)
        result.append(item)
    isolation = [r for r in rows if r["kind"] == "isolation" and r["cardinality"] == cardinality]
    assert len(isolation) == 1 and isolation[0]["producerCompletedWhileExporterBlocked"]
    print(json.dumps(isolation[0]), flush=True)
    result.extend(isolation)
(root / "summary.json").write_text(json.dumps(result, indent=2) + "\n")
