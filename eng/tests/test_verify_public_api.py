from pathlib import Path
import runpy
import tempfile
import unittest
import warnings
from zipfile import ZipFile

TOOLS = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify-public-api.py"))
PACKAGES = TOOLS["PACKAGES"]
FORWARDERS = TOOLS["FORWARDERS"]


class PackedApiGateTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.baseline = self.root / "baseline"
        self.output = self.root / "output"
        self.baseline.mkdir()
        self.output.mkdir()
        self.inventory = {f"{p}.api.txt": "public class Api {}\n" for p in PACKAGES}
        self.inventory[FORWARDERS] = "Example -> SharpLink.Abstractions\n"
        for name, value in self.inventory.items():
            (self.baseline / name).write_text(value, encoding="utf-8")

    def compare(self, net11, update=False):
        TOOLS["compare_inventories"](
            {"net10.0": self.inventory, "net11.0": net11}, self.baseline, self.output, update)

    def test_matching_targets_pass(self):
        self.compare(dict(self.inventory))

    def test_net11_only_api_and_forwarder_drift_fail(self):
        for name in ("SharpLink.Runtime.api.txt", FORWARDERS):
            with self.subTest(name=name):
                with self.assertRaisesRegex(ValueError, "Unreviewed public API"):
                    self.compare(self.inventory | {name: "Changed\n"})
                diff = (self.output / "public-api.diff").read_text(encoding="utf-8")
                self.assertIn(f"+++ packed/net11.0/{name}", diff)

    def test_update_never_rebaselines_when_targets_disagree(self):
        original = (self.baseline / FORWARDERS).read_bytes()
        with self.assertRaisesRegex(ValueError, "Unreviewed public API"):
            self.compare(self.inventory | {FORWARDERS: "Changed\n"}, update=True)
        self.assertEqual(original, (self.baseline / FORWARDERS).read_bytes())

    def test_missing_and_duplicate_net11_binary_fail(self):
        for copies in (0, 2):
            with self.subTest(copies=copies):
                package = PACKAGES[0]
                with ZipFile(self.root / f"{package}.3.0.0.nupkg", "w") as zip_file:
                    zip_file.writestr(f"lib/net10.0/{package}.dll", b"other-target")
                    with warnings.catch_warnings():
                        warnings.simplefilter("ignore", UserWarning)
                        for _ in range(copies):
                            zip_file.writestr(f"lib/net11.0/{package}.dll", b"net11")
                with self.assertRaisesRegex(ValueError, "must contain exactly one lib/net11.0/"):
                    TOOLS["extract_assemblies"](self.root, "3.0.0", "net11.0", self.root / f"case-{copies}")


if __name__ == "__main__":
    unittest.main()
