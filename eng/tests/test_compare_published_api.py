"""Fail-closed input validation and review-only diff behavior for published API evidence."""

import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import warnings
from zipfile import ZipFile

SPEC = importlib.util.spec_from_file_location("compare_published_api", Path(__file__).resolve().parents[1] / "compare-published-api.py")
COMPARE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(COMPARE)
PACKAGE = "SharpLink.Client"
VERSION = "3.0.0"
COMMIT = "a" * 40


def package_bytes(package, version):
    data = io.BytesIO()
    with ZipFile(data, "w") as archive:
        archive.writestr(f"{package}.nuspec", '<package xmlns="urn:nuget"><metadata>'
                         f'<id>{package}</id><version>{version}</version><repository commit="{COMMIT}" />'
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
            packages = COMPARE.PUBLISHED_PACKAGES if label == "published" else COMPARE.PACKAGES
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
        self.assertEqual(len(COMPARE.PUBLISHED_PACKAGES), 8)
        self.assertEqual(len(COMPARE.PACKAGES), 8)
        self.assertNotIn("SharpLink.GenerationControl", COMPARE.PACKAGES)
        with patch.object(COMPARE, "PACKAGES", (*COMPARE.PACKAGES, added)):
            self.check_added_package_is_validated(added)

    def check_added_package_is_validated(self, added):
        tool = self.root / "tool.dll"
        tool.write_bytes(b"tool")
        output = self.root / "report"

        for package in COMPARE.PACKAGES:
            (self.root / f"{package}.{VERSION}.nupkg").write_bytes(package_bytes(package, VERSION))

        def download(url, timeout):
            package = next(package for package in COMPARE.PUBLISHED_PACKAGES if f"/{package.lower()}/" in url)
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
        self.assertIn(f"| {added} | Added package (no 2.0.3 release) |", report)
        for suffix, addition in (("api.txt", "+public interface GenerationControl {}"),
                                 ("forwarders.txt", "+Example -> Abstractions")):
            difference = (output / f"diffs/{added}.{suffix}.diff").read_text(encoding="utf-8")
            self.assertIn("--- /dev/null\n", difference)
            self.assertIn(addition, difference)
        provenance = json.loads((output / "provenance.json").read_text(encoding="utf-8"))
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


if __name__ == "__main__":
    unittest.main()
