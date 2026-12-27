"""Offline checks for the paired probe. These tests never create a network namespace."""

from copy import deepcopy
from pathlib import Path
import runpy
from types import SimpleNamespace
import unittest


runner = runpy.run_path(str(Path(__file__).with_name("run-netem.py")))


class EvidenceTests(unittest.TestCase):
    def test_udp_segmentation_must_be_explicitly_off(self):
        verify = runner["verify_offloads"]
        flags = ("tcp-segmentation-offload: off\ngeneric-segmentation-offload: off\n"
                 "generic-receive-offload: off\n")
        for extra in ("", "\ttx-udp-segmentation: on", "\ttx-udp_tnl-segmentation: off"):
            with self.assertRaises(RuntimeError):
                verify(flags + extra, "test")
        verify(flags + "\ttx-udp-segmentation: off [fixed]\n", "test")

    def test_independent_receipts(self):
        validate = runner["validate_server"]
        args = SimpleNamespace(count=3, warmup=2)
        data = dict(serverSessionIds=["a", "b", "a"], callsPerServerSession={"a": 2, "b": 1})

        def receipt(index, method, session, left=0, right=0, output=0):
            return dict(id=index, method=method, sessionId=session, leftItems=left,
                        rightItems=right, outputItems=output)

        report = dict(started=6, duplicates=0, late=0, activeAtStop=0, active=0, incomplete=0,
                      forced=0, drained=True, calls=[
                          receipt(-1, "unary", "a"), receipt(-2, "unary", "a"),
                          receipt(-3, "named", "a", 8, 8), receipt(2, "duplex", "a", 8, 0, 8),
                          receipt(0, "unary", "a"), receipt(1, "named", "b", 8, 8)])
        self.assertEqual(validate(report, data, args)["measuredPerSession"], data["callsPerServerSession"])
        for field in ("duplicates", "late", "activeAtStop", "active", "incomplete", "forced"):
            with self.subTest(field=field), self.assertRaises(RuntimeError):
                validate(report | {field: 1}, data, args)
        for index, field, value in ((0, "id", -2), (2, "rightItems", 7), (3, "outputItems", 7),
                                    (4, "id", 3), (5, "method", "unary"), (5, "sessionId", "a")):
            bad = deepcopy(report)
            bad["calls"][index][field] = value
            with self.subTest(index=index, field=field), self.assertRaises(RuntimeError):
                validate(bad, data, args)


if __name__ == "__main__":
    unittest.main()
