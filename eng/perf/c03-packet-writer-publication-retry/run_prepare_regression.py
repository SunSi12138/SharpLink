#!/usr/bin/env python3
"""Repeat the exact repaired readiness fixture on both product trees.
This is a correctness control, not a performance measurement or proof of the
precise component that failed in the old compound assertion.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

BASE = "bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077"
FIXTURE = Path("test/SharpLink.IntegrationTests/RuntimeMultiClusterIntegrationTests.cs")
PROJECT = Path("test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj")
FILTER = "/*/*/RuntimeMultiClusterIntegrationTests/RuntimeDynamicResolverRequiresExactPreparationAndPreservesEndpointAdmission"
REPEATS = 12
ANSI = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")
COUNTS = ("total", "failed", "succeeded", "skipped")
EDGES = (
    "ResolverStartsTwoLiveUnpreparedEndpoints",
    "ExplicitPrepareSelectsAndBindsOnlyFirst",
    "AttemptPolicyGovernsOnlyPreparedEndpoint",
    "ResolverUpdateRetiresOldSessionWithoutReroutingCalls",
    "ExplicitReprepareUsesSecondAndReportsItsOwnGeneration",
    "NormalRemovalReleasesResolverAndLeavesBootstrapReady",
)


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def digest(data):
    return hashlib.sha256(data).hexdigest()


def execute(root, command, log, env):
    with log.open("w") as output:
        result = subprocess.run(command, cwd=root, stdout=output,
                                stderr=subprocess.STDOUT, env=env)
    return result.returncode


def inspect(log):
    text = ANSI.sub("", log.read_text(errors="replace"))
    matches = {key: re.findall(r"(?m)^\s*" + key + r":\s*(\d+)\s*$", text)
               for key in COUNTS}
    counts = {key: int(values[0]) if len(values) == 1 else None
              for key, values in matches.items()}
    # TUnit may omit captured successful test output; do not require logging
    # visibility. The actual exact test result is mandatory and fail-closed.
    edges = [json.loads(line.split("NMULTI ", 1)[1])["edge"]
             for line in text.splitlines() if "NMULTI {" in line]
    exact = counts == dict(total=1, failed=0, succeeded=1, skipped=0)
    return {"counts": counts, "edges": edges, "exact": exact,
            "edgeSequenceValidIfVisible": not edges or edges == list(EDGES)}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", required=True, type=Path)
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("expected clean candidate on pinned merged #1073")
    if git(root, "diff", "--name-only", BASE, head, "--", "src").splitlines() != [
            "src/SharpLink.Runtime/BufferWriterPool.cs"]:
        raise RuntimeError("unexpected production changes")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    fixture = (root / FIXTURE).read_bytes()
    report = {"baseline": BASE, "candidate": head, "fixtureSha256": digest(fixture),
              "filter": FILTER, "repeatsPerArm": REPEATS, "arms": {},
              "status": "INCOMPLETE"}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    env = dict(os.environ, TESTINGPLATFORM_TELEMETRY_OPTOUT="1", TUNIT_MAX_PARALLEL_TESTS="8",
               DOTNET_CLI_TELEMETRY_OPTOUT="1")
    with tempfile.TemporaryDirectory(prefix="c03-prepare-regression-") as tmp:
        dirs = {arm: Path(tmp) / arm for arm in ("A", "B")}
        try:
            for arm, revision in (("A", BASE), ("B", head)):
                d = dirs[arm]
                subprocess.run(["git", "worktree", "add", "--detach", str(d), revision], cwd=root, check=True)
                (d / FIXTURE).write_bytes(fixture)
                if digest((d / FIXTURE).read_bytes()) != report["fixtureSha256"]:
                    raise RuntimeError("fixture mismatch")
                expected = [str(FIXTURE)] if arm == "A" else []
                if git(d, "diff", "--name-only").splitlines() != expected:
                    raise RuntimeError("unexpected fixture overlay")
                log = out / f"{arm}-build.log"
                code = execute(d, ["dotnet", "build", str(PROJECT), "-c", "Release", "-m:1",
                                   "/nodeReuse:false"], log, env)
                report["arms"][arm] = {"subject": revision, "productTree": git(d, "rev-parse", "HEAD:src"),
                                      "buildExit": code, "runs": []}
                save()
                if code:
                    print(log.read_text(errors="replace")[-20000:], flush=True)
                    raise RuntimeError(f"{arm} build failed")
            for index in range(REPEATS):
                # Fixed alternating order, no retry-until-pass.
                for arm in (("A", "B") if index % 2 == 0 else ("B", "A")):
                    log = out / f"{index+1:02d}-{arm}.log"
                    code = execute(dirs[arm],
                                   ["dotnet", "run", "--project", str(PROJECT), "-c", "Release",
                                    "--no-build", "--", "--treenode-filter", FILTER], log, env)
                    result = inspect(log)
                    result.update(iteration=index+1, exitCode=code, logSha256=digest(log.read_bytes()))
                    report["arms"][arm]["runs"].append(result)
                    save()
                    print(arm, json.dumps(result), flush=True)
                    if code or not result["exact"] or not result["edgeSequenceValidIfVisible"]:
                        print(log.read_text(errors="replace")[-16000:], flush=True)
            success = all(len(a["runs"]) == REPEATS and
                          all(r["exitCode"] == 0 and r["exact"] and r["edgeSequenceValidIfVisible"]
                              for r in a["runs"]) for a in report["arms"].values())
            report["status"] = "FOCUSED_BASE_AND_CANDIDATE_PASS" if success else "FAILED"
            save()
            print("Decision", json.dumps({k: {"passes": sum(r["exitCode"] == 0 and r["exact"]
                       and r["edgeSequenceValidIfVisible"] for r in v["runs"]), "total": len(v["runs"])}
                      for k, v in report["arms"].items()}), flush=True)
            return 0 if success else 2
        finally:
            for d in dirs.values():
                if d.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(d)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
