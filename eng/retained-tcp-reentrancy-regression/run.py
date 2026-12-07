#!/usr/bin/env python3
"""Exact regression: restore only the unsafe inline worker dispatch as a negative control."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

PRODUCT = Path("src/SharpLink.Runtime/Transport/RetainedTcpPipeReader.cs")
PROJECT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
FILTER = "/*/*/RetainedTcpPipeReaderTests/"
FIXTURE = Path("test/SharpLink.UnitTests/Runtime/RetainedTcpPipeReaderTests.cs")
CASES = {
    "PendingReadContinuationCanSynchronouslyWaitForNextRead":
        "retained reader callback must not block the next physical read",
    "PendingReadContinuationCanSynchronouslyJoinReaderCompletion":
        "retained reader callback must not wait for its own worker shutdown",
}
SAFE = "            if (previous == Registered)\n                QueueContinuation();"
UNSAFE = "            if (previous == Registered)\n                Invoke();"


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--arm", required=True, choices=("inline-control", "current"))
    p.add_argument("--output", required=True, type=Path)
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain"):
        raise RuntimeError("expected a clean checkout")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {"arm": args.arm, "head": head, "status": "INCOMPLETE", "runs": []}

    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")

    env = dict(os.environ, TESTINGPLATFORM_TELEMETRY_OPTOUT="1",
               DOTNET_CLI_TELEMETRY_OPTOUT="1", TUNIT_MAX_PARALLEL_TESTS="8")

    def execute(work, command, name, timeout=900):
        log = out / (name + ".log")
        with log.open("w") as stream:
            result = subprocess.run(command, cwd=work, stdout=stream,
                                    stderr=subprocess.STDOUT, env=env, timeout=timeout)
        return result.returncode, log

    save()
    with tempfile.TemporaryDirectory(prefix="retained-tcp-reentrancy-") as tmp:
        work = Path(tmp) / "product"
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(work), head],
                           cwd=root, check=True)
            source = work / PRODUCT
            original = source.read_text()
            if original.count(SAFE) != 1 or UNSAFE in original:
                raise RuntimeError("dispatch anchor drift")
            negative = args.arm == "inline-control"
            if negative:
                # This is a one-line counterfactual on the same candidate,
                # not an assertion that we rebuilt a historical commit.
                source.write_text(original.replace(SAFE, UNSAFE))
            expected = PRODUCT.as_posix() if negative else ""
            if git(work, "diff", "--name-only") != expected:
                raise RuntimeError("unexpected negative-control overlay")
            if (work / FIXTURE).read_bytes() != (root / FIXTURE).read_bytes():
                raise RuntimeError("fixture differs between arms")
            (out / "overlay.diff").write_text(git(work, "diff") + "\n")
            report.update(sourceSha256=digest(source), fixtureSha256=digest(work / FIXTURE))
            save()
            code, log = execute(work, ["dotnet", "--info"], "runtime")
            if code:
                raise RuntimeError("runtime receipt failed")
            code, log = execute(work, ["dotnet", "build", PROJECT, "-c", "Release", "-v", "minimal"], "build")
            if code:
                print(log.read_text(errors="replace")[-20000:], flush=True)
                raise RuntimeError("build failed")
            for name, marker in CASES.items():
                code, log = execute(work, ["dotnet", "test", "--project", PROJECT,
                                          "-c", "Release", "--no-build",
                                          "--treenode-filter", FILTER + name,
                                          "--results-directory", str(out / name)],
                                    name, timeout=120)
                clean = re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", log.read_text(errors="replace"))
                counts = {}
                for key in ("total", "failed", "succeeded", "skipped"):
                    values = re.findall(r"(?m)^\s*" + key + r":\s*(\d+)\s*$", clean)
                    counts[key] = int(values[0]) if len(values) == 1 else None
                exact = (counts == dict(total=1, failed=int(negative),
                                        succeeded=int(not negative), skipped=0)
                         and code == (2 if negative else 0))
                if negative:
                    exact &= ("failed " + name in clean and marker in clean)
                row = {"case": name, "exitCode": code, "counts": counts,
                       "expectedOutcome": exact, "logSha256": digest(log)}
                report["runs"].append(row)
                save()
                print("Reentrancy", json.dumps(row), flush=True)
                if not exact:
                    print(clean[-16000:], flush=True)
            success = len(report["runs"]) == len(CASES) and all(r["expectedOutcome"] for r in report["runs"])
            report["status"] = ("EXPECTED_INLINE_RED" if negative else "CURRENT_GREEN") if success else "FAILED"
            save()
            print("Decision", json.dumps(report), flush=True)
            return 0 if success else 2
        except Exception as error:
            report.update(status="FAILED_OR_INCOMPLETE", error=repr(error))
            save()
            raise
        finally:
            if work.exists():
                subprocess.run(["git", "worktree", "remove", "--force", str(work)],
                               cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
