#!/usr/bin/env python3
"""Verify the archived exact old EOF fixture on its original product base and the actual candidate."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess

BASE = "6a955b662f396074195057318dedb075f9271d85"
# The test-only commit was not retained in dev ancestry after squash merge.
# Preserve its exact fixture instead of depending on an unreachable Git ref.
OLD = "8a697c793cef5f6a12b8194f1040b13c41ed3f65"
OLD_FIXTURE_BLOB = "c3393fde201c2a993d31a00badf52aa20951d0a3"
BASE_FIXTURE_BLOB = "1f18eca3d3241edf87bd95a00069dc6d8159fada"
OLD_FIXTURE = Path(__file__).resolve().parent / "ClientStreamProducerDeadlineTests.old.cs.txt"
PRODUCT = "src/SharpLink.Client/ClientConnection.cs"
UNIT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
INTEGRATION = "test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj"
FIXTURE = "test/SharpLink.UnitTests/Client/ClientStreamProducerDeadlineTests.cs"
FILTER = "/*/*/ClientStreamProducerDeadlineTests/ClientStreamTerminalShouldWaitForEnumeratorDisposal"
FAILURE = "no clean or error stream terminal may be published while disposal is pending"


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def counts(log):
    clean = re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", log)
    result = {}
    for field in ("total", "failed", "succeeded", "skipped"):
        values = re.findall(r"\b" + field + r":\s*(\d+)\b", clean)
        result[field] = int(values[-1]) if values else (0 if field == "failed" else None)
    return result, clean


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--arm", required=True, choices=("old", "current"))
    parser.add_argument("--out", required=True, type=Path)
    args = parser.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=False)
    revision = BASE if args.arm == "old" else git(root, "rev-parse", "HEAD")
    work = out.parent / ("stream-disposal-" + args.arm + "-worktree")
    receipt = {"arm": args.arm, "revision": revision, "status": "INCOMPLETE", "runs": [],
               "historicalFixtureRevision": OLD if args.arm == "old" else None}

    def save():
        (out / "summary.json").write_text(json.dumps(receipt, indent=2) + "\n")

    def run(command, name, expected_exit=0, expected_count=None, expected_failure=None):
        log = out / (name + ".log")
        with log.open("w") as stream:
            result = subprocess.run(command, cwd=work, stdout=stream, stderr=subprocess.STDOUT,
                                    timeout=900, check=False)
        row = {"name": name, "exitCode": result.returncode, "logSha256": sha(log)}
        receipt["runs"].append(row)
        if expected_count is not None:
            observed, clean = counts(log.read_text(errors="replace"))
            row["counts"] = observed
        save()
        print(json.dumps(row), flush=True)
        if result.returncode != expected_exit or (expected_count is not None and observed != expected_count):
            print(log.read_text(errors="replace")[-16000:], flush=True)
            raise RuntimeError("unexpected receipt: " + name)
        if expected_failure is not None:
            if ("failed ClientStreamTerminalShouldWaitForEnumeratorDisposal" not in clean or
                    expected_failure not in clean):
                raise RuntimeError("old product did not reproduce the exact pre-disposal wire assertion")

    save()
    try:
        subprocess.run(["git", "worktree", "add", "--detach", str(work), revision], cwd=root, check=True)
        if args.arm == "old":
            if git(work, "hash-object", FIXTURE) != BASE_FIXTURE_BLOB:
                raise RuntimeError("original old fixture drift")
            if git(root, "hash-object", str(OLD_FIXTURE)) != OLD_FIXTURE_BLOB:
                raise RuntimeError("archived test-only fixture drift")
            (work / FIXTURE).write_bytes(OLD_FIXTURE.read_bytes())
            if git(work, "hash-object", FIXTURE) != OLD_FIXTURE_BLOB:
                raise RuntimeError("old fixture copy mismatch")
            if git(work, "diff", "--name-only", "HEAD") != FIXTURE:
                raise RuntimeError("old control must change only the archived fixture")
            if git(work, "diff", "--name-only", "HEAD", "--", "src"):
                raise RuntimeError("old negative control must retain the exact old production tree")
            if git(work, "rev-parse", BASE + ":" + PRODUCT) != git(work, "hash-object", PRODUCT):
                raise RuntimeError("old ClientConnection blob drift")
            (out / "old-fixture.diff").write_text(git(work, "diff", "HEAD") + "\n")
        receipt["sourceSha256"] = sha(work / PRODUCT)
        receipt["fixtureSha256"] = sha(work / FIXTURE)
        receipt["fixtureBlob"] = git(work, "hash-object", FIXTURE)
        receipt["productTree"] = git(work, "rev-parse", revision + ":src")
        save()
        run(["dotnet", "--info"], "runtime")
        run(["dotnet", "build", UNIT, "-c", "Release", "-v", "minimal"], "build-unit")
        bin_dir = work / "test/SharpLink.UnitTests/bin/Release/net10.0"
        receipt["binarySha256"] = {
            name: sha(bin_dir / name) for name in ("SharpLink.UnitTests.dll", "SharpLink.Client.dll")}
        save()
        failed = args.arm == "old"
        run(["dotnet", "test", "--project", UNIT, "-c", "Release", "--no-build",
             "--treenode-filter", FILTER, "--results-directory", str(out / "focused-reports")],
            "focused", expected_exit=2 if failed else 0,
            expected_count=dict(total=1, failed=int(failed), succeeded=int(not failed), skipped=0),
            expected_failure=FAILURE if failed else None)
        if args.arm == "current":
            run(["dotnet", "test", "--project", UNIT, "-c", "Release", "--no-build",
                 "--results-directory", str(out / "unit-reports")],
                "full-unit", expected_count=dict(total=2424, failed=0, succeeded=2424, skipped=0))
            run(["dotnet", "run", "--project", INTEGRATION, "-c", "Release"],
                "full-integration", expected_count=dict(total=773, failed=0, succeeded=773, skipped=0))
        receipt["status"] = "EXPECTED_OLD_RED" if failed else "CURRENT_GREEN"
        save()
        return 0
    except Exception as error:
        receipt["status"] = "FAILED_OR_INCOMPLETE"
        receipt["error"] = repr(error)
        save()
        raise
    finally:
        if work.exists():
            subprocess.run(["git", "worktree", "remove", "--force", str(work)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
