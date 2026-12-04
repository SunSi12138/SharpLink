#!/usr/bin/env python3
"""Fail closed on missing or reordered windows, raw bytes and drain receipt drift."""
import copy
from pathlib import Path
import shutil
import tempfile
import unittest

import run_stability as stable


def receipt():
    report = {
        "receipt": "PASS", "error": None, "meterMode": "off", "traceOnly": False,
        "profile": "pending-timed", "concurrency": 8,
        "repetitionsPerWindowSize": stable.PENDING_REPEATS,
        "operationsPerWorker": [stable.PER_WORKER, stable.PER_WORKER * 4],
        "warmupOperationsPerWorker": stable.WARMUP,
        "measurementSchedule": stable.SCHEDULE, "injectedBytesPerOperation": 512,
        "strictZero": "PASS", "samples": [], "warmupSamples": [],
    }
    ordinal = 0

    def row(kind, n):
        nonlocal ordinal
        ordinal += 1
        drained = dict.fromkeys(("logicalCalls", "pendingCalls", "clientReservations",
                                 "clientSendBytes", "globalServerCalls", "pendingServerAdmissions",
                                 "serverConnectionCalls", "serverCancellations",
                                 "serverBindingUsers", "serverSendBytes"), 0)
        drained.update(sameConnection=True, clientSendIdle=True, serverSendIdle=True)
        expected = n if kind == "rpc" else 0
        injected = n * 512 if kind == "injected-tail" else 0
        boundary = {"gen0": 1, "gen1": 0, "gen2": 0, "threadPoolThreads": 8,
                    "threadPoolCompleted": 10, "threadPoolPending": 0}
        return {"ordinal": ordinal, "kind": kind, "requested": n, "completed": n,
                "clientPendingObserved": expected, "valid": True, "meterValid": True,
                "workerError": None, "initial": drained.copy(), "final": drained.copy(),
                "handlerCounts": dict.fromkeys(("calls", "registered", "published", "consumed"), expected),
                "startAllocatedBytes": 10, "logicalAllocatedBytes": 10,
                "drainedAllocatedBytes": 10 + injected, "logicalBytes": 0,
                "tailBytes": injected, "totalBytes": injected, "strictZeroCandidate": not injected,
                "elapsedSeconds": 1.0, "processCpuTicks": 10_000_000,
                "boundaryBefore": boundary.copy(), "boundaryAfter": boundary.copy()}

    report["warmupSamples"] += [row("rpc", stable.WARMUP * 8), row("harness", 128 * 8)]
    sizes = (stable.PER_WORKER * 8, stable.PER_WORKER * 32)
    for _ in range(stable.PENDING_REPEATS):
        for n in sizes:
            report["samples"] += [row("harness", n), row("rpc", n)]
    report["warmupSamples"].append(row("injected-tail", 128 * 8))
    for _ in range(stable.PENDING_REPEATS):
        for n in sizes:
            report["samples"].append(row("injected-tail", n))
    return report


class StabilityReceiptTests(unittest.TestCase):
    def test_full_exact_sequence_and_zero(self):
        data = stable.collect(receipt(), True)
        self.assertEqual(data["strictZero"], "PASS")
        self.assertEqual(data["allRpcOperations"], 10_485_760)
        self.assertEqual(data["allRpcBytes"], 0)

    def test_all_measured_rpc_windows_count_even_the_first_small_window(self):
        raw = receipt()
        rpc = raw["samples"][1]
        rpc.update(logicalAllocatedBytes=42, drainedAllocatedBytes=42,
                   logicalBytes=32, totalBytes=32, strictZeroCandidate=False)
        raw["strictZero"] = "FAIL"
        data = stable.collect(raw, True)
        self.assertEqual(data["allRpcBytes"], 32)
        self.assertEqual(data["strictZero"], "FAIL")
        raw["strictZero"] = "PASS"
        with self.assertRaises(RuntimeError):
            stable.collect(raw, True)

    def test_nonzero_harness_inconclusive_not_subtracted(self):
        raw = receipt()
        raw["samples"][0].update(logicalAllocatedBytes=42, drainedAllocatedBytes=42,
                                 logicalBytes=32, totalBytes=32, strictZeroCandidate=False)
        raw["strictZero"] = "INCONCLUSIVE"
        self.assertEqual(stable.collect(raw, True)["strictZero"], "INCONCLUSIVE")

    def test_reject_corrupt_or_incomplete_receipts(self):
        mutations = (
            lambda r: r["samples"].pop(),
            lambda r: r["warmupSamples"][2].update(ordinal=3),
            lambda r: r["samples"][1]["final"].update(serverBindingUsers=1),
            lambda r: r["samples"][1].update(totalBytes=1),
            lambda r: r["samples"][1]["handlerCounts"].update(published=0),
            lambda r: r["samples"][-1].update(tailBytes=0, totalBytes=0,
                                               drainedAllocatedBytes=10, strictZeroCandidate=True),
        )
        for mutate in mutations:
            with self.subTest(mutate=mutate):
                raw = copy.deepcopy(receipt())
                mutate(raw)
                with self.assertRaises(RuntimeError):
                    stable.collect(raw, True)

    def test_overlay_matches_exact_anchors_and_keeps_predicate(self):
        root = Path(__file__).resolve().parents[3]
        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp)
            for rel in stable.HARNESS_FILES:
                (target / rel).parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(root / rel, target / rel)
            original = (target / stable.RUNNER).read_text()
            stable.overlay(target)
            patched = (target / stable.RUNNER).read_text()
            def predicate(c):
                return c[c.index("    private static string ClassifyStrictZero("):
                         c.index("    private sealed record Options(")]
            self.assertEqual(predicate(original), predicate(patched))
            self.assertIn("WarmupPerWorker = 32768", patched)
            self.assertIn("perWorker is < 128 or > 65536", patched)
            self.assertIn(stable.SCHEDULE, patched)


if __name__ == "__main__":
    unittest.main()
