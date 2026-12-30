"""Offline checks of the independent priority-lane netem comparison."""

from contextlib import redirect_stderr
from io import StringIO
from pathlib import Path
import runpy
import unittest
from unittest.mock import patch


runner = runpy.run_path(str(Path(__file__).with_name("run-netem.py")))


class LaneTests(unittest.TestCase):
    def options(self, *args):
        argv = ["probe", "--scenario", "lanes", "--mode", "p99", "--dll", __file__, "--output", "unused"]
        with patch("sys.argv", argv + list(args)), redirect_stderr(StringIO()):
            return runner["options"]()

    def test_order_and_arguments(self):
        args = self.options()
        self.assertEqual((args.rounds, args.sessions, args.concurrency), (4, 3, 16))
        self.assertEqual(self.options("--mode", "smoke").rounds, 1)
        for change in (("--rounds", "3"), ("--baseline-dll", __file__), ("--sessions", "17"), ("--clean-link",)):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                self.options(*change)
        for arm in ("quic-split", "quic-lanes"):
            for role in ("server", "client"):
                self.assertEqual(runner["probe_settings"](args, role, arm, None), ("SHARPLINK_QUIC_COUNTERS=1",))
                command = runner["probe_arguments"](args, role, arm, 1337, "ca")
                self.assertEqual(command[:2], (role, arm))

    def test_lane_traffic_per_dedicated_session(self):
        args = self.options()
        ids = [c * 32 + "/0" for c in "abc"]
        records = [dict(id=i, sent=[1, 0, 10, 5], received=[2, 8, 0, 4]) for i in ids]
        sample = dict(transport="quic-lanes", sessions=3, concurrency=16, count=3000, warmup=30, workload="mixed",
                      topologyValid=True, authenticated=True, errors=0, workers=None, physicalConnections=3,
                      dialAttempts=3, streamsOpened=12, mapping=None, initial=None, laneBatches=records,
                      sessionIds=ids, callsPerServerSession={c * 32 + "/0": 1000 for c in "def"})
        check = runner["validate_topology"]
        check(sample, args, "quic-lanes")
        split = sample | dict(transport="quic-split", streamsOpened=3, laneBatches=None)
        check(split, args, "quic-split")
        with self.assertRaises(RuntimeError):
            check(split | dict(laneBatches=records), args, "quic-split")
        for change in (dict(streamsOpened=3), dict(physicalConnections=1), dict(dialAttempts=4),
                       dict(laneBatches=records[:2] + records[:1]), dict(laneBatches=None),
                       dict(laneBatches=[r | dict(sent=[1, 0, 10, 0]) for r in records]),
                       dict(laneBatches=[r | dict(received=[2, 0, 0, 4]) for r in records]),
                       dict(laneBatches=[r | dict(sent=[1, True, 10, 1]) for r in records]),
                       dict(laneBatches=[r | dict(sent=[1, 0, 10]) for r in records]),
                       dict(callsPerServerSession={"f" * 32 + f"/{4 * i}": 1000 for i in range(3)})):
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                check(sample | change, args, "quic-lanes")

    def test_paired_ratios_and_receipts(self):
        plan = runner["run_order"]("lanes", 4)
        self.assertEqual(plan, [["quic-split", "quic-lanes"], ["quic-lanes", "quic-split"]] * 2)
        rows = []
        for number, arms in enumerate(plan, 1):
            for arm in arms:
                scale = 2 if arm == "quic-lanes" else 1
                rows.append(dict(arm=arm, round=number, transport=arm, cipherSuite="AES", throughput=4 * scale,
                                 cpu=dict(totalUsPerRpc=6 / scale, allocatedBytesPerRpc=20 * scale),
                                 metrics={kind: dict(p99Us=10 / scale) for kind in runner["KINDS"]},
                                 probeSha256="probe", transportSha256="dll", concurrency=16,
                                 pool=dict(sessions=3), physicalConnections=3, dialAttempts=3,
                                 streamsOpened=12 if scale == 2 else 3,
                                 prepareUs=1, connectUs=2, firstCallUs=3))
        check = runner["controls"]
        result = check(rows, plan, "lanes")["quic-lanes/quic-split"]
        self.assertEqual(result["median"], dict(throughput=2, cpu=0.5, allocated=2, unaryP99=0.5,
                                               namedP99=0.5, duplexP99=0.5, preparation=1, connect=1, firstCall=1))
        for change in (dict(streamsOpened=12), dict(cipherSuite="changed"), dict(transportSha256="changed"),
                       dict(concurrency=64), dict(physicalConnections=1)):
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                check([rows[0] | change, *rows[1:]], plan, "lanes")
        with self.assertRaises(RuntimeError):
            check(rows, plan[::-1], "lanes")


if __name__ == "__main__":
    unittest.main()
