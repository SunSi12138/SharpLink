"""Guard the independent 2.x/3.x/4.x/5.x package probe against false provenance or fallback."""

from functools import partial
from pathlib import Path
import runpy
import struct
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, Mock, call, patch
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

    def test_read_pins_preserves_basenames_and_normalizes_sha256(self):
        path = self.root / "pins"
        filename = "SharpLink.Sdk.4.1.0.nupkg"
        line = "AB" * 32 + f" *{filename}\n"
        path.write_text(line, encoding="utf-8-sig")
        self.assertEqual(pairs["read_pins"](path), {filename: "ab" * 32})
        for content in (line + line, line[1:], line.replace("*", "*/"), line.replace("*", "*..\\")):
            with self.subTest(content=content), self.assertRaises(ValueError):
                path.write_text(content, encoding="utf-8")
                pairs["read_pins"](path)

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

    def test_no_historical_control_can_be_omitted_or_reassigned(self):
        inputs = partial(pairs["published_inputs"], root=self.root)
        props = self.root / "Directory.Build.props"
        props.write_text("<Project><VersionPrefix>5.0.0</VersionPrefix></Project>", encoding="utf-8")
        before = {"version": "4.1.0", "commit": "9843ec73ea195db8022a07ba0d90cbc73ca35ca6"}
        self.assertNotIn("4.0.0", pairs["PUBLISHED"])
        ledger = {"publishedBaseline": before, "release": "5.0.0"}
        args = SimpleNamespace()
        expected = []
        for role, version in (("baseline", "4.1.0"), ("v33", "3.3.0"), ("v32", "3.2.0"), ("previous", "3.1.0"),
                              ("compatible", "3.0.0"), ("legacy", "2.0.3")):
            directory, hashes = self.root / role, self.root / f"{version}.sha256"
            setattr(args, role, directory)
            setattr(args, role + "_hashes", hashes)
            expected.append((version, pairs["PUBLISHED"][version], directory, hashes))
        self.assertEqual(inputs(args, ledger), expected)
        for key in vars(args):
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "together"):
                inputs(SimpleNamespace(**{**vars(args), key: None}), ledger)
        for wrong in ({"version": "4.0.0", "commit": "ecf26a620201269f0486ecd824269093049faa6b"},
                      {**before, "commit": "a" * 40}, {**before, "commit": "a" * 39}, {**before, "commit": "0" * 40},
                      {**before, "commit": pairs["PUBLISHED"]["3.2.0"]}, {**before, "version": "3.2.0"}):
            with self.subTest(baseline=wrong), self.assertRaisesRegex(ValueError, "baseline"):
                inputs(args, {**ledger, "publishedBaseline": wrong})
        for wrong in ("2.0.3", "3.3.0", "4.0.0", "4.1.0-rc1", "4.00.0", "4.0.1", "4.1.1", "4.2.0"):
            with self.subTest(candidate=wrong), self.assertRaisesRegex(ValueError, "candidate"):
                inputs(args, {**ledger, "release": wrong})

        for version in ("5.0.0", "5.1.1", "5.2.0", "5.12.10"):
            with self.subTest(matching_candidate=version):
                props.write_text(f"<Project><VersionPrefix>{version}</VersionPrefix></Project>", encoding="utf-8")
                self.assertEqual(inputs(args, {**ledger, "release": version}), expected)
        for wrong in ("3.3.0", "4.0.0", "4.0.1", "4.01.0", "4.1.01", "4.1.0-rc1", "4.1.0", "5.0.0-rc1", "5.01.0", "5.0.01", "6.0.0"):
            props.write_text(f"<Project><VersionPrefix>{wrong}</VersionPrefix></Project>", encoding="utf-8")
            with self.subTest(unsupported=wrong), self.assertRaisesRegex(ValueError, "candidate"):
                inputs(args, {**ledger, "release": wrong})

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

    def test_both_implementation_dlls_must_match_the_combined_package(self):
        version = "5.0.0"
        output = self.root / "bin"
        output.mkdir()
        for package in pairs["core_for"](version):
            with ZipFile(self.root / f"{package}.{version}.nupkg", "w") as archive:
                for name in (("SharpLink.Client", "SharpLink.Server") if package == "SharpLink.Core" else (package,)):
                    dll = f"{name}.dll"
                    archive.writestr(f"lib/net10.0/{dll}", name)
                    (output / dll).write_text(name)
        pairs["verify_binaries"](output, self.root, version)
        for name in ("SharpLink.Client", "SharpLink.Server"):
            path = output / f"{name}.dll"
            path.write_bytes(b"modified")
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "differs"):
                pairs["verify_binaries"](output, self.root, version)
            path.write_text(name)

    def test_all_seven_self_pairs_and_distinct_abi_host_precede_mixed_checks(self):
        exercise = pairs["exercise"]
        published = {v: "fixture-" + v for v in ("4.1.0", "3.3.0", "3.2.0", "3.1.0", "3.0.0", "2.0.3")}
        rpc, abi = Mock(), Mock()
        with patch.dict(exercise.__globals__, verify_pair=rpc, verify_abi=abi):
            with self.assertRaisesRegex(ValueError, "Incomplete"):
                exercise("new", "host", {"4.1.0": "baseline"}, "5.0.0")
            with self.assertRaisesRegex(ValueError, "distinct"):
                exercise(published["4.1.0"], "host", published, "5.0.0")
            exercise("new", "host", published, "5.0.0")
        expected = [call("new", "new", check_capabilities="v4")]
        expected.extend(call(peer, peer, check_capabilities=version == "4.1.0")
                        for version, peer in published.items())
        for version, peer in published.items():
            expected.extend([call(peer, "new", rejection="v3-reject-v4" if version == "4.1.0" else "v2-server"),
                             call("new", peer, rejection="v4-reject-v3" if version == "4.1.0" else "v4-reject-v2")])
        self.assertEqual(rpc.call_args_list, expected)
        self.assertEqual(abi.call_args_list, [call("host", "new", "5.0.0", "5.0.0"),
                         *(call("host", peer, version, "5.0.0") for version, peer in published.items())])

    def test_self_and_mixed_negotiation_require_4_1_flags(self):
        verify = pairs["verify_capabilities"]
        flags = ["FlowControl", "HealthCheck", "ContractManifest", "GoAwayRequestBound", "BootstrapBindWindow"]
        verify("CAPABILITIES " + ", ".join(flags))
        for flag in ("FlowControl", "ContractManifest", "GoAwayRequestBound", "BootstrapBindWindow"):
            with self.subTest(flag=flag), self.assertRaisesRegex(ValueError, "Missing 4.1"):
                verify("CAPABILITIES " + ", ".join(value for value in flags if value != flag))
        for line in ("CAPABILITIES 32812", "", ", ".join(flags)):
            with self.subTest(line=line), self.assertRaises(ValueError):
                verify(line)

    def test_abi_requires_the_expected_identity_and_explicit_result(self):
        for version in ("5.0.0", "4.1.0", "3.3.0", "3.2.0", "3.1.0", "3.0.0", "2.0.3"):
            registration = f'ABI Registered {version} {pairs["ABI"]}\n'
            schema = "enriched portable=True"
            accepted = registration + f"ABI Schema {version} {schema} rpc=42\n"
            old = version == "2.0.3"
            identity = ("sharplink-4.0-api6-route64-schema-v1" if version == "4.1.0"
                        else "sharplink-2.0-api4-rpcchannel-codec-provider-v1" if old
                        else "sharplink-3.0-api5-prepared-contract-v1")
            rejected = (f"ABI IncompatibleManifest: Manifest compatibility mismatch: API {6 if version == '4.1.0' else 4 if old else 5}/7, "
                        f"Protocol {3 if version == '4.1.0' else 2}/4, ABI '{identity}'/sharplink-5.0-api7-protocol4-schema-v1, Generator '{version}'. "
                        "Action: delete stale generated outputs, then regenerate and rebuild this assembly "
                        "with the SharpLink SDK version that matches the current Runtime.\n")
            expected, wrong = (accepted, rejected) if version == "5.0.0" else (rejected, accepted)
            result = SimpleNamespace(returncode=0, stdout=expected)
            with patch.object(pairs["subprocess"], "run", return_value=result), patch("builtins.print"):
                pairs["verify_abi"]("host", "plugin", version, "5.0.0")
                for status, text in ((1, expected), (0, wrong), (0, expected.replace(pairs["ABI"], "other")),
                                     (0, expected.replace(version, "0.0.0")), (0, expected + "other\n"),
                                     (0, registration), (0, accepted.replace("rpc=42", "rpc=17")),
                                     (0, accepted.replace(schema, "original portable=False")),
                                     (0, accepted.replace(schema, "enriched portable=False")),
                                     (0, "ABI IncompatibleManifest: unrelated\n")):
                    result.returncode, result.stdout = status, text
                    with self.subTest(version=version, status=status, text=text), self.assertRaises(ValueError):
                        pairs["verify_abi"]("host", "plugin", version, "5.0.0")

    def test_only_protocol_specific_rejection_with_zero_dispatches_counts(self):
        server, client = Mock(), SimpleNamespace(returncode=0, stdout="CONNECT_OK\nCLIENT_PASS\n")
        server.stdout.readline.return_value = "SERVER_READY 12345\n"
        server.poll.return_value = server.returncode = 0
        server.communicate.return_value = ("SERVER_CALLS 5\nSERVER_PASS\n", None)
        verify = pairs["verify_pair"]
        with patch.object(pairs["subprocess"], "Popen") as start, patch("builtins.print"), \
                patch.dict(verify.__globals__, run_client=Mock(return_value=client)):
            start.return_value.__enter__.return_value = server
            verify("new", "new")
            for direction, evidence, marker in (
                ("v2-server", "SERVER_REJECT invalid_magic\n", "ConnectionClosed handshake"),
                ("v3-server", "", "ProtocolViolation 0x8A"),
                ("v3-reject-v4", "", "ConnectionClosed handshake"),
                ("v4-reject-v2", "", "ConnectionClosed handshake"),
                ("v4-reject-v3", "", "ConnectionClosed handshake"),
            ):
                output = evidence + "SERVER_CALLS 0\nSERVER_PASS\n"
                server.communicate.return_value = (output, None)
                client.returncode, client.stdout = 12, f"CONNECT_REJECT {marker}\n"
                verify("server", "client", rejection=direction)
                for wrong in ("SERVER_CALLS 0\nSERVER_PASS\n" if evidence else "SERVER_FAIL\n",
                              output.replace("CALLS 0", "CALLS 1"), output.replace("SERVER_PASS", "SERVER_FAIL")):
                    server.communicate.return_value = (wrong, None)
                    with self.assertRaisesRegex(ValueError, "dispatch count"):
                        verify("server", "client", rejection=direction)
                server.communicate.return_value = (output, None)
                for code, text in ((1, "CLIENT_FAIL"), (0, "CONNECT_OK"), (12, "CONNECT_REJECT Unavailable"),
                                   (12, "CONNECT_REJECT ConnectionClosed"), (0, f"CONNECT_REJECT {marker}")):
                    client.returncode, client.stdout = code, text
                    with self.assertRaisesRegex(ValueError, "connection rejection"):
                        verify("server", "client", rejection=direction)

    def test_verified_mixed_hello_must_close_before_ack(self):
        def observe(version, header, payload, reply):
            listener = Mock()
            client, server = MagicMock(), MagicMock()
            listener.accept.return_value = (client, None)
            client.recv.side_effect = [header, payload, b""]
            server.recv.return_value = reply
            with patch.object(pairs["socket"], "create_connection") as connect, patch("builtins.print"):
                connect.return_value.__enter__.return_value = server
                pairs["observe_handshake_closure"](listener, 12345, version)
                server.sendall.assert_called_once_with(header + payload)
                client.shutdown.assert_called_once_with(pairs["socket"].SHUT_WR)

        for version in (2, 3, 4):
            header = (struct.pack("<BIBBQ", 0x89, 32, 0, 0, 0) if version == 2 else
                      struct.pack("<BBBBIQ", 0x87 + version, 0, 0, 0, 32, 0))
            payload = struct.pack("<HQQ", 0, 1, 1).ljust(32, b"\0")
            observe(version, header, payload, b"")
            for request, body, response in ((header, payload, b"ack"), (header, payload[:-1], b""),
                                            (b"\0" + header[1:], payload, b"")):
                with self.subTest(version=version), self.assertRaises(ValueError):
                    observe(version, request, body, response)
        with self.assertRaisesRegex(ValueError, "features"):
            observe(4, header, bytes(32), b"")

    def test_only_v3_handshake_error_for_unimplemented_is_relayed(self):
        offer = struct.pack("<BIBBQ", 0x89, 3, 0, 0, 0)
        message = b"Peer sent Protocol v2 (0x89). Protocol v3 (0x8A) is required."
        payload = struct.pack("<HHB", 20, 0, len(message)) + message
        header = struct.pack("<BBBBIQ", 0x8A, 1, 1, 0, len(payload), 0)

        def observe(request, reply, body):
            listener = Mock()
            client, server = MagicMock(), MagicMock()
            listener.accept.return_value = (client, None)
            client.recv.side_effect = [request, b"abc"]
            server.recv.side_effect = [reply, body, b""]
            with patch.object(pairs["socket"], "create_connection") as connect, patch("builtins.print"):
                connect.return_value.__enter__.return_value = server
                pairs["observe_v3_rejection"](listener, 12345)
                server.sendall.assert_called_once_with(offer + b"abc")
                client.sendall.assert_called_once_with(header + payload)

        observe(offer, header, payload)
        for request, reply, body in (
            (b"\x8a" + offer[1:], header, payload),
            (offer, b"\x89" + header[1:], payload),
            (offer, header[:2] + b"\0" + header[3:], payload),
            (offer, header, payload[:-1]),
            (offer, header, b"\x15" + payload[1:]),
            (offer, header, payload.replace(b"v2", b"v3")),
        ):
            with self.assertRaises(ValueError):
                observe(request, reply, body)
