"""Guard the independent 2.x/3.x package probe against false provenance or fallback."""

from pathlib import Path
import runpy
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, call, patch
from zipfile import ZipFile

pairs = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify-package-pairs.py"))


class PackagePairTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)

    def test_hash_inventory_is_exact(self):
        path = self.root / "hashes"
        manifest = {"core.nupkg": {"sha256": "a" * 64}}
        line = "a" * 64 + "  core.nupkg\n"
        path.write_text(line, encoding="utf-8")
        pairs["check_pins"](path, manifest)
        for content in ("", line + line, line + line.replace("core", "extra"), "b" + line[1:]):
            with self.subTest(content=content), self.assertRaises(ValueError):
                path.write_text(content, encoding="utf-8")
                pairs["check_pins"](path, manifest)

    def test_restored_archives_not_unsigned_content_hash_or_project(self):
        manifest, libraries = {}, {}
        version = "2.0.3"
        for package in pairs["CORE"]:
            name = f"{package}.{version}.nupkg"
            path = self.root / package.lower() / version / name.lower()
            path.parent.mkdir(parents=True)
            path.write_bytes(name.encode())
            manifest[name] = {"sha256": pairs["digest"](path).hex()}
            libraries[f"{package}/{version}"] = {"type": "package", "sha512": "content-only"}

        def verify(items):
            pairs["verify_assets"]({"libraries": items}, self.root, manifest, version)

        verify(libraries)
        with self.assertRaisesRegex(ValueError, "Non-package"):
            verify({**libraries, "Fallback/1": {"type": "project"}})
        with self.assertRaisesRegex(ValueError, "Missing packages"):
            verify({})
        with self.assertRaisesRegex(ValueError, "Unexpected package"):
            verify({**libraries, "SharpLink.Runtime/3.0.0": {"type": "package"}})
        path.write_bytes(b"wrong bytes")
        with self.assertRaisesRegex(ValueError, "Restored bytes differ"):
            verify(libraries)

    def test_release_roles_and_legacy_cli(self):
        inputs = pairs["published_inputs"]
        before = {"version": "3.2.0", "commit": "c549dbce3131400aa7c4e2de63ee7b5656efea59"}
        ledger = {"publishedBaseline": before, "release": "3.3.0"}
        args = SimpleNamespace(baseline=self.root, baseline_hashes=self.root / "3.2.0.sha256",
                               previous=None, previous_hashes=None,
                               compatible=None, compatible_hashes=None, legacy=None, legacy_hashes=None)
        baseline = ("3.2.0", self.root, args.baseline_hashes)
        self.assertEqual(inputs(args, ledger), [baseline])
        for role in ("previous", "compatible", "legacy"):
            for suffix in ("", "_hashes"):
                key = role + suffix
                with self.subTest(key=key), self.assertRaisesRegex(ValueError, "together"):
                    inputs(SimpleNamespace(**{**vars(args), key: self.root}), ledger)
        args.previous = self.root / "previous"
        args.previous_hashes = self.root / "3.1.0.sha256"
        args.compatible = self.root / "prior"
        args.compatible_hashes = self.root / "3.0.0.sha256"
        args.legacy = self.root / "old"
        args.legacy_hashes = self.root / "2.0.3.sha256"
        self.assertEqual(inputs(args, ledger), [
            baseline, ("3.1.0", args.previous, args.previous_hashes),
            ("3.0.0", args.compatible, args.compatible_hashes), ("2.0.3", args.legacy, args.legacy_hashes)])
        for wrong in ({**before, "commit": "a" * 40}, {"version": "3.0.0", "commit": pairs["PUBLISHED"]["3.0.0"]},
                      {"version": "3.1.0", "commit": "de394a5bc5ab996c6d53462eb5f6a56d641cd5c5"}):
            with self.subTest(baseline=wrong), self.assertRaisesRegex(ValueError, "baseline"):
                inputs(args, {**ledger, "publishedBaseline": wrong})
        for wrong in ("2.0.3", "3.0.0", "3.0.1", "3.1.0", "3.2.0", "4.0.0", "3.3.0-rc1", "3.02.0"):
            with self.subTest(candidate=wrong), self.assertRaisesRegex(ValueError, "candidate"):
                inputs(args, {**ledger, "release": wrong})
        (self.root / "SharpLink.Sdk.2.0.3.nupkg").touch()
        # Combined mode must never silently put the legacy set in the compatible role.
        self.assertEqual(inputs(args, ledger)[0], baseline)
        args.legacy = args.legacy_hashes = None
        self.assertEqual(inputs(args, ledger)[0], baseline)
        args.previous = args.previous_hashes = None
        self.assertEqual(inputs(args, ledger)[0], baseline)
        args.compatible = args.compatible_hashes = None
        self.assertEqual(inputs(args, ledger), [("2.0.3", self.root, args.baseline_hashes)])

    def test_only_the_pinned_five_published_dlls_are_executed(self):
        version = "3.0.0"
        commit = pairs["PUBLISHED"][version]
        output = self.root / "bin"
        output.mkdir()
        for package in pairs["CORE"]:
            dll = f"{package}.dll"
            (output / dll).write_bytes(package.encode())
            with ZipFile(self.root / f"{package}.{version}.nupkg", "w") as archive:
                archive.writestr(f"lib/net10.0/{dll}", package)
                archive.writestr(f"{package}.nuspec",
                                 f"<package><metadata><id>{package}</id><version>{version}</version>"
                                 f'<repository commit="{commit}"/></metadata></package>')
        manifest = pairs["baseline_manifest"]
        self.assertEqual(len(manifest(self.root, version, commit)), 5)
        with self.assertRaisesRegex(ValueError, "Wrong baseline nuspec"):
            manifest(self.root, version, "0" * 40)
        (self.root / "SharpLink.Sdk.2.0.3.nupkg").touch()
        with self.assertRaisesRegex(ValueError, "exactly five"):
            manifest(self.root, version, commit)
        pairs["verify_binaries"](output, self.root, version)
        (output / "SharpLink.Client.dll").write_bytes(b"another build")
        with self.assertRaisesRegex(ValueError, "differs"):
            pairs["verify_binaries"](output, self.root, version)

    def test_both_mixed_directions_and_distinct_host(self):
        exercise = pairs["exercise"]
        rpc, abi = Mock(), Mock()
        with patch.dict(exercise.__globals__, verify_pair=rpc, verify_abi=abi):
            exercise("new", "host", {"3.2.0": "baseline", "3.1.0": "previous",
                                     "3.0.0": "prior", "2.0.3": "old"}, "3.3.0")
        self.assertEqual(rpc.call_args_list, [
            call("new", "new", reject=False), call("baseline", "baseline", reject=False),
            call("baseline", "new", reject=False), call("new", "baseline", reject=False),
            call("previous", "previous", reject=False),
            call("previous", "new", reject=False), call("new", "previous", reject=False),
            call("prior", "prior", reject=False),
            call("prior", "new", reject=False), call("new", "prior", reject=False),
            call("old", "old", reject=False), call("old", "new", reject=True), call("new", "old", reject=True)])
        self.assertEqual(abi.call_args_list, [
            call("host", "baseline", "3.2.0", "3.3.0"), call("host", "previous", "3.1.0", "3.3.0"),
            call("host", "prior", "3.0.0", "3.3.0"), call("host", "old", "2.0.3", "3.3.0")])

    def test_abi_requires_the_expected_identity_and_explicit_result(self):
        accepted = f'ABI Registered 3.0.0 {pairs["ABI"]}\n'
        rejected = f'ABI IncompatibleManifest: API 4/5 {pairs["ABI"]}\n'
        for version, expected, wrong in (("3.2.0", accepted.replace("3.0.0", "3.2.0"), accepted),
                                         ("3.1.0", accepted.replace("3.0.0", "3.1.0"), accepted),
                                         ("3.0.0", accepted, rejected), ("2.0.3", rejected, accepted)):
            result = SimpleNamespace(returncode=0, stdout=expected)
            with patch.object(pairs["subprocess"], "run", return_value=result), patch("builtins.print"):
                pairs["verify_abi"]("host", "plugin", version, "3.3.0")
                for status, text in ((1, expected), (0, wrong), (0, expected.replace(pairs["ABI"], "other"))):
                    result.returncode, result.stdout = status, text
                    with self.subTest(version=version, status=status, text=text), self.assertRaises(ValueError):
                        pairs["verify_abi"]("host", "plugin", version, "3.3.0")

    def test_only_a_handshake_rejection_with_zero_dispatches_counts_as_negative(self):
        server, client = Mock(), SimpleNamespace(returncode=12, stdout="CONNECT_REJECT Unimplemented\n")
        server.stdout.readline.return_value = "SERVER_READY 12345\n"
        server.poll.return_value = server.returncode = 0
        server.communicate.return_value = ("SERVER_CALLS 0\nSERVER_PASS\n", None)
        with patch.object(pairs["subprocess"], "Popen") as start, patch("builtins.print"), \
                patch.object(pairs["subprocess"], "run", return_value=client):
            start.return_value.__enter__.return_value = server
            pairs["verify_pair"]("peer", "candidate", reject=True)
            with self.assertRaisesRegex(ValueError, "dispatch count"):
                pairs["verify_pair"]("peer", "candidate", reject=False)
            client.stdout = "CONNECT_REJECT Unavailable\n"
            with self.assertRaisesRegex(ValueError, "explicit connection rejection"):
                pairs["verify_pair"]("peer", "candidate", reject=True)
            server.communicate.return_value = ("SERVER_CALLS 5\nSERVER_PASS\n", None)
            client.returncode, client.stdout = 0, "CONNECT_OK\nCLIENT_PASS\n"
            pairs["verify_pair"]("candidate", "peer", reject=False)
            with self.assertRaisesRegex(ValueError, "dispatch count"):
                pairs["verify_pair"]("candidate", "peer", reject=True)
