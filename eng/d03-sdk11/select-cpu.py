import json
import os
from pathlib import Path
import statistics
import sys
import time


def sample():
    return {int(p[0][3:]): list(map(int, p[1:9]))
            for line in Path("/proc/stat").read_text().splitlines()
            if (p := line.split()) and p[0].startswith("cpu") and p[0][3:].isdigit()}


def busy(a, b):
    delta = [y - x for x, y in zip(a, b)]
    return 100 * (sum(delta) - delta[3] - delta[4]) / max(1, sum(delta))


available = sorted(os.sched_getaffinity(0))
observed = {cpu: [] for cpu in available}
before = sample()
for _ in range(10):
    time.sleep(1)
    after = sample()
    for cpu in observed:
        observed[cpu].append(busy(before[cpu], after[cpu]))
    before = after
# Predeclared tie-break, selected before seeing any decode timings.
cpu = min(available, key=lambda c: (statistics.mean(observed[c]), max(observed[c]), c))
rate = observed[cpu]
passed = statistics.mean(rate) <= 10 and max(rate) <= 25
Path(sys.argv[1]).write_text(json.dumps(dict(cpu=cpu, observed=observed, passed=passed)) + "\n")
if not passed:
    raise SystemExit("No qualifying quiet CPU; benchmark did not start.")
print(cpu)
