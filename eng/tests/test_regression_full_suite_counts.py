#!/usr/bin/env python3
"""Keep the fixed-old regression runners' current-suite census exact."""

import importlib.util
from pathlib import Path
import runpy
import unittest


ROOT = Path(__file__).resolve().parents[2]
LINUX_UNIT_COUNT = 3552
LINUX_INTEGRATION_COUNT = 1980
RUNNERS = (
    ("send-credit-lease-race", LINUX_UNIT_COUNT + 8, 8),
    ("generated-stream-snapshot-regression", LINUX_UNIT_COUNT, 2),
    ("send-credit-terminal-regression", LINUX_UNIT_COUNT, 1),
)


def load_runner(name, script="run.py"):
    spec = importlib.util.spec_from_file_location(name, ROOT / "eng" / name / script)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def summary(total, failed=0, skipped=0, succeeded=None):
    if succeeded is None:
        succeeded = total - failed - skipped
    return f"total: {total}\nfailed: {failed}\nsucceeded: {succeeded}\nskipped: {skipped}\n"


class ExactRegressionSuiteCensusTests(unittest.TestCase):
    def test_regression_counts_match_the_reviewed_discovery_minus_explicit_probes(self):
        rules = runpy.run_path(str(ROOT / "eng" / "release_tests.py"))
        census = rules["read"](rules["INVENTORY"])
        for suite, count in (("SharpLink.UnitTests", LINUX_UNIT_COUNT),
                             ("SharpLink.IntegrationTests", LINUX_INTEGRATION_COUNT)):
            with self.subTest(suite=suite):
                self.assertEqual(census[suite]["total"] - len(rules["EXPLICIT"][suite]), count)

    def test_current_full_count_is_declared_and_exact(self):
        for name, count, _ in RUNNERS:
            with self.subTest(runner=name):
                runner = load_runner(name)
                self.assertEqual(runner.FULL_COUNT, count)
                self.assertEqual(runner.inspect_test_log(summary(count), False, False),
                                 dict(total=count, failed=0, succeeded=count, skipped=0))

    def test_disposal_current_census_matches_linux_suites(self):
        runner = load_runner("client-stream-disposal-regression")
        self.assertEqual(runner.FULL_COUNT, LINUX_UNIT_COUNT)
        self.assertEqual(runner.INTEGRATION_COUNT, LINUX_INTEGRATION_COUNT)

    def test_parallel_progress_does_not_replace_the_final_release_summary(self):
        # The eight workers report progress for one process. A successful
        # TUnit summary may omit the failed row and contain ANSI colours.
        def green(count):
            progress = "".join(f"worker {index} succeeded: 1\r" for index in range(8))
            return progress + f"\x1b[32mtotal: {count}\x1b[0m\nsucceeded: {count}\nskipped: 0\n"

        for name, count, _ in RUNNERS:
            with self.subTest(runner=name):
                self.assertEqual(load_runner(name).inspect_test_log(green(count), False, False),
                                 dict(total=count, failed=0, succeeded=count, skipped=0))
        hosting = load_runner("hosting-registration-regression")
        self.assertEqual(hosting.inspect(green(LINUX_UNIT_COUNT), LINUX_UNIT_COUNT, 0, ()),
                         dict(total=LINUX_UNIT_COUNT, failed=0, succeeded=LINUX_UNIT_COUNT, skipped=0))
        disposal = load_runner("client-stream-disposal-regression")
        for count in (LINUX_UNIT_COUNT, LINUX_INTEGRATION_COUNT):
            observed, _ = disposal.counts(green(count))
            self.assertEqual(observed, dict(total=count, failed=0, succeeded=count, skipped=0))

    def test_lease_probe_still_instruments_the_current_checkout_in_memory(self):
        probe = load_runner("send-credit-lease-race", "apply.py")
        # The audited Linux checkout uses LF even when this test runs on Windows.
        original = (ROOT / probe.SOURCE).read_text(encoding="utf-8").encode()
        instrumented = probe.instrument(original)
        self.assertEqual(instrumented.count(probe.HOOK.encode()), 1)
        self.assertEqual(instrumented.count(probe.DIAGNOSTICS.encode()), 1)
        self.assertEqual(instrumented.replace(probe.HOOK.encode(), b"")
                         .replace(probe.DIAGNOSTICS.encode(), b""), original)
        self.assertFalse((ROOT / probe.TEST).exists())
        self.assertTrue(Path(probe.__file__).with_name(Path(probe.TEST).name).is_file())

    def test_hosting_current_full_census_is_declared_and_exact(self):
        runner = load_runner("hosting-registration-regression")
        count = LINUX_UNIT_COUNT
        self.assertEqual(runner.FULL_COUNT, count)
        self.assertEqual(runner.inspect(summary(count), count, 0, ())["total"], count)
        for text in (summary(count - 1), summary(count + 1), summary(count, failed=1),
                     summary(count, skipped=1), summary(count, succeeded=count - 1)):
            with self.subTest(text=text):
                with self.assertRaises(ValueError):
                    runner.inspect(text, count, 0, ())

    def test_missing_or_undeclared_extra_case_is_rejected(self):
        for name, count, _ in RUNNERS:
            for delta in (-1, 1):
                with self.subTest(runner=name, delta=delta):
                    with self.assertRaises(ValueError):
                        load_runner(name).inspect_test_log(summary(count + delta), False, False)

    def test_failure_skip_and_inconsistent_success_are_rejected(self):
        for name, count, _ in RUNNERS:
            for text in (summary(count, failed=1), summary(count, skipped=1),
                         summary(count, succeeded=count - 1)):
                with self.subTest(runner=name, text=text):
                    with self.assertRaises(ValueError):
                        load_runner(name).inspect_test_log(text, False, False)

    def test_focused_current_census_is_unchanged(self):
        for name, _, focused in RUNNERS:
            with self.subTest(runner=name):
                runner = load_runner(name)
                self.assertEqual(runner.FOCUSED_COUNT, focused)
                self.assertEqual(runner.inspect_test_log(summary(focused), True, False)["total"], focused)
                with self.assertRaises(ValueError):
                    runner.inspect_test_log(summary(focused - 1), True, False)

    def test_old_control_cannot_pass_or_fail_without_its_exact_marker(self):
        for name, _, focused in RUNNERS:
            with self.subTest(runner=name):
                runner = load_runner(name)
                with self.assertRaises(ValueError):
                    runner.inspect_test_log(summary(focused), True, True)
                failed = 2 if name == "generated-stream-snapshot-regression" else 1
                with self.assertRaises(ValueError):
                    runner.inspect_test_log(summary(focused, failed=failed), True, True)


if __name__ == "__main__":
    unittest.main()
