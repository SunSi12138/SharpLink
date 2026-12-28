#!/usr/bin/env python3
"""Offline negative cases for the runtime constructor and factory policy."""

from pathlib import Path
import runpy
import unittest

ROOT = Path(__file__).resolve().parents[1]
GUARD = runpy.run_path(str(ROOT / "eng/verify-runtime-construction-boundary.py"))
CLIENT = "src/SharpLink.Client/SharpLinkClient.cs"
SERVER = "src/SharpLink.Server/SharpLinkServer.cs"


class ConstructionGuardTests(unittest.TestCase):
    def setUp(self):
        self.sources = {path: (ROOT / path).read_text(encoding="utf-8-sig")
                        for path in (CLIENT, SERVER, *GUARD["FACTORIES"].values())}

    def test_checked_in_constructor_bodies_and_factories(self):
        GUARD["verify"](self.sources)

    def test_additional_constructor_or_attachment_in_another_partial(self):
        for change in ("private SharpLinkClient() {}", "partial class SharpLinkClient(int id) {}",
                       "void AttachDynamicTopology() {}"):
            with self.subTest(change=change), self.assertRaises(ValueError):
                GUARD["verify"](self.sources | {"src/SharpLink.Client/Other.cs": change})

    def test_missing_binding_for_every_topology(self):
        for binding in GUARD["TOPOLOGIES"].values():
            with self.subTest(binding=binding), self.assertRaisesRegex(ValueError, "topology binding"):
                GUARD["verify"](self.sources | {CLIENT: self.sources[CLIENT].replace(binding, "")})

    def test_factory_must_be_unique_even_for_qualified_names(self):
        for role, path in GUARD["FACTORIES"].items():
            creation = f"new global::SharpLink.{role}.SharpLink{role}(composition);"
            for extra in (path, "test/Other.cs"):
                with self.subTest(role=role, extra=extra), self.assertRaisesRegex(ValueError, "construction"):
                    GUARD["verify"](self.sources | {extra: self.sources.get(extra, "") + creation})

    def test_ownership_is_supplied_by_the_composition(self):
        for path in (CLIENT, SERVER):
            changed = self.sources[path].replace("composition.FrameworkTasks;", "new FrameworkTaskSupervisor();")
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "task supervisor"):
                GUARD["verify"](self.sources | {path: changed})


if __name__ == "__main__":
    unittest.main()
