"""Synthetic cluster results. No transports or benchmark processes."""
from contextlib import redirect_stdout
from io import StringIO
import itertools
import unittest
from uuid import UUID

from report import render


def study():
    rows = []
    phases = ("Steady", "Slow", "Removed", "Recovered")
    policies = ("PowerOfTwo", "RoundRobin", "SharedCursor", "ProcessorCursor")
    for phase, c, policy in itertools.product(phases, (8, 32, 64), policies):
        calls = c * 64
        start = 2 if phase == "Removed" else 0
        live = 8 - start
        base, extra = divmod(calls, live // 2)
        nodes = [0] * (start // 2) + [base + (i < extra) for i in range(live // 2)]
        slots = [v for n in nodes for v in (n // 2, n - n // 2)]
        ids = range(3, 11) if phase == "Recovered" else range(start + 1, 9)
        shards = {"SharedCursor": [calls], "ProcessorCursor": [calls, 0]}.get(policy, [])
        rows.append(dict(round=1, phase=phase, concurrency=c, policy=policy, calls=calls,
                         nodes=nodes, connections=slots, peakOutstanding=c, cursorIncrements=shards,
                         sessions=[str(UUID(int=i)) for i in ids], elapsedTicks=1000, p99Ticks=50,
                         allocatedBytes=0, qps=calls * 1000, p99Us=50, bytesPerCall=0,
                         nodeMaxOverMean=max(nodes) * live / 2 / calls,
                         connectionMaxOverMean=max(slots) * live / calls))
    return dict(schema="cluster-study-v1", rounds=1, processors=2, operations=64, rows=rows,
                frequency=1_000_000, warmupPerWorker=32, delayMs=2)


class ReportTests(unittest.TestCase):
    def test_complete_round(self):
        with redirect_stdout(StringIO()) as text:
            render(study())
        self.assertEqual(len(text.getvalue().splitlines()), 49)

    def test_inconsistent_evidence(self):
        data = study()
        selected = data["rows"][3]
        for edits in (dict(cursorIncrements=[-1, 513]), dict(sessions=selected["sessions"] * 2),
                      dict(p99Ticks=1001, p99Us=1001), dict(peakOutstanding=True),
                      dict(connections=[0, 128] + [64] * 6, connectionMaxOverMean=2)):
            data["rows"][3] = {**selected, **edits}
            with self.subTest(edits=edits), self.assertRaises(ValueError):
                render(data)


if __name__ == "__main__":
    unittest.main()
