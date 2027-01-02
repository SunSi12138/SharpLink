"""Negative and positive synthetic ZIP fixtures for package identity checks."""

import importlib.util
import runpy
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path, PureWindowsPath
from zipfile import ZipFile

MODULE_PATH = Path(__file__).resolve().parents[1] / "verify-package-identities.py"
SPEC = importlib.util.spec_from_file_location("verify_package_identities", MODULE_PATH)
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)

INVENTORY = runpy.run_path(str(MODULE_PATH.with_name("package_inventory.py")))
ID = "SharpLink.Client"
VERSION = "3.0.0"
COMMIT = "a" * 40


def package(path: Path, package_id=ID, version=VERSION, commit=COMMIT, include_repository=True):
    repository = f'<repository type="git" commit="{commit}" />' if include_repository else ""
    nuspec = (
        '<?xml version="1.0"?><package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">'
        f"<metadata><id>{package_id}</id><version>{version}</version>{repository}</metadata></package>"
    )
    with ZipFile(path, "w") as archive:
        archive.writestr(f"{ID}.nuspec", nuspec)


class PackageIdentityTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.nupkg = root / f"{ID}.{VERSION}.nupkg"
        self.snupkg = root / f"{ID}.{VERSION}.snupkg"
        package(self.nupkg)
        package(self.snupkg, include_repository=False)

    def check(self):
        VERIFY.verify_pair(self.nupkg, self.snupkg, ID, VERSION, COMMIT)

    def test_valid_pair(self):
        self.check()

    def test_wrong_nupkg_id(self):
        package(self.nupkg, package_id="Unrelated.Package")
        with self.assertRaisesRegex(ValueError, "nuspec identity"):
            self.check()

    def test_wrong_nupkg_version(self):
        package(self.nupkg, version="99.0.0")
        with self.assertRaisesRegex(ValueError, "nuspec identity"):
            self.check()

    def test_wrong_symbol_version(self):
        package(self.snupkg, version="2.0.3")
        with self.assertRaisesRegex(ValueError, "nuspec identity"):
            self.check()

    def test_wrong_symbol_commit(self):
        package(self.snupkg, commit="b" * 40)
        with self.assertRaisesRegex(ValueError, "repository commit"):
            self.check()

    def test_wrong_symbol_filename(self):
        renamed = self.snupkg.with_name(f"{ID}.2.0.3.snupkg")
        self.snupkg.rename(renamed)
        with self.assertRaisesRegex(ValueError, "exact filename"):
            VERIFY.verify_pair(self.nupkg, renamed, ID, VERSION, COMMIT)

    def test_missing_nuspec(self):
        with ZipFile(self.snupkg, "w") as archive:
            archive.writestr("readme", "not a package")
        with self.assertRaisesRegex(ValueError, "expected one root"):
            self.check()


class PackageInventoryTests(unittest.TestCase):
    def test_local_only_source_mapping_uses_supplied_feed(self):
        with tempfile.TemporaryDirectory() as temp:
            feed = Path(temp) / "local & unpublished"
            feed.mkdir()
            config = INVENTORY["consumer_config"](feed)
            target = Path(temp) / "NuGet.config"
            config.write(target, encoding="utf-8", xml_declaration=True)
            parsed = ET.parse(target)
            sources = {item.get("key"): item.get("value") for item in parsed.findall("./packageSources/add")}
            mapped = [sources[item.get("key")] for item in parsed.findall("./packageSourceMapping/packageSource")
                      if item.find("package[@pattern='SharpLink.*']") is not None]
            self.assertEqual(mapped, [str(feed.resolve())])

    def test_publish_order_covers_direct_project_dependencies(self):
        packages = INVENTORY["packages_for_version"]("4.1.0-rc.1")
        baseline = INVENTORY["packages_for_version"]("4.0.0-rc.1")
        legacy = INVENTORY["packages_for_version"]("3.3.0")
        self.assertCountEqual(legacy, ["SharpLink." + name for name in (
            "Abstractions", "Runtime", "Sdk", "Client", "Server", "Hosting", "Serializer.SharpPack", "Compression.Zstd")])
        self.assertCountEqual(baseline, [*legacy, "SharpLink.Schema", "SharpLink.DynamicClient", "SharpLink.Interop.JsonRpc"])
        self.assertCountEqual(packages, [*baseline, "SharpLink.DynamicClient.Emit"])
        self.assertEqual(INVENTORY["DEPENDENCIES"]["SharpLink.DynamicClient.Emit"], ("SharpLink.DynamicClient",))
        packages = INVENTORY["packages_for_version"]("5.0.0-rc.1")
        self.assertEqual(set(packages), (set(baseline) - {"SharpLink.Client", "SharpLink.Server"}) |
                         {"SharpLink.Core", "SharpLink.DynamicClient.Emit", "SharpLink.Transport.Quic"})
        published = set()
        for package_id in packages:
            with self.subTest(package=package_id):
                assembly = INVENTORY["assemblies"](package_id)[0]
                project = MODULE_PATH.parents[1] / "src" / assembly / f"{assembly}.csproj"
                refs = [PureWindowsPath(item.get("Include")).stem
                        for item in ET.parse(project).findall(".//ProjectReference")
                        if item.get("ReferenceOutputAssembly") != "false" and item.get("PrivateAssets") != "all"]
                refs = ["SharpLink.Core" if name == "SharpLink.Server" else name for name in refs]
                self.assertCountEqual(refs, INVENTORY["DEPENDENCIES"][package_id])
                self.assertTrue(set(refs).issubset(published), refs)
                published.add(package_id)

    def test_package_smoke_references_all_5_0_libraries_directly_or_transitively(self):
        project = MODULE_PATH.parents[1] / "test/SharpLink.PackageSmoke/SharpLink.PackageSmoke.csproj"
        references = {item.get("Include"): item.get("Version")
                      for item in ET.parse(project).findall(".//PackageReference")
                      if INVENTORY["is_product"](item.get("Include"))}
        self.assertEqual(set(references.values()), {"$(SharpLinkPackageVersion)"})
        self.assertTrue({"SharpLink.Schema", "SharpLink.DynamicClient", "SharpLink.Interop.JsonRpc",
                         "SharpLink.DynamicClient.Emit"} <= references.keys())
        closure = set(references)
        for name in reversed(INVENTORY["PACKAGES"]):
            if name in closure:
                closure.update(INVENTORY["DEPENDENCIES"][name])
        self.assertCountEqual(closure, INVENTORY["PACKAGES"])

    def test_target_specific_library_and_symbol_layout(self):
        check = INVENTORY["verify_assets"]
        name = "SharpLink.DynamicClient"
        for symbols, extensions in ((True, ("pdb",)), (False, ("dll", "xml"))):
            files = [f"lib/{tfm}/{name}.{ext}" for tfm in ("net10.0", "net11.0") for ext in extensions]
            check(name, files, symbols)
            for invalid in (files[:-1], files + files[:1], files + ["ref/net11.0/Extra.dll"]):
                with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                    check(name, invalid, symbols)

    def test_historical_sdk_does_not_use_current_private_analyzer_list(self):
        files = [f"lib/{tfm}/SharpLink.Sdk.{ext}" for tfm in INVENTORY["TARGETS"] for ext in ("dll", "xml")]
        files += ["analyzers/dotnet/cs/SharpLink.Generator.dll"]
        check = INVENTORY["verify_assets"]
        check("SharpLink.Sdk", files, False, "4.1.0")
        with self.assertRaisesRegex(ValueError, "System.Text.Json.dll"):
            check("SharpLink.Sdk", files, False, "5.0.0")

    def test_library_cannot_bundle_cli_or_undeclared_analyzers(self):
        check = INVENTORY["verify_assets"]
        name = "SharpLink.Core"
        for symbols, extensions in ((True, ("pdb",)), (False, ("dll", "xml"))):
            files = [f"lib/{tfm}/{assembly}.{ext}" for tfm in INVENTORY["TARGETS"]
                     for assembly in INVENTORY["assemblies"](name) for ext in extensions]
            check(name, files, symbols)
            for extra in ("tools/net10.0/any/SharpLink.Cli.dll", "TOOLS/net10.0/any/DotnetToolSettings.xml",
                          "analyzers/dotnet/cs/SharpLink.Cli.dll", "buildTransitive/SharpLink.Generator.dll"):
                with self.subTest(extra=extra, symbols=symbols), self.assertRaises(ValueError):
                    check(name, files + [extra], symbols)
        metadata = self.metadata(name, "5.0.0")
        types = ET.SubElement(metadata, "packageTypes")
        ET.SubElement(types, "packageType", name="DotnetTool")
        with self.assertRaisesRegex(ValueError, "DotnetTool"):
            INVENTORY["verify_dependencies"](metadata, name, "5.0.0")

    def metadata(self, name, version):
        metadata = ET.Element("metadata")
        dependencies = ET.SubElement(metadata, "dependencies")
        references = ET.SubElement(metadata, "frameworkReferences")
        for tfm in ("net10.0", "net11.0"):
            group = ET.SubElement(dependencies, "group", targetFramework=tfm)
            for dependency in INVENTORY["dependencies_for_version"](version)[name]:
                if version == "3.3.0" and dependency == "SharpLink.Client":
                    continue
                ET.SubElement(group, "dependency", id=dependency, version=version)
            if name == "SharpLink.Interop.JsonRpc":
                group = ET.SubElement(references, "group", targetFramework=tfm)
                ET.SubElement(group, "frameworkReference", name="Microsoft.AspNetCore.App")
        return metadata

    def test_application_allows_di_abstractions_but_not_the_container_in_either_target(self):
        check = INVENTORY["verify_dependencies"]
        for name in ("SharpLink.Core", "SharpLink.Runtime", "SharpLink.Sdk", "SharpLink.Hosting"):
            for target in (0, 1):
                data = self.metadata(name, "5.0.0")
                group = data.findall("./dependencies/group")[target]
                dependency = ET.SubElement(group, "dependency", version="11.0.1",
                                           id="Microsoft.Extensions.DependencyInjection.Abstractions")
                check(data, name, "5.0.0")
                dependency.set("id", "Microsoft.Extensions.DependencyInjection")
                if name == "SharpLink.Hosting":
                    check(data, name, "5.0.0")
                else:
                    with self.subTest(name=name, target=target), self.assertRaisesRegex(ValueError, "DI container"):
                        check(data, name, "5.0.0")

    def test_emit_requires_only_the_matching_dynamic_client_in_each_target(self):
        check = INVENTORY["verify_dependencies"]
        name = "SharpLink.DynamicClient.Emit"
        check(self.metadata(name, "4.1.0"), name, "4.1.0")
        for target in (0, 1):
            for extra in ("SharpLink.Server", "External.Library"):
                data = self.metadata(name, "4.1.0")
                group = data.findall("./dependencies/group")[target]
                ET.SubElement(group, "dependency", id=extra, version="4.1.0")
                with self.assertRaisesRegex(ValueError, "unexpected dependency"):
                    check(data, name, "4.1.0")

    def test_server_client_dependency_is_new_for_both_4_0_targets(self):
        check = INVENTORY["verify_dependencies"]
        name = "SharpLink.Server"
        check(self.metadata(name, "3.3.0"), name, "3.3.0")
        metadata = self.metadata(name, "4.0.0")
        check(metadata, name, "4.0.0")
        group = metadata.findall("./dependencies/group")[1]
        group.remove(group.find("dependency[@id='SharpLink.Client']"))
        with self.assertRaisesRegex(ValueError, "net11.0"):
            check(metadata, name, "4.0.0")

    def test_json_rpc_needs_framework_and_exact_dependency_closure_for_each_target(self):
        check = INVENTORY["verify_dependencies"]
        name = "SharpLink.Interop.JsonRpc"
        check(self.metadata(name, "4.0.0"), name, "4.0.0")
        for child, key, value in (
                ("./dependencies/group", "targetFramework", "net11.0"),
                (".//dependency", "version", "3.3.0"),
                (".//dependency", "id", "SharpLink.Cli"),
                (".//frameworkReference", "name", "Microsoft.NETCore.App")):
            metadata = self.metadata(name, "4.0.0")
            metadata.find(child).set(key, value)
            with self.subTest(value=value), self.assertRaises(ValueError):
                check(metadata, name, "4.0.0")


if __name__ == "__main__":
    unittest.main()
