"""Synthetic evidence only. These checks need neither Git nor .NET."""
import unittest

import run


class ProbeChecks(unittest.TestCase):
    row = dict(n=1000, elapsedTicks=2_000_000, cpuTicks=30_000_000, allocatedBytes=6400,
               calls=1000, received=0, reads=0, frameBytes=15, contentions=0, collections=1)

    def metric(self, case="unary", **changes):
        return run.metrics({**self.row, **changes}, range(1000, 0, -1), 1_000_000, 1000, case)

    def test_nearest_rank_and_units(self):
        result = self.metric()
        self.assertEqual(result, dict(p50Us=500, p99Us=990, p999Us=999, opsPerSec=500,
                                      cpuUsPerOp=3000, avgCores=1.5, bytesPerOp=6.4))
        self.assertEqual(self.metric("pump", calls=0, reads=100, received=15000), result)

    def test_partial_windows(self):
        for bad in (dict(calls=999), dict(n=999), dict(elapsedTicks=999),
                    dict(allocatedBytes=-1), dict(case="pump", calls=0, reads=100, received=14999)):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                self.metric(**bad)

    scheduling = dict(voluntarySwitches=250, involuntarySwitches=0, userUs=2_100_000,
                      systemUs=900_000, completedWorkItems=1200, poolThreadsStart=7, poolThreadsEnd=6)

    def scheduled(self, case="unary", **changes):
        row = {k: v for k, v in self.row.items() if k not in run.DEFAULT_COUNTERS}
        row.update(n=500, calls=500, scheduling=self.scheduling)
        return run.metrics({**row, **changes}, range(500), 1_000_000, 500, case, scheduling=True)

    def test_scheduling_units_and_pairs(self):
        a = self.scheduled()
        self.assertEqual(a, dict(voluntarySwitchesPerKOp=500, involuntarySwitchesPerKOp=0,
                                 completedWorkItemsPerKOp=2400, cpuUsPerOp=6000, avgCores=1.5,
                                 poolThreadsStart=7, poolThreadsEnd=6, poolThreadsDelta=-1))
        self.assertEqual(self.scheduled("pump", calls=0, received=7500, reads=10), a)
        b = self.scheduled(scheduling={**self.scheduling, "voluntarySwitches": 125})
        pair = run.compare(a, b, run.SCHEDULING_METRICS)
        rows = [dict(order=order, **pair) for order in run.orders(1)]
        table = list(run.summarize({}, rows, run.SCHEDULING_METRICS))
        self.assertEqual([r["pct_voluntarySwitchesPerKOp"] for r in table], [-50] * 3)
        self.assertIsNone(pair["pct_involuntarySwitchesPerKOp"])
        self.assertIsNone(pair["pct_poolThreadsDelta"])
        self.assertNotIn("A_bytesPerOp", pair)
        self.assertNotIn("A_p99Us", pair)

    def test_scheduling_rejects_mixed_or_incomplete_windows(self):
        with self.assertRaises(ValueError):
            self.metric(scheduling=self.scheduling)
        for bad in (dict(allocatedBytes=0), dict(scheduling={}), dict(elapsedTicks=498),
                    dict(calls=499), dict(case="pump", calls=0, reads=5, received=7499),
                    dict(scheduling={**self.scheduling, "voluntarySwitches": -1}),
                    dict(scheduling={**self.scheduling, "poolThreadsEnd": True})):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                self.scheduled(**bad)

    def test_order_and_pairwise_medians(self):
        self.assertEqual(run.orders(1), ("AB", "BA"))
        self.assertEqual(run.orders(2), ("BA", "AB"))
        a = self.metric()
        ab = run.compare(a, self.metric(cpuTicks=60_000_000))
        ba = run.compare(self.metric(cpuTicks=120_000_000), a)
        table = list(run.summarize({}, [dict(order="AB", **ab), dict(order="BA", **ba)]))
        self.assertEqual([r["pct_cpuUsPerOp"] for r in table], [100, -75, 12.5])
        self.assertEqual(table[-1]["pairs"], 2)
        self.assertIsNone(run.compare(self.metric(allocatedBytes=0), a)["pct_bytesPerOp"])


if __name__ == "__main__":
    unittest.main()
