import importlib.util
import json
from pathlib import Path
import unittest
from copy import deepcopy


SCRIPT = Path(__file__).resolve().parents[1] / "replay-split-resources.py"
SPEC = importlib.util.spec_from_file_location("split_resources", SCRIPT)
reader = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(reader)
PIN = "a" * 64


def pair(t, c, s):
    return dict(start=t, clientAt=t+1, end=t+2, clientBytes=c, serverBytes=s)


def report(retry=False):
    name = reader.RECOVERED if retry else reader.OFF
    session = "00ab00ab-00ab-00ab-00ab-00ab00ab00ab"
    n = 1024
    failures = n if retry else 0
    rpc = dict(schemaVersion=1, mode="resource", featureProfile=name, configuration="Release",
               runtimePatch="10.0.15", serverRuntimePatch="10.0.15", jit=True, runtimeProfile="Balanced",
               transport="tcp-loopback-two-process", concurrency=1, accounting="client-server-separate-processes",
               shape="prepared-generated-unary-int32-to-int32", method="RetryAsync(int)",
               physicalSession=session, serverPhysicalSession=session, sameSessionReused=True,
               clientDrained=True, serverDrained=True, warmupOperations=512, logicalCompleted=n, verifiedKeys=n,
               attempts=n+failures, unavailable=failures, latencyTicks=None)
    binding = dict(profile=name)
    for pid, role in enumerate(("client", "server"), start=10):
        rpc[role+"Pid"] = pid
        rpc[role+"CanaryDeadlineTicks"] = 1900 if retry else None
        rpc[role+"TypedHits"] = failures
        meter = dict(attempts=0, unexpected=0)
        if retry and role == "client":
            meter.update(attempts=2*n, retries=n)
        for side in ("client", "server"):
            ok = n if retry and side == role else 0
            count = 2 * ok if side == "server" else ok
            meter[side] = dict(started=count, completed=ok, activeAdded=count, activeRemoved=count, duration=ok)
            if count > ok:
                meter[side].update(failedUnavailable=n, unavailableDuration=n)
        rpc[role] = dict(frequency=None, elapsedTicks=None, cpuTicks=None, meterReceipt=meter)
        binding[role] = dict(pid=pid, startUtcTicks=100+pid, session=session, runtimePatch="10.0.15",
                             entrySha256=PIN.upper(), loadedClosureSha256=str(pid)*32, frequency=1000)
    window = dict(ready=1, begin=10, logical=100, clientDrained=115, serverDrained=120, drain=120)
    raw = dict(binding=binding, frequency=1000, periodMs=10, settleMs=250, window=window,
               baseline=pair(2, 901, 911), drained=pair(120, 902, 912), settled=pair(372, 903, 913),
               samples=[pair(9, 904, 914), pair(20, 98, 5), pair(50, 10, 99), pair(99, 905, 915)])
    peaks = dict(count=2, clientBytes=98, serverBytes=99, pairedSumBytes=109, firstGapTicks=12, maxGapTicks=49,
                 tailGapTicks=49, maxReadSpanTicks=2)
    return dict(schemaVersion=1, featureProfile=name, mode="resource", instrumented=True,
                measure="working-set-bytes", rpc=rpc,
                resources=dict(observerPid=12, raw=raw, finalBinding=deepcopy(binding),
                               status="DESCRIPTIVE", sampledPeaks=peaks))


def check(value, pin=PIN):
    return reader.replay(json.dumps(value).encode(), value["featureProfile"], pin)


class SplitResources(unittest.TestCase):
    def test_peak_is_paired_not_sum_or_outside_window(self):
        for retry in (True, False):
            self.assertEqual(109, check(report(retry))["sampledPeaks"]["pairedSumBytes"])

    def test_sparse_windows_are_never_zero_peaks(self):
        value = report()
        frame = value["resources"]
        frame["raw"]["samples"] = [pair(20, 98, 5)]
        frame["sampledPeaks"].update(count=1, serverBytes=5, pairedSumBytes=103, maxGapTicks=79, tailGapTicks=79)
        with self.assertRaises(ValueError):
            check(value)
        frame["status"] = "INCONCLUSIVE"
        self.assertEqual(1, check(value)["sampledPeaks"]["count"])
        frame["raw"]["samples"] = [pair(9, 500, 500), pair(99, 600, 600)]
        frame["sampledPeaks"] = None
        self.assertIsNone(check(value)["sampledPeaks"])

    def test_bad_provenance(self):
        data = json.dumps(report()).encode()
        with self.assertRaises(ValueError):
            reader.replay(data, reader.RECOVERED, PIN)
        with self.assertRaises(ValueError):
            check(report(), "c"*64)
        with self.assertRaises(ValueError):
            reader.replay(b'{"mode":"resource",' + data[1:], reader.OFF, PIN)

    def test_tampering(self):
        for path, bad in (
            ("rpc.client.cpuTicks", 0), ("rpc.server.elapsedTicks", 0), ("rpc.server.frequency", 1000),
            ("rpc.latencyTicks", []), ("rpc.serverDrained", False), ("rpc.sameSessionReused", False),
            ("rpc.serverPhysicalSession", ""), ("rpc.serverRuntimePatch", "10.0.16"),
            ("rpc.attempts", 1024), ("rpc.verifiedKeys", 1023), ("rpc.clientTypedHits", 0),
            ("rpc.client.meterReceipt.retries", 0), ("rpc.server.meterReceipt.server.unavailableDuration", 0),
            ("rpc.server.meterReceipt.client.started", 1), ("resources.observerPid", 10),
            ("resources.finalBinding.client.startUtcTicks", 123), ("resources.finalBinding.server.pid", 101),
            ("resources.raw.binding.server.loadedClosureSha256", "0"*64), ("resources.raw.frequency", 2000),
            ("resources.raw.window.drain", 115), ("resources.raw.window.clientDrained", 99),
            ("resources.raw.baseline.end", 11), ("resources.raw.settled.start", 371),
            ("resources.raw.drained.serverBytes", 0), ("resources.raw.periodMs", True),
            ("resources.raw.samples", [pair(20, 98, 5), pair(10, 10, 99)]),
            ("resources.sampledPeaks.pairedSumBytes", 197), ("resources.sampledPeaks.clientBytes", 99),
            ("resources.sampledPeaks.maxGapTicks", 30), ("resources.sampledPeaks.maxReadSpanTicks", 0),
            ("resources.sampledPeaks.tailGapTicks", 48), ("resources.sampledPeaks.count", 2.0)
        ):
            value = report(True)
            current = value
            *keys, last = path.split(".")
            for key in keys:
                current = current[key]
            current[last] = bad
            with self.subTest(path=path), self.assertRaises(ValueError):
                check(value)


if __name__ == "__main__":
    unittest.main()
