#!/usr/bin/env python3
"""Fail closed on product overlay drift, counter overlap or gate weakening."""
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import run as experiment


class LifetimeReaderDriverTests(unittest.TestCase):
    def test_exact_overlays_all_three_variants(self):
        repo = Path(__file__).resolve().parents[3]
        for variant in ("dev", "v1", "v4"):
            with self.subTest(variant=variant), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                subprocess.run(["git", "init", "-q", str(root)], check=True)
                for path in (*experiment.stable.HARNESS_FILES, experiment.TRANSPORT,
                             experiment.SOCKET, experiment.PREPARE):
                    (root / path).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(repo / path, root / path)
                experiment.prepare_repair(root)
                self.assertEqual(experiment.git(root, "hash-object", experiment.PREPARE.as_posix()),
                                 experiment.PREPARE_REPAIRED_BLOB)
                if variant != "dev":
                    experiment.candidate(root)
                    if variant == "v1":
                        experiment.restore_frozen_reader(repo, root)
                        self.assertEqual(experiment.git(root, "hash-object", experiment.READER.as_posix()),
                                         experiment.FROZEN_READER_BLOB)
                    socket = (root / experiment.SOCKET).read_text()
                    self.assertEqual(socket.count("useRetainedTcpReader: socket.ProtocolType == ProtocolType.Tcp"), 2)
                experiment.stable.overlay(root)
                experiment.instrument(root, variant)
                self.assertIn("CaptureReadCensus", (root / experiment.stable.RUNNER).read_text())
                transport = (root / experiment.TRANSPORT).read_text()
                self.assertIn("EndStart(beforeRead)", transport)
                self.assertIn("EndOutsideStart(35, beforeAdvance)", transport)
                self.assertIn("Record(5, GC.GetAllocatedBytesForCurrentThread() - beforeForward)", transport)
                if variant != "dev":
                    reader = (root / experiment.READER).read_text()
                    self.assertIn("EndFinish(beforeFinish)", reader)
                    if variant == "v4":
                        self.assertIn("Task.Run(RunReceiveWorkerAsync)", reader)
                        self.assertIn("count = await read.ConfigureAwait(false);", reader)
                        self.assertIn("await _worker.ConfigureAwait(false);", reader)
                        self.assertIn("EndOutsideStart(20, before)", reader)
                        self.assertIn("EndOutsideStart(25, before)", reader)
                        self.assertIn("Record(30, GC.GetAllocatedBytesForCurrentThread() - beforeHandoff)", reader)
                        self.assertNotIn("awaiter.UnsafeOnCompleted(_resume);", reader)
                    else:
                        self.assertIn("awaiter.UnsafeOnCompleted(_resume);", reader)
                        self.assertIn("Record(15, GC.GetAllocatedBytesForCurrentThread() - beforeSubscribe)", reader)

    def test_counter_shape_and_histograms(self):
        n = len(experiment.KEYS)
        self.assertEqual(n, 40)
        row = {"readBefore": [0] * n, "readAfter": [3, 328, 1, 1, 1] + [0] * (n - 5)}
        actual = experiment.counter_delta(row)
        self.assertEqual(actual["readStart216Scopes"], 1)
        self.assertEqual(actual["readStart32Scopes"], 1)
        for bad in ([2, 328, 1, 1, 1] + [0] * (n - 5),
                    [3, 327, 1, 1, 1] + [0] * (n - 5),
                    [-1] + [0] * (n - 1), [0] * (n - 1)):
            with self.assertRaises(RuntimeError):
                experiment.counter_delta(dict(row, readAfter=bad))

    def test_nested_subscription_and_handoff_not_added_twice(self):
        counts = dict.fromkeys(experiment.KEYS, 0)
        for site in ("readStart", "subscribe", "handoff", "workerIdle", "readAdvance"):
            counts[site + "Scopes"] = 1
            counts[site + "Bytes"] = 32
            counts[site + "32Scopes"] = 1
        # Synthetic nested scopes overlap readStart; separate idle and
        # Advance extents increase only the expanded observed totals.
        sample = dict(ordinal=4, kind="rpc", requested=10, totalBytes=96,
                      readBefore=[0] * len(experiment.KEYS),
                      readAfter=[counts[k] for k in experiment.KEYS])
        with patch.object(experiment.stable, "collect",
                          return_value=dict(allRpcOperations=10, allRpcBytes=96, strictZero="FAIL")):
            result = experiment.census_summary(dict(samples=[sample], warmupSamples=[]), True)
        actual = result["counts"]
        self.assertEqual(actual["totalReadScopes"], 1)
        self.assertEqual(actual["totalReadBytes"], 32)
        self.assertEqual(actual["observedReadScopes"], 3)
        self.assertEqual(actual["observedReadBytes"], 96)

    @staticmethod
    def arm(box, read, size, observed=None, observed_bytes=None, read32=0,
            sub32=0, observed32=None, observed216=None):
        return {"counts": dict(
            readStart216Scopes=box, totalReadScopes=read, totalReadBytes=size,
            readFinishScopes=0, readFinishBytes=0, totalRead32Scopes=read32,
            subscribeScopes=sub32, subscribeBytes=32 * sub32, subscribe32Scopes=sub32,
            observedReadScopes=read if observed is None else observed,
            observedReadBytes=size if observed_bytes is None else observed_bytes,
            observedRead32Scopes=read32 if observed32 is None else observed32,
            observedRead216Scopes=box if observed216 is None else observed216)}

    def test_original_dev_gate_and_new_worker_extents_both_required(self):
        a = self.arm(4, 5, 944)
        b = self.arm(0, 1, 80)
        yes = experiment.site_pair(a, b)
        self.assertEqual(experiment.site_status({"AB": yes, "BA": yes}),
                         "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY")
        no_target = experiment.site_pair(self.arm(0, 1, 80), b)
        self.assertEqual(experiment.site_status({"AB": yes, "BA": no_target}),
                         "INCONCLUSIVE_TARGET_NOT_REPRODUCED")
        for bad in (self.arm(1, 1, 216), self.arm(0, 5, 400), self.arm(0, 1, 944),
                    self.arm(0, 1, 80, observed=5),
                    self.arm(0, 1, 80, observed_bytes=1000),
                    self.arm(0, 1, 80, observed216=1)):
            self.assertEqual(experiment.site_status(
                {"AB": yes, "BA": experiment.site_pair(a, bad)}),
                "STOP_SITE_NO_NET_SAVING")

    def test_absent_manual_subscription_alone_cannot_qualify(self):
        a = self.arm(0, 9, 336, read32=8, sub32=8)
        yes = experiment.crossing_pair(a, self.arm(0, 1, 80))
        self.assertEqual(experiment.crossing_status({"AB": yes, "BA": yes}),
                         "CROSSING_SAVING_SUPPORTED_DIAGNOSTIC_ONLY")
        missing = experiment.crossing_pair(self.arm(0, 1, 80), self.arm(0, 1, 80))
        self.assertEqual(experiment.crossing_status({"AB": yes, "BA": missing}),
                         "INCONCLUSIVE_CROSSING_NOT_REPRODUCED")
        for bad in (self.arm(0, 9, 336, read32=8),
                    self.arm(0, 1, 32, read32=1, sub32=1),
                    self.arm(0, 1, 80, observed=10),
                    self.arm(0, 1, 80, observed_bytes=400),
                    self.arm(0, 1, 80, observed32=8),
                    self.arm(0, 1, 80, observed216=1)):
            self.assertEqual(experiment.crossing_status(
                {"AB": yes, "BA": experiment.crossing_pair(a, bad)}),
                "STOP_CROSSING_NO_INCREMENTAL_SAVING")


if __name__ == "__main__":
    unittest.main()
