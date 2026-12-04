#!/usr/bin/env python3
"""Check both temporary overlays and keep attribution conservative."""
import sys
sys.dont_write_bytecode = True
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import run as subject


class ReadStartDriverTests(unittest.TestCase):
    def test_classification(self):
        node = dict(sameSource=True, sameRegistrations=True, freeListWasEmpty=True,
                    activeHeadChanged=True, activeHeadWasPriorFreeHead=False, headNextWasPriorHead=True,
                    activeHeadType="System.Threading.CancellationTokenSource+CallbackNode",
                    callbackStateIsReader=True)
        none = dict(node, activeHeadChanged=False)
        w = dict(returnedSourceType="StateMachineBox.StreamPipeReader",
                 firstSourceObservationOnReader=True, identityTrackingComplete=True,
                 external=none, internal=none)
        event = dict(site="ReadStart", bytes=216, witness=w)
        self.assertEqual(subject.classify(event), "BOX_SIGNATURE_FIRST_ON_READER")
        self.assertEqual(subject.classify(dict(event, witness=dict(w, firstSourceObservationOnReader=False))),
                         "UNRESOLVED")
        self.assertEqual(subject.classify(dict(event, bytes=80, witness=dict(w, external=node))),
                         "EXTERNAL_NODE_SIGNATURE")
        self.assertEqual(subject.classify(dict(event, bytes=80, witness=dict(w, internal=node))),
                         "INTERNAL_NODE_SIGNATURE")
        self.assertEqual(subject.classify(dict(event, bytes=80, witness=dict(w, external=node, internal=node))),
                         "AMBIGUOUS_BOTH_NODE_WITNESSES")
        self.assertEqual(subject.classify(dict(event, site="ReadAwaitStart", witness=None)), "OUTER_AWAIT_SCOPE")
        self.assertEqual(subject.classify(dict(event, bytes=1048)), "UNRESOLVED")

    def test_rpc_requires_positive_scope_witness(self):
        sample = dict(windows=[dict(kind="rpc", ordinal=4, read={
            "clientRead": dict(events=[dict(site="ReadStart", witness=None)])})])
        with self.assertRaises(RuntimeError):
            subject.read_rows(sample)

    def test_exact_source_anchors(self):
        root = Path(__file__).resolve().parents[3]
        for calibration in (True, False):
            with self.subTest(calibration=calibration), tempfile.TemporaryDirectory() as tmp:
                target = Path(tmp)
                subprocess.run(["git", "init", "-q", str(target)], check=True)
                paths = (subject.PROGRAM, subject.RUNTIME_PROJECT) if calibration else (
                    *subject.stable.HARNESS_FILES, subject.POOL, subject.WRITER,
                    subject.TRANSPORT, subject.RUNTIME_PROJECT)
                for path in paths:
                    (target / path).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(root / path, target / path)
                expected = subject.overlay_calibration(target) if calibration else subject.overlay_rpc(target)
                self.assertIn(str(subject.IDENTITY), expected)
                if calibration:
                    self.assertIn("--c03-readstart-calibration", (target / subject.PROGRAM).read_text())
                else:
                    self.assertIn("identityBefore", (target / subject.TRANSPORT).read_text())
                    self.assertIn("C03ReadWitness? Witness", (target / subject.PROBE).read_text())
                    self.assertIn("CaptureC03Residual", (target / subject.stable.FIXTURE).read_text())


if __name__ == "__main__":
    unittest.main()
