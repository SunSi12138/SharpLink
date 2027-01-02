"""Offline controls for staging release packages. Never run an SDK or contact a feed."""

import hashlib
import io
import json
from pathlib import Path
import runpy
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
import xml.etree.ElementTree as ET
from zipfile import ZipFile, ZipInfo

boundary = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify-release-boundary.py"))
pairs = boundary["pairs"]
COMMIT = "a" * 40
DEPS = {"3.0.0": "11.0.0", "2.0.3": "10.0.12", "3.1.0": "11.0.1", "3.2.0": "11.0.2", "3.3.0": "11.0.3",
        "4.1.0": "11.0.4", "candidate": "11.0.5"}


def package(name, version, commit=COMMIT, dependency="Microsoft.Example"):
    buffer = io.BytesIO()
    deps = ""
    if version in DEPS or version == "5.0.0":
        source = "candidate" if version == "5.0.0" else version
        deps = (f'<dependencies><group targetFramework="net10.0">'
                f'<dependency id="{dependency}" version="{DEPS[source]}"/></group>'
                '<group targetFramework="net11.0"><dependency id="Other.Target" version="1.0.0"/>'
                '</group></dependencies>')
    with ZipFile(buffer, "w") as archive:
        archive.writestr(ZipInfo(f"{name}.nuspec"), f'<package xmlns="urn:example"><metadata><id>{name}</id>'
                         f'<version>{version}</version><repository commit="{commit}"/>{deps}</metadata></package>')
    return buffer.getvalue()


class ReleaseBoundaryTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.candidate = self.root / "candidate"
        self.candidate.mkdir()
        eng = self.root / "eng"
        eng.mkdir()
        (self.root / "global.json").write_text("{}", encoding="utf-8")
        (self.root / "Directory.Build.props").write_text(
            "<Project><VersionPrefix>5.0.0</VersionPrefix></Project>", encoding="utf-8")
        (eng / "release-versions.json").write_text(json.dumps({
            "release": "5.0.0", "publishedBaseline": {"version": "4.1.0", "commit": pairs["PUBLISHED"]["4.1.0"]}
        }), encoding="utf-8")
        self.hashes = eng / "package-hashes"
        self.hashes.mkdir()
        self.published = {}
        for version, commit in pairs["PUBLISHED"].items():
            hashes = []
            for name in pairs["CORE"]:
                filename = f"{name}.{version}.nupkg"
                data = package(name, version, commit)
                self.published[f'https://api.nuget.org/v3-flatcontainer/{name.lower()}/{version}/{filename.lower()}'] = data
                hashes.append(f"{hashlib.sha256(data).hexdigest()}  {filename}\n")
            (self.hashes / f"{version}.sha256").write_text("".join(hashes), encoding="utf-8")
        hashes = []
        for name in pairs["smoke"]["packages_for_version"]("5.0.0"):
            for suffix in ("nupkg", "snupkg"):
                filename = f"{name}.5.0.0.{suffix}"
                data = package(name, "5.0.0")
                (self.candidate / filename).write_bytes(data)
                hashes.append(f"{hashlib.sha256(data).hexdigest()}  {filename}\n")
        self.pins = self.candidate / "SHA256SUMS"
        self.pins.write_text("".join(hashes), encoding="utf-8")
        self.args = SimpleNamespace(candidate=self.candidate, candidate_hashes=None, commit=COMMIT,
                                    unsigned_candidate=False)
        self.download = Mock(side_effect=self.fetch)
        self.run = Mock(side_effect=self.local_run)
        for context in (patch.dict(boundary["verify"].__globals__, ROOT=self.root, HASHES=self.hashes),
                        patch("urllib.request.urlopen", self.download), patch("subprocess.run", self.run)):
            context.start()
            self.addCleanup(context.stop)

    def fetch(self, url, timeout):
        response = io.BytesIO(self.published[url])
        response.url = url
        return response

    def local_run(self, command, *, cwd, check, **kwargs):
        self.assertTrue(check)
        if command[1] != "restore":
            self.assertEqual(command[2], boundary["GATE"])
            self.assertEqual("--unsigned-candidate" in command, self.args.unsigned_candidate)
            for key, version in (("--baseline", "4.1.0"), ("--v33", "3.3.0"), ("--v32", "3.2.0"), ("--previous", "3.1.0"),
                                 ("--compatible", "3.0.0"), ("--legacy", "2.0.3")):
                directory = command[command.index(key) + 1]
                self.assertEqual(command[command.index(key + "-hashes") + 1], self.hashes / f"{version}.sha256")
                self.assertEqual({p.name for p in directory.glob("*.nupkg")},
                                 {f"{name}.{version}.nupkg" for name in pairs["CORE"]})
            self.assertEqual(command[command.index("--candidate-hashes") + 1], self.args.candidate_hashes or self.pins)
            self.assertEqual(command[command.index("--commit") + 1], COMMIT)
            feed = command[command.index("--dependencies") + 1]
            self.assertEqual({p.name for p in feed.iterdir()},
                             {f"Microsoft.Example.{v}.nupkg" for v in DEPS.values()} | {"System.Transitive.1.0.0.nupkg"})
            self.check_local_gate(command)
            return

        config = ET.parse(command[command.index("--configfile") + 1])
        self.assertIsNotNone(config.find("packageSources/clear"))
        self.assertEqual([n.get("value") for n in config.findall("packageSources/add")],
                         ["https://api.nuget.org/v3/index.json"])
        self.assertEqual({n.get("pattern") for n in config.findall(".//package")}, {"Microsoft.*", "System.*"})
        refs = ET.parse(command[2]).findall(".//PackageReference")
        self.assertEqual([n.attrib for n in refs], [{"Include": "Microsoft.Example", "Version": DEPS[cwd.name]}])
        cache = Path(kwargs["env"]["NUGET_PACKAGES"])
        self.assertEqual(cache.parent, cwd)
        self.assertFalse(cache.exists())
        libraries = {}
        for name, version in (("Microsoft.Example", DEPS[cwd.name]), ("System.Transitive", "1.0.0")):
            location = cache / name.lower() / version
            location.mkdir(parents=True)
            (location / f"{name.lower()}.{version}.nupkg").write_bytes(package(name, version))
            libraries[f"{name}/{version}"] = {"type": "package"}
        (cwd / "obj").mkdir()
        (cwd / "obj/project.assets.json").write_text(json.dumps({"libraries": libraries}), encoding="utf-8")

    def check_local_gate(self, command):
        # Parse the wrapper's actual CLI and recheck staged bytes without invoking the SDK.
        signatures = Mock()
        builds = {}

        def build(folder, feed, version, manifest, deps, *, host=False):
            folder.mkdir()
            for package in pairs["core_for"](version):
                name = f"{package}.{version}.nupkg"
                self.assertEqual(pairs["digest"](feed / name).hex(), manifest[name]["sha256"])
            builds[folder] = (feed, version, host)
            return folder

        exercise = Mock()
        with patch("sys.argv", list(map(str, command[2:]))), patch("builtins.print") as log, \
                patch.dict(pairs["main"].__globals__, ROOT=self.root, verify_signatures=signatures,
                           build=build, exercise=exercise):
            pairs["main"]()
        exercise.assert_called_once()
        current, host, peers, candidate = exercise.call_args.args
        self.assertEqual(candidate, "5.0.0")
        self.assertEqual(set(peers), set(pairs["PUBLISHED"]))
        self.assertEqual(len({current, host, *peers.values()}), 8)
        self.assertEqual(builds[current], (self.candidate, candidate, False))
        self.assertEqual(builds[host], (self.candidate, candidate, True))
        baseline = command[command.index("--baseline") + 1]
        self.assertNotEqual(baseline, self.candidate)
        self.assertEqual(builds[peers["4.1.0"]], (baseline, "4.1.0", False))
        unsigned = self.args.unsigned_candidate
        signed = [c.args[0] for c in signatures.call_args_list]
        expected = [command[command.index(key) + 1] for key in ("--baseline", "--v33", "--v32", "--previous", "--compatible", "--legacy")]
        self.assertEqual(signed, expected if unsigned else [self.candidate, *expected])
        label = "PRECHECK (unsigned candidate)" if unsigned else "Signed-package boundary"
        log.assert_any_call(f"{label}: candidate 5.0.0 self-pair passed")
        log.assert_any_call(f"{label}: published 4.1.0 self-pair passed, both mixed directions and generated ABI rejected")
        for version in ("3.3.0", "3.2.0", "3.1.0", "3.0.0", "2.0.3"):
            log.assert_any_call(f"{label}: published {version} self-pair passed, both mixed directions and generated ABI rejected")

    def test_signed_and_unsigned_gate_invocations(self):
        for unsigned in (True, False):
            self.args.unsigned_candidate = unsigned
            if not unsigned:
                self.args.candidate_hashes = self.pins.rename(self.root / "signed.sha256")
            boundary["verify"](self.args)
            self.assertEqual(self.download.call_count, 30)
            self.assertEqual(self.run.call_count, 8)
            self.download.reset_mock()
            self.run.reset_mock()

    def test_different_candidate_bytes_fail_before_download(self):
        self.pins.write_text("", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Hash inventory"):
            boundary["verify"](self.args)
        self.download.assert_not_called()
        self.run.assert_not_called()

    def test_signed_baseline_must_correspond_to_the_ledger_commit(self):
        ledger = self.root / "eng/release-versions.json"
        ledger.write_text(ledger.read_text().replace(pairs["PUBLISHED"]["4.1.0"], "e" * 40), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "signed 4.1.0 baseline"):
            boundary["verify"](self.args)
        self.download.assert_not_called()
        self.run.assert_not_called()

    def test_published_assembly_cannot_replace_a_candidate_package(self):
        filename = "SharpLink.Runtime.4.1.0.nupkg"
        url = next(url for url in self.published if url.endswith("/" + filename.lower()))
        (self.candidate / "SharpLink.Runtime.5.0.0.nupkg").write_bytes(self.published[url])
        with self.assertRaisesRegex(ValueError, "nuspec|version"):
            boundary["verify"](self.args)
        self.download.assert_not_called()
        self.run.assert_not_called()

    def test_candidate_cannot_replace_the_signed_baseline_even_with_matching_hashes(self):
        filename = "SharpLink.Runtime.4.1.0.nupkg"
        url = next(url for url in self.published if url.endswith("/" + filename.lower()))
        original = hashlib.sha256(self.published[url]).hexdigest()
        changed = (self.candidate / "SharpLink.Runtime.5.0.0.nupkg").read_bytes()
        self.published[url] = changed
        pins = self.hashes / "4.1.0.sha256"
        pins.write_text(pins.read_text().replace(original, hashlib.sha256(changed).hexdigest()), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Wrong baseline nuspec"):
            boundary["verify"](self.args)
        self.run.assert_not_called()

    def test_changed_published_bytes_fail_before_restore(self):
        self.published = {url: b"wrong" for url in self.published}
        with self.assertRaisesRegex(ValueError, "Hash inventory"):
            boundary["verify"](self.args)
        self.run.assert_not_called()

    def test_swapped_compatible_inventory_never_reaches_gate(self):
        for version, restores in (("3.3.0", 1), ("3.2.0", 2), ("3.1.0", 3), ("3.0.0", 4), ("2.0.3", 5)):
            with self.subTest(version=version):
                self.run.reset_mock()
                path = self.hashes / f"{version}.sha256"
                original = path.read_bytes()
                path.write_bytes((self.hashes / "4.1.0.sha256").read_bytes())
                with self.assertRaisesRegex(ValueError, "Hash inventory"):
                    boundary["verify"](self.args)
                self.assertEqual([c.args[0][1] for c in self.run.call_args_list], ["restore"] * restores)
                path.write_bytes(original)

    def test_direct_and_transitive_dependencies_cannot_supply_product_packages(self):
        name = pairs["CORE"][0]
        (self.candidate / f"{name}.4.1.0.nupkg").write_bytes(
            package(name, "4.1.0", dependency="SharpLink.Unknown"))
        with self.assertRaisesRegex(ValueError, "Unexpected external dependency"):
            boundary["direct_dependencies"](self.candidate, "4.1.0")
        for name, kind in (("SharpLink.Client", "package"), ("System.Example", "project"), ("Other", "package")):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "Unexpected external asset"):
                boundary["stage_dependencies"]({"libraries": {f"{name}/1.0.0": {"type": kind}}},
                                               self.root, self.root, [])

    def test_dependency_archive_cannot_change_across_restores(self):
        cache = self.root / "cache"
        folder = cache / "system.example" / "1.0.0"
        folder.mkdir(parents=True)
        path = folder / "system.example.1.0.0.nupkg"
        path.write_bytes(package("System.Example", "1.0.0"))
        assets = {"libraries": {"System.Example/1.0.0": {"type": "package"}}}
        boundary["stage_dependencies"](assets, cache, self.root, ["System.Example"])
        path.write_bytes(package("System.Example", "1.0.0", commit="b" * 40))
        with self.assertRaisesRegex(ValueError, "Conflicting bytes"):
            boundary["stage_dependencies"](assets, cache, self.root, ["System.Example"])

    def test_gate_failure_is_fatal(self):
        def fail_gate(command, **kwargs):
            if command[1] != "restore":
                raise subprocess.CalledProcessError(1, command)
            self.local_run(command, **kwargs)
        self.run.side_effect = fail_gate
        with self.assertRaises(subprocess.CalledProcessError):
            boundary["verify"](self.args)
