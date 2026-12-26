"""Synthetic accounting checks. No build, network, or benchmark required."""
import unittest
from pathlib import Path
from unittest.mock import patch

import run


class Accounting(unittest.TestCase):
    def setUp(self):
        def sample(count, lost=0):
            return dict(count=count, lost=lost, totalTicks=count, maxTicks=int(count > 0), zeroTicks=0,
                        atLeast1Us=0, atLeast10Us=0, threads=int(count > 0), busiestThreadSamples=count)

        self.sites = {s: sample(4) for s in ("ClockPair", "Reserve", "Release", "PublishRead", "PublishGate",
                                           "ResponseRead", "ResponseGate", "RemoveCas")}
        # One inline success, a lost CAS and a writer beaten by transition.
        # Four flat insert attempts including one failed CAS and one additional skipped index.
        self.sites.update(InlineAttempt=sample(3, 2), InlineCas=sample(2, 1), NextId=sample(8),
                          PrepareFlat=sample(3), AllocateArray=sample(1), ProbeSlot=sample(5, 1),
                          InsertCas=sample(4, 1), FullRoundYield=sample(0))
        self.row = dict(calls=4, elapsedTicks=10, flat=True, sites=self.sites)

    def test_sdk_uses_both_snapshot_roots(self):
        roots = [Path("plain"), Path("trace")]
        with patch.object(run.subprocess, "check_output", return_value="11.0.100\n") as version:
            self.assertEqual(run.snapshot_sdk(roots), "11.0.100")
            self.assertEqual([c.kwargs["cwd"] for c in version.call_args_list], roots)
            version.side_effect = ["11.0.100", "11.0.101"]
            with self.assertRaisesRegex(ValueError, "SDK"):
                run.snapshot_sdk(roots)

    def test_transition_and_skips(self):
        run.validate(self.row, 4, True, False)

    def test_inconsistent_ledger(self):
        for name in ("PublishRead", "Release", "NextId", "InlineAttempt", "ProbeSlot", "RemoveCas"):
            with self.subTest(name=name), self.assertRaises(ValueError):
                run.validate({**self.row, "sites": {**self.sites, name: self.sites["FullRoundYield"]}},
                             4, True, False)

    def test_repeated_allocation(self):
        with self.assertRaises(ValueError):
            run.validate(self.row, 4, True, True)


if __name__ == "__main__":
    unittest.main()
