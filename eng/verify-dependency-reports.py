#!/usr/bin/env python3
"""Check release package-list reports and surface dependency findings for review."""

import json
from pathlib import Path
import xml.etree.ElementTree as ET
import sys


def solution_projects(root):
    solution = ET.parse(root / "Sharplink.slnx")
    return {root / entry.attrib["Path"].replace(chr(92), "/") for entry in solution.iter("Project")}


def check(directory, expected):
    blockers = []
    scanned = None
    for mode in ("vulnerable", "deprecated"):
        report = json.loads((directory / f"{mode}.json").read_text(encoding="utf-8-sig"))
        if report.get("version") != 1 or not report.get("projects"):
            raise ValueError(f"Missing {mode} project report")
        parameters = report.get("parameters", "").split()
        if not {"--" + mode, "--include-transitive"}.issubset(parameters):
            raise ValueError(f"Expected transitive {mode} scan")
        if "https://api.nuget.org/v3/index.json" not in report.get("sources", []):
            raise ValueError(f"Missing NuGet.org source in {mode} report")
        if report.get("problems"):
            raise ValueError(f"Incomplete {mode} report: {report['problems']}")
        projects = {Path(project["path"]) for project in report["projects"]}
        if scanned is not None and projects != scanned:
            raise ValueError("Vulnerability and deprecation project sets differ")
        scanned = projects
        count = 0
        for project in report["projects"]:
            name = Path(project["path"]).stem
            for framework in project.get("frameworks", []):
                for group in ("topLevelPackages", "transitivePackages"):
                    for package in framework.get(group, []):
                        count += 1
                        print(name, framework["framework"], group, json.dumps(package, sort_keys=True))
                        if mode == "vulnerable":
                            issues = package.get("vulnerabilities")
                            if not issues:
                                raise ValueError(f"Missing advisories for {package['id']}")
                            for issue in issues:
                                severity = issue["severity"].lower()
                                if severity not in ("low", "moderate", "high", "critical"):
                                    raise ValueError(f"Unknown severity for {package['id']}")
                                if severity in ("high", "critical"):
                                    blockers.append((name, package["id"], issue))
        if missing := expected - projects:
            raise ValueError(f"Missing projects in {mode} scan: {sorted(missing)}")
        print(f"{mode}: {len(projects)} projects, {count} package references reported")
    if blockers:
        raise ValueError(f"High or critical dependency findings: {blockers}")


if __name__ == "__main__":
    check(Path(sys.argv[1]), solution_projects(Path(__file__).resolve().parents[1]))
