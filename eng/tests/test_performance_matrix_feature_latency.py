"""Synthetic, offline feature latency checks; no RPC, compiler or clock required."""
import importlib.util
import json
from argparse import Namespace
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("feature_latency", Path(__file__).resolve().parents[1] / "feature_latency.py")
latency = importlib.util.module_from_spec(spec)
spec.loader.exec_module(latency)


def named():
    return dict(schemaVersion=1, mode="performance", featureProfile="tcp-named-stream-credit512",
                frequency=2_000_000, windows=[dict(kind="timed-stream", flows=128,
                    latencyTicks=list(range(128, 0, -1)), elapsedTicks=9500, sameSessionDrained=True)])


class FeatureLatencyTests(unittest.TestCase):
    def test_named_credit_separates_caller_and_window_without_inventing_drain_time(self):
        raw = named()
        result = latency.describe_feature_latency(raw)
        self.assertEqual(named(), raw)
        calls = result["logical"]
        self.assertEqual(128, calls["sampleCount"])
        self.assertEqual(2_000_000, calls["frequencyHz"])
        self.assertEqual(dict(p50=64, p95=122, p99=127, p999=128), calls["nearestRanks"])
        self.assertEqual(dict(p50=32, p95=61, p99=63.5, p999=64), calls["latencyMicroseconds"])
        self.assertIs(calls["p999UsesMaximumRank"], True)
        self.assertEqual(dict(windowTicks=9500, frequencyHz=2_000_000), result["clientThroughLocalDrain"])
        self.assertEqual(dict(sameSessionDrained=True, drainOnlyMicroseconds=None), result["physical"])

    def test_rank_boundaries_ties_and_zero(self):
        for n, p999 in ((1, 1), (512, 512), (999, 999), (1000, 999), (2000, 1998)):
            point = latency.describe_ticks(list(range(n)), expected_count=n, frequency=1_000_000)
            self.assertEqual(p999 - 1, point["latencyMicroseconds"]["p999"])
            self.assertIs(point["p999UsesMaximumRank"], p999 == n)
        tied = latency.describe_ticks([3, 3, 3], expected_count=3, frequency=12_000_000)
        self.assertEqual(dict(p50=.25, p95=.25, p99=.25, p999=.25), tied["latencyMicroseconds"])
        self.assertIs(tied["p999UsesMaximumRank"], True)

    def test_missing_or_illegal_samples_and_clock(self):
        for bad in (False, True, -1, 1 << 63, None, 1.0, "1", float("nan"), float("inf")):
            with self.assertRaises(ValueError):
                latency.describe_ticks([bad], expected_count=1, frequency=1)
            with self.assertRaises(ValueError):
                latency.describe_ticks([1], expected_count=bad, frequency=1)
            with self.assertRaises(ValueError):
                latency.describe_ticks([1], expected_count=1, frequency=bad)
        for values, n, frequency in ((None, 1, 1), ([], 0, 1), ([], 1, 1), ([1], 2, 1),
                                     ([1, 1], 1, 1), ([1], 1, 0), ("1", 1, 1)):
            with self.assertRaises(ValueError):
                latency.describe_ticks(values, expected_count=n, frequency=frequency)

    def test_incompatible_modes_missing_drain_duplicate_or_wrong_window(self):
        for key, value in (("schemaVersion", True), ("mode", "allocation"), ("featureProfile", "unknown"),
                           ("windows", []), ("windows", named()["windows"] * 2)):
            with self.assertRaises(ValueError):
                latency.describe_feature_latency({**named(), key: value})
        for key, value in (("kind", "control"), ("sameSessionDrained", False), ("sameSessionDrained", 1),
                           ("elapsedTicks", 8255), ("elapsedTicks", None), ("latencyTicks", None)):
            raw = named()
            raw["windows"][0][key] = value
            with self.assertRaises(ValueError):
                latency.describe_feature_latency(raw)

    def test_oneway_independent_clocks_do_not_supply_latency(self):
        raw = dict(schemaVersion=1, mode="performance", featureProfile="tcp-oneway-plain",
                   windows=[dict(client=dict(elapsedTicks=100, frequency=10),
                                 server=dict(elapsedTicks=800, frequency=80))])
        self.assertEqual(dict(featureProfile="tcp-oneway-plain", latency="not-measured"),
                         latency.describe_feature_latency(raw))


class LatencyReplayTests(unittest.TestCase):
    def test_replay_only_after_validation_and_never_rewrite_receipts(self):
        script = Path(__file__).resolve().parents[1] / "verify-feature-batches.py"
        module = importlib.util.spec_from_file_location("batches", script)
        batches = importlib.util.module_from_spec(module)
        module.loader.exec_module(batches)
        matrix = batches.matrix
        profiles = ["tcp-named-stream-credit512", "tcp-oneway-plain", "tcp-unary-plain"]
        plan = matrix.make_plan(Namespace(mode="performance", feature_profile=profiles))
        commit = "a" * 40
        session = "00000000-0000-0000-0000-000000000119"

        def synthetic(command, **kwargs):
            path = Path(command[-1])
            name = path.parent.name
            entry = plan["profiles"][profiles.index(name)]
            report = dict(schemaVersion=1, featureProfile=name, mode="performance",
                          shape=entry["shape"], transport=entry["transport"], configuration="Release",
                          runtimeProfile="Balanced", runtimePatch="10.0.15", jit=True, physicalSession=session,
                          serverPhysicalSession=session, clientPid=3, serverPid=4, concurrency=1)
            if name == profiles[0]:
                report.update(named())
                report["creditWitness"] = dict(creditBytes=512, clientWaiters=2, completedItemsPerDirection=256,
                                               directionCount=2, directions=[1, 2], sameSession=True, separateWindow=True)
                side = dict(startAllocatedBytes=0, logicalAllocatedBytes=0, drainedAllocatedBytes=0,
                            completed=128, cpuTicks=100)
                report["windows"][0].update(itemsPerDirection=1024, totalInputItems=128 * 2048, client=side, server=side)
            elif name == profiles[1]:
                clock = dict(elapsedTicks=100, frequency=1000, cpuTicks=1000)
                report.update(clientIssuers=1, windows=[
                    dict(id=i, kind=kind, localAccepted=n, remoteReceived=n, remoteCompleted=n,
                         sameSessionDrained=True, client=clock, server=clock)
                    for i, (kind, n) in enumerate(entry["windows"])])
            else:
                side = dict(started=0, completed=0, activeAdded=0, activeRemoved=0, duration=0)
                n = entry["operations"]
                report.update(operations=n, meterMode="off", meterInstrumentCount=1, meterValid=True,
                              meterReceipt=dict(client=side, server=side, unexpected=0, attempts=0),
                              frequency=1000, elapsedTicks=n, cpuTicks=100, latencyTicks=[1] * n,
                              sameSessionDrained=True)
            matrix.write_new(path, report)
            return Namespace(returncode=0)

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "batch"
            expected = Path(tmp) / "expected.json"
            matrix.write_new(expected, plan)
            binary = Path(tmp) / "synthetic.txt"
            binary.write_bytes(b"fixture")
            dll = matrix.hashlib.sha256(binary.read_bytes()).hexdigest()
            with patch.object(matrix, "BENCHMARK", binary), \
                    patch.object(matrix.subprocess, "check_output", side_effect=[commit, ""]), \
                    patch.object(matrix.subprocess, "run", side_effect=synthetic), patch("builtins.print"):
                self.assertEqual(0, matrix.run(Namespace(output=root, dotnet="never-executed"), plan))

            def run(*flags):
                return subprocess.run([sys.executable, "-B", str(script), "--expected", str(expected), *flags],
                                      check=False, capture_output=True, text=True)

            args = ["--commit", commit, "--batch", str(root), dll]
            before = {p: p.read_bytes() for p in root.rglob("*.json")}
            default = run(*args)
            described = run(*args, "--describe-latency")
            self.assertEqual(0, default.returncode, default.stderr)
            self.assertEqual(0, described.returncode, described.stderr)
            output = json.loads(described.stdout)
            points = output.pop("latencyDescriptions")
            self.assertEqual(json.loads(default.stdout), output)
            self.assertEqual("not-assessed", output["performanceDecision"])
            self.assertEqual(64, points[profiles[0]]["logical"]["latencyMicroseconds"]["p999"])
            self.assertEqual("not-measured", points[profiles[1]]["latency"])
            self.assertEqual("unsupported", points[profiles[2]]["latency"])
            self.assertEqual(before, {p: p.read_bytes() for p in root.rglob("*.json")})
            self.assertNotEqual(0, run("--plan", str(expected), "--describe-latency").returncode)
            wrong_mode = matrix.make_plan(Namespace(mode="allocation", feature_profile=profiles))
            with self.assertRaisesRegex(ValueError, "requires performance"):
                batches.verify(wrong_mode, None, [(root, dll)], commit, describe_latency=True)

            for filename in ("receipt.json", "raw.json"):
                target = root / profiles[0] / filename
                altered = json.loads(before[target])
                if filename == "receipt.json":
                    altered["measurement"]["latencyMicroseconds"]["p50"] += 1
                else:
                    altered["windows"][0]["latencyTicks"][0] -= 1
                target.write_text(json.dumps(altered))
                refused = run(*args, "--describe-latency")
                self.assertNotEqual(0, refused.returncode)
                self.assertEqual("", refused.stdout)
                target.write_bytes(before[target])
