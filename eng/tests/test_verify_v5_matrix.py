"""Negative controls for backend coverage, tail samples and unload evidence."""

from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import patch

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    MATRIX = runpy.run_path(str(ENG / "verify-v5-matrix.py"))


class MatrixTests(unittest.TestCase):
    def test_replay_requires_three_matching_backends_and_physical_release(self):
        def row():
            return dict(traces=MATRIX["TRACES"], ReservedStreamBytes=0, remoteBytes=0,
                        counts=dict(Products=2, Rows=4, Posts=1, ValidPosts=1, Sums=1, Joins=7, JoinExits=7))

        results = {backend: row() for backend in MATRIX["BACKENDS"]}
        unload = dict(generations=8, types=0, assemblies=0, contexts=0)
        result = dict(results=results, disconnects=list(results), unload=unload)
        check = MATRIX["validate_matrix"]
        check(result)
        for target, change in ((result, dict(disconnects=["static"])), (unload, dict(types=1)),
                               (unload, dict(generations=0)), (results["interpreted"], dict(remoteBytes=1)),
                               (results["static"], dict(traces=[])), (results["emit"]["counts"], dict(Joins=8))):
            with self.subTest(change=change), patch.dict(target, change), self.assertRaises(ValueError):
                check(result)

    def test_latency_nearest_rank_counts_and_per_output_denominator(self):
        cold, hot = {}, {}
        for name, outputs in MATRIX["METHODS"].items():
            cold[name] = dict(Us=10, Bytes=100, firstUs=5 if outputs else None)
            hot[name] = dict(latenciesUs=list(range(100, 0, -1)), firstUs=[1] * 100 if outputs else None,
                             Outputs=outputs, batchUs=10000, Bytes=32000, cpuMs=1, rssBytes=1024)
        result = dict(backend="emit", setup={name: dict(Us=1, Bytes=1024) for name in
                                            ("discover", "prepare", "plan", "bindMethods")},
                      samples=dict(cold=cold, hot=hot))

        def summary():
            return MATRIX["summarize"](result, "emit", 100)

        join = summary()["JoinAsync"]
        self.assertEqual((join["p50Us"], join["p99Us"], join["p999Us"]), (50, 99, 100))
        self.assertEqual((join["bytesPerCall"], join["bytesPerOutput"]), (320, 20))
        self.assertEqual((join["callsPerSecond"], join["outputsPerSecond"]), (10_000, 160_000))
        for change in (dict(firstUs=[1] * 99), dict(latenciesUs=[float("nan")] * 100),
                       dict(firstUs=[101] * 100), dict(Outputs=0), dict(batchUs=0)):
            with self.subTest(change=change), patch.dict(hot["JoinAsync"], change), self.assertRaises(ValueError):
                summary()
        with patch.dict(result, backend="interpreted"), self.assertRaises(ValueError):
            summary()


if __name__ == "__main__":
    unittest.main()
