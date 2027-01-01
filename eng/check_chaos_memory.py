"""Check that full-duration chaos reports use consistent, post-collection samples."""
import json
import math
from pathlib import Path
import sys


def number(n):
    return type(n) in (int, float) and math.isfinite(n)


def check(report):
    def require(ok, reason):
        if not ok:
            raise ValueError(f"Invalid chaos memory evidence: {reason}")

    duration = report["ActualElapsedSeconds"]
    interval = report["CheckpointIntervalSeconds"]
    rows = report["MemorySamples"]
    require(number(duration) and duration > 0 and number(interval) and interval > 0, "duration")
    require(type(rows) is list and len(rows) >= (3 if duration >= 2 * interval else 2), "missing checkpoints")
    require(rows[0]["ElapsedSeconds"] == 0 and rows[-1]["ElapsedSeconds"] == duration, "workload bounds")
    previous_index, previous_time = 0, 0
    for row in rows:
        t, index = row["ElapsedSeconds"], row["FullGcIndex"]
        heap, fragmentation = row["GcHeapSizeBytes"], row["GcFragmentedBytes"]
        size = row["RetainedBytes"]
        require(number(t) and t >= previous_time and type(index) is int and index > previous_index,
                "non-monotonic time or reused GC snapshot")
        # Preserve the live estimate as a diagnostic. It does not describe this GC.
        require(all(type(n) is int for n in (heap, fragmentation, size, row["TotalMemoryEstimateBytes"]))
                and heap > fragmentation >= 0 and size == heap - fragmentation, "inconsistent full GC")
        previous_time, previous_index = t, index

    start, end = report["RetainedMemoryStart"], report["RetainedMemoryEnd"]
    require(type(start) is int and type(end) is int and start == rows[0]["RetainedBytes"]
            and end == rows[-1]["RetainedBytes"], "endpoints")
    growth = report["RetainedMemoryGrowthPercent"]
    require(number(growth) and growth == (end - start) * 100.0 / start, "growth")
    last_six = report["LastSixHoursRetainedMemoryGrowthPercent"]
    if duration < 21600:
        require(last_six is None, "short runs have no six-hour window")
    else:
        baseline = next(r["RetainedBytes"] for r in rows if r["ElapsedSeconds"] >= duration - 21600)
        require(number(last_six) and last_six == (end - baseline) * 100.0 / baseline and last_six <= 5,
                "six-hour growth")


if __name__ == "__main__":
    check(json.loads(Path(sys.argv[1]).read_bytes()))
