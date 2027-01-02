"""Synthetic RFC-529 probe rows for replay tests only."""
import hashlib
import importlib.util
import json
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location(
    "compression", Path(__file__).resolve().parents[1] / "perf/v5/compression/replay.py")
compression = importlib.util.module_from_spec(spec)
spec.loader.exec_module(compression)
SHA = "a" * 40


def synthetic():
    rows = []
    modes = ["raw", "requests", "responses", "both", "random", "small"]
    for transport in ("tcp", "named-pipe"):
        for r, offset in enumerate((40, 10, 20, 50, 30)):
            for p, mode in enumerate(modes[r:] + modes[:r]):
                for callback in ([True, False] if r % 2 else [False, True]):
                    size = 512 if mode == "small" else 8192
                    request = mode in ("requests", "both")
                    response = mode in ("responses", "both")
                    base = offset + 100 * modes.index(mode) + 1000 * callback + 2000 * (transport == "named-pipe")
                    rows.append(dict(transport=transport, round=r+1, position=p+1, callback=callback,
                                     mode=mode, payloadBytes=size, validated=128,
                                     requestBytes=(69 if request else size+43)*128,
                                     responseBytes=(55 if response else size+29)*128,
                                     encodedRequests=128 if request else 0, encodedResponses=128 if response else 0,
                                     cpuMilliseconds=base/10, allocatedBytes=base*128,
                                     p50Us=base+64, p99Us=base+127, maxUs=base+128,
                                     sortedUs=list(range(base+1, base+129))))
    return dict(commit=SHA, runtime="10.0.16", cores=4, serverGc=False, profile="zstd-rfc8878-w23-checksum/v1",
                warmupPerRow=16, samplesPerRow=128, rows=rows)


def encode(data):
    return json.dumps(data).encode()


class ReplayTests(unittest.TestCase):
    def reject(self, change):
        data = synthetic()
        change(data)
        with self.assertRaises(ValueError):
            compression.replay(encode(data), SHA)

    def test_digest_counts_and_five_round_medians_by_direction(self):
        raw = encode(synthetic())
        result = compression.replay(raw, SHA)
        self.assertEqual(result["rawSha256"], hashlib.sha256(raw).hexdigest())
        self.assertEqual(result["validated"], 15360)
        self.assertEqual(len(result["medians"]), 24)
        self.assertIn(dict(transport="named-pipe", callback=True, mode="requests",
                           requestBytes=8832, responseBytes=1052288, cpuMilliseconds=313,
                           allocatedBytes=3130*128, p50Us=3194, p99Us=3257, maxUs=3258), result["medians"])

    def test_revision_metadata_and_duplicate_keys(self):
        for key, value in (("commit", "b"*40), ("runtime", "11.0.0"), ("cores", True), ("serverGc", 0),
                           ("profile", "zstd"), ("warmupPerRow", 15), ("samplesPerRow", 128.0), ("other", 1)):
            with self.subTest(key=key):
                self.reject(lambda d: d.update({key: value}))
        for sha in ("0"*40, SHA[:8]):
            with self.assertRaises(ValueError):
                compression.replay(encode(synthetic() | dict(commit=sha)), sha)
        raw = encode(synthetic()).replace(b'"validated":', b'"validated": 0, "validated":', 1)
        with self.assertRaisesRegex(ValueError, "duplicate"):
            compression.replay(raw, SHA)

    def test_missing_duplicate_or_reordered_rows(self):
        self.reject(lambda d: d["rows"].pop())
        self.reject(lambda d: d["rows"].__setitem__(117, d["rows"][116]))
        self.reject(lambda d: d["rows"].reverse())
        self.reject(lambda d: d["rows"][60].update(transport="tcp"))
        self.reject(lambda d: d["rows"][12].update(callback=False))
        self.reject(lambda d: d["rows"][12].update(mode="raw"))

    def test_counts_byte_decisions_and_process_totals(self):
        for i, key, value in ((0, "round", True), (0, "position", 1.0), (0, "callback", 0), (0, "validated", 127),
                              (10, "payloadBytes", 8192), (2, "encodedRequests", 127), (2, "encodedResponses", 128),
                              (4, "encodedResponses", 0), (8, "encodedRequests", 128), (10, "encodedResponses", False),
                              (6, "requestBytes", 0), (6, "responseBytes", 8192*128), (4, "requestBytes", 8832),
                              (2, "responseBytes", 7040), (10, "responseBytes", 512*128-1), (0, "allocatedBytes", -1),
                              (0, "cpuMilliseconds", -1), (0, "cpuMilliseconds", float("inf"))):
            with self.subTest(row=i, key=key, value=value):
                self.reject(lambda d: d["rows"][i].update({key: value}))

    def test_raw_samples_and_exact_order_statistics(self):
        self.reject(lambda d: d["rows"][0]["sortedUs"].pop())
        for value in (True, 0, -1, 999, float("nan"), float("inf")):
            with self.subTest(value=value):
                self.reject(lambda d: d["rows"][0]["sortedUs"].__setitem__(0, value))
        for key, value in (("p50Us", 104.5), ("p99Us", 166), ("maxUs", 167)):
            with self.subTest(key=key):
                self.reject(lambda d: d["rows"][0].update({key: value}))
