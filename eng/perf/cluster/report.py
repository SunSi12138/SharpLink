"""Check a completed --cluster-study run and print within-round comparisons."""
import itertools
import json
import math
from pathlib import Path
from statistics import median
import sys
from uuid import UUID


def check(ok, label):
    if not ok:
        raise ValueError(f"invalid cluster study: {label}")


def counter(value):
    return type(value) is int and 0 <= value < 1 << 63


def report(path):
    render(json.loads(Path(path).read_text(encoding="utf-8")))


def render(data):
    check(data["schema"] == "cluster-study-v1", "schema")
    phases = ("Steady", "Slow", "Removed", "Recovered")
    levels = (8, 32, 64)
    policies = ("PowerOfTwo", "RoundRobin", "SharedCursor", "ProcessorCursor")
    check(all(counter(data[k]) and data[k] > 0 for k in ("rounds", "operations", "frequency", "processors"))
          and data["rounds"] <= 10 and 64 <= data["operations"] <= 8192, "bounds")
    check(data["warmupPerWorker"] == 32 and data["delayMs"] == 2, "workload")
    rounds = range(1, data["rounds"] + 1)
    rows = {}
    sessions = {}
    for row in data["rows"]:
        n, phase, c, policy = key = tuple(row[k] for k in ("round", "phase", "concurrency", "policy"))
        check(key not in rows and n in rounds and c in levels and phase in phases and policy in policies, key)
        check(all(counter(row[k]) for k in ("round", "concurrency", "calls", "elapsedTicks", "p99Ticks",
                                             "allocatedBytes", "peakOutstanding"))
              and 0 < row["p99Ticks"] <= row["elapsedTicks"], key)
        rows[key] = row
        calls = row["calls"]
        slots, nodes = row["connections"], row["nodes"]
        check(len(slots) == 8 and all(counter(v) for v in slots + nodes)
              and sum(slots) == calls == data["operations"] * c, key)
        if phase != "Slow":
            check(min(slots[2:] if phase == "Removed" else slots) > 0, key)
        check(nodes == [sum(slots[i:i + 2]) for i in range(0, 8, 2)], key)
        check((nodes[0] == 0) == (phase == "Removed"), key)
        live = nodes[1:] if phase == "Removed" else nodes
        check(min(live) > 0 and 0 < row["peakOutstanding"] <= c, key)
        if policy in ("RoundRobin", "SharedCursor"):
            check(max(live) - min(live) <= 1, key)
        shards = row["cursorIncrements"]
        width = {"SharedCursor": 1, "ProcessorCursor": data["processors"]}.get(policy, 0)
        check(len(shards) == width and all(counter(v) for v in shards)
              and sum(shards) == (calls if width else 0), key)
        ids = frozenset(UUID(value) for value in row["sessions"])
        check(len(row["sessions"]) == len(ids) == 2 * len(live) and all(v.int for v in ids)
              and sessions.setdefault((n, phase), ids) == ids, key)
        frequency = data["frequency"]
        for k, v in (("qps", calls * frequency / row["elapsedTicks"]),
                     ("p99Us", row["p99Ticks"] * 1e6 / frequency),
                     ("bytesPerCall", row["allocatedBytes"] / calls),
                     ("nodeMaxOverMean", max(live) * len(live) / calls),
                     ("connectionMaxOverMean", max(slots) * len(ids) / calls)):
            check(math.isclose(row[k], v) and math.isfinite(v) and v >= 0, (key, k))
    check(set(rows) == set(itertools.product(rounds, phases, levels, policies)), "matrix")
    for n in rounds:
        steady, slow, removed, recovered = (sessions[n, p] for p in phases)
        check(steady == slow and removed == steady & recovered, f"round {n} replacement")

    print("phase c policy base qps p99_us B/op node_max/mean conn_max/mean peak shards dQPS% dp99% dB/op")
    for phase, c, policy in itertools.product(phases, levels, policies):
        base = "SharedCursor" if policy == "ProcessorCursor" else "PowerOfTwo"
        pairs = [(rows[n, phase, c, policy], rows[n, phase, c, base]) for n in rounds]
        values = [median(r[k] for r, _ in pairs) for k in (
            "qps", "p99Us", "bytesPerCall", "nodeMaxOverMean", "connectionMaxOverMean",
            "peakOutstanding")]
        values.append(median(sum(v > 0 for v in r["cursorIncrements"]) for r, _ in pairs))
        values.extend(median(100 * (r[k] / b[k] - 1) for r, b in pairs) for k in ("qps", "p99Us"))
        values.append(median(r["bytesPerCall"] - b["bytesPerCall"] for r, b in pairs))
        print(phase, c, policy, base, *(f"{v:.3f}" for v in values))


if __name__ == "__main__":
    report(sys.argv[1])
