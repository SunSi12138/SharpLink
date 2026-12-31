import importlib.util
from pathlib import Path
from tempfile import TemporaryDirectory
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

    def test_generated_version_bindings_reject_stamp_drift(self):
        root = Path(__file__).resolve().parents[2]
        stamps = {"Generated ABI": 7, "Protocol major": 4, "Generated schema format": 1}
        versions.verify_generated_bindings(root, "5.0.0", stamps)
        for key in stamps:
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "ABI identity"):
                versions.verify_generated_bindings(root, "5.0.0", {**stamps, key: stamps[key] + 1})

    def test_check_only_install_commands_and_package_references(self):
        with TemporaryDirectory() as directory:
            path = Path(directory) / "example.md"
            path.write_text(
                'Generated ABI sharplink-4.0-api6-route64-schema-v1\n'
                'dotnet add App package SharpLink.Client --version 4.1.0\n'
                'dotnet add package SharpLink.Server --version 4.1.0\n'
                '<PackageReference Include="SharpLink.Sdk" Version="4.1.0" />\n'
                '|`dotnet tool install --global SharpLink.Cli --version 4.1.0`|\n', encoding="utf-8")
            versions.verify_install_examples(path, "4.1.0")

    def test_v5_rejects_unrelated_package_even_with_correct_pin(self):
        with TemporaryDirectory() as directory:
            path = Path(directory) / "example.md"
            path.write_text("dotnet add package SharpLink.Core --version 5.0.0", encoding="utf-8")
            versions.verify_install_examples(path, "5.0.0")
            for line in ('<PackageReference Include="SharpLink" Version="5.0.0" />',
                         'dotnet add package sharplink --version 5.0.0'):
                with self.subTest(line=line), self.assertRaisesRegex(ValueError, "Use SharpLink.Core"):
                    path.write_text(line, encoding="utf-8")
                    versions.verify_install_examples(path, "5.0.0")

    def test_stale_or_missing_install_version_is_rejected_even_after_a_correct_pin(self):
        with TemporaryDirectory() as directory:
            path = Path(directory) / "example.md"
            for line in ('<PackageReference Version="4.0.0" Include="SharpLink.Sdk" />',
                         'dotnet add App package SharpLink.Sdk --version 4.0.0',
                         'dotnet add package SharpLink.Sdk',
                         '`dotnet tool install --global SharpLink.Cli --version 4.0.0`'):
                with self.subTest(line=line), self.assertRaisesRegex(ValueError, "example.md:2: SharpLink"):
                    path.write_text("dotnet add package SharpLink.Client --version 4.1.0\n" + line, encoding="utf-8")
                    versions.verify_install_examples(path, "4.1.0")

    def test_installation_guides_and_sample_defaults_are_checked_together(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "doc").mkdir()
            install = "dotnet add package SharpLink.Sdk --version 4.1.0"
            guides = ("README.md", "doc/getting-started.md", "doc/cli.md", "doc/dynamic-client-emit.md",
                      "doc/json-rpc.md", "doc/schema-dynamic-client.md")
            for guide in guides:
                (root / guide).write_text(install, encoding="utf-8")
            sample = root / "samples" / "App" / "App.csproj"
            sample.parent.mkdir(parents=True)
            project = ('<Project><PropertyGroup><SharpLinkPackageVersion>4.1.0</SharpLinkPackageVersion>'
                       '</PropertyGroup><ItemGroup><PackageReference Include="SharpLink.Sdk" '
                       'Version="$(SharpLinkPackageVersion)" /></ItemGroup></Project>')
            sample.write_text(project, encoding="utf-8")
            versions.verify_example_versions(root, "4.1.0")
            for guide in guides:
                (root / guide).write_text(install.replace("4.1.0", "4.0.0"), encoding="utf-8")
                with self.subTest(guide=guide), self.assertRaisesRegex(ValueError, "expected 4.1.0"):
                    versions.verify_example_versions(root, "4.1.0")
                (root / guide).write_text(install, encoding="utf-8")
            sample.write_text(project.replace("4.1.0", "4.0.0"), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "App.csproj: SharpLink.Sdk"):
                versions.verify_example_versions(root, "4.1.0")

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
