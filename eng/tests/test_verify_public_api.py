import hashlib
import io
import json
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import Mock, patch
import warnings
from zipfile import ZipFile

TOOLS = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify-public-api.py"))
PACKAGES = TOOLS["PACKAGES"]
ASSEMBLIES = [name for package in PACKAGES for name in TOOLS["_inventory"]["assemblies"](package)]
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
        self.inventory = {f"{p}.api.txt": "public class Api {}\n" for p in ASSEMBLIES}
        self.inventory[FORWARDERS] = "Example -> SharpLink.Abstractions\n"
        for name, value in self.inventory.items():
            (self.baseline / name).write_text(value, encoding="utf-8")

    def compare(self, net11, update=False):
        TOOLS["compare_inventories"](
            {"net10.0": self.inventory, "net11.0": net11}, self.baseline, self.output, update)

    def test_cli_reads_candidate_version_but_preserves_published_baseline(self):
        main = TOOLS["main"]
        script = self.root / "eng/verify-public-api.py"
        script.parent.mkdir()
        (script.parent / "release-versions.json").write_text('{"release":"3.1.0"}', encoding="utf-8")
        extract = Mock(side_effect=FileNotFoundError)
        args = [str(script), str(self.root), "--output", str(self.output)]
        with patch.dict(main.__globals__, __file__=str(script), extract_assemblies=extract):
            with patch("sys.argv", args), self.assertRaises(FileNotFoundError):
                main()
            self.assertEqual(extract.call_args.args[1], "3.1.0")
            for version in (None, "3.0.0", "3.3.0", "4.0.0", "4.1.0"):
                target = ["--baseline", str(script.parent / "public-api" / version)] if version else []
                with self.subTest(baseline=version), patch("sys.argv", args + ["--update"] + target), \
                        patch("sys.stderr", new_callable=io.StringIO) as error, self.assertRaises(SystemExit):
                    main()
                self.assertIn("API baselines are frozen", error.getvalue())
            extract.assert_called_once()

    def test_candidate_inventory_follows_the_reviewed_version(self):
        main = TOOLS["main"]
        script = self.root / "eng/verify-public-api.py"
        script.parent.mkdir()
        ledger = script.parent / "release-versions.json"
        ledger.write_text('{"release":"4.2.0","publishedBaseline":{"version":"4.1.0"}}', encoding="utf-8")
        compare = Mock()
        with patch.dict(main.__globals__, __file__=str(script), extract_assemblies=Mock(),
                        emit_inventory=Mock(), read_inventory=Mock(), compare_inventories=compare), \
                patch("sys.argv", [str(script), str(self.root), "--output", str(self.output)]):
            main()
        self.assertEqual(compare.call_args.args[1], script.parent / "public-api/4.2.0")

    def test_json_rpc_inventory_uses_the_matching_aspnet_runtime(self):
        assemblies = self.root / "assemblies"
        assemblies.mkdir()
        for framework in ("net10.0", "net11.0"):
            for current in (False, True):
                with self.subTest(framework=framework, current=current), patch("subprocess.run"):
                    bridge = assemblies / "SharpLink.Interop.JsonRpc.dll"
                    if current:
                        bridge.touch()
                    else:
                        bridge.unlink(missing_ok=True)
                    TOOLS["emit_inventory"]("tool", assemblies, self.output, framework)
                    config = (self.root / f"{framework}.runtimeconfig.json").read_text(encoding="utf-8")
                    frameworks = json.loads(config)["runtimeOptions"]["frameworks"]
                    expected = ["Microsoft.NETCore.App"]
                    if current:
                        expected.append("Microsoft.AspNetCore.App")
                    self.assertEqual(frameworks, [{"name": name, "version": framework[3:] + ".0"}
                                                  for name in expected])

    def test_matching_targets_pass(self):
        self.compare(dict(self.inventory))

    def test_net11_only_api_and_forwarder_drift_fail(self):
        for name in ("SharpLink.Runtime.api.txt", "SharpLink.Interop.JsonRpc.api.txt",
                     "SharpLink.DynamicClient.Emit.api.txt", FORWARDERS):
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

    def test_optional_libraries_allow_only_reviewed_grants_on_both_targets(self):
        commit, digest = "a" * 40, "b" * 64
        expected = {"SharpLink.Transport.Quic": ["SharpLink.QuicTests"], "SharpLink.Schema": [], "SharpLink.DynamicClient.Emit": [],
                    "SharpLink.DynamicClient": ["SharpLink.DynamicClient.Emit"],
                    "SharpLink.Interop.JsonRpc": ["SharpLink.IntegrationTests"]}
        self.assertEqual(set(expected), set(ASSEMBLIES) - set(TOOLS["LEGACY_PACKAGES"]))
        for assembly, friends in expected.items():
            for tfm in ("net10.0", "net11.0"):
                with self.subTest(assembly=assembly, tfm=tfm):
                    row = dict(Name=assembly, Version="5.0.0.0", InformationalVersion=f"5.0.0+{commit}",
                               ModuleVersionId="5e67b9c7-2c70-4188-8a1d-9911908932e0", Sha256=digest,
                               TargetFramework=f".NETCoreApp,Version=v{tfm[3:]}", Grants=friends, Forwarders=[])
                    args = (assembly, tfm, "5.0.0", commit, digest)
                    validate = TOOLS["validate_metadata"]
                    validate(row, *args)
                    wrong = [] if friends else ["SharpLink.IntegrationTests"]
                    for grants in (wrong, friends + ["SharpLink.UnitTests"]):
                        with self.assertRaisesRegex(ValueError, "friend"):
                            validate(row | {"Grants": grants}, *args)
                    with self.assertRaisesRegex(ValueError, "forwarder"):
                        validate(row | {"Forwarders": ["Example -> SharpLink.Abstractions"]}, *args)

    def test_4_0_dynamic_client_grants_no_emit_access(self):
        commit, digest = "a" * 40, "b" * 64
        for tfm in ("net10.0", "net11.0"):
            row = dict(Name="SharpLink.DynamicClient", Version="4.0.0.0", InformationalVersion=f"4.0.0+{commit}",
                       ModuleVersionId="5e67b9c7-2c70-4188-8a1d-9911908932e0", Sha256=digest,
                       TargetFramework=f".NETCoreApp,Version=v{tfm[3:]}", Grants=[], Forwarders=[])
            args = (row["Name"], tfm, "4.0.0", commit, digest)
            TOOLS["validate_metadata"](row, *args)
            with self.assertRaisesRegex(ValueError, "friend"):
                TOOLS["validate_metadata"](row | {"Grants": ["SharpLink.DynamicClient.Emit"]}, *args)

    def test_friend_changes_are_scoped_to_the_new_line(self):
        commit, digest = "a" * 40, "b" * 64
        for version, grants in (("3.3.0", TOOLS["LEGACY_FRIENDS"]), ("4.0.0", TOOLS["V40_FRIENDS"]),
                                ("4.1.0", TOOLS["V41_FRIENDS"]), ("5.0.0", TOOLS["FRIENDS"])):
            for name in ("Abstractions", "Client", "Server"):
                with self.subTest(version=version, assembly=name):
                    assembly = "SharpLink." + name
                    friends = sorted("SharpLink." + item for item in grants[name].split())
                    row = dict(Name=assembly, Version=f"{version}.0", InformationalVersion=f"{version}+{commit}",
                               ModuleVersionId="5e67b9c7-2c70-4188-8a1d-9911908932e0", Sha256=digest,
                               TargetFramework=".NETCoreApp,Version=v11.0", Grants=friends, Forwarders=[])
                    validate = TOOLS["validate_metadata"]
                    validate(row, assembly, "net11.0", version, commit, digest)
                    if name == "Server":
                        probe = {"SharpLink.RcSoak"}
                        self.assertEqual(bool(probe.intersection(friends)), version == "5.0.0")
                        with self.assertRaisesRegex(ValueError, "friend"):
                            validate(row | {"Grants": sorted(set(friends) ^ probe)},
                                     assembly, "net11.0", version, commit, digest)
                    with self.assertRaisesRegex(ValueError, "friend"):
                        validate(row | {"Grants": friends + friends[:1]}, assembly, "net11.0", version, commit, digest)
                    other = TOOLS["FRIENDS"] if version == "3.3.0" else TOOLS["LEGACY_FRIENDS"]
                    row["Grants"] = sorted("SharpLink." + item for item in other[name].split())
                    with self.assertRaisesRegex(ValueError, "friend"):
                        validate(row, assembly, "net11.0", version, commit, digest)


class BuildArchiveTests(unittest.TestCase):
    version = "4.1.0"
    assembly_count = 25
    package_files = 24

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.packages = self.root / "feed"
        self.packages.mkdir()
        self.output = self.root / "pack-origin.zip"
        self.commit = "a" * 40
        self.files = {}
        for package in TOOLS["packages_for_version"](self.version):
            spec = (f"<package><metadata><id>{package}</id><version>{self.version}</version>"
                    f'<repository commit="{self.commit}"/></metadata></package>')
            for suffix in ("nupkg", "snupkg"):
                with ZipFile(self.packages / f"{package}.{self.version}.{suffix}", "w") as archive:
                    archive.writestr(f"{package}.nuspec", spec)
                    if suffix == "nupkg":
                        for name, tfm, asset in TOOLS["shipped_assets"](package):
                            path = TOOLS["build_path"](name, tfm)
                            binary = self.root / path
                            binary.parent.mkdir(parents=True)
                            self.files[path.as_posix()] = payload = asset.encode()
                            binary.write_bytes(payload)
                            archive.writestr(asset, payload)
                            (binary.parent / "unrelated.dll").write_bytes(b"must not upload")

    def capture(self, commit=None):
        with patch("subprocess.check_output", return_value=self.commit + "\n"):
            TOOLS["archive_build"](self.root, self.packages, self.version, commit or self.commit, self.output)

    def test_original_binary_allowlist_and_replay_pins(self):
        self.capture()
        with ZipFile(self.output) as evidence:
            self.assertCountEqual(evidence.namelist(), [*self.files, "provenance.json", "packages.sha256"])
            report = json.loads(evidence.read("provenance.json"))
            self.assertEqual(report["commit"], self.commit)
            self.assertEqual(len(report["assemblies"]), self.assembly_count)
            self.assertEqual(len(report["packages"]), self.package_files)
            for row in report["assemblies"]:
                data = evidence.read(row["path"])
                self.assertEqual(data, self.files[row["path"]])
                self.assertEqual(hashlib.sha256(data).hexdigest(), row["sha256"])
            pins = self.root / "pins"
            pins.write_bytes(evidence.read("packages.sha256"))
            pairs = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify-package-pairs.py"))
            pairs["check_pins"](pins, report["packages"])
        with self.assertRaises(FileExistsError):
            self.capture()

    def test_reject_missing_original_generator_and_changed_library(self):
        (self.root / "src/SharpLink.Generator/bin/Release/netstandard2.0/SharpLink.Generator.dll").unlink()
        with self.assertRaises(FileNotFoundError):
            self.capture()
        (self.root / "src/SharpLink.Abstractions/bin/Release/net11.0/SharpLink.Abstractions.dll").write_bytes(b"other")
        with self.assertRaisesRegex(ValueError, "differs"):
            self.capture()
        self.assertFalse(self.output.exists())

    def test_reject_wrong_checkout_or_missing_symbols(self):
        with self.assertRaisesRegex(ValueError, "checkout"):
            self.capture("b" * 40)
        (self.packages / f"SharpLink.Sdk.{self.version}.snupkg").unlink()
        with self.assertRaisesRegex(ValueError, "closure mismatch"):
            self.capture()
        self.assertFalse(self.output.exists())


class V40BuildArchiveTests(BuildArchiveTests):
    version = "4.0.0"
    assembly_count = 23
    package_files = 22


class LegacyBuildArchiveTests(BuildArchiveTests):
    version = "3.0.0"
    assembly_count = 17
    package_files = 16


if __name__ == "__main__":
    unittest.main()
