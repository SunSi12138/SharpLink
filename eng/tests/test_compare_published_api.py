"""Review historical differences and gate current releases against published package bytes."""

import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch
import warnings
from zipfile import ZipFile

SPEC = importlib.util.spec_from_file_location("compare_published_api", Path(__file__).resolve().parents[1] / "compare-published-api.py")
COMPARE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(COMPARE)
PACKAGE = "SharpLink.Client"
VERSION = "3.0.0"
COMMIT = "a" * 40


def package_bytes(package, version, commit=COMMIT):
    data = io.BytesIO()
    with ZipFile(data, "w") as archive:
        archive.writestr(f"{package}.nuspec", '<package xmlns="urn:nuget"><metadata>'
                         f'<id>{package}</id><version>{version}</version><repository commit="{commit}" />'
                         '</metadata></package>')
        targets = ["net10.0"] if version == COMPARE.PUBLISHED_VERSION else ["net11.0", "net10.0"]
        for tfm in targets:
            archive.writestr(f"lib/{tfm}/{package}.dll", f"{package}:{tfm}".encode())
        if package == "SharpLink.Sdk":
            archive.writestr("analyzers/dotnet/cs/SharpLink.Generator.dll", b"analyzer")
    return data.getvalue()


class PublishedApiEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.assemblies = self.root / "assemblies"
        self.assemblies.mkdir()
        self.package = self.root / f"{PACKAGE}.{VERSION}.nupkg"

    def write_package(self, package=PACKAGE, version=VERSION, commit=COMMIT, dlls=None):
        expected = [f"lib/net11.0/{PACKAGE}.dll", f"lib/net10.0/{PACKAGE}.dll"]
        with warnings.catch_warnings(), ZipFile(self.package, "w") as archive:
            warnings.simplefilter("ignore", UserWarning)  # Deliberately duplicate ZIP entries.
            archive.writestr(f"{PACKAGE}.nuspec", '<package xmlns="urn:nuget"><metadata>'
                             f'<id>{package}</id><version>{version}</version><repository commit="{commit}" />'
                             '</metadata></package>')
            for name in (expected if dlls is None else dlls):
                archive.writestr(name, name.encode())

    def extract(self):
        return COMPARE.extract_package(self.package, PACKAGE, VERSION, self.assemblies,
                                       self.package.as_uri(), frameworks=COMPARE.CANDIDATE_FRAMEWORKS, expected_commit=COMMIT)

    def test_actual_bytes_and_source_are_recorded(self):
        self.write_package()
        result = self.extract()
        self.assertEqual(result["package_sha256"], COMPARE.sha256(self.package.read_bytes()))
        compared = f"lib/net10.0/{PACKAGE}.dll"
        additional = f"lib/net11.0/{PACKAGE}.dll"
        self.assertEqual(result["assembly_path"], compared)
        self.assertEqual(result["assembly_sha256"], COMPARE.sha256(compared.encode()))
        self.assertEqual(result["additional_shipping_assembly_sha256"], {additional: COMPARE.sha256(additional.encode())})
        self.assertEqual(result["source"], self.package.as_uri())
        self.assertEqual((result["id"], result["version"], result["repository_commit"]), (PACKAGE, VERSION, COMMIT))
        self.assertEqual((self.assemblies / f"{PACKAGE}.dll").read_bytes(), compared.encode())

    def test_missing_package_fails(self):
        with self.assertRaises(FileNotFoundError):
            self.extract()
        self.assertEqual(list(self.assemblies.iterdir()), [])

    def test_wrong_nuspec_identity_fails_without_extracting(self):
        for package, version in (("Unrelated", VERSION), (PACKAGE, "2.0.3")):
            with self.subTest(package=package, version=version):
                self.write_package(package=package, version=version)
                with self.assertRaisesRegex(ValueError, "nuspec identity"):
                    self.extract()
                self.assertEqual(list(self.assemblies.iterdir()), [])

    def test_wrong_candidate_commit_fails(self):
        self.write_package(commit="b" * 40)
        with self.assertRaisesRegex(ValueError, "repository commit"):
            self.extract()

    def test_missing_duplicate_or_ambiguous_shipping_dll_fails(self):
        net10, net11 = (f"lib/{tfm}/{PACKAGE}.dll" for tfm in ("net10.0", "net11.0"))
        valid = [net10, net11]
        for entries in ([], [net10], [net11], [net10, net11.upper()],
                        valid + [net10], valid + [net11], valid + [net10.upper()],
                        valid + [f"ref/net10.0/{PACKAGE}.dll"], valid + ["lib/net10.0/Other.dll"],
                        valid + [f"lib/net9.0/{PACKAGE}.dll"], valid + ["runtimes/win-x64/native/Other.dll"]):
            with self.subTest(entries=entries):
                self.write_package(dlls=entries)
                with self.assertRaisesRegex(ValueError, "shipping DLLs"):
                    self.extract()
                self.assertEqual(list(self.assemblies.iterdir()), [])

    def test_published_package_rejects_extra_target(self):
        self.write_package(version=COMPARE.PUBLISHED_VERSION)
        with self.assertRaisesRegex(ValueError, "shipping DLLs"):
            COMPARE.extract_package(self.package, PACKAGE, COMPARE.PUBLISHED_VERSION, self.assemblies,
                                    "official package", frameworks=(COMPARE.COMPARISON_FRAMEWORK,))
        self.assertEqual(list(self.assemblies.iterdir()), [])

    def test_missing_or_duplicate_nuspec_fails(self):
        for duplicate in (False, True):
            self.write_package()
            if duplicate:
                with warnings.catch_warnings(), ZipFile(self.package, "a") as archive:
                    warnings.simplefilter("ignore", UserWarning)
                    archive.writestr(f"{PACKAGE}.nuspec", "<package />")
            else:
                with ZipFile(self.package, "w") as archive:
                    archive.writestr(f"lib/net10.0/{PACKAGE}.dll", b"dll")
            with self.assertRaisesRegex(ValueError, "exactly one root"):
                self.extract()

    def inventory(self, output, version, packages=None):
        output.mkdir()
        for package in COMPARE.PACKAGES if packages is None else packages:
            for suffix in ("api.txt", "forwarders.txt"):
                (output / f"{package}.{suffix}").write_text("", encoding="utf-8")
            (output / f"{package}.assembly.json").write_text(json.dumps({"Name": package, "Version": version}), encoding="utf-8")

    def test_wrong_assembly_version_fails(self):
        output = self.root / "inventory"
        self.inventory(output, "2.0.3.0")
        with patch.object(COMPARE.subprocess, "run"), self.assertRaisesRegex(ValueError, "unexpected assembly identity"):
            COMPARE.generate_inventory(self.assemblies, output, [{"id": PACKAGE}], VERSION, self.root / "tool.dll")

    def test_incomplete_extractor_output_fails(self):
        output = self.root / "inventory"
        self.inventory(output, "3.0.0.0")
        (output / "SharpLink.Sdk.forwarders.txt").unlink()
        with patch.object(COMPARE.subprocess, "run"), self.assertRaisesRegex(ValueError, "inventory mismatch"):
            COMPARE.generate_inventory(self.assemblies, output, [{"id": PACKAGE}], VERSION, self.root / "tool.dll")

    def test_stale_candidate_dll_build_identity_fails(self):
        output = self.root / "inventory"
        self.inventory(output, "3.0.0.0")
        identity_file = output / f"{PACKAGE}.assembly.json"
        identity_file.write_text(json.dumps({"Name": PACKAGE, "Version": "3.0.0.0",
                                            "InformationalVersion": "3.0.0+" + "b" * 40}), encoding="utf-8")
        with patch.object(COMPARE.subprocess, "run"), self.assertRaisesRegex(ValueError, "assembly build identity"):
            COMPARE.generate_inventory(self.assemblies, output, [{"id": PACKAGE}], VERSION, self.root / "tool.dll", COMMIT)

    def test_breaking_api_and_forwarder_changes_are_reported_without_failure(self):
        for label in ("published", "candidate"):
            packages = COMPARE.HISTORICAL_PUBLISHED_PACKAGES if label == "published" else COMPARE.PACKAGES
            self.inventory(self.root / label, "3.0.0.0", packages)
        (self.root / "published" / f"{PACKAGE}.api.txt").write_text("public class Removed {}\n", encoding="utf-8")
        (self.root / "candidate" / f"{PACKAGE}.api.txt").write_text("public sealed class Added {}\n", encoding="utf-8")
        (self.root / "published/SharpLink.Sdk.forwarders.txt").write_text("Contract -> Old\n", encoding="utf-8")
        (self.root / "candidate/SharpLink.Sdk.forwarders.txt").write_text("Contract -> New\n", encoding="utf-8")
        COMPARE.write_differences(self.root, VERSION)
        self.assertEqual(len(list((self.root / "diffs").iterdir())), 16)
        api_diff = (self.root / f"diffs/{PACKAGE}.api.txt.diff").read_text(encoding="utf-8")
        self.assertIn("-public class Removed {}", api_diff)
        self.assertIn("+public sealed class Added {}", api_diff)
        forwarder_diff = (self.root / "diffs/SharpLink.Sdk.forwarders.txt.diff").read_text(encoding="utf-8")
        self.assertIn("-Contract -> Old", forwarder_diff)
        self.assertIn("+Contract -> New", forwarder_diff)
        self.assertIn("[1 / 1]", (self.root / "README.md").read_text(encoding="utf-8"))

    def test_shipping_package_inventory_is_required_and_extra_output_is_rejected(self):
        for mutation in ("missing-api", "missing-forwarders", "unexpected"):
            with self.subTest(mutation=mutation):
                output = self.root / mutation
                self.inventory(output, "3.0.0.0")
                if mutation == "unexpected":
                    (output / "SharpLink.Unreviewed.api.txt").write_text("public class Unexpected {}", encoding="utf-8")
                else:
                    suffix = "api.txt" if mutation == "missing-api" else "forwarders.txt"
                    (output / f"SharpLink.Hosting.{suffix}").unlink()
                with patch.object(COMPARE.subprocess, "run"), self.assertRaisesRegex(ValueError, "inventory mismatch"):
                    COMPARE.generate_inventory(self.assemblies, output, [], VERSION, self.root / "tool.dll")

    def test_missing_shipping_candidate_package_fails_before_historical_download(self):
        tool = self.root / "tool.dll"
        tool.write_bytes(b"tool")
        output = self.root / "report"

        for package in COMPARE.PACKAGES:
            if package != "SharpLink.Hosting":
                (self.root / f"{package}.{VERSION}.nupkg").write_bytes(package_bytes(package, VERSION))
        with patch.object(COMPARE.subprocess, "run") as extractor, \
                patch.object(COMPARE.urllib.request, "urlopen") as download:
            with self.assertRaises(FileNotFoundError):
                COMPARE.compare(self.root, output, VERSION, COMMIT, tool)
        extractor.assert_not_called()
        download.assert_not_called()
        self.assertFalse(output.exists())

    def test_added_package_is_validated_and_reported_without_fabricated_history(self):
        # Keep exercising the generic added-package case independently of the current release.
        added = "SharpLink.ExampleNewPackage"
        self.assertEqual(len(COMPARE.HISTORICAL_PUBLISHED_PACKAGES), 8)
        self.assertEqual(len(COMPARE.HISTORICAL_PACKAGES), 8)
        self.assertNotIn("SharpLink.GenerationControl", COMPARE.PACKAGES)
        with patch.object(COMPARE, "HISTORICAL_PACKAGES", (*COMPARE.HISTORICAL_PACKAGES, added)):
            self.check_added_package_is_validated(added)

    def check_added_package_is_validated(self, added):
        tool = self.root / "tool.dll"
        tool.write_bytes(b"tool")
        output = self.root / "report"

        for package in COMPARE.HISTORICAL_PACKAGES:
            (self.root / f"{package}.{VERSION}.nupkg").write_bytes(package_bytes(package, VERSION))

        def download(url, timeout):
            package = next(package for package in COMPARE.HISTORICAL_PUBLISHED_PACKAGES if f"/{package.lower()}/" in url)
            response = io.BytesIO(package_bytes(package, COMPARE.PUBLISHED_VERSION))
            response.url = url
            return response

        def extract_inventory(command, check):
            assemblies, destination = map(Path, command[-2:])
            version = COMPARE.PUBLISHED_VERSION if destination.name == "published" else VERSION
            self.inventory(destination, version + ".0", [path.stem for path in assemblies.glob("*.dll")])
            for identity_path in destination.glob("*.assembly.json"):
                identity = json.loads(identity_path.read_text(encoding="utf-8"))
                identity["InformationalVersion"] = f"{version}+{COMMIT}"
                identity_path.write_text(json.dumps(identity), encoding="utf-8")
            if destination.name == "candidate":
                (destination / f"{added}.api.txt").write_text("public interface GenerationControl {}\n", encoding="utf-8")
                (destination / f"{added}.forwarders.txt").write_text("Example -> Abstractions\n", encoding="utf-8")

        with patch.object(COMPARE.urllib.request, "urlopen", side_effect=download) as downloads, \
                patch.object(COMPARE.subprocess, "run", side_effect=extract_inventory):
            COMPARE.compare(self.root, output, VERSION, COMMIT, tool)

        self.assertEqual(downloads.call_count, 8)
        self.assertFalse(any(added.lower() in call.args[0] for call in downloads.call_args_list))
        self.assertFalse(list((output / "published").glob(f"{added}.*")))
        report = (output / "README.md").read_text(encoding="utf-8")
        self.assertIn("Published 2.0.3 → candidate 3.0.0", report)
        self.assertIn(f"| {added} | Added package (no 2.0.3 release) |", report)
        for suffix, addition in (("api.txt", "+public interface GenerationControl {}"),
                                 ("forwarders.txt", "+Example -> Abstractions")):
            difference = (output / f"diffs/{added}.{suffix}.diff").read_text(encoding="utf-8")
            self.assertIn("--- /dev/null\n", difference)
            self.assertIn(addition, difference)
        provenance = json.loads((output / "provenance.json").read_text(encoding="utf-8"))
        self.assertEqual(provenance["schema_version"], 1)
        self.assertEqual(provenance["published_version"], "2.0.3")
        self.assertEqual(provenance["candidate_version"], VERSION)
        self.assertEqual(provenance["package_sets"]["added"], [added])
        self.assertEqual(len(provenance["packages"]["published"]), 8)
        self.assertTrue(all("additional_shipping_assembly_sha256" not in r for r in provenance["packages"]["published"]))
        self.assertEqual(len(provenance["packages"]["candidate"]), 9)
        record = next(item for item in provenance["packages"]["candidate"] if item["id"] == added)
        self.assertEqual(record["repository_commit"], COMMIT)
        self.assertEqual(record["source"], (self.root / f"{added}.{VERSION}.nupkg").resolve().as_uri())
        self.assertEqual(record["package_sha256"], COMPARE.sha256((self.root / f"{added}.{VERSION}.nupkg").read_bytes()))
        self.assertEqual(record["assembly_sha256"], COMPARE.sha256(f"{added}:net10.0".encode()))
        self.assertEqual(set(record["inventory_sha256"]), {"api.txt", "forwarders.txt"})

    def test_existing_output_is_never_overwritten(self):
        marker = self.root / "reviewed.api.txt"
        marker.write_bytes(b"reviewed")
        with patch.object(COMPARE.urllib.request, "urlopen") as download:
            with self.assertRaisesRegex(ValueError, "Output already exists"):
                COMPARE.compare(self.root, self.root, VERSION, COMMIT, self.root / "tool.dll")
        download.assert_not_called()
        self.assertEqual(marker.read_bytes(), b"reviewed")

    def test_download_failure_does_not_publish_partial_report(self):
        tool = self.root / "tool.dll"
        tool.write_bytes(b"tool")
        output = self.root / "report"
        with patch.object(COMPARE, "extract_package", return_value={}), \
                patch.object(COMPARE, "generate_inventory"), \
                patch.object(COMPARE.urllib.request, "urlopen", side_effect=OSError("offline")):
            with self.assertRaisesRegex(OSError, "offline"):
                COMPARE.compare(self.root, output, VERSION, COMMIT, tool)
        self.assertFalse(output.exists())
        self.assertEqual(list(self.root.glob("sharplink-published-api-*")), [])


class RemovalInventoryTests(unittest.TestCase):
    def test_checked_in_ledger_matches_both_reviewed_surfaces(self):
        root = COMPARE.ROOT / "eng/public-api"
        old = COMPARE.reviewed["read_inventory"](root / COMPARE.BASELINE, COMPARE.PUBLISHED_PACKAGES)
        new = COMPARE.reviewed["read_inventory"](root / COMPARE.REVIEWED_CANDIDATE)
        expected = COMPARE.approved_removals((root / COMPARE.REMOVALS_FILE).read_bytes(),
                                             COMPARE.REVIEWED_CANDIDATE)
        for package in COMPARE.PUBLISHED_PACKAGES:
            name = f"{package}.api.txt"
            with self.subTest(package=package):
                self.assertEqual(COMPARE.removal_groups(old[name], new[name]), expected.get(package, {}))
        self.assertEqual(old["SharpLink.Sdk.forwarders.txt"], new["SharpLink.Sdk.forwarders.txt"])

    def test_exact_owner_overload_base_attributes_constraints_and_multiline_parameters(self):
        old = """namespace N
{
    public class Outer<T> : Base
        where T : IService
    {
        public class Inner
        {
            [Marker]
            public void Run(int x = 0) { }
            public void Run(string x) { }
            public Inner(
                        string value,
                        bool option = false) { }
        }
    }
    public class Other
    {
        public void Run(int x = 0) { }
    }
}
"""
        new = old.replace(" : Base", " : Next").replace(" : IService", " : IOther").replace(
            "            [Marker]\n            public void Run(int x = 0) { }\n", "").replace(
            "bool option = false", "bool option = true")
        self.assertEqual(COMPARE.removal_groups(old, new), {
            "N.Outer<T>": dict(removed=["public class Outer<T> : Base\n    where T : IService"],
                               added=["public class Outer<T> : Next\n    where T : IOther"]),
            "N.Outer<T>+Inner": dict(removed=["[Marker]\npublic void Run(int x = 0) { }",
                                             "public Inner(\n            string value,\n            bool option = false) { }"],
                                     added=["public Inner(\n            string value,\n            bool option = true) { }"]),
        })
        # Moving an identical overload to another type still removes the original.
        moved = old.replace("            public void Run(string x) { }\n", "").replace(
            "    public class Other\n    {", "    public class Other\n    {\n        public void Run(string x) { }")
        self.assertEqual(COMPARE.removal_groups(old, moved), {
            "N.Outer<T>+Inner": dict(removed=["public void Run(string x) { }"], added=[])})

    def test_removed_type_includes_every_member_and_extension_receiver(self):
        old = """namespace N
{
    public static class Extensions
    {
        extension(IClient client)
        {
            public int Count { get; }
            public T Get<T>()
                where T : IService { }
        }
    }
}
"""
        self.assertEqual(COMPARE.removal_groups(old, "\n"), {
            "N.Extensions": dict(removed=["public static class Extensions"], added=[]),
            "N.Extensions::extension(IClient client)": dict(
                removed=["extension(IClient client)", "public int Count { get; }",
                         "public T Get<T>()\n    where T : IService { }"], added=[])})
        with self.assertRaisesRegex(ValueError, "Unclosed"):
            COMPARE.removal_groups(old[:-2], old)
        with self.assertRaisesRegex(ValueError, "changed order"):
            COMPARE.removal_groups("public class A {}\npublic class B {}\npublic class C {}\n",
                                   "public class B {}\npublic class A {}\n")


class MinorReleaseGateTests(unittest.TestCase):
    version = "4.1.0"
    baseline = "4.0.0"
    published_commit = "b" * 40

    def setUp(self):
        pin = patch.dict(COMPARE.pairs["PUBLISHED"], {self.baseline: self.published_commit})
        pin.start()
        self.addCleanup(pin.stop)
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.output = self.root / "report"
        self.tool = self.root / "tool.dll"
        self.tool.write_bytes(b"tool")
        (self.root / "eng").mkdir()
        self.ledger = self.root / "eng/release-versions.json"
        self.ledger.write_text(json.dumps({"release": self.version, "publishedBaseline": {
            "version": self.baseline, "commit": self.published_commit}}), encoding="utf-8")
        self.download_identity = self.baseline, self.published_commit
        for package in COMPARE.PACKAGES:
            (self.root / f"{package}.{self.version}.nupkg").write_bytes(package_bytes(package, self.version))
        self.addition = "public class Added {}\n"
        self.inventory = self.root / "eng/public-api"
        for version in (self.baseline, self.version):
            directory = self.inventory / version
            directory.mkdir(parents=True)
            (directory / "SharpLink.Sdk.forwarders.txt").touch()
            for package in COMPARE.reviewed["packages_for_version"](version):
                content = "public class Api {}\n"
                if version == self.version and package == "SharpLink.Runtime":
                    content += self.addition
                (directory / f"{package}.api.txt").write_text(content, encoding="utf-8")
        self.added = sorted(name + ".api.txt" for name in COMPARE.NEW_PACKAGES)
        self.drift = {}
        self.published_drift = {}
        self.identity_override = {}
        self.metadata_override = {}
        self.runtimes = []
        self.removals = self.inventory / COMPARE.REMOVALS_FILE
        self.write_approvals([])

    def write_approvals(self, changes):
        self.removals.write_text(json.dumps(dict(published=self.baseline, candidate=self.version, changes=changes)),
                                 encoding="utf-8")

    def download(self, url, timeout):
        package = next(name for name in COMPARE.PUBLISHED_PACKAGES if f"/{name.lower()}/" in url)
        self.assertEqual(url, f"https://api.nuget.org/v3-flatcontainer/{package.lower()}/4.0.0/"
                              f"{package.lower()}.4.0.0.nupkg")
        response = io.BytesIO(package_bytes(package, *self.download_identity))
        response.url = url
        return response

    def identity(self, path):
        package = path.stem
        version, commit = ((self.baseline, self.published_commit) if path.parent.parent.name == "published"
                           else (self.version, COMMIT))
        return dict(Name=package, Version=version + ".0", InformationalVersion=f"{version}+{commit}",
                    ModuleVersionId="48191395-a8c5-46f7-88c0-a8239138a47a",
                    FullName=f"{package}, Version={version}.0, Culture=neutral, PublicKeyToken=null")

    def emit(self, command, check, **kwargs):
        if command[1:4] == ["nuget", "verify", "--all"]:
            self.assertEqual({path.name for path in command[4:]},
                             {f"{name.lower()}.{self.baseline}.nupkg" for name in COMPARE.PUBLISHED_PACKAGES})
            self.runtimes.append("signed")
            return
        self.assertEqual(command[1:3], ["exec", "--runtimeconfig"])
        assemblies, destination = map(Path, command[-2:])
        runtime = json.loads(Path(command[3]).read_text(encoding="utf-8"))["runtimeOptions"]
        tfm = destination.parent.name
        self.assertEqual(runtime["tfm"], tfm)
        frameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"]
        self.assertEqual(runtime["frameworks"], [
            {"name": name, "version": tfm[3:] + ".0"} for name in frameworks])
        self.runtimes.append((destination.name, tfm))
        destination.mkdir()
        self.rows = []
        shipping = COMPARE.PUBLISHED_PACKAGES if destination.name == "published" else COMPARE.PACKAGES
        for package in shipping:
            path = assemblies / f"{package}.dll"
            self.assertEqual(path.read_bytes(), f"{package}:{tfm}".encode())
            identity = self.identity(path)
            if destination.name == "published" and tfm == "net11.0":
                identity.update(self.identity_override)
            (destination / f"{package}.assembly.json").write_text(json.dumps(identity), encoding="utf-8")
            for suffix in ("api.txt", "forwarders.txt"):
                filename = f"{package}.{suffix}"
                content = "public class Api {}\n" if suffix == "api.txt" else ""
                if destination.name == "candidate":
                    if filename == "SharpLink.Runtime.api.txt":
                        content += self.addition
                    content += self.drift.get((tfm, filename), "")
                else:
                    content += self.published_drift.get((tfm, filename), "")
                (destination / filename).write_text(content, encoding="utf-8")
            row = dict(identity, TargetFramework=f".NETCoreApp,Version=v{tfm[3:]}",
                       Forwarders=content.splitlines(), Sha256=COMPARE.sha256(path.read_bytes()))
            if destination.name == "published" and tfm == "net11.0":
                row.update(self.metadata_override)
            self.rows.append(row)

    def compare(self):
        with patch.object(COMPARE, "ROOT", self.root), \
                patch.object(COMPARE.urllib.request, "urlopen", side_effect=self.download) as downloads, \
                patch.object(COMPARE.subprocess, "run", side_effect=self.emit), \
                patch.object(COMPARE.subprocess, "check_output", side_effect=lambda _: json.dumps(self.rows)):
            COMPARE.compare(self.root, self.output, self.version, COMMIT, self.tool)
        self.assertEqual(downloads.call_count, 11)

    def test_both_runtimes_compare_actual_packages_with_expected_assembly_versions(self):
        self.compare()
        self.assertEqual(self.runtimes, [("candidate", "net10.0"), ("candidate", "net11.0"), "signed",
                                         ("published", "net10.0"), ("published", "net11.0")])
        report = json.loads((self.output / "provenance.json").read_text(encoding="utf-8"))
        self.assertEqual(report["schema_version"], 2)
        self.assertEqual(report["published_version"], self.baseline)
        self.assertEqual(report["candidate_version"], self.version)
        self.assertEqual(report["published_source_commit"], self.published_commit)
        self.assertEqual(report["candidate_source_commit"], COMMIT)
        self.assertEqual(report["changed_inventories"], {tfm: sorted(self.added + ["SharpLink.Runtime.api.txt"])
                                                        for tfm in ("net10.0", "net11.0")})
        self.assertEqual(report["unreviewed_inventories"], {"net10.0": [], "net11.0": []})
        summary = (self.output / "README.md").read_text(encoding="utf-8")
        self.assertIn("Checked assembly versions 4.0.0.0 → 4.1.0.0.", summary)
        for target in ("net10.0", "net11.0"):
            detail = (self.output / target / "README.md").read_text(encoding="utf-8")
            self.assertIn(f"Published 4.0.0 → candidate 4.1.0 ({target})", detail)
            self.assertEqual(len(list((self.output / target / "diffs").glob("*.diff"))), 24)
            for label, version, commit in (("published", self.baseline, self.published_commit),
                                           ("candidate", self.version, COMMIT)):
                records = report["packages"][label][target]
                self.assertEqual(len(records), 11 if label == "published" else 12)
                for record in records:
                    self.assertEqual((record["version"], record["repository_commit"]), (version, commit))
                    self.assertEqual(record["assembly_identity"]["Version"], version + ".0")
                    self.assertEqual(record["assembly_path"], f"lib/{target}/{record['id']}.dll")

    def test_new_packages_have_no_published_files_and_must_match_their_reviewed_surfaces(self):
        self.assertEqual(self.added, ["SharpLink.DynamicClient.Emit.api.txt"])
        self.drift = {("net11.0", name): "unexpected\n" for name in self.added}
        with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
            self.compare()
        report = json.loads((self.output / "provenance.json").read_text(encoding="utf-8"))
        self.assertEqual(report["unreviewed_inventories"], {"net10.0": [], "net11.0": self.added})
        self.assertEqual(report["package_sets"]["added"], sorted(COMPARE.NEW_PACKAGES))
        for name in self.added:
            self.assertFalse((self.output / "net11.0/published" / name).exists())
            diff = self.output / "net11.0/diffs" / f"{name}.diff"
            self.assertIn("--- /dev/null\n", diff.read_text(encoding="utf-8"))

    def test_replacing_a_member_cannot_be_authorized_by_a_reviewed_minor_release_inventory(self):
        filename = "SharpLink.Runtime.api.txt"
        previous = "public class Api {}\npublic class Removed {}\n"
        (self.inventory / self.baseline / filename).write_text(previous, encoding="utf-8")
        for tfm in ("net10.0", "net11.0"):
            self.published_drift[(tfm, filename)] = "public class Removed {}\n"
        with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
            self.compare()

    def review_example(self):
        filename = "SharpLink.Runtime.api.txt"
        old = "public class Removed {}\n"
        with (self.inventory / self.baseline / filename).open("a", encoding="utf-8") as file:
            file.write(old)
        for target in COMPARE.CANDIDATE_FRAMEWORKS:
            self.published_drift[target, filename] = old
        return dict(package="SharpLink.Runtime", type="Removed", removed=[old.strip()], added=[],
                    migration="Replace Removed with Added.", approved=True)

    def test_draft_is_offline_unapproved_exclusive_and_outside_checkout(self):
        change = self.review_example()
        with tempfile.TemporaryDirectory() as directory, patch.object(COMPARE, "ROOT", self.root), \
                patch.object(COMPARE.urllib.request, "urlopen", side_effect=AssertionError("unexpected download")):
            draft = Path(directory) / "draft.json"
            with self.assertRaisesRegex(ValueError, "outside"):
                COMPARE.draft_removals(self.root / "draft.json")
            COMPARE.draft_removals(draft)
            with self.assertRaises(FileExistsError):
                COMPARE.draft_removals(draft)
            data = draft.read_bytes()
            self.assertEqual(json.loads(data), dict(published=self.baseline, candidate=self.version,
                                                     changes=[dict(change, migration="", approved=False)]))
            with self.assertRaisesRegex(ValueError, "unapproved"):
                COMPARE.approved_removals(data, self.version)
            self.assertEqual(json.loads(self.removals.read_bytes())["changes"], [])

    def test_exact_approved_removal_passes_on_both_targets_and_keeps_evidence(self):
        change = self.review_example()
        self.write_approvals([change])
        self.compare()
        ledger = self.removals.read_bytes()
        self.assertEqual((self.output / COMPARE.REMOVALS_FILE).read_bytes(), ledger)
        report = json.loads((self.output / "provenance.json").read_bytes())
        self.assertEqual(report["removal_ledger_sha256"], COMPARE.sha256(ledger))
        group = {"Removed": dict(removed=["public class Removed {}"], added=[])}
        for target in COMPARE.CANDIDATE_FRAMEWORKS:
            details = json.loads((self.output / target / "removals.json").read_bytes())
            self.assertEqual(details, {"SharpLink.Runtime": dict(actual=group, approved=group)})

    def test_approval_does_not_cover_other_members_packages_or_replacements(self):
        change = self.review_example()
        for index, override in enumerate((dict(type="*"), dict(package=PACKAGE), dict(removed=["public class *"]),
                                          dict(added=["public class Added {}"]), dict(type="Wrong"),
                                          dict(removed=change["removed"] + ["public class Stale {}"]))):
            with self.subTest(override=override):
                self.write_approvals([dict(change, **override)])
                self.output = self.root / f"mismatch-{index}"
                with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
                    self.compare()

    def test_approval_expires_when_removal_is_reverted(self):
        change = self.review_example()
        self.write_approvals([change])
        self.published_drift.clear()
        (self.inventory / self.baseline / "SharpLink.Runtime.api.txt").write_text(
            "public class Api {}\n", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
            self.compare()

    def test_approval_never_excuses_forwarders_or_single_target_drift(self):
        self.write_approvals([self.review_example()])
        self.drift["net10.0", "SharpLink.Runtime.api.txt"] = "public class Extra {}\n"
        self.drift["net11.0", "SharpLink.Sdk.forwarders.txt"] = "A -> B\n"
        with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
            self.compare()
        report = json.loads((self.output / "provenance.json").read_bytes())
        self.assertEqual(report["unreviewed_inventories"], {
            "net10.0": ["SharpLink.Runtime.api.txt"], "net11.0": ["SharpLink.Sdk.forwarders.txt"]})

    def test_ledger_rejects_ambiguous_incomplete_or_unapproved_entries_and_wrong_versions(self):
        change = self.review_example()
        ledger = dict(published=self.baseline, candidate=self.version, changes=[change])
        for override in (dict(approved=1), dict(approved=False), dict(migration="  "), dict(migration="TODO"),
                         dict(removed=[]), dict(removed=change["removed"] * 2), dict(added=["a", "a"]),
                         dict(extra=True), dict(package="SharpLink.DynamicClient.Emit")):
            with self.subTest(override=override), self.assertRaises(ValueError):
                COMPARE.approved_removals(json.dumps(dict(ledger, changes=[dict(change, **override)])), self.version)
        for override in (dict(published="3.3.0"), dict(candidate="4.2.0"), dict(changes=[change] * 2),
                         dict(changes=[{}]), dict(changes=None), dict(extra=True)):
            with self.subTest(override=override), self.assertRaises(ValueError):
                COMPARE.approved_removals(json.dumps(dict(ledger, **override)), self.version)
        for version in ("4.1.0-rc.1", "4.1.1", "4.2.0"):
            with self.subTest(version=version), self.assertRaises(ValueError):
                COMPARE.approved_removals(json.dumps(ledger), version)
        with self.assertRaisesRegex(ValueError, "Duplicate field"):
            COMPARE.approved_removals(json.dumps(ledger).replace('"approved":', '"approved": false, "approved":'),
                                      self.version)

    def test_only_3_0_candidates_use_the_review_only_boundary(self):
        with patch.object(COMPARE, "ROOT", self.root):
            for suffix in ("", "-rc.1"):
                self.assertEqual(COMPARE.release_boundary("3.0.0" + suffix), ("2.0.3", None))
                for stale in ("3.1.0", "3.2.0", "3.3.0", "4.0.0"):
                    with self.assertRaisesRegex(ValueError, "reviewed candidate"):
                        COMPARE.release_boundary(stale + suffix)
                self.assertEqual(COMPARE.release_boundary("4.1.0" + suffix), (self.baseline, self.published_commit))
            self.ledger.write_text(self.ledger.read_text(encoding="utf-8").replace(self.version, self.baseline),
                                   encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "reviewed candidate"):
                COMPARE.release_boundary(self.baseline)

    def test_reject_old_baseline_even_with_its_original_commit(self):
        self.ledger.write_text(json.dumps({"release": self.version, "publishedBaseline": {
            "version": "3.0.0", "commit": "9b081c916e062c252767a556a8eda52b38ed8913"}}), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "published 4.0.0 source commit"):
            self.compare()
        self.assertFalse(self.runtimes)
        self.assertFalse(self.output.exists())

    def test_reject_wrong_published_package_version_or_source_before_reflection(self):
        for version, commit, reason in (("3.0.0", self.published_commit, "nuspec identity"),
                                        (self.baseline, COMMIT, "repository commit")):
            with self.subTest(version=version, commit=commit):
                self.download_identity = version, commit
                self.runtimes.clear()
                with self.assertRaisesRegex(ValueError, reason):
                    self.compare()
                self.assertEqual(self.runtimes, [("candidate", "net10.0"), ("candidate", "net11.0"), "signed"])
                self.assertFalse(self.output.exists())

    def test_reject_redirect_to_another_package_source(self):
        response = io.BytesIO()
        response.url = "https://example.invalid/package.nupkg"
        with patch.object(COMPARE.urllib.request, "urlopen", return_value=response), \
                self.assertRaisesRegex(ValueError, "Unexpected NuGet redirect"):
            COMPARE.download_published(self.root, self.baseline)

    def test_one_target_api_or_forwarder_drift_fails_and_retains_complete_report(self):
        for tfm, filename in (("net10.0", "SharpLink.Sdk.forwarders.txt"),
                              ("net11.0", "SharpLink.Runtime.api.txt"),
                              ("net11.0", "SharpLink.Hosting.forwarders.txt")):
            with self.subTest(tfm=tfm, filename=filename):
                self.output = self.root / filename
                self.drift = {(tfm, filename): "added line\n"}
                with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
                    self.compare()
                diff = self.output / tfm / "diffs" / f"{filename}.diff"
                self.assertIn("+added line", diff.read_text(encoding="utf-8"))
                self.assertEqual(len(list(self.output.glob("*/diffs/*.diff"))), 48)

    def test_missing_reviewed_addition_is_not_a_clean_comparison(self):
        self.addition = ""
        with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
            self.compare()
        report = json.loads((self.output / "provenance.json").read_text(encoding="utf-8"))
        self.assertEqual(report["changed_inventories"], {"net10.0": self.added, "net11.0": self.added})
        self.assertEqual(report["unreviewed_inventories"], {tfm: ["SharpLink.Runtime.api.txt"]
                                                           for tfm in ("net10.0", "net11.0")})

    def test_identical_unreviewed_drift_in_both_packages_is_rejected(self):
        key = ("net10.0", "SharpLink.Client.api.txt")
        self.published_drift[key] = self.drift[key] = "unexpected\n"
        with self.assertRaisesRegex(ValueError, "SharpLink.Client.api.txt"):
            self.compare()

    def test_reviewed_inventory_cannot_authorize_removals_or_forwarder_changes(self):
        filename = "SharpLink.Runtime.api.txt"
        (self.inventory / self.baseline / filename).write_text("public class Api {}\nremoved\n", encoding="utf-8")
        forwarders = "SharpLink.Sdk.forwarders.txt"
        (self.inventory / self.version / forwarders).write_text("added\n", encoding="utf-8")
        for tfm in ("net10.0", "net11.0"):
            self.published_drift[(tfm, filename)] = "removed\n"
            self.drift[(tfm, forwarders)] = "added\n"
        with self.assertRaisesRegex(ValueError, "API or forwarder drift"):
            self.compare()
        report = json.loads((self.output / "provenance.json").read_text(encoding="utf-8"))
        self.assertEqual(report["unreviewed_inventories"], {tfm: [filename, forwarders]
                                                           for tfm in ("net10.0", "net11.0")})

    def test_reject_stale_assembly_or_wrong_target_without_publishing_evidence(self):
        for identity, metadata in (({"Version": "3.0.0.0"}, {}), ({"Version": "4.1.0.0"}, {}),
                                   ({"InformationalVersion": f"4.0.0+{COMMIT}"}, {}),
                                   ({"FullName": "Unexpected"}, {}), ({}, {"Sha256": "0" * 64}),
                                   ({}, {"TargetFramework": ".NETCoreApp,Version=v10.0"})):
            with self.subTest(identity=identity, metadata=metadata):
                self.identity_override, self.metadata_override = identity, metadata
                with self.assertRaises(ValueError):
                    self.compare()
                self.assertFalse(self.output.exists())

    def test_reject_unreviewed_baseline_and_extra_candidate_package(self):
        (self.root / "Extra.nupkg").touch()
        with self.assertRaisesRegex(ValueError, "Candidate package mismatch"):
            self.compare()
        self.ledger.write_text(self.ledger.read_text(encoding="utf-8").replace(self.published_commit, COMMIT),
                               encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "published 4.0.0 source commit"):
            self.compare()
        self.assertFalse(self.runtimes)

    def test_unsigned_baseline_stops_before_reflecting_over_its_assemblies(self):
        with patch.dict(COMPARE.pairs, verify_signatures=Mock(side_effect=ValueError("unsigned"))), \
                self.assertRaisesRegex(ValueError, "unsigned"):
            self.compare()
        self.assertEqual(self.runtimes, [("candidate", "net10.0"), ("candidate", "net11.0")])
        self.assertFalse(self.output.exists())


if __name__ == "__main__":
    unittest.main()
