"""Offline replay of the Linux TUnit ABI churn receipts."""

import json
from pathlib import Path
import runpy
import tempfile
import unittest


gate = runpy.run_path(str(Path(__file__).resolve().parents[1] / "check_abi_churn.py"))
SHA = "a" * 40
MODES = "normal,cancellation-before-first,cancellation-mid-stream,consumer-break,service-exception"
RESULT = """
  In process file artifacts produced:
    - /runner/TestResults/SharpLink.IntegrationTests-linux-net10.0-report.html

\x1b[32mTest run summary: Passed!\x1b[90m - \x1b[m/runner/SharpLink.IntegrationTests.dll (net10.0|x64)
\x1b[m  total: 1
  failed: 0
\x1b[32m  succeeded: 1
\x1b[m  skipped: 0
  duration: 548ms
"""


def write_receipt(directory, commit, run, attempt, rounds=2, history=False):
    """Each synthetic round comprises ten two-second process windows."""
    directory.mkdir(exist_ok=True)
    rows = []

    def add(method, parameter="", arguments=(None,)):
        for index, argument in enumerate(arguments, 1):
            info = dict(namespace="SharpLink.IntegrationTests", typeName="RuntimeAssemblyIntegrationTests",
                        methodName=method, parameterTypeFullNames=[parameter] if parameter else [])
            signature = f"({parameter})" if parameter else ""
            uid = f"SharpLink.IntegrationTests.RuntimeAssemblyIntegrationTests.1.1.{method}{signature}.{index}.1.0"
            display = method if argument is None else f"{method}({argument})"
            rows.append(dict(uid=uid, displayName=display, type=info))

    add("OneHundredClientReplacementsShouldLeaveOneReusableRegistration")
    add("MultiClusterReplacementShouldPublishCoordinatorRoutesBeforeOldDrainAndAfterCallerCancellation")
    add("Api4DynamicStreamExitShouldReleaseItsCollectibleContext", "System.String", MODES.split(","))
    add("RejectedApi4DynamicRegistrationShouldReleaseItsCollectibleContext")
    add("CollectibleContextShouldUnloadAfterFrameworkReferencesAreReleased", "System.Boolean", ("False", "True"))
    discovery = dict(schemaVersion=1, tests=[rows[1], rows[0], *rows[2:]])
    (directory / "tests.json").write_text(json.dumps(discovery), encoding="utf-8")
    clock = 1_000_000_000
    with (directory / "test.log").open("w", encoding="utf-8") as log:
        if not history:
            print(f"commit={commit} run={run} attempt={attempt} started_ns={clock}", file=log)
        for number in range(1, rounds + 1):
            for row in rows:
                print(f"round={number} uid={row['uid']}", file=log)
                log.write(RESULT if row != rows[-1] else RESULT.replace("548ms", "1s 077ms"))
                clock += 2_000_000_000
                if not history:
                    print(f"ended_ns={clock}", file=log)
    summary = dict(commit=commit, duration_seconds=rounds * 20, rounds=rounds, test_processes=rounds * 10,
                   client_registration_replacements=rounds * 100, route_publication_before_old_drain=rounds,
                   api4_stream_exits=rounds * 5, api4_stream_exit_modes=MODES, registration_rejections=rounds,
                   framework_reference_unloads=rounds * 2, run=run, attempt=attempt)
    (directory / "summary.txt").write_text("".join(f"{k}={v}\n" for k, v in summary.items()), encoding="utf-8")


class AbiChurnTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.args = (self.root, SHA, 12, 3)
        write_receipt(*self.args)

    def check(self, seconds=40):
        return gate["check"](*self.args, seconds)

    def reject(self, name, changes):
        path = self.root / name
        original = path.read_text(encoding="utf-8")
        for before, after in changes:
            with self.subTest(field=before, replacement=after):
                self.assertIn(before, original)
                path.write_text(original.replace(before, after, 1), encoding="utf-8")
                with self.assertRaises(ValueError):
                    self.check()
        path.write_text(original, encoding="utf-8")

    def test_full_timed_run_and_explicit_historical_review(self):
        self.assertEqual(self.check(), dict(rounds=2, test_processes=20, duration_seconds=40,
                                            test_duration_ms=2 * (548 * 9 + 1077), timed=True))
        with self.assertRaises(ValueError):
            self.check(41)
        write_receipt(*self.args, history=True)
        with self.assertRaises(ValueError):
            self.check()
        self.assertFalse(gate["check_history"](*self.args, 40)["timed"])
        with self.assertRaises(ValueError):
            gate["check_history"](*self.args, 41)

    def test_local_timed_receipts_cannot_qualify_or_substitute_for_hosted_runs(self):
        local = gate["check_local"]
        with self.assertRaises(ValueError):
            local(self.root, SHA, 40)
        write_receipt(self.root, SHA, "", "")
        self.assertTrue(local(self.root, SHA, 40)["timed"])
        with self.assertRaises(ValueError):
            local(self.root, SHA, 41)
        with self.assertRaises(ValueError):
            self.check()
        for run, attempt in (("", ""), (0, 2), (1, ""), ("", 1)):
            write_receipt(self.root, SHA, run, attempt)
            with self.subTest(run=run, attempt=attempt), self.assertRaises(ValueError):
                gate["check"](self.root, SHA, run, attempt, 40)

    def test_discovery_mapping_and_case_order_are_fixed(self):
        path = self.root / "tests.json"
        original = path.read_text(encoding="utf-8")
        for field in ("uid", "displayName", "methodName", "typeName", "namespace", "parameterTypeFullNames"):
            rows = json.loads(original)["tests"]
            target = rows[2] if field in rows[2] else rows[2]["type"]
            target[field] = "wrong"
            with self.subTest(field=field), self.assertRaises(ValueError):
                path.write_text(json.dumps(dict(schemaVersion=1, tests=rows)), encoding="utf-8")
                self.check()
        rows = json.loads(original)["tests"]
        for altered in (rows[:-1], rows + [rows[1]], rows[:2] + [rows[3], rows[2]] + rows[4:],
                        rows[:-2] + [rows[-1], rows[-2]]):
            path.write_text(json.dumps(dict(schemaVersion=1, tests=altered)), encoding="utf-8")
            with self.assertRaises(ValueError):
                self.check()

    def test_missing_or_substituted_receipts_and_counters(self):
        for path in self.root.iterdir():
            original = path.read_bytes()
            path.unlink()
            with self.subTest(name=path.name), self.assertRaises(ValueError):
                self.check()
            path.write_bytes(original)
        fields = (self.root / "summary.txt").read_text(encoding="utf-8").splitlines(keepends=True)
        self.reject("summary.txt", [(line, replacement) for line in fields
                                    for replacement in ("", line * 2, line.rstrip() + "1\n")])

    def test_no_partial_duplicate_or_failed_process(self):
        rows = json.loads((self.root / "tests.json").read_text(encoding="utf-8"))["tests"]
        self.reject("test.log", [
            ("round=1", "round=2"), (rows[2]["uid"], rows[3]["uid"]), (RESULT, RESULT * 2), (RESULT, ""),
            ("Passed!", "Failed!"), ("total: 1", "total: 2"), ("failed: 0", "failed: 1"),
            ("succeeded: 1", "succeeded: 0"), ("skipped: 0", "skipped: 1"), ("548ms", "0ms"),
            ("548ms", "3s 000ms"), ("ended_ns=41000000000", ""),
            ("ended_ns=41000000000", "ended_ns=41000000000\nround=3 uid=extra"),
        ])

    def test_clocks_and_identity_are_independent_of_summary(self):
        self.reject("test.log", [(SHA, "b" * 40), ("run=12", "run=13"), ("attempt=3", "attempt=2"),
                                 ("started_ns=1000000000", "started_ns=1000000001"),
                                 ("ended_ns=3000000000", "ended_ns=500000000"),
                                 ("ended_ns=41000000000", "ended_ns=40000000000")])
        path = self.root / "summary.txt"
        path.write_text(path.read_text().replace("duration_seconds=40", "duration_seconds=3600"))
        with self.assertRaises(ValueError):
            self.check(3600)
        log = self.root / "test.log"
        log.write_text(log.read_text().replace("ended_ns=41000000000", "ended_ns=3601000000000"))
        with self.assertRaises(ValueError):
            self.check(3600)


if __name__ == "__main__":
    unittest.main()
