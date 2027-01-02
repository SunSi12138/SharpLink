"""Check the five independent integration runs in the PR sessions job."""
import argparse
from pathlib import Path
import re
import runpy

rules = runpy.run_path(str(Path(__file__).with_name("release_tests.py")))
require = rules["require"]
read = rules["read"]
SUITE = "SharpLink.IntegrationTests"


def selections(listing):
    cases = rules["discovered"](listing, SUITE)
    require(rules["fingerprint"](cases) == read(rules["INVENTORY"])[SUITE], "Unreviewed integration discovery")
    for name in rules["EXPLICIT"][SUITE]:
        del cases[f"{SUITE}.{name}"]
    groups = dict(node={}, emit={}, gateway={}, full=cases, native={})
    for row in read(listing)["tests"]:
        uid, tag = row["uid"], row["type"]
        if uid not in cases:
            continue
        cls, method = tag["typeName"], tag["methodName"]
        if cls.startswith("NodeV5"):
            groups["node"][uid] = cases[uid]
        if cls == "JsonRpcGatewayTests":
            groups["gateway"][uid] = cases[uid]
        if cls == "IntegrationBehaviorTests" and method.startswith("EmitV5"):
            groups["emit"][uid] = cases[uid]
            if method == "EmitV5AndInterpreterExchangeWireVectorsWithStaticProcess":
                groups["native"][uid] = cases[uid]
    require(all(groups.values()) and len(groups["native"]) == 1, "Missing expected integration selection")
    return groups


def verify(directory, commit):
    require(re.fullmatch("[0-9a-f]{40}", commit), "Missing checkout commit")
    expected = selections(directory / "discovery.json")
    files = list(directory.rglob("*.tunit-report.json"))
    require(len(files) == len(expected), "Expected five separate integration reports")
    seen = set()
    counts = {}
    for path in files:
        name = path.parent.name
        require(name in expected and path.parent.parent == directory, f"Unexpected report location {path}")
        report = read(path)
        generation = report["publicationGeneration"]
        require(re.fullmatch("[0-9a-f]{32}", generation) and generation not in seen,
                f"Missing or reused TUnit publication in {name}")
        seen.add(generation)
        require(report["schemaVersion"] == 1 and report["assemblyName"] == SUITE and report["commitSha"] == commit
                and report["runtimeVersion"].startswith(".NET 10.0.") and "-net10.0." in path.name,
                f"Wrong commit, suite, schema or runtime in {name}")
        selected = expected.pop(name)
        rules["check_cases"](report, selected)
        if name in ("node", "full"):
            rules["check_change_matrix"](report)
        if name == "full":
            rules["check_timers"](report, "Controlled")
        counts[name] = len(selected)
    require(not expected, "Missing integration report")
    return counts


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("commit")
    args = parser.parse_args()
    print(verify(args.directory, args.commit))
