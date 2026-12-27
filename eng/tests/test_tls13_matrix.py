"""Exercise the TLS matrix arithmetic without launching the benchmark."""
from pathlib import Path
import runpy
import unittest


matrix = runpy.run_path(str(Path(__file__).resolve().parents[1] / "run-tls13-matrix.py"))


class Tls13MatrixTests(unittest.TestCase):
    def test_process_bytes_per_completed_rpc(self):
        timing = dict(frequency=1000, elapsedTicks=64, processCpuTimeSpanTicks=100,
                      operationsPerSecond=2000, latencyTicks=[2] * 128,
                      p50Ticks=2, p95Ticks=2, p99Ticks=2,
                      allocationCounter="GC.GetTotalAllocatedBytes(precise: true)",
                      allocationWindow="worker-launch-through-logical-completion",
                      processAllocatedBytesStart=10000, processAllocatedBytesEnd=11280,
                      processAllocatedBytes=1280, processAllocatedBytesPerRpc=10.0)
        metrics = matrix["timing_metrics"](timing, 128, 16)
        self.assertEqual(metrics["processAllocatedBytes"], 1280)
        self.assertEqual(metrics["processAllocatedBytesPerRpc"], 10.0)
        for change in (dict(processAllocatedBytesEnd=9999), dict(processAllocatedBytes=11280),
                       dict(processAllocatedBytesPerRpc=80), dict(processAllocatedBytesStart=True),
                       dict(allocationWindow="through-drain"), dict(allocationCounter="thread")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                matrix["timing_metrics"]({**timing, **change}, 128, 16)

    def test_independent_modes_at_selected_concurrencies(self):
        for workers in (matrix["DEFAULT_CONCURRENCY"], (16, 64), (1, 8, 16, 32, 64)):
            rows = list(matrix["plan"](2, workers))
            self.assertEqual(len({row["name"] for row in rows}), 16 * len(workers))
            for row in rows:
                key = "processAllocatedBytesPerRpc" if row["mode"] == "timing" else "sslWritesPerRpc"
                row["metrics"] = {key: row["repetition"]}
            groups = matrix["summarize"](rows, 2, workers)
            self.assertEqual(len(groups), 4 * len(workers))
            for group in groups:
                self.assertEqual(group["timing"], {"processAllocatedBytesPerRpc": 1.5})
                self.assertEqual(group["writes"], {"sslWritesPerRpc": 1.5})
            with self.assertRaises(ValueError):
                matrix["summarize"](rows[:-1], 2, workers)
