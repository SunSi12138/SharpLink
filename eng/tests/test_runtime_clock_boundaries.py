"""A reviewed absolute expiry must not become a wall-clock duration."""

from contextlib import redirect_stdout
import io
from pathlib import Path
import runpy
import shutil
import tempfile
import unittest


class RuntimeClockBoundaries(unittest.TestCase):
    @staticmethod
    def verify(root):
        with redirect_stdout(io.StringIO()):
            return runpy.run_path(str(root / "eng/verify-runtime-architecture.py"))

    def test_absolute_expiry_reads_are_bound_to_the_exact_reviewed_sites(self):
        real = Path(__file__).resolve().parents[2]
        checked = self.verify(real)
        expiry = checked["expiry_checks"]
        self.assertEqual(sum(len(sites) for _, sites in expiry.values()), 18)
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            for relative in {"eng/verify-runtime-architecture.py", *checked["utc_sites"], *checked["yield_sites"]}:
                (root / relative).parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(real / relative, root / relative)
            self.verify(root)
            for relative, (_, sites) in expiry.items():
                path = root / relative
                original = " ".join(path.read_text(encoding="utf-8-sig").split())
                for site in sites:
                    with self.subTest(relative=relative, site=site):
                        # Preserve the number of reads and change the actual expression.
                        changed = site.replace("GetUtcNow()", "GetUtcNow().AddSeconds(1)")
                        path.write_text(original.replace(site, changed), encoding="utf-8")
                        with self.assertRaisesRegex(ValueError, "Reviewed expression changed"):
                            self.verify(root)
                path.write_text(original + " var elapsed = Clock.GetUtcNow() - start;", encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "Unreviewed UTC sites"):
                    self.verify(root)
                shutil.copyfile(real / relative, path)
            (root / "src/Elapsed.cs").write_text("var elapsed = DateTimeOffset.UtcNow - start;", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "Unreviewed UTC sites"):
                self.verify(root)
