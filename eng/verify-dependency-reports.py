#!/usr/bin/env python3
"""Check release package-list reports and surface dependency findings for review."""

import json
from pathlib import Path
import runpy
import sys


def check(directory, shipping):
    blockers = []
    for mode in ("vulnerable", "deprecated"):
        report = json.loads((directory / f"{mode}.json").read_text(encoding="utf-8-sig"))
        if report.get("version") != 1 or not report.get("projects"):
            raise ValueError(f"Missing {mode} project report")
        for problem in report.get("problems", []):
            print(problem)
            if problem.get("level", "").lower() == "error":
                raise ValueError(f"Failed to inspect dependencies for {mode}")
        seen = set()
        count = 0
        for project in report["projects"]:
            name = Path(project["path"]).stem
            seen.add(name)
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
                                if issue["severity"].lower() in ("high", "critical"):
                                    blockers.append((name, package["id"], issue["advisoryurl"]))
        if missing := set(shipping) - seen:
            raise ValueError(f"Missing projects in {mode} scan: {sorted(missing)}")
        print(f"{mode}: {len(seen)} projects, {count} package references reported")
    if blockers:
        raise ValueError(f"High or critical dependency findings: {blockers}")


if __name__ == "__main__":
    packages = runpy.run_path(str(Path(__file__).with_name("verify-public-api.py")))["PACKAGES"]
    check(Path(sys.argv[1]), packages)
