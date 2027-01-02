"""Negative controls for the isolated 5.0 package consumers."""

import base64
from copy import deepcopy
import hashlib
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    CONSUMERS = runpy.run_path(str(ENG / "verify-v5-consumers.py"))


class ConsumerTests(unittest.TestCase):
    version = "5.0.0"
    framework = "net10.0"

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        self.feed = root / "feed"
        self.feed.mkdir()
        self.cache = root / "cache"
        self.assets = {"libraries": {}, "targets": {self.framework: {}}}
        self.project = {}
        self.assets["project"] = {"frameworks": {self.framework: self.project}}
        self.targets = self.assets["targets"][self.framework]
        self.references = CONSUMERS["CASES"]["Application"]
        self.populate()

    def populate(self):
        self.project["dependencies"] = dict.fromkeys(self.references, {"target": "Package"})
        for name in CONSUMERS["closure"](self.references):
            identity = f"{name}/{self.version}"
            path = self.cache / identity.lower()
            path.mkdir(parents=True, exist_ok=True)
            package = f"{name}.{self.version}.nupkg"
            data = package.encode()
            (self.feed / package).write_bytes(data)
            (path / package.lower()).write_bytes(data)
            self.assets["libraries"][identity] = {
                "path": identity.lower(),
                "sha512": base64.b64encode(hashlib.sha512(data).digest()).decode(),
            }
            dlls = ("SharpLink.Client", "SharpLink.Server") if name == "SharpLink.Core" else (name,)
            paths = {f"lib/{self.framework}/{dll}.dll": {"related": ".xml"} for dll in dlls}
            self.targets[identity] = {"type": "package", "compile": paths, "runtime": paths.copy()}

    def check(self):
        CONSUMERS["verify_assets"](self.assets, self.framework, self.references, self.version, self.feed, self.cache)

    def test_dynamic_restore_must_select_exact_target_dlls_before_native_publish(self):
        self.references = ("SharpLink.DynamicClient",)
        for tfm, other in (("net10.0", "net11.0"), ("net11.0", "net10.0")):
            self.framework = tfm
            self.assets["project"]["frameworks"][tfm] = self.project
            self.targets = self.assets["targets"][tfm] = {}
            self.populate()
            self.check()
            self.framework = f"{tfm}/linux-x64"
            self.targets = self.assets["targets"][self.framework] = deepcopy(self.targets)
            self.check()
            core = self.targets[f"SharpLink.Core/{self.version}"]
            dynamic = self.targets[f"SharpLink.DynamicClient/{self.version}"]
            wrong = {f"lib/{other}/SharpLink.DynamicClient.dll": {}}
            for row, change in ((dynamic, {"compile": wrong}), (dynamic, {"runtime": wrong}),
                                (dynamic, {"runtimeTargets": wrong}),
                                (core, {"runtime": {f"lib/{tfm}/SharpLink.Client.dll": {}}}),
                                (core, {"compile": {**core["compile"], f"lib/{tfm}/extra.dll": {}}})):
                with self.subTest(tfm=tfm, change=change), patch.dict(row, change), self.assertRaises(ValueError):
                    self.check()

    def test_old_abi_control_requires_the_specific_generator_error_and_no_other_failure(self):
        diagnostic = ("CSC : error SHARPLINK068: Assembly 'Api6Plugin, Version=1.0.0.0' uses an incompatible "
                      "SharpLink generated ABI. Rebuild/regenerate with the SharpLink 5 SDK (API 7, Protocol 4).")
        check = CONSUMERS["check_legacy_diagnostic"]
        with patch("builtins.print"):
            check(subprocess.CompletedProcess([], 1, diagnostic + "\n" + diagnostic))
        for status, log in ((0, diagnostic), (1, ""), (1, diagnostic.replace("068", "069")),
                            (1, diagnostic.replace("Api6Plugin", "Other")), (1, diagnostic.replace("7,", "6,")),
                            (1, diagnostic + "\nCSC : error CS0433: Ambiguous reference")):
            with self.subTest(status=status, log=log), self.assertRaises(ValueError):
                check(subprocess.CompletedProcess([], status, log))

    def test_every_library_is_the_only_reference_in_one_case(self):
        cases = list(CONSUMERS["CASES"].values())
        self.assertCountEqual(cases, [(name,) for name in CONSUMERS["DEPENDENCIES"]] +
                              [("SharpLink.Core", "SharpLink.Sdk")])

    def test_transitive_sdk_does_not_mask_the_wrong_entry_points(self):
        self.check()
        self.project["dependencies"]["SharpLink.Sdk"] = {"target": "Package"}
        with self.assertRaisesRegex(ValueError, "direct references"):
            self.check()
        self.references = CONSUMERS["CASES"]["ExplicitSdk"]
        self.check()
        del self.project["dependencies"]["SharpLink.Sdk"]
        with self.assertRaisesRegex(ValueError, "direct references"):
            self.check()

    def test_adapter_packages_require_only_their_own_optional_dependency(self):
        sharp_pack = ("SharpPack/2.0.0", "SharpPack.Core/2.0.0", "SharpPack.Generator/2.0.0")
        zstd = ("ZstdSharp.Port/0.9.1",)
        for case, dependencies, other in (("SharpPack", sharp_pack, zstd), ("Zstd", zstd, sharp_pack)):
            with self.subTest(case=case):
                self.targets.clear()
                self.references = CONSUMERS["CASES"][case]
                self.populate()
                with self.assertRaisesRegex(ValueError, "optional dependencies"):
                    self.check()
                self.targets.update(dict.fromkeys(dependencies, {"type": "package"}))
                self.check()
                self.targets.update(dict.fromkeys(other, {"type": "package"}))
                with self.assertRaisesRegex(ValueError, "optional dependencies"):
                    self.check()

    def test_app_does_not_gain_optional_dependencies_or_generator_runtime_assets(self):
        self.check()
        for package in ("SharpLink.Transport.Quic", "SharpLink.DynamicClient.Emit", "SharpLink.Compression.Zstd",
                        "SharpLink.Interop.JsonRpc", "Microsoft.AspNetCore.Http", "ZstdSharp.Port", "ZstdSharp.Other",
                        "SharpPack", "SharpPack.Core", "SharpPack.Generator",
                        "Microsoft.Extensions.DependencyInjection"):
            with self.subTest(package=package):
                key = f"{package}/{self.version}"
                self.targets[key] = {"type": "package"}
                with self.assertRaises(ValueError):
                    self.check()
                del self.targets[key]
        app = self.targets[f"SharpLink.Core/{self.version}"]
        for extra in ({"type": "project"}, {"frameworkReferences": ["Microsoft.AspNetCore.App"]},
                      {"runtime": {"lib/net10.0/SharpLink.Generator.dll": {}}},
                      {"runtimeTargets": {"runtimes/win/lib/net10.0/SharpLink.Generator.dll": {}}}):
            with self.subTest(extra=extra), patch.dict(app, extra), self.assertRaises(ValueError):
                self.check()

    def test_host_must_supply_the_container(self):
        self.references = CONSUMERS["CASES"]["Hosted"]
        self.populate()
        self.targets["Microsoft.Extensions.DependencyInjection.Abstractions/11.0.1"] = {"type": "package"}
        with self.assertRaisesRegex(ValueError, "DI container"):
            self.check()
        self.targets["Microsoft.Extensions.DependencyInjection/11.0.1"] = {"type": "package"}
        self.check()

    def test_gateway_alone_requires_the_web_framework(self):
        self.references = CONSUMERS["CASES"]["Gateway"]
        self.populate()
        with self.assertRaisesRegex(ValueError, "web framework"):
            self.check()
        self.targets[f"SharpLink.Interop.JsonRpc/{self.version}"]["frameworkReferences"] = ["Microsoft.AspNetCore.App"]
        self.check()

    def test_sdk_only_rejects_application_or_runtime(self):
        self.references = CONSUMERS["CASES"]["Contracts"]
        self.populate()
        del self.targets[f"SharpLink.Core/{self.version}"]
        with self.assertRaisesRegex(ValueError, "SharpLink.Runtime"):
            self.check()
        del self.targets[f"SharpLink.Runtime/{self.version}"]
        self.check()

    def test_restored_package_and_assets_digest_both_match_the_candidate(self):
        item = self.assets["libraries"][f"SharpLink.Core/{self.version}"]
        with patch.dict(item, sha512="wrong"), self.assertRaisesRegex(ValueError, "Package bytes"):
            self.check()
        (self.cache / item["path"] / "sharplink.core.5.0.0.nupkg").write_bytes(b"stale restore")
        with self.assertRaisesRegex(ValueError, "Package bytes"):
            self.check()
