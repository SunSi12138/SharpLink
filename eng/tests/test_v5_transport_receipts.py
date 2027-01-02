import runpy
from pathlib import Path
import unittest
from unittest.mock import patch

probe = runpy.run_path(str(Path(__file__).resolve().parents[1] / "perf/v5/transports.py"))


class TransportReceipts(unittest.TestCase):
    def setUp(self):
        metrics = dict(sendQueueUs=list(range(512)), admissionQueueUs=[], rss=1, cpuMs=1)
        self.client = dict(metrics=metrics, latencyUs=list(range(512)), bytes=256, workers=8, sessions=4,
                           elapsedSeconds=2, failures=0, handshakeUs=[1, 2, 3, 4], firstUs=[1, 2, 3, 4], parents=1)
        self.server = dict(metrics=metrics | {"admissionQueueUs": list(range(100, 612))}, executed=548, parents=1, sessions=4)

    def test_incomplete_or_nonfinite_samples_fail(self):
        for item in (dict(latencyUs=[]), dict(latencyUs=[float("nan")] * 512), dict(elapsedSeconds=0),
                     dict(failures=1), dict(sessions=3), dict(parents=4), dict(handshakeUs=[1])):
            with self.subTest(item=list(item)), self.assertRaises(ValueError):
                probe["summarize"]("shared", self.client | item, self.server)
        for item in (dict(executed=547), dict(parents=4), dict(sessions=3)):
            with self.subTest(item=list(item)), self.assertRaises(ValueError):
                probe["summarize"]("shared", self.client, self.server | item)
        with self.assertRaises(ValueError):
            probe["summarize"]("exclusive", self.client, self.server)
        for invalid in (dict(admissionQueueUs=[]), dict(admissionQueueUs=[-1] * 512),
                        dict(sendQueueUs=[]), dict(cpuMs=float("inf")), dict(rss=float("inf"))):
            with self.subTest(item=list(invalid)), self.assertRaises(ValueError):
                probe["summarize"]("shared", self.client, self.server | {"metrics": self.server["metrics"] | invalid})

    def test_boolean_values_never_count_as_measurements_or_shared_parent_counts(self):
        for endpoint, fields in ((self.client, ("parents", "elapsedSeconds", "failures", "handshakeUs",
                                                "firstUs", "latencyUs")),
                                 (self.server, ("parents",)),
                                 (self.client["metrics"], ("cpuMs", "rss", "sendQueueUs")),
                                 (self.server["metrics"], ("cpuMs", "rss", "sendQueueUs", "admissionQueueUs"))):
            for key in fields:
                value = endpoint[key]
                bad = [*value[:-1], True] if isinstance(value, list) else bool(value)
                with self.subTest(key=key), patch.dict(endpoint, {key: bad}), self.assertRaises(ValueError):
                    probe["summarize"]("shared", self.client, self.server)

    def test_percentile_and_cpu_are_derived_from_endpoint_samples(self):
        values = probe["summarize"]("shared", self.client, self.server)
        self.assertEqual(506, values["steadyP99Us"])
        self.assertEqual(506, values["serverQueueP99Us"])
        self.assertEqual(606, values["serverAdmissionQueueP99Us"])
        self.assertEqual(256, values["operationsPerSecond"])
        for mapping in ("exclusive", "tls"):
            self.assertEqual(values, probe["summarize"](mapping, self.client | {"parents": 4},
                                                        self.server | {"parents": 4}))

    @patch("subprocess.check_output")
    def test_link_parameters_and_drop_evidence_are_required(self, command):
        command.return_value = "qdisc netem 8001: root limit 1000 delay 10ms loss 0.5%\n Sent 12 pkt (dropped 3, "
        self.assertEqual(3, probe["link"]("netem")["dropped"])
        with self.assertRaises(ValueError):
            probe["link"]("loopback")
        command.return_value = "qdisc noqueue 0: root refcnt 2\n Sent 0 bytes 0 pkt (dropped 0, "
        self.assertEqual(0, probe["link"]("loopback")["dropped"])
        command.return_value = command.return_value.replace("dropped 0", "dropped 1")
        with self.assertRaises(ValueError):
            probe["link"]("loopback")
        self.assertEqual((9, 4), probe["drop_counts"](*(dict(dropped=n) for n in [1, 4, 8, 10])))
        with self.assertRaises(ValueError):
            probe["drop_counts"](*(dict(dropped=n) for n in [1, 4, 3, 10]))
        for invalid in ("qdisc noqueue", "qdisc netem delay 1ms loss 0.5% (dropped 3, ",
                        "qdisc netem delay 10ms loss 0.5%"):
            command.return_value = invalid
            with self.assertRaises(ValueError):
                probe["link"]("netem")
