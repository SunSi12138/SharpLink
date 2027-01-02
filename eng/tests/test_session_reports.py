"""Offline controls for PR integration selections and report isolation."""
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[2]
session = runpy.run_path(str(ROOT / "eng/verify_session_reports.py"))
fixtures = runpy.run_path(str(ROOT / "eng/tests/test_release_tests.py"))
SUITE = session["SUITE"]
write = fixtures["write"]


class SessionReports(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)

    def test_native_echo_is_also_an_emit_case_but_not_a_replacement_for_the_full_suite(self):
        tests = []
        methods = [
            ("NodeV5Tests", "Node"),
            ("NodeV5OtherTests", "Pressure"),
            ("IntegrationBehaviorTests", "EmitV5Check"),
            ("IntegrationBehaviorTests", "EmitV5AndInterpreterExchangeWireVectorsWithStaticProcess"),
            ("JsonRpcGatewayTests", "Request"),
            ("OtherTests", "EmitV5Unrelated"),
        ]
        for cls, method in methods:
            tag = dict(typeName=cls, methodName=method, assemblyFullName=SUITE + ", Version=5.0")
            tests.append(dict(uid=f"{SUITE}.{cls}.{method}", displayName=method, type=tag))
        for name in session["rules"]["EXPLICIT"][SUITE]:
            tests.append(dict(uid=f"{SUITE}.{name}", type=dict(assemblyFullName=SUITE), displayName=name))
        path = self.root / "discovery.json"
        write(path, dict(schemaVersion=1, tests=tests))
        inventory = self.root / "inventory.json"
        write(inventory, {SUITE: session["rules"]["fingerprint"]({r["uid"]: r["displayName"] for r in tests})})
        with patch.dict(session["rules"], INVENTORY=inventory):
            groups = session["selections"](path)
            self.assertEqual({k: len(v) for k, v in groups.items()}, dict(node=2, emit=2, gateway=1, full=6, native=1))
            self.assertLess(groups["native"].keys(), groups["emit"].keys())
            write(path, dict(schemaVersion=1, tests=tests[1:]))
            with self.assertRaisesRegex(ValueError, "Unreviewed"):
                session["selections"](path)

    def test_rejects_missing_overwritten_reused_or_unrelated_reports(self):
        expected = {}
        for generation, name in enumerate(("node", "emit", "gateway", "full", "native")):
            listing, report = fixtures["fixture"](SUITE, generation, "Linux")
            expected[name] = {test["uid"]: test["displayName"] for test in listing["tests"]}
            (self.root / name).mkdir()
            write(self.root / name / "test-net10.0.tunit-report.json", report)
        verify = session["verify"]
        journal = Mock()
        timers = Mock()
        with patch.dict(verify.__globals__, selections=lambda _: expected.copy()), \
                patch.dict(session["rules"], check_change_matrix=journal, check_timers=timers):
            self.assertEqual(verify(self.root, fixtures["SHA"]), {k: 2 for k in expected})
            timers.assert_called_once()
            self.assertEqual(timers.call_args.args[1], "Controlled")
            self.assertEqual(timers.call_args.args[0]["publicationGeneration"], f"{3:032x}")
            generations = sorted(call.args[0]["publicationGeneration"] for call in journal.call_args_list)
            self.assertEqual(generations, [f"{n:032x}" for n in (0, 3)])
            with self.assertRaisesRegex(ValueError, "Wrong commit"):
                verify(self.root, "b" * 40)
            path = self.root / "full/test-net10.0.tunit-report.json"
            write(path, report)
            with self.assertRaisesRegex(ValueError, "reused"):
                verify(self.root, fixtures["SHA"])
            path.unlink()
            with self.assertRaisesRegex(ValueError, "five separate"):
                verify(self.root, fixtures["SHA"])

    def test_pr_keeps_each_directory_and_checks_it_before_upload(self):
        job = (ROOT / ".github/workflows/v5-packages.yml").read_text().split("\n  quic:")[0]
        self.assertEqual(job.count("--results-directory"), 3)
        for marker in ("node:NodeV5*", "emit:IntegrationBehaviorTests", "gateway:JsonRpcGatewayTests",
                       "session-tests/${selection%%:*}", "session-tests/full", "session-tests/native",
                       "--list-tests json > session-tests/discovery.json"):
            self.assertIn(marker, job)
        self.assertLess(job.index("eng/verify_session_reports.py"), job.index("actions/upload-artifact@"))
        self.assertIn("            session-tests/\n", job)
