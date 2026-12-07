import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
rows = {arm: json.loads((root / f"{arm}-multi.json").read_text()) for arm in ("A1", "A2", "B1", "B2", "A3")}
for row in rows.values():
    if not (row["Calls"] == 65536 and row["Warm"] == 32768 and row["Credit"] == 4 and
            row["Sources"] == 131072 and row["Naturals"] > 0 and
            row["ServerCredit"] == row["ClientCredit"] == 16777216):
        raise ValueError("Invalid multi-input shape or physical receipt")

def compare(stock, candidate):
    a, b = rows[stock], rows[candidate]
    return {"stock": stock, "candidate": candidate, "bytes_delta": b["BytesPerFlow"] - a["BytesPerFlow"],
            "qps_ratio": b["Qps"] / a["Qps"], "cpu_ratio": b["CpuUs"] / a["CpuUs"]}

aa = [compare("A1", "A2"), compare("A2", "A3")]
ab, ba = compare("A2", "B1"), compare("A3", "B2")
noise = max(abs(pair["bytes_delta"]) for pair in aa)
qualified = noise <= 64 and all(0.95 <= p["qps_ratio"] <= 1.05 and 0.95 <= p["cpu_ratio"] <= 1.05 for p in aa)
# These diagnostics do not waive any full performance gate or imply p99 coverage.
suitable = all(p["bytes_delta"] <= max(64, 2 * noise) and p["qps_ratio"] >= 0.95 and p["cpu_ratio"] <= 1.05 for p in (ab, ba))
status = "A/A unstable; no comparison conclusion" if not qualified else (
    "no measured short-control regression" if suitable else "short-control regression signal")
print(json.dumps({"scope": "short multi-input control; not formal performance", "status": status,
                  "A/A": aa, "AB": ab, "BA": ba, "raw": rows}, indent=2))
