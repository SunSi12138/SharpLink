#!/usr/bin/env python3
"""Reject missing, reduced, skipped or failed TUnit discoveries, even with exit 0."""
import json
from pathlib import Path
import re
import sys


def inspect(text, expected):
    text = re.sub(r"\x1b\[[0-9;]*m", "", text)
    counts = {}
    for key in ("total", "failed", "succeeded", "skipped"):
        matches = re.findall(r"\b" + key + r":\s*(\d+)\b", text)
        counts[key] = int(matches[-1]) if matches else (0 if key == "failed" else None)
    wanted = {"total": expected, "failed": 0, "succeeded": expected, "skipped": 0}
    if counts != wanted:
        raise ValueError(f"Unexpected TUnit receipt: {counts}; expected {wanted}")
    return counts


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: verify_test_log.py <log> <expected-count>")
    print(json.dumps(inspect(Path(sys.argv[1]).read_text(), int(sys.argv[2]))))
