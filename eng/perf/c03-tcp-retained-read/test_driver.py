#!/usr/bin/env python3
"""Exact overlay and conservative qualification checks."""
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import run as experiment


class RetainedReaderDriverTests(unittest.TestCase):
    def test_exact_product_and_census_overlays(self):
        repo = Path(__file__).resolve().parents[3]
        for candidate in (False, True):
            with self.subTest(candidate=candidate), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                subprocess.run(["git", "init", "-q", str(root)], check=True)
                for path in (*experiment.stable.HARNESS_FILES, experiment.TRANSPORT, experiment.SOCKET,
                             experiment.PREPARE):
                    (root / path).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(repo / path, root / path)
                experiment.prepare_repair(root)
                self.assertEqual(experiment.git(root, "hash-object", experiment.PREPARE.as_posix()),
                                 experiment.PREPARE_REPAIRED_BLOB)
                if candidate:
                    experiment.candidate(root)
                    socket = (root / experiment.SOCKET).read_text()
                    self.assertEqual(socket.count("useRetainedTcpReader: socket.ProtocolType == ProtocolType.Tcp"), 2)
                    self.assertIn("RetainedTcpPipeReader", (root / experiment.TRANSPORT).read_text())
                experiment.stable.overlay(root)
                experiment.instrument(root, candidate)
                self.assertIn("CaptureReadCensus", (root / experiment.stable.RUNNER).read_text())
                self.assertIn("EndStart(beforeRead)", (root / experiment.TRANSPORT).read_text())
                if candidate:
                    reader = (root / experiment.READER).read_text()
                    self.assertIn("EndFinish(beforeFinish)", reader)
                    self.assertIn("Record(15, GC.GetAllocatedBytesForCurrentThread() - beforeSubscribe)", reader)
                    start = reader.index("public override ValueTask<ReadResult> ReadAsync(")
                    stop = reader.index("public override bool TryRead(", start)
                    read = reader[start:stop]
                    self.assertEqual(read.count("awaiter.IsCompleted"), 1)
                    self.assertLess(read.index("var pending = _completion.Arm();"), read.index("if (awaiter.IsCompleted)"))
                    self.assertLess(read.index("_completion.DiscardUnpublished();"), read.index("awaiter.UnsafeOnCompleted(_resume);"))
                    self.assertIn("Record(5, GC.GetAllocatedBytesForCurrentThread() - beforeForward)",
                                  (root / experiment.TRANSPORT).read_text())

    def test_no_target_reproduction_or_scope_shifting_cannot_pass(self):
        def arm(target, scopes, size):
            return {"counts": dict(readStart216Scopes=target, totalReadScopes=scopes,
                                   totalReadBytes=size, readFinishScopes=0, readFinishBytes=0)}
        a = arm(4, 6, 1024)
        b = arm(0, 1, 80)
        yes = experiment.site_pair(a, b)
        self.assertEqual(experiment.site_status({"AB": yes, "BA": yes}),
                         "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY")
        no_target = experiment.site_pair(arm(0, 1, 80), b)
        self.assertEqual(experiment.site_status({"AB": yes, "BA": no_target}),
                         "INCONCLUSIVE_TARGET_NOT_REPRODUCED")
        for bad in (arm(1, 1, 216), arm(0, 6, 400), arm(0, 4, 1200)):
            self.assertEqual(experiment.site_status({"AB": yes, "BA": experiment.site_pair(a, bad)}),
                             "STOP_SITE_NO_NET_SAVING")

    def test_incremental_crossing_reduction_does_not_replace_the_original_gate(self):
        def arm(target, scopes, size, subscopes=None, subbytes=None, box=0):
            return {"counts": dict(subscribe32Scopes=target,
                                   subscribeScopes=target if subscopes is None else subscopes,
                                   subscribeBytes=32 * target if subbytes is None else subbytes,
                                   totalRead32Scopes=target, totalReadScopes=scopes,
                                   totalReadBytes=size, readStart216Scopes=box)}
        a = arm(8, 9, 336)
        yes = experiment.crossing_pair(a, arm(4, 5, 208))
        self.assertEqual(experiment.crossing_status({"AB": yes, "BA": yes}),
                         "CROSSING_SAVING_SUPPORTED_DIAGNOSTIC_ONLY")
        missing = experiment.crossing_pair(arm(0, 1, 80), arm(0, 1, 80))
        self.assertEqual(experiment.crossing_status({"AB": yes, "BA": missing}),
                         "INCONCLUSIVE_CROSSING_NOT_REPRODUCED")
        for bad in (arm(8, 9, 336), arm(4, 10, 240), arm(4, 5, 400),
                    arm(4, 5, 208, subscopes=9, subbytes=288),
                    arm(4, 5, 208, box=1)):
            self.assertEqual(experiment.crossing_status(
                {"AB": yes, "BA": experiment.crossing_pair(a, bad)}),
                "STOP_CROSSING_NO_INCREMENTAL_SAVING")

    def test_exact_counter_validation(self):
        n = len(experiment.KEYS)
        s = {"readBefore": [0] * n, "readAfter": [3, 328, 1, 1, 1] + [0] * (n - 5)}
        d = experiment.counter_delta(s)
        self.assertEqual(d["readStart216Scopes"], 1)
        self.assertEqual(d["readStart32Scopes"], 1)
        for bad in ([2, 328, 1, 1, 1] + [0] * (n - 5),
                    [3, 327, 1, 1, 1] + [0] * (n - 5),
                    [-1] + [0] * (n - 1), [0] * (n - 1)):
            with self.assertRaises(RuntimeError):
                experiment.counter_delta(dict(s, readAfter=bad))


if __name__ == "__main__":
    unittest.main()
