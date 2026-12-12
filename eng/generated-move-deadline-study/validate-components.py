#!/usr/bin/env python3
"""Compile actual deadline sources and tests with Roslyn, without NuGet/MSBuild/TUnit.

This restricted component harness is evidence for the selected test methods only.
It does not replace the repository build, stock test runner, analyzers, or TCP gates.
"""

import argparse
import datetime
import hashlib
import json
import pathlib
import re
import shutil
import subprocess
import sys
import time

TOOL_ROOT = pathlib.Path(__file__).resolve().parent
DEFAULT_REPO_ROOT = TOOL_ROOT.parent.parent
SOURCE_PATHS = [
    "src/SharpLink.Abstractions/RpcDeadline.cs",
    "src/SharpLink.Abstractions/SharpLinkTime.cs",
    "src/SharpLink.Abstractions/SharpLinkTimer.cs",
    "src/SharpLink.Abstractions/SharpLinkTimer.GeneratedMove.cs",
    "src/SharpLink.Abstractions/GeneratedMoveDeadlineScope.cs",
    "src/SharpLink.Runtime/GeneratedOutputPhysicalTail.cs",
    "test/SharpLink.UnitTests/Runtime/ManualTimeProvider.cs",
    "test/SharpLink.UnitTests/Runtime/GeneratedMoveSharedDeadlineTests.cs",
    "test/SharpLink.UnitTests/Runtime/GeneratedMoveDeadlineRaceTests.cs",
    "test/SharpLink.UnitTests/Runtime/GeneratedOutputPhysicalTailTests.cs",
]
R1_TEST_PATH = "test/SharpLink.UnitTests/Runtime/GeneratedMoveReusableWaiterTests.cs"


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def source_snapshot(paths, repository):
    snapshot = []
    for path in paths:
        record = {
            "path": str(path),
            "repositoryPath": str(path.relative_to(repository)) if path.is_relative_to(repository) else None,
            "harnessPath": str(path.relative_to(TOOL_ROOT)) if path.is_relative_to(TOOL_ROOT) else None,
        }
        try:
            contents = path.read_bytes()
            record.update(sha256=hashlib.sha256(contents).hexdigest(), bytes=len(contents))
        except OSError as error:
            record["readError"] = str(error)
        snapshot.append(record)
    return snapshot


def git_text(repository, *arguments):
    return subprocess.check_output(["git", "-C", str(repository), *arguments], text=True).strip()


def find_sdk(root):
    """Accept an exact SDK directory, or an installation containing one SDK."""
    root = root.expanduser().resolve()
    if (root / "Roslyn/bincore/csc.dll").is_file():
        return root, root.parent.parent
    candidates = sorted(path.parent.parent.parent for path in root.glob("sdk/*/Roslyn/bincore/csc.dll"))
    if len(candidates) != 1:
        raise ValueError("--sdk-root must identify one exact SDK directory containing Roslyn/bincore/csc.dll, "
                         "or a dotnet installation with exactly one SDK")
    return candidates[0], root


def decode_output(value):
    return value.decode(errors="replace") if isinstance(value, bytes) else value or ""


def run_logged(command, stem, timeout, repository):
    command = [str(part) for part in command]
    started = time.monotonic()
    record = {"command": command, "startedUtc": datetime.datetime.now(datetime.timezone.utc).isoformat()}
    try:
        result = subprocess.run(command, cwd=repository, text=True, capture_output=True, timeout=timeout)
        record.update(exitCode=result.returncode, timeout=False)
        stdout, stderr = result.stdout, result.stderr
    except subprocess.TimeoutExpired as error:
        record.update(exitCode=None, timeout=True)
        stdout, stderr = decode_output(error.stdout), decode_output(error.stderr)
    except OSError as error:
        record.update(exitCode=None, timeout=False, launchError=str(error))
        stdout, stderr = "", str(error) + "\n"
    record["seconds"] = time.monotonic() - started
    stem.with_suffix(".stdout.log").write_text(stdout)
    stem.with_suffix(".stderr.log").write_text(stderr)
    stem.with_suffix(".command.json").write_text(json.dumps(record, indent=2) + "\n")
    print(stdout, end="")
    if stderr:
        print(stderr, file=sys.stderr, end="")
    return record


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repository", type=pathlib.Path, default=DEFAULT_REPO_ROOT,
                        help="source checkout or worktree to validate; defaults to this tool's repository")
    parser.add_argument("--dotnet", required=True, help="dotnet executable or an existing environment wrapper")
    parser.add_argument("--sdk-root", required=True, type=pathlib.Path,
                        help="exact SDK directory, e.g. /path/to/dotnet/sdk/10.0.102; an installation with one SDK also works")
    parser.add_argument("--runtime-version", required=True, help="exact runtime/reference-pack patch, e.g. 10.0.2")
    parser.add_argument("--output", required=True, type=pathlib.Path, help="new output directory; existing directories are never overwritten")
    parser.add_argument("--expected-cases", type=int, default=30, help="exact expected case census (R1: 30; A: 21)")
    args = parser.parse_args()
    repository = args.repository.expanduser().resolve()
    version = re.fullmatch(r"(\d+)\.(\d+)\.\d+(?:[-+][A-Za-z0-9.-]+)?", args.runtime_version)
    if version is None or args.expected_cases <= 0:
        parser.error("supply an exact runtime patch and a positive --expected-cases")
    try:
        sdk, installation = find_sdk(args.sdk_root)
    except ValueError as error:
        parser.error(str(error))
    dotnet = shutil.which(args.dotnet)
    if dotnet is None:
        parser.error("--dotnet executable was not found or is not executable")
    dotnet = pathlib.Path(dotnet).resolve()
    framework = f"net{version.group(1)}.{version.group(2)}"
    reference_root = installation / "packs/Microsoft.NETCore.App.Ref" / args.runtime_version / "ref" / framework
    references = sorted(reference_root.glob("*.dll"))
    if not references or not (reference_root / "System.Runtime.dll").is_file():
        parser.error(f"matching reference assemblies were not found at {reference_root}")

    sources = [repository / path for path in SOURCE_PATHS]
    if (repository / R1_TEST_PATH).is_file():
        sources.append(repository / R1_TEST_PATH)
    harness_sources = [TOOL_ROOT / "support/HarnessSupport.cs", TOOL_ROOT / "support/ComponentRunner.cs"]
    sources.extend(harness_sources)
    initial = source_snapshot(sources, repository)
    if any("readError" in entry for entry in initial):
        parser.error("required repository or harness sources are missing: " +
                     ", ".join(entry["repositoryPath"] or entry["harnessPath"] or entry["path"]
                               for entry in initial if "readError" in entry))
    output = args.output.expanduser().resolve()
    if output.exists():
        parser.error("--output already exists; choose a new directory to preserve previous evidence")
    output.mkdir(parents=True)
    compiler = sdk / "Roslyn/bincore/csc.dll"
    source_record = {
        "schemaVersion": 1,
        "validationKind": "restricted-source-component-harness",
        "stockTUnitExecution": False,
        "repositoryRoot": str(repository),
        "repositoryCommit": git_text(repository, "rev-parse", "HEAD"),
        "selectedSourceStatus": git_text(repository, "status", "--porcelain", "--",
                                         *[str(path) for path in sources if path.is_relative_to(repository)]),
        "harnessRepositoryRoot": str(DEFAULT_REPO_ROOT),
        "harnessRepositoryCommit": git_text(DEFAULT_REPO_ROOT, "rev-parse", "HEAD"),
        "harnessSourceStatus": git_text(DEFAULT_REPO_ROOT, "status", "--porcelain", "--",
                                       str(pathlib.Path(__file__).resolve()), *[str(path) for path in harness_sources]),
        "sources": initial,
        "driver": {"path": str(pathlib.Path(__file__).resolve()), "sha256": sha256(pathlib.Path(__file__))},
        "dotnet": {"path": str(dotnet), "sha256": sha256(dotnet)},
        "sdkRoot": str(sdk),
        "compiler": {"path": str(compiler), "sha256": sha256(compiler)},
        "referencePack": {"path": str(reference_root), "version": args.runtime_version,
                          "files": [{"name": path.name, "sha256": sha256(path)} for path in references]},
    }
    (output / "sourcehashes.json").write_text(json.dumps(source_record, indent=2) + "\n")
    assembly = output / "ComponentValidation.dll"
    response_file = output / "compile.rsp"
    options = ["/nostdlib+", "/target:exe", "/langversion:14.0", "/nullable:enable", "/optimize+",
               "/debug:portable", "/warnaserror+", "/deterministic+", f'/out:"{assembly}"']
    options.extend(f'/reference:"{path}"' for path in references)
    options.extend(f'"{path}"' for path in sources)
    response_file.write_text("\n".join(options) + "\n")
    runtimeconfig = {"runtimeOptions": {"tfm": framework, "framework": {
        "name": "Microsoft.NETCore.App", "version": args.runtime_version}, "rollForward": "Disable"}}
    assembly.with_suffix(".runtimeconfig.json").write_text(json.dumps(runtimeconfig, indent=2) + "\n")

    compile_result = run_logged([dotnet, compiler, "/noconfig", "@" + str(response_file)], output / "compile", 120, repository)
    execution = None
    if compile_result["exitCode"] == 0:
        execution = run_logged([dotnet, assembly, output / "case-results.json", args.expected_cases], output / "run", 120, repository)
    final = source_snapshot(sources, repository)
    passed = compile_result["exitCode"] == 0 and execution is not None and execution["exitCode"] == 0 and final == initial
    report = {
        "schemaVersion": 1,
        "validationKind": "restricted-source-component-harness",
        "stockTUnitExecution": False,
        "status": "PASS" if passed else "FAIL",
        "expectedCases": args.expected_cases,
        "compile": compile_result,
        "execution": execution,
        "sourceSnapshotUnchanged": final == initial,
        "fullRepositoryBuild": "NOT_RUN",
        "stockTUnit": "NOT_RUN",
        "generatedTcp": "NOT_RUN",
        "limitations": [
            "Direct source compilation omits project-reference/ABI/generator/package validation and analyzers.",
            "Discovery-only attribute stubs are not TUnit behavior; selected tests run sequentially.",
            "This harness supplies no allocation, performance, generated TCP, or full RPC qualification.",
        ],
        "finalSourceSnapshot": final,
    }
    (output / "validation-report.json").write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps({"status": report["status"], "expectedCases": args.expected_cases,
                      "compiled": compile_result["exitCode"] == 0,
                      "executionExitCode": execution["exitCode"] if execution else None,
                      "sourceSnapshotUnchanged": report["sourceSnapshotUnchanged"], "output": str(output)}))
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
