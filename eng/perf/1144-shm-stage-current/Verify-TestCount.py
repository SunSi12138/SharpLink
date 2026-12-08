#!/usr/bin/env python3
import json
import re
import sys
from pathlib import Path

expected = int(sys.argv[2])
path = Path(sys.argv[1])
text = re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", path.read_text(encoding="utf-8-sig", errors="replace"))
values = {}
for key in ("total", "failed", "succeeded", "skipped"):
    counts = re.findall(r"(?m)^\s*" + key + r":\s*([0-9,]+)\s*$", text)
    if len(counts) != 1:
        raise SystemExit(f"{path.name}: expected one TUnit {key} counter; got {counts}")
    values[key] = int(counts[0].replace(",", ""))
print(json.dumps({"scope": path.stem, "expected": expected, "observed": values}, sort_keys=True))
if values != dict(total=expected, failed=0, succeeded=expected, skipped=0):
    raise SystemExit(f"{path.name}: observed suite does not match the candidate census")
