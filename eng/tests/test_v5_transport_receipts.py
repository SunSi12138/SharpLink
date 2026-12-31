import runpy
from pathlib import Path
import unittest
from unittest.mock import patch

probe = runpy.run_path(str(Path(__file__).resolve().parents[1] / "perf/v5/transports.py"))


class TransportReceipts(unittest.TestCase):
    def setUp(self):
        metrics = dict(sendQueueUs=list(range(512)), rss=1, cpuMs=1)
        self.client = dict(metrics=metrics, latencyUs=list(range(512)), bytes=256, workers=8, sessions=4,
                           elapsedSeconds=2, failures=0, handshakeUs=[1, 2, 3, 4], firstUs=[1, 2, 3, 4], parents=1)
        self.server = dict(metrics=metrics, executed=548)

    def test_incomplete_or_nonfinite_samples_fail(self):
        for item in (dict(latencyUs=[]), dict(latencyUs=[float("nan")] * 512), dict(elapsedSeconds=0),
                     dict(failures=1), dict(sessions=3), dict(parents=4), dict(handshakeUs=[1])):
            with self.subTest(item=list(item)), self.assertRaises(ValueError):
                probe["summarize"]("shared", self.client | item, self.server)
        with self.assertRaises(ValueError):
            probe["summarize"]("shared", self.client, self.server | {"executed": 547})
        with self.assertRaises(ValueError):
            probe["summarize"]("exclusive", self.client, self.server)

    def test_percentile_and_cpu_are_derived_from_endpoint_samples(self):
        values = probe["summarize"]("shared", self.client, self.server)
        self.assertEqual(506, values["steadyP99Us"])
        self.assertEqual(506, values["serverQueueP99Us"])
        self.assertEqual(256, values["operationsPerSecond"])

    @patch("subprocess.check_output")
    def test_link_parameters_and_drop_evidence_are_required(self, command):
        command.return_value = "qdisc netem 8001: root limit 1000 delay 10ms loss 0.5%\n Sent 12 pkt (dropped 3, "
        self.assertEqual(3, probe["link"]("netem")["dropped"])
        with self.assertRaises(ValueError):
            probe["link"]("loopback")
        for invalid in ("qdisc noqueue", "qdisc netem delay 1ms loss 0.5% (dropped 3, ",
                        "qdisc netem delay 10ms loss 0.5%"):
            command.return_value = invalid
            with self.assertRaises(ValueError):
                probe["link"]("netem")
