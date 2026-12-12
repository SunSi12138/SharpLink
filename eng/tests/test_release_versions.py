import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location(
    "verify_release_versions", Path(__file__).resolve().parents[1] / "verify-release-versions.py")
versions = importlib.util.module_from_spec(spec)
spec.loader.exec_module(versions)


class ReleaseVersionsTests(unittest.TestCase):
    def verify(self, published, current, policy, **extra):
        versions.verify_transition(
            dict(name="entry", published=published, current=current, policy=policy, **extra),
            {"Protocol minor": 5},
        )

    def test_published_transitions(self):
        for before, after, policy in ((4, 5, "increment"), (2, 2, "unchanged"),
                                      (None, 1, "initial"), (4, 5, "floor")):
            with self.subTest(policy=policy):
                self.verify(before, after, policy)

    def test_only_one_increment_from_published(self):
        for before, after in ((4, 6), (4, 4), (None, 1), (4, 5.0), (False, 1)):
            with self.subTest(before=before, after=after), self.assertRaises(ValueError):
                self.verify(before, after, "increment")

    def test_new_axis_starts_at_one(self):
        for before, after in ((None, 2), (None, 0), (None, True), (0, 1)):
            with self.subTest(before=before, after=after), self.assertRaises(ValueError):
                self.verify(before, after, "initial")

    def test_floor_must_match_minor_and_published_increment(self):
        for before, after in ((3, 4), (3, 5), (None, 5), (5, 6)):
            with self.subTest(before=before, after=after), self.assertRaises(ValueError):
                self.verify(before, after, "floor")

    def test_unchanged_requires_published_value(self):
        for before, after in ((2, 3), (None, 1)):
            with self.subTest(before=before, after=after), self.assertRaises(ValueError):
                self.verify(before, after, "unchanged")

    def test_unpublished_drafts_cannot_reserve_numbers(self):
        for before, after, policy, drafts in ((4, 6, "increment", [5]),
                                              (4, 5, "increment", []),
                                              (None, 2, "initial", [1]),
                                              (4, 5, "floor", [5])):
            with self.subTest(policy=policy, drafts=drafts), self.assertRaises(ValueError):
                self.verify(before, after, policy, reservedDraftVersions=drafts)
