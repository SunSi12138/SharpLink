"""Synthetic validation cases. These tests never produce performance evidence."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("paired", ROOT / "eng/perf/v5/compare.py")
paired = importlib.util.module_from_spec(spec)
spec.loader.exec_module(paired)
import baseline


class PairedTests(unittest.TestCase):
    def test_only_the_final_3x_release_can_be_the_baseline(self):
        self.assertEqual(baseline.COMMIT, "a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867")
        baseline.verify_version(baseline.COMMIT, "3.3.0", True)
        for version in ("3.2.0", "3.3.0-rc1", "4.0.0", "4.1.0", "5.0.0"):
            with self.assertRaises(ValueError):
                baseline.verify_version(baseline.COMMIT, version, True)
        with self.assertRaises(ValueError):
            baseline.verify_version("0" * 40, "3.3.0", True)
        with self.assertRaises(ValueError):
            baseline.verify_version("1" * 40, "4.1.0", False)
        with patch.object(baseline, "git", side_effect=[baseline.COMMIT, "0" * 40]):
            with self.assertRaisesRegex(ValueError, "reviewed commit"):
                baseline.resolve(baseline.TAG, True)

    def test_plan_has_common_and_candidate_only_cells(self):
        plan = paired.plan("full")
        self.assertEqual(len(plan), 27)
        for cell in plan:
            roles = paired.order(cell, 0)
            if cell["shape"] in ("bidi", "callback", "queue"):
                self.assertEqual(roles, ["candidate"])
            else:
                self.assertEqual(roles, ["baseline", "candidate"])
                self.assertEqual(paired.order(cell, 1), roles[::-1])
        self.assertEqual([c["workers"] for c in plan if c["shape"] == "idle"], [1, 1000, 10000])

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        (self.root / "raw").mkdir()
        builds = {role: dict(commit=commit, version=version, sdk="synthetic", dll="synthetic",
                             binaries={f"SharpLink.{name}.dll": "0" * 64
                                       for name in ("LoadTest", "Server", "Runtime")},
                             workload=paired.digest(paired.HERE / "Workload.cs"))
                  for role, commit, version in (("baseline", paired.COMMIT, "3.3.0"), ("candidate", "a" * 40, "5.0.0"))}
        cells = paired.plan("smoke")
        affinity = [0, 1, 2, 3]
        self.manifest = dict(builds=builds, cells=cells, profile="smoke", rounds=6, host="synthetic",
                             cpu="synthetic", affinity=affinity, environment=paired.runtime_knobs(affinity))
        paired.write(self.root / "manifest.json", self.manifest)
        start = 0
        for i, cell in enumerate(cells):
            for r in range(6):
                for j, role in enumerate(paired.order(cell, r)):
                    data = dict(**cell, runtime="10.synthetic", serverGC=False, cores=4, errors=0, sessions=1,
                                clientVersion=builds[role]["version"], serverVersion=builds[role]["version"],
                                frequency=1000000, connectTicks=100, samples=[100] * 128, warm=[5] * 16,
                                firstCallTicks=125, clientSessions=1,
                                elapsedTicks=100000, cpuMs=30, allocated=5000, emptyRss=100, rss=300,
                                readyRss=200, contextCount=2)
                    paired.write(self.root / "raw" / f"c{i:02}-r{r:02}-{j}-{role}.json",
                                 {"data": data, "exit": 0, "commit": builds[role]["commit"],
                                  "command": paired.command(builds[role], cell), "affinity": affinity,
                                  "startNs": start, "endNs": start + 1000000000})
                    start += 1000000000

    def test_replay_and_no_single_outlier_verdict(self):
        report = paired.review(self.root)
        self.assertEqual(report["status"], "Measured")
        self.assertEqual(len(report["skipped"]), 27)
        self.assertEqual(report["results"][0]["baseline"]["p999Us"]["median"], 100)
        self.assertEqual(report["results"][0]["baseline"]["firstCallUs"]["median"], 125)
        self.assertEqual(report["results"][0]["baseline"]["warmMedianUs"]["median"], 5)
        for i, file in enumerate(sorted((self.root / "raw").glob("c00*candidate.json"))):
            record = json.loads(file.read_text())
            record["data"].update(samples=[130] * 128, elapsedTicks=120000)
            file.write_text(json.dumps(record))
            if i == 0:
                self.assertEqual(paired.review(self.root)["status"], "Measured")
        self.assertEqual(paired.review(self.root)["status"], "Review")

    def test_reject_shortened_plan_wrong_source_and_empty_evidence(self):
        path = self.root / "manifest.json"
        for change in ({"cells": []}, {"rounds": 4}, {"profile": "standard"}):
            path.write_text(json.dumps(self.manifest | change))
            with self.assertRaises(ValueError):
                paired.review(self.root)
        self.manifest["builds"]["baseline"]["commit"] = "a" * 40
        path.write_text(json.dumps(self.manifest))
        with self.assertRaises(ValueError):
            paired.review(self.root)

    def test_idle_reports_both_live_ends_and_actual_contexts(self):
        for version, contexts in (("3.3.0", 157), ("5.0.0", 1)):
            cell = paired.plan("full")[-1]
            child = dict(Sessions=10000, Contexts=contexts, Version=version, ReadyRss=30000, EmptyRss=10000)
            data = dict(**cell, runtime="10.synthetic", serverGC=False, cores=4, errors=0,
                        clientVersion=version, serverVersion=version, sessions=10000, clientSessions=10000,
                        frequency=1000000, connectTicks=100, samples=[], warm=[], emptyRss=20000, rss=50000,
                        readyRss=50000, serverReadyRss=20000, serverEmptyRss=10000,
                        contextCount=contexts + 1, idleClient=child)
            row = paired.sample(cell, data, version)
            self.assertEqual(row["residentDeltaPerSession"], 3)
            self.assertEqual(row["clientDeltaPerSession"], 2)
            self.assertEqual(row["serverDeltaPerSession"], 1)
            for bad in ({"contextCount": 10001}, {"sessions": 9999}, {"clientSessions": 9999},
                        {"idleClient": child | {"ReadyRss": 35000}}, {"idleClient": child | {"Sessions": 9999}}):
                with self.subTest(version=version, bad=bad), self.assertRaises(ValueError):
                    paired.sample(cell, data | bad, version)

    def test_check_actual_interleaving_and_core_binding(self):
        path = next((self.root / "raw").glob("c01*candidate.json"))
        record = json.loads(path.read_text())
        for bad in ({"startNs": 0}, {"endNs": record["startNs"] + 1}, {"affinity": [1, 2, 3, 4]}):
            path.write_text(json.dumps(record | bad))
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                paired.review(self.root)
        path.write_text(json.dumps(record))
        paired.write(self.root / "failure.json", {"status": "Failed"})
        with self.assertRaisesRegex(ValueError, "failed collection"):
            paired.review(self.root)

    def test_invalid_raw_samples_cannot_pass(self):
        path = next((self.root / "raw").glob("c01*candidate.json"))
        record = json.loads(path.read_text())
        for bad in ({"errors": 1}, {"samples": []}, {"samples": [-1] * 128}, {"elapsedTicks": 500},
                    {"runtime": "10.other"}, {"serverGC": True}, {"cpuMs": float("nan")}, {"workers": 1},
                    {"serverVersion": "4.1.0"}, {"clientVersion": "3.3.0"}, {"cores": 1}, {"firstCallTicks": 0},
                    {"samples": [100] * 127 + [50000]}, {"clientSessions": 0}):
            path.write_text(json.dumps(record | {"data": record["data"] | bad}))
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                paired.review(self.root)
        path.unlink()
        with self.assertRaises(FileNotFoundError):
            paired.review(self.root)
