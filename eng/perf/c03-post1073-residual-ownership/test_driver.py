#!/usr/bin/env python3
"""Validate exact overlay anchors and fail-closed diagnostic accounting."""
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import shutil
import tempfile
import unittest

import run as evidence
import run_trace


class ResidualEvidenceTests(unittest.TestCase):
    def test_ownership_reconciliation(self):
        s = dict(tracksOwnership=True, active=0, pending=0, returning=0, ownershipMismatches=0,
                 rentStarts=100, rentSucceeded=100, returned=99, directReleased=1,
                 newWriters=8, retained=6, drops=1, drained=0)
        self.assertTrue(evidence.pool_settled(s))
        for changes in (dict(active=1), dict(pending=1), dict(returning=1), dict(ownershipMismatches=1),
                        dict(rentStarts=101), dict(returned=98), dict(retained=7)):
            self.assertFalse(evidence.pool_settled(dict(s, **changes)))

    def test_event_receipts_fail_closed(self):
        before = {"count": 1, "items": [{"ordinal": 1}], "lost": 0}
        after = {"count": 3, "items": [{"ordinal": 1}, {"ordinal": 2}, {"ordinal": 3}], "lost": 0}
        self.assertEqual(evidence.event_slice(before, after, "count", "items", "lost"),
                         [{"ordinal": 2}, {"ordinal": 3}])
        with self.assertRaises(RuntimeError):
            evidence.event_slice(before, dict(after, lost=1), "count", "items", "lost")
        with self.assertRaises(RuntimeError):
            evidence.event_slice(before, dict(after, items=after["items"][:-1]), "count", "items", "lost")
        with self.assertRaises(RuntimeError):
            evidence.difference({"x": 2}, {"x": 1}, ("x",))

    def test_source_anchors_for_both_diagnostic_modes(self):
        root = Path(__file__).resolve().parents[3]
        for inventory in (False, True):
            with self.subTest(inventory=inventory), tempfile.TemporaryDirectory() as tmp:
                target = Path(tmp)
                paths = (*evidence.stable.HARNESS_FILES, evidence.POOL, evidence.WRITER,
                         evidence.TRANSPORT, evidence.RUNTIME_PROJECT)
                for rel in paths:
                    (target / rel).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(root / rel, target / rel)
                # The temporary probe file is added to a git worktree in CI.
                import subprocess
                subprocess.run(["git", "init", "-q", str(target)], check=True)
                evidence.stable.overlay(target)
                evidence.instrument(target, inventory)
                pool = (target / evidence.POOL).read_text()
                writer = (target / evidence.WRITER).read_text()
                self.assertIn("RecordNew(observation, shell, activation)", pool)
                self.assertEqual("C03BeginLease(_c03)" in pool, inventory)
                self.assertEqual("C03EndLease(null)" in writer, inventory)
                self.assertIn("CaptureC03Residual", (target / evidence.stable.FIXTURE).read_text())
                self.assertIn("ReadAwaitStart", (target / evidence.TRANSPORT).read_text())

    def test_trace_reader_supports_both_profiles(self):
        root = Path(__file__).resolve().parents[3]
        with tempfile.TemporaryDirectory() as tmp:
            reader = Path(tmp)
            shutil.copyfile(root / run_trace.READER / "Program.cs", reader / "Program.cs")
            run_trace.configure_reader(reader)
            text = (reader / "Program.cs").read_text()
            self.assertIn('is not ("pending-timed" or "sync-timed")', text)
            self.assertIn("transport-read-stack", text)
            self.assertIn("(pending ? expected : 0)", text)
            self.assertIn("TRACE_COMPLETE_NO_MEASURED_TICKS", text)
            self.assertIn("&& samplerObserved;", text)
            self.assertNotIn("&& rpc.Length != 0", text)

    def test_trace_receipt_distinguishes_no_samples_from_invalid_collection(self):
        good = dict(status="DIAGNOSTIC_VALID_NOT_EXACT_BYTES",
                    measuredRpcOperations=run_trace.REPEATS * evidence.stable.PER_WORKER * 5 * 8,
                    eventsLost=0, rpcTicksWithoutStack=0, markerComplete=True,
                    samplerObserved=True, rpcTicks=1, warmupRpcTicks=2,
                    warmupRpcTicksWithStack=2)
        self.assertEqual(run_trace.validate_trace_summary(good), "DIAGNOSTIC_VALID_NOT_EXACT_BYTES")
        no_ticks = dict(good, status="TRACE_COMPLETE_NO_MEASURED_TICKS", rpcTicks=0)
        self.assertEqual(run_trace.validate_trace_summary(no_ticks), "TRACE_COMPLETE_NO_MEASURED_TICKS")
        for changes in (dict(eventsLost=1), dict(rpcTicksWithoutStack=1),
                        dict(markerComplete=False), dict(samplerObserved=False),
                        dict(measuredRpcOperations=0), dict(warmupRpcTicksWithStack=0),
                        dict(status="DIAGNOSTIC_VALID_NOT_EXACT_BYTES")):
            with self.subTest(changes=changes), self.assertRaises(RuntimeError):
                run_trace.validate_trace_summary(dict(no_ticks, **changes))


if __name__ == "__main__":
    unittest.main()
