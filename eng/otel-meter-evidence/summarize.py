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
            first_series = [r for r in rows if r["kind"] == "record" and r["mode"] == mode + "-first-series"
                            and r["cardinality"] == cardinality]
            assert len(first_series) == 2
            item["firstSeriesThreadBytes"] = [r["threadBytes"] for r in first_series]
            item["firstSeriesMedianThreadBytes"] = statistics.median(item["firstSeriesThreadBytes"])
        print(json.dumps(item), flush=True)
        result.append(item)
    isolation = [r for r in rows if r["kind"] == "isolation" and r["cardinality"] == cardinality]
    assert len(isolation) == 3
    for receipt in isolation:
        assert receipt["producerCompletedWhileExporterBlocked"]
        assert receipt["producerThread"] != receipt["exporterThread"]
        assert receipt["warmupSequence"] < receipt["blockedSequence"] < receipt["finalSequence"]
        for name in ("Started", "Completed", "DurationCount"):
            assert receipt["blockedReceipt"][name] == 2 * receipt["pairs"]
            assert receipt["receipt"][name] == 4 * receipt["pairs"]
        for snapshot in (receipt["blockedReceipt"], receipt["receipt"]):
            assert snapshot["Active"] == 0 and snapshot["InvalidPoints"] == 0
            for name in ("StartedPoints", "CompletedPoints", "ActivePoints", "DurationPoints"):
                assert snapshot[name] == 2 * cardinality
        print(json.dumps(receipt), flush=True)
    result.extend(isolation)
    full = next(r for r in result if r.get("cardinality") == cardinality and r.get("mode") == "full")
    rollup = next(r for r in result if r.get("cardinality") == cardinality and r.get("mode") == "rollup")
    comparison = {
        "kind": "rollup-tradeoff",
        "cardinality": cardinality,
        "producerNsChangePct": 100 * (rollup["medianNsPerPair"] / full["medianNsPerPair"] - 1),
        "firstSeriesBytesChangePct": 100 * (rollup["firstSeriesMedianThreadBytes"] / full["firstSeriesMedianThreadBytes"] - 1),
        "collectNsChangePct": 100 * (rollup["collectMedianNs"] / full["collectMedianNs"] - 1),
    }
    print(json.dumps(comparison), flush=True)
    result.append(comparison)
(root / "summary.json").write_text(json.dumps(result, indent=2) + "\n")
