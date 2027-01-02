"""Offline archive and stream evidence checks for the CLI gate. No .NET invocation."""

import hashlib
import importlib.util
import json
from pathlib import Path
import shlex
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET
from zipfile import ZipFile

PATH = Path(__file__).resolve().parents[1] / "verify-cli-package.py"
SPEC = importlib.util.spec_from_file_location("verify_cli_package", PATH)
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)
VERSION = "4.1.0-preview.3"
COMMIT = "a" * 40
PREFIX = "tools/net10.0/any/"
RUNTIME = ".NETCoreApp,Version=v10.0"
TOOL = "SharpLink.Cli"
REPOSITORY = "https://github.com/SunSi12138/SharpLink"
DLLS = {"SharpLink.Cli", "SharpLink.Runtime", "SharpLink.Abstractions", "SharpLink.Client", "SharpLink.Schema",
        "SharpLink.DynamicClient", "Microsoft.Extensions.DependencyInjection.Abstractions",
        "Microsoft.Extensions.Logging.Abstractions"}


def metadata(package_id, package_type="DotnetTool", commit=COMMIT, version=VERSION, url=REPOSITORY, extra=""):
    return (
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">'
        f'<metadata><id>{package_id}</id><version>{version}</version>'
        f'<repository type="git" url="{url}" commit="{commit}" />'
        f'<packageTypes><packageType name="{package_type}" /></packageTypes>{extra}</metadata></package>'
    )


def zip_files(path, files):
    with ZipFile(path, "w") as archive:
        for name, contents in files.items():
            archive.writestr(name, contents)


class CliPackageTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.directory = self.root / "cli"
        self.directory.mkdir()
        self.path = self.directory / f"{TOOL}.{VERSION}.nupkg"
        self.libraries = self.root / "libraries"
        self.libraries.mkdir()
        self.assets = {
            f'{name}/{VERSION if name.startswith("SharpLink.") else "11.0.1"}':
                {"runtime": {f"{name}.dll": {}}}
            for name in DLLS
        }
        self.files = {
            f"{TOOL}.nuspec": metadata(TOOL),
            "_rels/.rels": "<Relationships/>",
            "[Content_Types].xml": "<Types/>",
            "package/services/metadata/core-properties/a1.psmdcp": "<properties/>",
            PREFIX + "DotnetToolSettings.xml": (
                '<DotNetCliTool Version="1"><Commands>'
                '<Command Name="sharplink" EntryPoint="SharpLink.Cli.dll" Runner="dotnet" />'
                '</Commands></DotNetCliTool>'
            ),
            PREFIX + TOOL + ".runtimeconfig.json": json.dumps({"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
            }}),
            **{PREFIX + name + ".dll": name for name in DLLS}
        }
        self.flush()

    def flush(self):
        self.files[PREFIX + TOOL + ".deps.json"] = json.dumps({
            "runtimeTarget": {"name": RUNTIME}, "targets": {RUNTIME: self.assets}
        })
        zip_files(self.path, self.files)

    def check(self, digest=None):
        return VERIFY.verify_package(self.path, VERSION, COMMIT, digest)

    def libraries_fixture(self, omit_analyzer=False, different_client=False):
        for name in VERIFY.RUNTIME_LIBS | {"SharpLink.Sdk"}:
            files = {
                f"{name}.nuspec": metadata(name, "Dependency"),
                f"lib/net10.0/{name}.dll": "different" if different_client and name == "SharpLink.Client" else name,
            }
            if name == "SharpLink.Sdk":
                prefix = "analyzers/dotnet/cs/"
                props = ET.parse(VERIFY.ROOT / "src/SharpLink.Generator/SharpLink.Generator.AnalyzerDependencies.props")
                for node in props.findall(".//_SharpLinkAnalyzerDependencyName"):
                    for dll in node.attrib["Include"].split(";"):
                        files[prefix + dll + ".dll"] = dll
                if not omit_analyzer:
                    files[prefix + "SharpLink.Generator.dll"] = "generator"
            zip_files(self.libraries / f"{name}.{VERSION}.nupkg", files)

    def test_unified_package_and_server_assembly_versions_are_checked_separately(self):
        version = "5.0.0-rc.1"
        self.path = self.directory / f"{TOOL}.{version}.nupkg"
        self.files[f"{TOOL}.nuspec"] = metadata(TOOL, version=version)
        self.assets = {key.replace(VERSION, version): value for key, value in self.assets.items()}
        self.assets[f"SharpLink.Core/{version}"] = {}
        self.assets[f"SharpLink.Sdk/{version}"] = {"runtime": {"SharpLink.Sdk.dll": {}}}
        for name in ("SharpLink.Sdk", "SharpLink.Server"):
            self.files[PREFIX + name + ".dll"] = name
        self.assets["SharpLink.Server/5.0.0.0"] = {"runtime": {"SharpLink.Server.dll": {}}}
        self.flush()
        VERIFY.verify_package(self.path, version, COMMIT)
        for original, invalid in (("SharpLink.Server/5.0.0.0", "SharpLink.Server/5.0.0.1"),
                                  (f"SharpLink.Core/{version}", "SharpLink.Core/5.0.0.0"),
                                  (f"SharpLink.Sdk/{version}", "SharpLink.Sdk/5.0.0.0")):
            with self.subTest(invalid=invalid):
                self.assets[invalid] = self.assets.pop(original)
                self.flush()
                with self.assertRaisesRegex(ValueError, "runtime identity"):
                    VERIFY.verify_package(self.path, version, COMMIT)
                self.assets[original] = self.assets.pop(invalid)

    def test_packed_readmes_preserve_code_and_resolve_release_links(self):
        (self.root / "samples").mkdir()
        (self.root / "guide.md").touch()
        text = "[guide](guide.md#迁移) [samples](samples/) [link](https://example.org)\n    return a * b;\n"
        (self.root / "README.md").write_text(text, encoding="utf-8")
        expected = text.replace("](guide", f"]({REPOSITORY}/blob/v{VERSION}/guide").replace(
            "](samples/", f"]({REPOSITORY}/tree/v{VERSION}/samples/")
        other = self.root / "other.nupkg"
        zip_files(self.path, {"README.md": expected.replace("\n", "\r\n")})
        zip_files(other, {"README.md": expected})
        VERIFY.verify_package_readmes(self.root, VERSION, [self.path, other])
        for bad in (text, expected.replace(VERSION, "4.0.0"), expected.replace(";", "")):
            with self.subTest(bad=bad):
                zip_files(other, {"README.md": bad})
                with self.assertRaisesRegex(ValueError, "other.nupkg"):
                    VERIFY.verify_package_readmes(self.root, VERSION, [self.path, other])

    def test_portable_tool_with_explicit_digest_and_no_symbol_package(self):
        self.assertEqual(VERIFY.candidate(self.directory, VERSION), self.path)
        digest = hashlib.sha256(self.path.read_bytes()).hexdigest()
        self.assertEqual(self.check(digest), digest)

    def test_inspect_only_uses_neither_dotnet_nor_a_library_feed(self):
        args = [str(PATH), str(self.directory), "--version", VERSION, "--commit", COMMIT, "--inspect-only"]
        with patch("sys.argv", args), patch("subprocess.run") as run:
            self.assertEqual(VERIFY.main(), 0)
            run.assert_not_called()

    def test_reject_extra_archive_and_wrong_filename(self):
        extra = self.directory / "old.snupkg"
        extra.touch()
        with self.assertRaisesRegex(ValueError, "dedicated"):
            VERIFY.candidate(self.directory, VERSION)
        extra.unlink()
        self.path.rename(extra)
        with self.assertRaisesRegex(ValueError, "filename"):
            VERIFY.verify_package(extra, VERSION, COMMIT)

    def test_reject_bad_digest_before_running_tool(self):
        args = [str(PATH), str(self.directory), "--version", VERSION, "--commit", COMMIT, "--sha256", "f" * 64]
        with patch("sys.argv", args), patch("subprocess.run") as run:
            self.assertEqual(VERIFY.main(), 1)
            run.assert_not_called()

    def test_reject_malformed_source_commit_and_version(self):
        for version, commit in ((VERSION, "a" * 8), ("../bad", COMMIT), ("4.0", COMMIT), ("4.1.0+", COMMIT)):
            with self.subTest(version=version, commit=commit), self.assertRaises(ValueError):
                VERIFY.check_inputs(version, commit)

    def test_reject_wrong_source_identity_type_and_external_dependency(self):
        for options in ({"commit": "b" * 40}, {"url": "https://example.invalid/other"},
                        {"version": "3.0.0"}, {"package_type": "Dependency"},
                        {"extra": '<dependencies><dependency id="Unknown" version="1.0.0" /></dependencies>'}):
            with self.subTest(options=options):
                self.files[TOOL + ".nuspec"] = metadata(TOOL, **options)
                self.flush()
                with self.assertRaises(ValueError):
                    self.check()

    def test_reject_unexpected_command_runner_and_entrypoint(self):
        name = PREFIX + "DotnetToolSettings.xml"
        original = self.files[name]
        for value in ("sharplink", "dotnet", "SharpLink.Cli.dll"):
            with self.subTest(value=value):
                self.files[name] = original.replace(value, "other")
                self.flush()
                with self.assertRaisesRegex(ValueError, "entry point"):
                    self.check()

    def test_reject_missing_file_or_dependency_declaration(self):
        removed = self.files.pop(PREFIX + "SharpLink.DynamicClient.dll")
        self.flush()
        with self.assertRaisesRegex(ValueError, "runtime file mismatch"):
            self.check()
        self.files[PREFIX + "SharpLink.DynamicClient.dll"] = removed
        self.assets.pop("SharpLink.Schema/" + VERSION)
        self.flush()
        with self.assertRaisesRegex(ValueError, "Missing required runtime"):
            self.check()

    def test_reject_wrong_dependency_version(self):
        self.assets["SharpLink.Client/3.0.0"] = self.assets.pop("SharpLink.Client/" + VERSION)
        self.flush()
        with self.assertRaisesRegex(ValueError, "runtime identity"):
            self.check()

    def test_reject_generators_unlisted_files_and_path_aliases(self):
        for name in (PREFIX + "SharpLink.Generator.dll", PREFIX + "SharpLink.DynamicClient.Emit.dll",
                     PREFIX + "Microsoft.CodeAnalysis.CSharp.dll",
                     PREFIX + "Extra.dll", PREFIX + "SharpLink.Cli.DLL", PREFIX + "../unexpected",
                     "tools/net11.0/any/SharpLink.Cli.dll", "build/SharpLink.Cli.targets"):
            with self.subTest(name=name):
                self.files[name] = "unwanted"
                self.flush()
                with self.assertRaises(ValueError):
                    self.check()
                self.files.pop(name)

    def test_verify_same_batch_and_copy_only_expected_compiler_inputs(self):
        self.libraries_fixture()
        VERIFY.verify_libraries(self.path, self.libraries, VERSION, COMMIT, self.root)
        self.assertTrue((self.root / "analyzers/SharpLink.Generator.dll").is_file())
        self.assertTrue((self.root / "refs/SharpLink.Sdk.dll").is_file())
        self.assertFalse((self.root / "refs/SharpLink.Runtime.dll").exists())

    def test_reject_library_substitution(self):
        self.libraries_fixture(different_client=True)
        with self.assertRaisesRegex(ValueError, "differs from the library batch"):
            VERIFY.verify_libraries(self.path, self.libraries, VERSION, COMMIT, self.root)

    def test_reject_incomplete_sdk_analyzers(self):
        self.libraries_fixture(omit_analyzer=True)
        with self.assertRaisesRegex(ValueError, "analyzer dependency closure"):
            VERIFY.verify_libraries(self.path, self.libraries, VERSION, COMMIT, self.root)

    def test_disposable_nuget_config_has_one_local_source(self):
        env = VERIFY.isolation(self.root)
        sources = ET.parse(self.root / "NuGet.Config").findall(".//packageSources/add")
        self.assertEqual([item.get("value") for item in sources], [str(self.root / "feed")])
        self.assertEqual(env["NUGET_PACKAGES"], str(self.root / "packages"))
        self.assertNotIn("NUGET_FALLBACK_PACKAGES", env)


class CliStreamEvidenceTests(unittest.TestCase):
    def setUp(self):
        sample = VERIFY.ROOT / "samples/SchemaModes/run.py"
        spec = importlib.util.spec_from_file_location("schema_modes", sample)
        modes = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(modes)
        self.modes = modes

    def test_action_installs_one_candidate_in_two_clean_sample_environments(self):
        action = (VERIFY.ROOT / ".github/actions/verify-cli/action.yml").read_text()
        self.assertEqual(action.count("dotnet pack "), 1)
        self.assertEqual(action.count("samples/SchemaModes/run.py"), 1)
        before, loop = action.split("for framework in net10.0 net11.0; do")
        command, after = loop.split("done")
        self.assertIn("set -euo pipefail", before)
        self.assertIn("sha256sum artifacts/cli/SharpLink.Cli.*.nupkg", before)
        self.assertIn('echo "sha256=$digest" >> "$GITHUB_OUTPUT"', after)
        args = shlex.split(command.replace("\\\n", " "))
        self.assertEqual(args[:3], ["python3", "-B", "samples/SchemaModes/run.py"])
        workspaces = []
        digest = "e" * 64

        def observe(work, options):
            self.assertEqual(options.framework, framework)
            self.assertEqual(options.libraries, Path("artifacts/nuget"))
            self.assertEqual(options.tools, Path("artifacts/cli"))
            self.assertEqual(options.sha256, digest)
            self.assertFalse(any(work.iterdir()))
            env = self.modes.isolate(work)
            self.assertEqual(Path(env["NUGET_PACKAGES"]), work / "packages")
            workspaces.append(work)

        with patch.object(self.modes, "exercise", observe):
            for framework in ("net10.0", "net11.0"):
                argv = [{"$framework": framework, "$digest": digest}.get(arg, arg) for arg in args[2:]]
                with patch.object(sys, "argv", argv):
                    self.modes.main()
        self.assertEqual(len(workspaces), 2)
        self.assertNotEqual(*workspaces)
        self.assertFalse(any(work.exists() for work in workspaces))

    def test_rejects_wrong_prefix_terminal_or_producer_exits(self):
        prefix = '{"type":"item","seq":0,"data":19}\n{"type":"item","seq":1,"data":17}\n'
        terminal = '{"type":"terminal","count":2,"status":"cancelled"}\n'
        output = prefix + terminal
        uploads = ("Upload slot 1 exited count=1 status=cancelled\n"
                   "Upload slot 0 exited count=1 status=cancelled\n")

        def check(stdout, stderr):
            self.modes.check_stream(SimpleNamespace(stdout=stdout, stderr=stderr), [19, 17], "cancelled")

        check(output, uploads)
        for stdout in (prefix, output + terminal, terminal + prefix, output.replace("19", "20"),
                       output.replace('"count":2', '"count":1'), output.replace("cancelled", "ok")):
            with self.subTest(stdout=stdout), self.assertRaises(ValueError):
                check(stdout, uploads)
        for stderr in ("", uploads + uploads, uploads.replace("slot 0", "slot 1"),
                       uploads.replace("count=1", "count=2"), uploads.replace("cancelled", "completed")):
            with self.subTest(stderr=stderr), self.assertRaises(ValueError):
                check(output, stderr)


if __name__ == "__main__":
    unittest.main()
