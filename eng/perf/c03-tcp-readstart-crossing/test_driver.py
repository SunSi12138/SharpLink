#!/usr/bin/env python3
"""Exact overlay anchors and fail-closed scope accounting."""
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import run as subject


class CrossingDriverTests(unittest.TestCase):
    def test_exact_overlays(self):
        repo = Path(__file__).resolve().parents[3]
        for mode in ("calibration", "sites", "status"):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                subprocess.run(["git", "init", "-q", str(root)], check=True)
                paths = (subject.PROGRAM,) if mode == "calibration" else (
                    *subject.stable.HARNESS_FILES, subject.TRANSPORT, subject.SOCKET)
                for path in paths:
                    (root / path).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(repo / path, root / path)
                if mode == "calibration":
                    subject.calibration_overlay(root)
                    self.assertIn("--c03-socket-crossing-calibration", (root / subject.PROGRAM).read_text())
                else:
                    subject.scope_overlay(root, mode == "status")
                    reader = (root / subject.READER).read_text()
                    self.assertIn("C03ReadCrossingCensus.Stop(5, beforeSubscribe)", reader)
                    self.assertIn("C03ReadCrossingCensus.Stop(6, beforeSynchronousFinish)", reader)
                    self.assertIn("C03ReadCrossingCensus.Stop(7, beforePrefix)", reader)
                    self.assertEqual("completedBeforeSubscribe = awaiter.IsCompleted" in reader,
                                     mode == "status")
                    probe = (root / subject.PROBE).read_text()
                    self.assertIn("C03ReadCrossingCensus.CopyTo(result, Counters.Length);", probe)
                    self.assertIn("new long[Counters.Length + C03ReadCrossingCensus.Length]", probe)
                    self.assertIn("for (var i = 0; i < Counters.Length; i++)", probe)
                    self.assertNotIn("i < result.Length", probe)

    def test_counter_shape_and_histograms(self):
        before = [0] * subject.COUNTER_COUNT
        after = before.copy()
        i = subject.ORIGINAL_COUNT + subject.SITES.index("subscribe") * len(subject.FIELDS)
        after[i:i+6] = [2, 112, 1, 1, 0, 0]
        row = subject.delta(dict(readBefore=before, readAfter=after))
        self.assertEqual(row["sites"]["subscribe"]["32Scopes"], 1)
        for bad in ([1, 112, 1, 1, 0, 0], [2, 111, 1, 1, 0, 0], [-1, 0, 0, 0, 0, 0]):
            invalid = after.copy()
            invalid[i:i+6] = bad
            with self.assertRaises(RuntimeError):
                subject.delta(dict(readBefore=before, readAfter=invalid))
        with self.assertRaises(RuntimeError):
            subject.delta(dict(readBefore=before, readAfter=after[:-1]))


if __name__ == "__main__":
    unittest.main()
