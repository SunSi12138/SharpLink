"""Filesystem-only checks for current, historical and untrusted cleanup paths."""

import os
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch

layout = runpy.run_path(str(Path(__file__).resolve().parents[1] / "build_layout.py"))
build_dir = layout["build_dir"]
tree_root = layout["tree_root"]
clean = layout["clean"]


class BuildLayoutTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.parent = Path(temp.name).resolve()
        self.root = layout["create"](self.parent)
        self.checkout = self.parent / "checkout one"
        self.other = self.parent / "checkout two"
        for directory in (self.checkout, self.other):
            (directory / "eng").mkdir(parents=True)
            (directory / "eng/build_layout.py").touch()
        environment = patch.dict(os.environ, SharpLinkBuildRoot=str(self.root))
        environment.start()
        self.addCleanup(environment.stop)

    def test_default_and_historical_checkouts_use_local_bin(self):
        project = "test/Example"
        old = self.parent / "old"
        expected = "test/Example/bin/Release/net10.0"
        self.assertEqual(build_dir(old, project), old / expected)
        (self.checkout / expected).mkdir(parents=True)
        self.assertFalse(build_dir(self.checkout, project).exists())
        del os.environ["SharpLinkBuildRoot"]
        self.assertEqual(build_dir(self.checkout, project), self.checkout / expected)
        with self.assertRaises(ValueError):
            clean(self.checkout)

    def test_project_file_worktree_and_build_dimensions_are_distinct(self):
        paths = {build_dir(root, project, config, tfm, rid)
                 for root in (self.checkout, self.other)
                 for project in ("a/Same.csproj", "b/Same.csproj", "a/Other.csproj")
                 for config in ("Debug", "Release")
                 for tfm in ("net10.0", "net11.0")
                 for rid in ("", "linux-x64", "linux-arm64")}
        self.assertEqual(len(paths), 72)
        self.assertTrue(all(path.is_relative_to(self.root) for path in paths))

    def test_clean_preserves_siblings_and_retained_data(self):
        tree = tree_root(self.checkout)
        retained = [tree / name for name in ("publish", "packages", "locks", "evidence")]
        retained.extend([tree_root(self.other) / "obj", self.checkout / "bin"])
        disposable = [tree / name for name in ("bin", "obj", "generated")]
        for path in retained + disposable:
            path.mkdir(parents=True)
            (path / "marker").touch()
        clean(self.checkout)
        self.assertTrue(all((path / "marker").is_file() for path in retained))
        self.assertFalse(any(path.exists() for path in disposable))

    def test_clean_rejects_redirected_output_or_unowned_root(self):
        tree = tree_root(self.checkout)
        tree.mkdir(parents=True)
        (tree / "obj").symlink_to(self.other, target_is_directory=True)
        with self.assertRaises(ValueError):
            clean(self.checkout)
        (tree / "obj").unlink()
        (self.root / layout["MARKER"]).unlink()
        with self.assertRaises(ValueError):
            clean(self.checkout)
        os.environ["SharpLinkBuildRoot"] = "relative"
        with self.assertRaises(ValueError):
            tree_root(self.checkout)


if __name__ == "__main__":
    unittest.main()
