"""Keep library push inputs aligned with the same verified archive set in both release jobs."""

from pathlib import Path
import runpy
import unittest


ROOT = Path(__file__).resolve().parents[2]
publication_order = runpy.run_path(str(ROOT / "eng/verify-package-batch.py"))["publication_order"]
inventory = runpy.run_path(str(ROOT / "eng/package_inventory.py"))


class PublicationOrderTests(unittest.TestCase):
    def test_exact_release_dependencies_and_symbols(self):
        for version in ("3.3.0", "4.0.0", "4.1.0", "5.0.0"):
            packages = inventory["packages_for_version"](version)
            batch = {f"{name}.{version}.{ext}": {} for name in reversed(packages)
                     for ext in ("snupkg", "nupkg")}
            order = publication_order(batch, packages, version)
            self.assertEqual(order, [f"{name}.{version}.nupkg" for name in packages])
            self.assertEqual(f"SharpLink.DynamicClient.Emit.{version}.nupkg" in order, version in ("4.1.0", "5.0.0"))
            self.assertNotIn(f"SharpLink.Cli.{version}.nupkg", order)
            seen = set()
            for name in packages:
                self.assertTrue(set(inventory["dependencies_for_version"](version)[name]).issubset(seen))
                seen.add(name)

    def test_refuse_missing_symbols_duplicate_ids_empty_or_unknown_archives(self):
        package = "SharpLink.Abstractions"
        library = package + ".4.1.0.nupkg"
        pair = {library, package + ".4.1.0.snupkg"}
        for files, ids in (({library}, [package]), (pair, [package] * 2), (set(), []),
                           (pair | {"SharpLink.Cli.4.1.0.nupkg"}, [package])):
            with self.assertRaises(ValueError):
                publication_order(files, ids, "4.1.0")

    def test_both_preflight_and_publish_use_the_verified_plan(self):
        workflow = (ROOT / ".github/workflows/release-gate.yml").read_text(encoding="utf-8")
        before, publish = workflow.split("  publish-nuget:\n", 1)
        prepare, push = publish.split("      - name: NuGet login (OIDC)", 1)
        for section in (before, prepare):
            self.assertIn('--publish-list "$RUNNER_TEMP/library-order.txt"', section)
        self.assertIn('mapfile -t libraries < "$RUNNER_TEMP/library-order.txt"', push)
        self.assertIn('dotnet nuget push "artifacts/nuget/$archive"', push)
        self.assertNotIn("package_inventory.py", push)
