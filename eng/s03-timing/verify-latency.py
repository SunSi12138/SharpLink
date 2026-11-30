#!/usr/bin/env python3
"""Recompute reported P50/P99 from the retained raw, nonaggregated measured stream timings."""
import gzip
import json
import math
from pathlib import Path
import struct
import sys

root = Path(sys.argv[1])
checked = 0
for line in (root/"rows.jsonl").read_text(encoding="utf-8").splitlines():
    row = json.loads(line)
    if "raw" not in row:
        continue
    blob = gzip.decompress((root/Path(row["command"][-1]).name).read_bytes())
    frequency, count = struct.unpack_from("<qi", blob)
    vals = sorted(n for n, in struct.iter_unpack("<q", blob[12:]))
    assert frequency > 0 and len(vals) == count == row["raw"]["run"]["Streams"] and vals[0] > 0
    for p, key in ((.5, "p50_us"), (.99, "p99_us")):
        expected = vals[math.ceil(p*count)-1]*1_000_000/frequency
        assert math.isclose(row["raw"][key],expected,rel_tol=1e-12)
    checked += 1
if checked == 0:
    raise RuntimeError("No valid measured stream latencies")
print(f"{checked} raw windows with fully reconciled samples and P50/P99")
