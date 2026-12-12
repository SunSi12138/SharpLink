"""Guard the independent 2.x/3.0 package probe against false provenance or fallback."""

from pathlib import Path
import runpy
import tempfile
import unittest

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
