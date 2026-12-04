import contextlib
import io
import tempfile
import unittest
from pathlib import Path

from summarize import CASES, read_receipt, summarize


def receipt(arm="candidate", jit="default", changed=None):
    rows = []
    for case, thread, offset in (("single", 1, 100), ("nested", 1, 500),
                                 ("parallel-a", 2, 900), ("parallel-b", 3, 910)):
        for sample in range(3):
            start = offset + sample * 100
            rows.append(dict(case=case, sample=sample, thread=thread, start=start, end=start + 50, bytes=0))
    if changed:
        changed(rows)
    lines = [f"[ObservableMeter] mode={arm} runtime=10.0.15 tiered={'0' if jit == 'fixed' else 'default'}",
             "[ObservableMeter] positiveControlBytes=19456 rejected=True"]
    for r in rows:
        lines.append("[ObservableMeter] case={case} sample={sample} polls=8192 thread={thread} bytes={bytes} "
                     "nsPerPoll=80.000 start={start} end={end}".format(**r))
    raw = [r["bytes"] for case in CASES for r in sorted(
        (r for r in rows if r["case"] == case), key=lambda r: r["sample"])]
    result = "ZERO" if all(value == 0 for value in raw) else "NONZERO"
    lines.append(f"[ObservableMeter] {result} instruments=5 windows=12 rawBytes={raw}")
    return "\n".join(lines) + "\n"


class ObservableReceiptTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)

    def parse(self, content):
        path = self.root / "receipt.log"
        path.write_text(content)
        return read_receipt(path, "candidate", "default")

    def test_valid_receipt(self):
        self.assertEqual(len(self.parse(receipt())), 12)

    def test_duplicate_sample_rejected(self):
        with self.assertRaisesRegex(ValueError, "missing or duplicate"):
            self.parse(receipt(changed=lambda rows: rows[2].update(sample=0)))

    def test_case_thread_change_rejected(self):
        with self.assertRaisesRegex(ValueError, "case changed recording thread"):
            self.parse(receipt(changed=lambda rows: rows[1].update(thread=4)))

    def test_same_parallel_thread_rejected(self):
        def change(rows):
            for r in rows:
                if r["case"] == "parallel-b":
                    r["thread"] = 2

        with self.assertRaisesRegex(ValueError, "not independent"):
            self.parse(receipt(changed=change))

    def test_nonoverlapping_parallel_window_rejected(self):
        def change(rows):
            rows[9].update(start=950, end=990)

        with self.assertRaisesRegex(ValueError, "no actual window overlap"):
            self.parse(receipt(changed=change))

    def test_positive_control_rejected_if_not_detected(self):
        with self.assertRaisesRegex(ValueError, "positive control"):
            self.parse(receipt().replace("rejected=True", "rejected=False"))

    def test_final_receipt_mismatch_rejected(self):
        with self.assertRaisesRegex(ValueError, "final raw receipt differs"):
            self.parse(receipt().replace("rawBytes=[0,", "rawBytes=[24,"))

    def test_candidate_only_qualification_without_baseline(self):
        for jit in ("default", "fixed"):
            for trial in (1, 2):
                (self.root / f"{jit}-candidate-{trial}.log").write_text(receipt(jit=jit))
        with contextlib.redirect_stdout(io.StringIO()):
            summarize(self.root, "qualification")
        self.assertTrue((self.root / "summary.json").exists())

    def test_nonzero_window_fails_even_when_remaining_windows_are_zero(self):
        for jit in ("default", "fixed"):
            for trial in (1, 2):
                (self.root / f"{jit}-candidate-{trial}.log").write_text(receipt(jit=jit))
        (self.root / "default-candidate-1.log").write_text(
            receipt(changed=lambda rows: rows[0].update(bytes=24)))
        with contextlib.redirect_stdout(io.StringIO()), self.assertRaisesRegex(ValueError, "nonzero allocation"):
            summarize(self.root, "qualification")
        self.assertTrue((self.root / "summary.json").exists())


if __name__ == "__main__":
    unittest.main()
