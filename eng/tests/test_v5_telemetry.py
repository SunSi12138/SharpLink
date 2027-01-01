"""Synthetic inputs for the RFC-526 replayer only. No performance evidence is produced."""
import hashlib
import importlib.util
import json
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location(
    "telemetry", Path(__file__).resolve().parents[1] / "perf/v5/telemetry/replay.py")
telemetry = importlib.util.module_from_spec(spec)
spec.loader.exec_module(telemetry)
SHA = "a" * 40


def synthetic():
    data = dict(commit=SHA, serverCommit=SHA, instruments=list(telemetry.INSTRUMENTS), frequency=10**9,
                runtime="10.0.16", cores=4, serverGc=False, transport="TCP loopback", workers=8,
                warmupPerRow=1024, countsIncludeWarmup=True, rows=[])
    for i in range(15):
        r, p = divmod(i, 3)
        mode = (r + p) % 3
        n = 9216 if mode else 0
        w = 1024 if mode else 0
        warmup = dict(Calls=2*w, Attempts=w, Activities=3*w if mode == 2 else 0, Acquired=w, Returned=w, Active=0)
        observers = {}
        for phase in ("before", "warmup", "measured", "drained", "after"):
            enabled = phase not in ("before", "after")
            observers[phase] = dict(enabledInstruments=7 if enabled and mode else 0,
                                    activityListener=enabled and mode == 2)
        seconds = 1 + r
        allocated = 8192 * (r + 100)
        start = (1 + 6*i) * 10**9
        first = (1 + i) * 10**6
        data["rows"].append(dict(round=r+1, position=p+1, mode=telemetry.MODES[mode],
                                 warmupValidated=1024, warmupCounters=warmup, validated=8192, observers=observers,
                                 startTimestamp=start, endTimestamp=start + seconds*10**9,
                                 startBytes=first, endBytes=first+allocated, elapsedSeconds=seconds,
                                 throughput=8192/seconds, allocatedBytes=allocated,
                                 allocatedBytesPerCall=allocated/8192, Calls=2*n, Attempts=n,
                                 Activities=3*n if mode == 2 else 0, Acquired=n, Returned=n, Active=0))
    return data


def encode(data):
    return json.dumps(data).encode()


class ReplayTests(unittest.TestCase):
    def reject(self, change):
        data = synthetic()
        change(data)
        with self.assertRaises(ValueError):
            telemetry.replay(encode(data), SHA)

    def test_rotations_digest_and_medians(self):
        raw = encode(synthetic())
        summary = telemetry.replay(raw, SHA)
        self.assertEqual(summary["rawSha256"], hashlib.sha256(raw).hexdigest())
        self.assertEqual(summary["evidence"], "listener-checkpoints")
        self.assertEqual(summary["medians"], {mode: dict(throughput=8192/3, allocatedBytesPerCall=102)
                                              for mode in telemetry.MODES})

    def test_missing_duplicate_or_reordered_rows(self):
        self.reject(lambda d: d["rows"].pop())
        self.reject(lambda d: d["rows"].reverse())
        self.reject(lambda d: d["rows"].__setitem__(3, d["rows"][0]))
        self.reject(lambda d: d["rows"][0].update(mode="meter"))

    def test_observers_include_the_ambient_state_and_disposal(self):
        for index, phase, key, value in [(0, "measured", "enabledInstruments", 1),
                                         (0, "warmup", "activityListener", True),
                                         (1, "drained", "activityListener", True),
                                         (1, "measured", "enabledInstruments", 6),
                                         (2, "before", "enabledInstruments", 7),
                                         (2, "measured", "activityListener", False),
                                         (2, "after", "activityListener", True),
                                         (2, "drained", "activityListener", 1)]:
            with self.subTest(index=index, phase=phase, key=key):
                self.reject(lambda d: d["rows"][index]["observers"][phase].update({key: value}))
        self.reject(lambda d: d["rows"][7]["observers"].pop("after"))
        self.reject(lambda d: d["instruments"].pop())

    def test_exact_counts_and_numerical_integrity(self):
        for key, value in (("round", True), ("position", 3.0), ("validated", 8191),
                           ("warmupValidated", 1023), ("Calls", 16384), ("Attempts", 8192),
                           ("Acquired", 8192), ("Returned", 8192), ("Active", False),
                           ("Activities", 24576), ("allocatedBytes", -1), ("startBytes", 1),
                           ("endBytes", 1), ("allocatedBytesPerCall", 99.99), ("throughput", 8193),
                           ("startTimestamp", 1), ("endTimestamp", 1), ("elapsedSeconds", 0),
                           ("elapsedSeconds", float("nan")), ("throughput", float("inf"))):
            with self.subTest(key=key, value=value):
                self.reject(lambda d: d["rows"][2].update({key: value}))
        self.reject(lambda d: d["rows"][1]["warmupCounters"].update(Calls=2047))
        self.reject(lambda d: d["rows"][2]["warmupCounters"].update(Activities=0))
        self.reject(lambda d: d["rows"][1].update(Acquired=0, Returned=0, Active=0))
        self.reject(lambda d: d["rows"][1].update(elapsedSeconds=2, throughput=4096))
        self.reject(lambda d: d["rows"][1].update(allocatedBytes=8192, allocatedBytesPerCall=1))
        self.reject(lambda d: d["rows"][1].update(startTimestamp=1, endTimestamp=10**9+1))

    def test_revision_and_metadata(self):
        for key, value in (("commit", "b"*40), ("serverCommit", "c"*40), ("workers", 7),
                           ("cores", True), ("serverGc", 0), ("transport", "pipe"), ("frequency", 10**6),
                           ("runtime", "11.0.0"), ("warmupPerRow", 0), ("countsIncludeWarmup", 1)):
            self.reject(lambda d: d.update({key: value}))
        with self.assertRaises(ValueError):
            telemetry.replay(b'{"commit":"other",' + encode(synthetic())[1:], SHA)
        with self.assertRaises(ValueError):
            telemetry.replay(encode(synthetic()), SHA[:8])

    def test_old_artifacts_are_only_for_historical_inspection(self):
        data = synthetic()
        legacy = {key: data[key] for key in telemetry.HEADER}
        legacy["rows"] = [{key: row[key] for key in telemetry.ROW} for row in data["rows"]]
        raw = encode(legacy)
        with self.assertRaises(ValueError):
            telemetry.replay(raw, SHA)
        self.assertEqual(telemetry.replay(raw, SHA, historical=True)["evidence"], "historical-counts-only")
        with self.assertRaises(ValueError):
            telemetry.replay(encode(synthetic()), SHA, historical=True)
