#!/usr/bin/env python3
"""Reproduce the original generation-zero Prepare failure, then qualify a test-only readiness barrier."""
import argparse
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
V4 = "1d58afae9833a131107c15b112c7dd4662f14557"
BASE = "d42cd5f499b76baf0c6a026e3c46df35db21d15f"
V4_DIR = HERE.parent / "c03-tcp-lifetime-read"
SPEC = importlib.util.spec_from_file_location("frozen_v4_driver", V4_DIR / "run.py")
v4 = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(v4)
git, digest = v4.git, v4.digest
FIXTURE = Path("test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.NStudyUnaryResultLifetime.cs")
ORIGINAL = "1d2800c2b931035c37d28f998319add7d4fa605e"
CONTROL = "8675d66f3ed26eabc853067005a8fb727e071166"
REPAIRED = "56abb9fde313c605d99f86357b7d40fe18f7c438"
METHODS = {
    "awaited": "NStudyAwaitedUnaryDoesNotKeepTheCollectibleResultAssembly",
    "intercepted": "NStudyInterceptedUnaryDoesNotKeepTheCollectibleResultAssembly",
}
TRANSPORTS = ("tcp", "shared-memory")
FAILURE = "Remote contract manifest does not advertise RPC contract 'SharpLink.CodecPublicationDrainProvider.IDrainService' (-6772998708339203566)."
GENERATION = "remote manifest generation=0."
PREPARE_LINE = "            await proxy.PrepareAsync(ct);\n"
REPAIR_LINES = """            // Registration publishes the new server manifest asynchronously. Wait
            // for this contract's exact wire identity before attempting Bind.
            await harness.Client.WaitForRemoteContractAsync(proxy.ContractId,
                GetDynamicModule(harness.Client, assembly).Manifest.RpcAssemblyHash, ct);
"""


def inspect_test(log, code, mode, method):
    clean = re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", log)
    counts = {}
    for key in ("total", "failed", "succeeded", "skipped"):
        matches = re.findall(r"\b" + key + r":\s*(\d+)\b", clean)
        if not matches:
            raise RuntimeError("missing test census: " + key)
        counts[key] = int(matches[-1])
    old = mode == "old"
    expected = dict(total=2, failed=2 if old else 0, succeeded=0 if old else 2, skipped=0)
    if counts != expected or code != (2 if old else 0):
        raise RuntimeError(f"unexpected {mode}/{method} result: exit={code}, counts={counts}")
    if old:
        for transport in TRANSPORTS:
            if f"failed {method}({transport})" not in clean:
                raise RuntimeError("missing exact old negative test name: " + transport)
        if clean.count(FAILURE) < 2 or clean.count(GENERATION) < 2:
            raise RuntimeError("old control did not reproduce the original manifest failure twice")
    return counts, clean


def inspect_receipts(directory, mode, logs):
    expected_names = {f"{t}-{k}.json" for t in TRANSPORTS for k in METHODS}
    if {p.name for p in directory.iterdir()} != expected_names:
        raise RuntimeError("missing or unexpected per-test manifest witnesses")
    rows = []
    old = mode == "old"
    for kind in METHODS:
        for transport in TRANSPORTS:
            path = directory / f"{transport}-{kind}.json"
            row = json.loads(path.read_text())
            expected = dict(transport=transport, intercept=kind == "intercepted",
                            mode=mode, sameSession=True, bindOperations=0 if old else 1,
                            broadcastEntered=True, broadcastReleased=not old,
                            oldManifestRejected=old, exactManifestWaitObserved=not old,
                            collectibleReleased=not old)
            if any(row.get(key) != value for key, value in expected.items()):
                raise RuntimeError(f"invalid manifest receipt {path.name}: {row}")
            if not isinstance(row.get("session"), str) or not row["session"]:
                raise RuntimeError("missing physical Session identity")
            failure = row.get("failure")
            if old:
                if (row.get("preparedCount") != 0 or not isinstance(failure, str)
                        or FAILURE not in failure or GENERATION not in failure
                        or f"session='{row['session']}'" not in failure
                        or failure not in logs[kind]):
                    raise RuntimeError("old receipt does not match logged generation-zero failure before Bind")
            elif failure is not None:
                raise RuntimeError("successful control contains a failure")
            rows.append(row)
    if len({r["session"] for r in rows}) != 4:
        raise RuntimeError("expected four independent physical Sessions")
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--arm", choices=("dev", "v4"), required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if v4.BASE != BASE or git(root, "status", "--porcelain") or git(root, "merge-base", V4, head) != V4:
        raise RuntimeError("expected clean evidence branch from the frozen V4 experiment")
    for path in ("src", "test", "Directory.Build.props", "Directory.Packages.props",
                 "global.json", "eng/perf/c03-tcp-lifetime-read",
                 "eng/perf/c03-callstate-pool-contended-retry"):
        expected = V4 if path.startswith("eng/") else BASE
        if git(root, "rev-parse", f"{head}:{path}") != git(root, "rev-parse", f"{expected}:{path}"):
            raise RuntimeError("frozen source drift: " + path)
    for name, expected in (("fixture-control.cs", CONTROL), ("fixture-repaired.cs", REPAIRED)):
        if git(root, "hash-object", str(HERE / name)) != expected:
            raise RuntimeError("fixture witness drift: " + name)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    receipt = {"arm": args.arm, "baseline": BASE, "v4": V4, "evidence": head,
               "originalFixtureBlob": ORIGINAL, "controlFixtureBlob": CONTROL,
               "repairedFixtureBlob": REPAIRED, "status": "INCOMPLETE",
               "runs": [], "witnesses": {}}
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1",
               TESTINGPLATFORM_TELEMETRY_OPTOUT="1", TUNIT_MAX_PARALLEL_TESTS="8")

    def save():
        (out / "summary.json").write_text(json.dumps(receipt, indent=2) + "\n")

    def execute(command, work, name, stage_env, expected=0):
        log = out / (name + ".log")
        with log.open("w") as stream:
            result = subprocess.run(command, cwd=work, env=stage_env, stdout=stream,
                                    stderr=subprocess.STDOUT, timeout=900, check=False)
        row = {"name": name, "exitCode": result.returncode, "logSha256": digest(log)}
        receipt["runs"].append(row)
        save()
        if result.returncode != expected:
            print(log.read_text(errors="replace")[-24000:], flush=True)
            raise RuntimeError(f"{name} exit {result.returncode}, expected {expected}")
        return row, log.read_text(errors="replace")

    save()
    try:
        with tempfile.TemporaryDirectory(prefix="c03-manifest-barrier-") as tmp:
            work = Path(tmp) / args.arm
            try:
                subprocess.run(["git", "worktree", "add", "--detach", str(work), BASE], cwd=root, check=True)
                if git(work, "hash-object", FIXTURE.as_posix()) != ORIGINAL:
                    raise RuntimeError("original lifetime fixture drift")
                original = (work / FIXTURE).read_text()
                if original.count(PREPARE_LINE) != 1:
                    raise RuntimeError("ambiguous original Prepare line")
                if original.replace(PREPARE_LINE, REPAIR_LINES + PREPARE_LINE) != (HERE / "fixture-repaired.cs").read_text():
                    raise RuntimeError("minimal repair must only insert the exact manifest wait")
                paths = set()
                if args.arm == "v4":
                    v4.candidate(work)
                    paths.update(v4.PRODUCT)
                v4.check_paths(work, paths)
                receipt["productInputs"] = {str(p): digest(work / p)
                    for p in v4.PRODUCT if (work / p).is_file()}
                receipt["productPatchSha256"] = None
                patch = out / "product.diff"
                patch.write_text(git(work, "diff", "--", "src") + "\n")
                receipt["productPatchSha256"] = digest(patch)
                execute(["dotnet", "--info"], work, "runtime", env)
                for fixture, modes in (("fixture-control.cs", ("old", "repaired")),
                                       ("fixture-repaired.cs", ("plain-repair",))):
                    (work / FIXTURE).write_bytes((HERE / fixture).read_bytes())
                    v4.check_paths(work, paths | {FIXTURE})
                    (out / (fixture + ".diff")).write_text(git(work, "diff", "--", FIXTURE.as_posix()) + "\n")
                    execute(["dotnet", "build", v4.INTEGRATION, "-c", "Release", "-m:1",
                             "/nodeReuse:false"], work, "build-" + fixture, env)
                    bin_dir = work / "test/SharpLink.IntegrationTests/bin/Release/net10.0"
                    binaries = ("SharpLink.Runtime.dll", "SharpLink.Client.dll",
                                "SharpLink.Server.dll", "SharpLink.IntegrationTests.dll")
                    hashes = {name: digest(bin_dir / name) for name in binaries}
                    receipt.setdefault("binaries", {})[fixture] = hashes
                    for mode in modes:
                        stage_env = dict(env)
                        witnesses = out / mode
                        witnesses.mkdir()
                        stage_env.update(C03_MANIFEST_MODE=mode, C03_MANIFEST_RECEIPTS=str(witnesses))
                        logs = {}
                        for kind, method in METHODS.items():
                            if {name: digest(bin_dir / name) for name in binaries} != hashes:
                                raise RuntimeError("compiled control binary changed between runs")
                            command = ["dotnet", "run", "--project", v4.INTEGRATION,
                                       "-c", "Release", "--no-build", "--",
                                       "--treenode-filter", f"/*/*/RuntimeAssemblyIntegrationTests/{method}"]
                            row, log = execute(command, work, mode + "-" + kind, stage_env,
                                               expected=2 if mode == "old" else 0)
                            try:
                                row["counts"], logs[kind] = inspect_test(log, row["exitCode"], mode, method)
                            except Exception:
                                print(log[-24000:], flush=True)
                                raise
                            save()
                            print("ManifestTest", json.dumps(row), flush=True)
                        if mode != "plain-repair":
                            receipt["witnesses"][mode] = inspect_receipts(witnesses, mode, logs)
                        elif list(witnesses.iterdir()):
                            raise RuntimeError("plain repair unexpectedly produced diagnostic receipts")
                        save()
                if {str(p): digest(work / p) for p in v4.PRODUCT if (work / p).is_file()} != receipt["productInputs"]:
                    raise RuntimeError("product changed during fixture controls")
            finally:
                if work.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(work)], cwd=root, check=False)
        receipt["status"] = "MANIFEST_RACE_REPRODUCED_AND_REPAIR_SUPPORTED"
        save()
        print("ManifestBarrier", json.dumps(receipt), flush=True)
        return 0
    except Exception as error:
        receipt["status"] = "FAILED_OR_INCONCLUSIVE"
        receipt["error"] = repr(error)
        save()
        print("ManifestBarrier", json.dumps(receipt), flush=True)
        raise


if __name__ == "__main__":
    raise SystemExit(main())
