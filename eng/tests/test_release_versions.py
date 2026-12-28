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

    def test_minor_reset_is_limited_to_the_first_revision_of_a_new_wire_major(self):
        entry = dict(name="Protocol minor", published=5, current=0, policy="major-reset")
        versions.verify_transition(entry, {}, new_protocol_major=True)
        floor = {**entry, "name": "Minimum compatible minor"}
        versions.verify_transition(floor, {"Protocol minor": 0}, new_protocol_major=True)
        for bad, new_major in ((entry, False), (dict(entry, current=1), True),
                               (dict(entry, name="Generated ABI"), True), (floor, True)):
            with self.assertRaises(ValueError):
                versions.verify_transition(bad, {"Protocol minor": 5}, new_protocol_major=new_major)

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
