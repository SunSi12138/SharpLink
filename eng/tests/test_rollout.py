"""Controls for the local, offline endpoint switch exercise."""

import runpy
import tempfile
import unittest
from pathlib import Path
from xml.etree import ElementTree

ENG = Path(__file__).resolve().parents[1]
tool = runpy.run_path(str(ENG / "rollout/run.py"))


class DeploymentTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.live = self.root / "A"
        self.live.mkdir()
        self.initial = {"app.dll": b"app", "plugin.dll": b"plugin", "settings.json": b"{}"}
        for name, data in self.initial.items():
            (self.live / name).write_bytes(data)
        self.record = tool["archive"](self.live, self.root)

    def test_restores_the_whole_directory_without_reusing_files(self):
        (self.live / "settings.json").unlink()
        (self.live / "plugin.dll").write_bytes(b"changed")
        (self.live / "leftover").write_bytes(b"stale")
        result = tool["restore"](self.live, self.root, self.record)
        self.assertEqual(result, self.record["files"])
        self.assertEqual({p.name: p.read_bytes() for p in self.live.iterdir()}, self.initial)

    def test_changed_archive_fails_before_live_files_are_removed(self):
        (self.root / self.record["archive"]).write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "Archive changed"):
            tool["restore"](self.live, self.root, self.record)
        self.assertEqual({p.name: p.read_bytes() for p in self.live.iterdir()}, self.initial)

    def test_missing_plugin_or_stale_file_digest_cannot_pass(self):
        files = self.record["files"]
        for invalid in ({k: v for k, v in files.items() if k != "plugin.dll"},
                        {**files, "plugin.dll": files["app.dll"]}):
            with self.subTest(files=invalid), self.assertRaises(ValueError):
                tool["restore"](self.live, self.root, dict(self.record, files=invalid))

    def test_third_party_resolution_is_offline_and_product_packages_stay_pinned(self):
        feed = self.root / "feed"
        cache = self.root / "cache"
        feed.mkdir()
        cache.mkdir()
        tool["offline_config"](self.root, feed, cache)
        config = ElementTree.parse(self.root / "NuGet.config")
        sources = {s.get("key"): Path(s.get("value")) for s in config.findall("./packageSources/add")}
        self.assertEqual(set(sources.values()), {feed.resolve(), cache.resolve()})
        for rule in config.findall("./packageSourceMapping/packageSource"):
            products = [p.get("pattern") for p in rule.findall("package") if p.get("pattern").startswith("SharpLink")]
            self.assertEqual(products, ["SharpLink", "SharpLink.*"] if sources[rule.get("key")] == feed.resolve() else [])
