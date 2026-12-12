from pathlib import Path
import runpy
import tempfile
import unittest
import warnings
from zipfile import ZipFile

TOOLS = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify-public-api.py"))
PACKAGES = TOOLS["PACKAGES"]
FORWARDERS = TOOLS["FORWARDERS"]


class PackedApiGateTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.baseline = self.root / "baseline"
        self.output = self.root / "output"
        self.baseline.mkdir()
        self.output.mkdir()
        self.inventory = {f"{p}.api.txt": "public class Api {}\n" for p in PACKAGES}
        self.inventory[FORWARDERS] = "Example -> SharpLink.Abstractions\n"
        for name, value in self.inventory.items():
            (self.baseline / name).write_text(value, encoding="utf-8")

    def compare(self, net11, update=False):
        TOOLS["compare_inventories"](
            {"net10.0": self.inventory, "net11.0": net11}, self.baseline, self.output, update)

    def test_matching_targets_pass(self):
        self.compare(dict(self.inventory))

    def test_net11_only_api_and_forwarder_drift_fail(self):
        for name in ("SharpLink.Runtime.api.txt", FORWARDERS):
            with self.subTest(name=name):
                with self.assertRaisesRegex(ValueError, "Unreviewed public API"):
                    self.compare(self.inventory | {name: "Changed\n"})
                diff = (self.output / "public-api.diff").read_text(encoding="utf-8")
                self.assertIn(f"+++ packed/net11.0/{name}", diff)

    def test_update_never_rebaselines_when_targets_disagree(self):
        original = (self.baseline / FORWARDERS).read_bytes()
        with self.assertRaisesRegex(ValueError, "Unreviewed public API"):
            self.compare(self.inventory | {FORWARDERS: "Changed\n"}, update=True)
        self.assertEqual(original, (self.baseline / FORWARDERS).read_bytes())

    def test_missing_and_duplicate_net11_binary_fail(self):
        for copies in (0, 2):
            with self.subTest(copies=copies):
                package = PACKAGES[0]
                with ZipFile(self.root / f"{package}.3.0.0.nupkg", "w") as zip_file:
                    zip_file.writestr(f"lib/net10.0/{package}.dll", b"other-target")
                    with warnings.catch_warnings():
                        warnings.simplefilter("ignore", UserWarning)
                        for _ in range(copies):
                            zip_file.writestr(f"lib/net11.0/{package}.dll", b"net11")
                with self.assertRaisesRegex(ValueError, "must contain exactly one lib/net11.0/"):
                    TOOLS["extract_assemblies"](self.root, "3.0.0", "net11.0", self.root / f"case-{copies}")

    def test_sdk_layout_requires_both_libraries_and_unique_generator_no_ref_or_runtime(self):
        sdk = "SharpLink.Sdk"
        expected = [f"lib/{tfm}/{sdk}.dll" for tfm in TOOLS["FRAMEWORKS"]] + [TOOLS["GENERATOR"]]
        validate = TOOLS["validate_layout"]
        validate(sdk, expected + ["analyzers/dotnet/cs/System.Text.Json.dll"])
        for invalid in (expected[:-1], expected[1:], expected + [expected[-1]],
                        expected + ["ref/net10.0/Extra.dll"], expected + ["runtimes/linux/lib/extra.dll"],
                        expected[:-1] + ["other/SharpLink.Generator.dll"]):
            with self.subTest(assets=invalid), self.assertRaisesRegex(ValueError, "layout"):
                validate(sdk, invalid)

    def test_packaged_metadata_rejects_changed_assembly_origin_target_grants_and_forwarders(self):
        commit, digest = "a" * 40, "b" * 64
        row = dict(Name="SharpLink.Hosting", Version="3.0.0.0", InformationalVersion=f"3.0.0+{commit}",
                   ModuleVersionId="5e67b9c7-2c70-4188-8a1d-9911908932e0", Sha256=digest,
                   TargetFramework=".NETCoreApp,Version=v10.0", Grants=["SharpLink.UnitTests"], Forwarders=[])

        def check(actual):
            TOOLS["validate_metadata"](actual, row["Name"], "net10.0", "3.0.0", commit, digest, row)

        check(row)
        for change in ({"ModuleVersionId": "3789a060-939c-4634-8077-dee18788265c"}, {"Sha256": "0" * 64},
                       {"Name": "SharpLink.Server"}, {"TargetFramework": ".NETCoreApp,Version=v11.0"},
                       {"InformationalVersion": "3.0.0+other"}, {"Forwarders": ["A -> B"]},
                       {"Grants": []}, {"Grants": ["Other", "SharpLink.UnitTests"]}):
            with self.subTest(change=change), self.assertRaises(ValueError):
                check(row | change)


if __name__ == "__main__":
    unittest.main()
