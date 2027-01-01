"""Offline controls for Release Gate discovery, native case traces and replay."""

import json
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
gate = runpy.run_path(str(ROOT / "eng/release_tests.py"))
SHA = "a" * 40
SUITE = "SharpLink.LoadTest.Tests"


def write(path, data):
    path.write_text(json.dumps(data), encoding="utf-8")


def fixture(suite, generation, system):
    counts = dict(total=2, passed=2, failed=0, skipped=0, cancelled=0, timedOut=0, flaky=0)
    group = dict(namespace=suite, className="Cases", tests=[], summary=counts.copy())
    report = dict(schemaVersion=1, assemblyName=suite, publicationGeneration=f"{generation:032x}",
                  groups=[group], summary=counts, spans=[], operatingSystem=system, commitSha=SHA,
                  runtimeVersion=".NET 10.0.16")
    listing = dict(schemaVersion=1, tests=[])
    for index in (1, 2):
        uid = f"{suite}.Cases.1.1.Read(System.Int32).{index}.1.0"
        display = f"Read({index})"
        listing["tests"].append(dict(uid=uid, displayName=display, type=dict(assemblyFullName=suite + ", Version=5.0")))
        key = dict(traceId=f"{index:032x}", spanId=f"{index:016x}")
        group["tests"].append(dict(id=uid, displayName=display, status="passed", methodName="Read",
                                   className="Cases", **key))
        tags = {"tunit.session.id": "session", "tunit.test.node_uid": uid, "test.case.result.status": "pass",
                "tunit.test.class": suite + ".Cases", "tunit.test.method": "Read", "tunit.assembly.name": suite}
        span = dict(source="TUnit", status="Unset", durationMs=0.5, startTimeMs=1800000000000)
        report["spans"].extend([dict(span, spanType="test case", **key,
                                     tags=[dict(key=k, value=v) for k, v in tags.items()]),
                                dict(span, spanType="test body", traceId=key["traceId"], parentSpanId=key["spanId"])])
    return listing, report


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.jobs = []
        inventory = {}
        for generation, (os, (axis, systems)) in enumerate(gate["PLATFORMS"].items()):
            directory = self.root / os
            directory.mkdir()
            self.jobs.append(dict(name=f"matrix-build-test ({axis})", conclusion="success",
                                  started_at="2027-01-15T07:59:00Z", completed_at="2027-01-15T08:10:00Z",
                                  steps=[dict(name=s, conclusion="success") for s in gate["SUITES"].values()]))
            for number, suite in enumerate(gate["SUITES"]):
                listing, report = fixture(suite, generation * 10 + number + 1, systems[0] + "15")
                for key in gate["EXPLICIT"].get(suite, {}):
                    listing["tests"].append(dict(uid=f"{suite}.{key}", displayName="Probe",
                                                 type=dict(assemblyFullName=suite)))
                path = directory / f"{suite}.json"
                write(path, listing)
                write(directory / f"{suite}-net10.0.tunit-report.json", report)
                inventory[suite] = gate["fingerprint"](gate["discovered"](path, suite))
        baseline = self.root / "inventory.json"
        write(baseline, inventory)
        patched = patch.dict(gate["receipt"].__globals__, INVENTORY=baseline)
        patched.start()
        self.addCleanup(patched.stop)
        for os in gate["PLATFORMS"]:
            write(self.root / os / "receipt.json", self.receipt(os))
        self.report = self.root / "Linux" / f"{SUITE}-net10.0.tunit-report.json"
        self.listing = self.root / "Linux" / f"{SUITE}.json"

    def receipt(self, os="Linux"):
        return gate["receipt"](self.root / os, os, SHA, 28, 1, set())

    def replay(self, attempt=1):
        gate["replay"](self.root, SHA, 28, attempt, self.jobs)

    def test_discovery_must_start_with_a_fresh_directory(self):
        discover = gate["discover"]
        with patch("subprocess.run") as run:
            fresh = self.root / "new"
            discover(fresh)
            self.assertEqual([c.args[0] for c in run.call_args_list],
                             [["dotnet", str(Path("test") / s / "bin/Release/net10.0" / f"{s}.dll"),
                               "--list-tests", "json"] for s in gate["SUITES"]])
            self.assertTrue(all(c.kwargs["check"] for c in run.call_args_list))
            with self.assertRaises(FileExistsError):
                discover(fresh)

    def test_explicit_probes_are_listed_separately_and_never_accepted_as_skips(self):
        suite = "SharpLink.IntegrationTests"
        row = self.receipt()["suites"][suite]
        self.assertEqual(row["total"], row["summary"]["passed"] + len(row["explicitNotRun"]))
        path = self.root / "Linux" / f"{suite}-net10.0.tunit-report.json"
        report = gate["read"](path)
        report["groups"][0]["tests"].append(dict(id=next(iter(row["explicitNotRun"])), status="skipped"))
        write(path, report)
        with self.assertRaisesRegex(ValueError, "Unexpected"):
            self.receipt()

    def test_full_replay_requires_the_original_attempt_and_real_steps(self):
        self.replay()
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.replay(2)
        self.jobs[0]["steps"][0]["conclusion"] = "skipped"
        with self.assertRaisesRegex(ValueError, "unsuccessful"):
            self.replay()
        self.jobs[0]["steps"][0]["conclusion"] = "success"
        self.jobs[0]["started_at"] = "2027-01-16T08:00:00Z"
        with self.assertRaisesRegex(ValueError, "Stale"):
            self.replay()

    def test_replay_rechecks_raw_bytes_and_publications(self):
        body = self.report.read_bytes()
        self.report.write_bytes(body + b" ")
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.replay()
        self.report.write_bytes(body)
        path = self.root / "Windows" / self.report.name
        write(path, dict(gate["read"](path), publicationGeneration=gate["read"](self.report)["publicationGeneration"]))
        write(path.parent / "receipt.json", self.receipt("Windows"))
        with self.assertRaisesRegex(ValueError, "reused"):
            self.replay()
        self.report.unlink()
        with self.assertRaisesRegex(ValueError, "one TUnit report"):
            self.replay()

    def test_missing_duplicate_substituted_or_changed_argument_in_discovery(self):
        original = gate["read"](self.listing)
        first, second = original["tests"]
        for rows in ([first], [first, first], [first, dict(second, uid=second["uid"] + "Replacement")],
                     [first, dict(second, displayName="Read(33)")]):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                write(self.listing, dict(original, tests=rows))
                self.receipt()
        write(self.listing, dict(original, tests=[second, first]))
        self.receipt()

    def test_green_summary_cannot_hide_missing_extra_or_skipped_cases_and_false_traces(self):
        for change in (
            lambda r, t: t.pop(),
            lambda r, t: t.append(t[0]),
            lambda r, t: t[1].update(t[0]),
            lambda r, t: t[0].update(id="other"),
            lambda r, t: t[0].update(displayName="Read(7)"),
            lambda r, t: t[0].update(status="skipped"),
            lambda r, t: t[0].update(status="error"),
            lambda r, t: t[0].update(status="flaky"),
            lambda r, t: r["summary"].update(skipped=1),
            lambda r, t: r["groups"][0]["summary"].update(failed=1),
            lambda r, t: r["spans"].clear(),
            lambda r, t: r["spans"].pop(),
            lambda r, t: r["spans"][0]["tags"][2].update(value="fail"),
            lambda r, t: r["spans"][1].update(status="Error"),
            lambda r, t: r.update(commitSha="b" * 40),
            lambda r, t: r.update(runtimeVersion=".NET 11.0.0"),
            lambda r, t: r.update(operatingSystem="Microsoft Windows 11"),
        ):
            with self.subTest(line=change.__code__.co_firstlineno), self.assertRaises(ValueError):
                _, report = fixture(SUITE, 3, "Ubuntu 24.04")
                change(report, report["groups"][0]["tests"])
                write(self.report, report)
                self.receipt()

    def test_gate_discovers_checks_archives_and_retrieves_same_attempt(self):
        workflow = (ROOT / ".github/workflows/release-gate.yml").read_text(encoding="utf-8")
        job = workflow.split("\n  matrix-build-test:\n")[1].split("\n  aot-smoke:")[0]
        for name in gate["SUITES"].values():
            step = job.index(f"      - name: {name}\n")
            self.assertLess(job.index("eng/release_tests.py discover"), step)
            self.assertLess(step, job.index("eng/release_tests.py check"))
        self.assertEqual(job.count('--results-directory "${{ github.workspace }}/artifacts/test-results/'), 5)
        self.assertIn("Preserve test discovery and raw results\n        if: always()", job)
        self.assertIn("tunit-${{ runner.os }}-${{ github.run_id }}-${{ github.run_attempt }}", job)
        self.assertIn('gh run download "$id" -R "$GITHUB_REPOSITORY" -n "tunit-$platform-$id-$attempt"', workflow)
        self.assertNotIn("continue-on-error", job)
