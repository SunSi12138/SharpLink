"""Offline controls for the release dependency scan."""

import contextlib
import io
import json
from pathlib import Path
import runpy
import tempfile
import unittest

check = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify-dependency-reports.py"))["check"]


class DependencyReportTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.folder = Path(work.name)
        self.reports = {mode: {
            "sources": ["https://api.nuget.org/v3/index.json"],
            "version": 1, "parameters": f"--{mode} --include-transitive",
            "projects": [{"path": "/repo/src/SharpLink.Client/SharpLink.Client.csproj"}]
        } for mode in ("vulnerable", "deprecated")}

    def verify(self):
        for mode, content in self.reports.items():
            (self.folder / (mode + ".json")).write_text(json.dumps(content), encoding="utf-8")
        with contextlib.redirect_stdout(io.StringIO()):
            check(self.folder, {Path("/repo/src/SharpLink.Client/SharpLink.Client.csproj")})

    def test_complete_clean_reports(self):
        self.verify()

    def test_missing_transitives_and_incomplete_reports(self):
        self.reports["vulnerable"]["parameters"] = "--vulnerable"
        with self.assertRaisesRegex(ValueError, "transitive"):
            self.verify()
        self.reports["vulnerable"]["parameters"] += " --include-transitive"
        self.reports["deprecated"]["problems"] = [{"level": "warning", "message": "Source unavailable"}]
        with self.assertRaisesRegex(ValueError, "Incomplete"):
            self.verify()

    def test_unexpected_source_or_swapped_report(self):
        self.reports["vulnerable"]["sources"] = []
        with self.assertRaisesRegex(ValueError, "source"):
            self.verify()
        self.reports["vulnerable"] = self.reports["deprecated"]
        with self.assertRaisesRegex(ValueError, "transitive"):
            self.verify()

    def test_project_sets_and_shipping_identity(self):
        self.reports["deprecated"]["projects"][0]["path"] = "/repo/test/SharpLink.Client/SharpLink.Client.csproj"
        with self.assertRaisesRegex(ValueError, "sets differ"):
            self.verify()
        self.reports["vulnerable"]["projects"] = self.reports["deprecated"]["projects"]
        with self.assertRaisesRegex(ValueError, "Missing projects"):
            self.verify()

    def test_missing_generator_in_both_reports(self):
        self.verify()
        with self.assertRaisesRegex(ValueError, "SharpLink.Generator"):
            check(self.folder, {Path("/repo/src/SharpLink.Generator/SharpLink.Generator.csproj")})

    def test_high_severity_in_each_dependency_group(self):
        for group in ("topLevelPackages", "transitivePackages"):
            for severity in ("High", "Critical"):
                with self.subTest(group=group, severity=severity):
                    self.reports["vulnerable"]["projects"][0]["frameworks"] = [{
                        "framework": "net10.0", group: [{"id": "Dependency", "vulnerabilities": [
                            {"severity": severity, "advisoryUrl": "https://example.invalid/advisory"}]}],
                    }]
                    with self.assertRaisesRegex(ValueError, "High or critical"):
                        self.verify()


if __name__ == "__main__":
    unittest.main()
