"""Offline controls for Linux's explicit process matrix and evidence replay."""

import json
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
gate = runpy.run_path(str(ROOT / "eng/release_isolated.py"))
helpers = runpy.run_path(str(Path(__file__).with_name("test_release_tests.py")))
SHA = helpers["SHA"]
read = gate["read"]


def write(path, obj):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj), encoding="utf-8")


def single_case(suite, generation, key):
    _, report = helpers["fixture"](suite, generation, "Ubuntu 24.04")
    report["summary"].update(total=1, passed=1)
    group = report["groups"][0]
    group["summary"] = report["summary"].copy()
    group["tests"] = group["tests"][:1]
    group["tests"][0].update(id=suite + "." + key, displayName=key)
    report["spans"] = report["spans"][:2]
    for span in report["spans"]:
        span["startTimeMs"] += generation * 1000
    for tag in report["spans"][0]["tags"]:
        if tag["key"] == "tunit.test.node_uid":
            tag["value"] = suite + "." + key
    return report


class IsolatedTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name) / "isolated"
        self.discovery = Path(tmp.name) / "listings"
        self.step = dict(name=gate["STEP"], conclusion="success",
                         started_at="2027-01-15T07:59:00Z", completed_at="2027-01-15T08:10:00Z")
        self.jobs = [dict(name="matrix-build-test (ubuntu-latest)", conclusion="success", steps=[self.step])]
        rules = gate["RULES"]
        review = {}
        for suite, keys in rules["EXPLICIT"].items():
            cases = {suite + "." + key: key for key in keys}
            review[suite] = rules["fingerprint"](cases)
            tests = [dict(uid=k, displayName=v, type=dict(assemblyFullName=suite)) for k, v in cases.items()]
            write(self.discovery / (suite + ".json"), dict(schemaVersion=1, tests=tests))
        baseline = self.discovery / "inventory.json"
        write(baseline, review)
        patched = patch.dict(rules, INVENTORY=baseline)
        patched.start()
        self.addCleanup(patched.stop)
        self.traces = []
        for generation, (name, (suite, key)) in enumerate(gate["plan"]().items(), start=1):
            trace = self.root / name / "worker-net10.0.tunit-report.json"
            write(trace, single_case(suite, generation, key))
            self.traces.append(trace)
        self.outputs()
        write(self.root / "receipt.json", self.receipt())

    def outputs(self):
        complete = dict(phase="complete", invariant=True)
        scenarios = gate["PENDING"]["SCENARIOS"]
        probes = []
        for name in scenarios:
            item = dict(complete, scenario=name, exitCode=0)
            if name.startswith("deadline-"):
                item.update(firstId=1, secondId=3, sameReference=True, futureBefore=True, futureAfter=True,
                            pendingAfterScan=True, oldReason="DeadlineExceeded", reasonAfterScan="DeadlineExceeded",
                            firstError="DeadlineExceeded", secondError=None, active=0, count=0)
            elif name.startswith("logger-"):
                item.update(escaped=None, completed=True, returned=True, policyAcquires=1, policyReports=1,
                            loggerReports=1, countAfter=0, activeAfter=0, connectionsOpened=0, nextSucceeded=True)
            elif name == "metric-plus":
                item.update(registered=1, ownerRegistered=1, activeBefore=1, countBefore=1, escaped=None,
                            operationError="ConnectionClosed", active=0, count=0, positiveHits=1, negativeHits=0, hits=1)
            else:
                calls = int(name != "no-listener")
                item.update(escaped=None, operationError=None, ownerRegisteredBeforeNext=1, nextSucceeded=True,
                            nextError=None, activeBefore=0, countBefore=0, active=0, count=0,
                            positiveHits=calls, negativeHits=calls, hits=2 * calls)
            write(self.root / "pending" / (name + ".json"), item)
            probes.append(dict(item, selectedModePassed=True))
        write(self.root / "pending/summary.json", dict(mode="regression", scenarios=scenarios, reports=probes))
        grid = [dict(collection=k, count=n, fragmentSize=f, medianNanoseconds=1, exactRoundtrip=True)
                for k in ("array", "list") for n in (64, 256, 1024) for f in (4 + 16 * n, 1, 7, 64)]
        baseline = [dict(row, implementation="baseline", allocatedBytesPerOperation=10) for row in grid]
        candidate = [dict(row, implementation="candidate", medianNanoseconds=2, allocatedBytesPerOperation=8)
                     for row in grid]
        comparisons = [dict(collection=row["collection"], count=row["count"], fragmentSize=row["fragmentSize"],
                            segmentCount=1 + (3 + 16 * row["count"]) // row["fragmentSize"],
                            baselineNanoseconds=1, candidateNanoseconds=2, speedupRatio=0.5,
                            baselineAllocatedBytes=10, candidateAllocatedBytes=8, allocationDeltaBytes=-2)
                       for row in grid]
        write(self.root / "offset/report.json",
              dict(complete, candidateMeasurements=candidate, baselineMeasurements=baseline, comparisons=comparisons))
        write(self.root / "offset/summary.json", dict(complete, candidateCells=24, baselineCells=24, comparisonCells=24))
        fragmentation = dict(complete, measurements=grid)
        write(self.root / "codec/datetimeoffset-fragmentation.json", fragmentation)
        dates, boundary, zones = [], [], {}
        for name, zone, kind, case, origin in gate["date_cases"]():
            source = dict(ticks=1, kind=kind)
            row = dict(complete, operation="read" if origin else "write", dateCase=case, zone=zone,
                       offsetTicks=gate["CODEC"]["ZONES"][zone], source=source)
            if origin:
                row.update({k: source for k in gate["CODEC"]["DATE_PATHS"]}, sourceZone=zones[origin])
                (dates if case == "normal" else boundary).append(dict(row, selectedModePassed=True))
            else:
                zones[name] = zone
            write(self.root / "codec" / (name + ".json"), row)
        write(self.root / "codec/summary.json", dict(mode="regression", dateTime=dates, dateTimeBoundary=boundary,
                                                     infrastructureErrors=[], performance=fragmentation))

    def receipt(self):
        return gate["receipt"](self.root, self.discovery, SHA, 1001, 1)

    def replay(self, attempt=1):
        gate["replay"](self.root, self.discovery, SHA, 1001, attempt, self.jobs)

    def test_requires_all_workers_in_same_successful_step(self):
        self.replay()
        self.assertEqual(len(self.receipt()["executions"]), 33)
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.replay(2)
        self.step["conclusion"] = "skipped"
        with self.assertRaisesRegex(ValueError, "Missing"):
            self.replay()
        self.step.update(conclusion="success", completed_at="2027-01-15T07:59:59Z")
        with self.assertRaisesRegex(ValueError, "Stale"):
            self.replay()

    def test_wrong_uid_reused_publication_and_missing_worker_are_rejected(self):
        first, last = self.traces[0], self.traces[-1]
        row = read(first)
        original = last.read_bytes()
        write(last, row)
        with self.assertRaisesRegex(ValueError, "Wrong isolated assembly"):
            self.replay()
        last.write_bytes(original)
        second = self.traces[1]
        write(second, dict(read(second), publicationGeneration=row["publicationGeneration"]))
        with self.assertRaisesRegex(ValueError, "Reused"):
            self.replay()
        last.unlink()
        with self.assertRaisesRegex(ValueError, "Wrong number"):
            self.replay()

    def test_repeated_uid_reports_cannot_be_swapped_before_attestation(self):
        first, second = self.traces[:2]
        original = first.read_bytes()
        first.write_bytes(second.read_bytes())
        second.write_bytes(original)
        with self.assertRaisesRegex(ValueError, "order"):
            self.receipt()

    def test_offset_comparisons_must_reconcile_with_both_measurements(self):
        path = self.root / "offset/report.json"
        result = read(path)
        rows = result["comparisons"]
        for changes in (dict(comparisons=[{}] * 24), dict(comparisons=[rows[1]] + rows[1:]),
                        dict(comparisons=[dict(rows[0], speedupRatio=2)] + rows[1:]),
                        dict(baselineMeasurements=result["candidateMeasurements"])):
            with self.assertRaises(ValueError):
                write(path, dict(result, **changes))
                self.receipt()

    def test_native_trace_cannot_be_skipped_or_substituted(self):
        path = self.traces[0]
        original = path.read_bytes()
        path.write_bytes(original + b" ")
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.replay()
        item = read(path)
        item["groups"][0]["tests"][0]["status"] = "skipped"
        write(path, item)
        with self.assertRaisesRegex(ValueError, "skipped"):
            self.replay()

    def test_ci_cannot_use_a_local_or_anonymous_trace(self):
        with self.assertRaisesRegex(ValueError, "local result"):
            gate["replay"](self.root, self.discovery, None, None, None, self.jobs)
        with self.assertRaisesRegex(ValueError, "Invalid isolated run identity"):
            gate["receipt"](self.root, self.discovery, None, 1001, 1)
        path = self.traces[0]
        row = read(path)
        del row["commitSha"]
        write(path, row)
        with self.assertRaisesRegex(ValueError, "commit"):
            self.receipt()

    def test_pending_workers_must_prove_their_claim_even_when_summary_agrees(self):
        summary = self.root / "pending/summary.json"
        original = summary.read_bytes()
        for name, key, bad in (("deadline-response", "secondError", "DeadlineExceeded"),
                               ("deadline-cancel", "firstError", "Cancelled"),
                               ("deadline-disconnect", "pendingAfterScan", False),
                               ("deadline-response", "secondId", 1), ("deadline-response", "firstId", True),
                               ("deadline-cancel", "active", 1), ("deadline-disconnect", "futureAfter", False),
                               ("metric-control", "negativeHits", 0), ("no-listener", "hits", 1),
                               ("metric-minus", "countBefore", 1), ("metric-plus", "ownerRegistered", True),
                               ("logger-control", "returned", False), ("logger-throw", "policyReports", 0)):
            with self.subTest(name=name, key=key):
                path = self.root / "pending" / (name + ".json")
                source = path.read_bytes()
                data = read(summary)
                row = next(r for r in data["reports"] if r["scenario"] == name)
                row[key] = bad
                write(path, dict(read(path), **{key: bad}))
                write(summary, data)
                with self.assertRaisesRegex(ValueError, "pending scenario"):
                    self.receipt()
                path.write_bytes(source)
                summary.write_bytes(original)
        valid = read(self.root / "pending/deadline-response.json")
        for field in valid:
            with self.subTest(missing=field):
                partial = valid.copy()
                del partial[field]
                self.assertFalse(gate["PENDING"]["regression_matches"]("deadline-response", partial))

    def test_degraded_or_unrelated_sidecars_fail_before_attestation(self):
        for relative, key, bad in (("pending/summary.json", "mode", "characterize"),
                                   ("pending/metric-plus.json", "invariant", False),
                                   ("codec/Asia-Tokyo-Utc-to-Etc-UTC.json", "zone", "Asia/Tokyo"),
                                   ("codec/boundary-max-local-write.json", "dateCase", "normal"),
                                   ("offset/report.json", "candidateMeasurements", [])):
            with self.subTest(relative=relative):
                path = self.root / relative
                original = path.read_bytes()
                write(path, dict(read(path), **{key: bad}))
                with self.assertRaises(ValueError):
                    self.receipt()
                path.write_bytes(original)
        path = self.root / "offset/report.json"
        result = read(path)
        result["candidateMeasurements"][0] = result["candidateMeasurements"][1]
        write(path, result)
        with self.assertRaisesRegex(ValueError, "cell"):
            self.receipt()

    def test_real_jobs_preserve_and_bind_both_gate_and_nightly_receipts(self):
        for name in ("nightly", "release-gate"):
            workflow = (ROOT / ".github/workflows" / (name + ".yml")).read_text(encoding="utf-8")
            job = workflow.split("\n  matrix-build-test:\n")[1].split("\n  aot-smoke:")[0]
            self.assertIn("- name: " + gate["STEP"], job)
            self.assertIn("eng/release_isolated.py artifacts/isolated artifacts/test-results", job)
            self.assertIn("tunit-isolated-Linux-${{ github.run_id }}-${{ github.run_attempt }}", job)
            self.assertIn("artifacts/isolated/**/*.json", job)
            self.assertNotIn("continue-on-error", job)
        self.assertIn('gh run download "$id" -R "$GITHUB_REPOSITORY" -n "tunit-isolated-Linux-$id-$attempt"', workflow)
        source = (ROOT / "eng/release_promotion.py").read_text(encoding="utf-8")
        self.assertIn('"release_isolated.py"))["replay"]', source)
