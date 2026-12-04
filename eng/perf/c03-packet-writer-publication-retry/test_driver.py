#!/usr/bin/env python3
import sys
sys.dont_write_bytecode = True
import unittest
from pathlib import Path
import shutil
import tempfile

import run as writer


class WriterExperimentTests(unittest.TestCase):
    def test_target_must_be_reproduced_in_both_orders(self):
        comparison = dict(baselinePositiveMisses=3, candidateRecoveredAfterPositiveObservation=2,
                          savedPositiveMisses=3, savedNewWriters=2, savedNewBytes=1088)
        self.assertEqual(writer.site_status({"AB": comparison, "BA": comparison}),
                         "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY")
        for changes, expected in (
            ({"baselinePositiveMisses": 0}, "INCONCLUSIVE_TARGET_NOT_REPRODUCED"),
            ({"candidateRecoveredAfterPositiveObservation": 0}, "INCONCLUSIVE_OR_NO_SITE_SAVING"),
            ({"savedNewWriters": 0}, "INCONCLUSIVE_OR_NO_SITE_SAVING"),
            ({"savedNewBytes": -1}, "INCONCLUSIVE_OR_NO_SITE_SAVING"),
            ({"savedPositiveMisses": 0}, "INCONCLUSIVE_OR_NO_SITE_SAVING"),
        ):
            self.assertEqual(writer.site_status({"AB": comparison, "BA": dict(comparison, **changes)}), expected)

    def test_counter_delta(self):
        a = [1, 2, 3, 4, 100, 200]
        b = [2, 4, 6, 8, 220, 500]
        d = writer.counter_delta({"writerBefore": a, "writerAfter": b})
        self.assertEqual((d["newWriters"], d["recovered"], d["newBytes"]), (3, 7, 420))
        with self.assertRaises(RuntimeError):
            writer.counter_delta({"writerBefore": b, "writerAfter": a})

    def test_raw_nonregression_checks_all_windows_and_timing(self):
        a = dict(bytesPerRpc=.002, allRpcBytesPerRpc=.002, qps=100, cpuUsPerRpc=1)
        aa = {"meanDifference": .0001}
        self.assertTrue(writer.raw_pair(a, a, aa, .0001)["passes"])
        for changes in ({"bytesPerRpc": .004}, {"allRpcBytesPerRpc": .004}, {"qps": 96},
                        {"cpuUsPerRpc": 1.04}):
            self.assertFalse(writer.raw_pair(a, dict(a, **changes), aa, .0001)["passes"])

    def test_exact_candidate_overlay(self):
        root = Path(__file__).resolve().parents[3]
        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp)
            for rel in (*writer.stable.HARNESS_FILES, writer.PRODUCT):
                (target / rel).parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(root / rel, target / rel)
            writer.stable.overlay(target)
            writer.instrument(target, True)
            self.assertIn("CaptureWriterCensus", (target / writer.PRODUCT).read_text())
            self.assertIn("WriterBefore", (target / writer.stable.RUNNER).read_text())


if __name__ == "__main__":
    unittest.main()
