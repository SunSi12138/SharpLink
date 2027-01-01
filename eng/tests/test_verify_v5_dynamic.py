"""Check the contract-free pipe clients' raw clock and dispatch evidence."""

from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import patch

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    DYNAMIC = runpy.run_path(str(ENG / "verify-v5-dynamic.py"))


class DynamicTests(unittest.TestCase):
    def test_distinct_stages_and_unrounded_serial_samples(self):
        samples = list(range(100, 0, -1))
        for role, backend in (("emitted", "Emit"), ("aot", "Interpreted")):
            elapsed = f"{backend} 10000000 1 2 3 4 5 6 100 5100"
            row = DYNAMIC["measurements"](role, elapsed, " ".join(map(str, samples)))
            self.assertEqual(row["ticks"], dict(discovery=1, create=2, prepare=3, plan=4, bindMethods=5,
                                                 coldUnary=6, batch=5100, latencies=samples))
            self.assertEqual((row["backend"], row["frequencyHz"], row["warmup"], row["calls"]),
                             (backend, 10_000_000, 100, 100))
            self.assertEqual((row["discoveryUs"], row["prepareUs"], row["planUs"], row["meanUnaryUs"]),
                             (0.1, 0.3, 0.4, 5.1))

    def test_invalid_backend_clock_or_workload(self):
        elapsed = "Interpreted 10000000 1 2 3 4 5 6 100 100"
        check = DYNAMIC["measurements"]
        for index, value in ((0, "Emit"), (1, "0"), (2, "-1"), (3, "0"), (4, "nan"), (5, "0"),
                             (6, ""), (7, "0"), (8, "99"), (9, "99")):
            fields = elapsed.split()
            fields[index] = value
            with self.subTest(index=index), self.assertRaises(ValueError):
                check("aot", " ".join(fields), "1 " * 100)
        for last in ("", "0", "1 1", "1.1", "NaN"):
            with self.subTest(last=last), self.assertRaises(ValueError):
                check("aot", elapsed, "1 " * 99 + last)

    def test_host_dispatches_include_warmup_and_both_cold_calls(self):
        check = DYNAMIC["dispatches"]
        self.assertEqual(check(b"403 3 3 6\n")["ProductAsync"], 403)
        for counts in (b"402 3 3 6", b"404 3 3 6", b"403 2 3 6", b"403 3 4 6", b"403 3 3 5"):
            with self.subTest(counts=counts), self.assertRaises(ValueError):
                check(counts)


if __name__ == "__main__":
    unittest.main()
