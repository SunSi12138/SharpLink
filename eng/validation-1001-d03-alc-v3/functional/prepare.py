#!/usr/bin/env python3
"""Controlled D03 generated-only experiment. No benchmark runs during prepare."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess

HOME = Path(__file__).resolve().parent
FILES = ["D03Decode.csproj", "Program.cs"]
PLAN = json.loads((HOME.parent / "plan.json").read_text())
PROFILES = PLAN["chunkSizes"]


def run(args, **kwargs):
    deadline = PLAN["buildTimeoutSeconds"]
    if type(deadline) is not int or not 0 < deadline <= 300:
        raise RuntimeError("Invalid bounded build timeout.")
    return subprocess.run(["timeout", "--kill-after=10s", f"{deadline}s", *map(str, args)],
                          timeout=deadline + 15, check=True, **kwargs)


def get(args, **kwargs):
    return subprocess.check_output([str(a) for a in args], timeout=30, text=True, **kwargs).strip()


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def identities():
    return {str((HOME / name).relative_to(HOME.parent)): sha(HOME / name) for name in [*FILES, "prepare.py"]}


def read(path):
    return json.loads(path.read_text())


def write(path, value):
    with path.open("x") as stream:
        json.dump(value, stream, indent=2, sort_keys=True)
        stream.write("\n")


def append(path, value):
    with path.open("a") as stream:
        stream.write(json.dumps(value, sort_keys=True) + "\n")


def sdk_metadata(dotnet, directory):
    sdk = get([dotnet, "--version"], cwd=directory)
    if sdk != PLAN["sdk"]:
        raise RuntimeError(f"Expected SDK {PLAN['sdk']}, got {sdk}.")
    return get([dotnet, "--info"], cwd=directory)


def arm_path(work, arm):
    return work / arm / "bin" / "D03Decode.dll"


def execute(dotnet, work, arm, *params, cpu=None):
    env = dict(os.environ)
    for key in tuple(env):
        folded = key.casefold()
        if folded.startswith("complus_") or folded.startswith("coreclr_") or folded.startswith("dotnet_"):
            if folded not in {"dotnet_cli_home", "dotnet_cli_telemetry_optout"}:
                del env[key]
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    prefix = [] if cpu is None else ["taskset", "-c", cpu]
    return get([*prefix, dotnet, arm_path(work, arm), *params], env=env, cwd=work)


def prepare(repo, work, dotnet):
    base, candidate = PLAN["base"], PLAN["candidate"]
    if get(["git", "-C", repo, "rev-parse", f"{candidate}^{{tree}}"]) != PLAN["productTree"]:
        raise RuntimeError("Wrong exact clean candidate tree.")
    changed = get(["git", "-C", repo, "diff", "--name-only", base, candidate, "--", "src"]).splitlines()
    if changed != ["src/SharpLink.Generator/RpcGenerator.CollectionCodecEmitter.cs"]:
        raise RuntimeError(f"Unexpected production difference: {changed}")
    if work.exists():
        raise ValueError("Preparation requires a new work directory.")
    work.mkdir(parents=True)
    artifacts = {}
    sdk = {}
    runtime = {}
    for arm in ("base", "candidate"):
        ref = PLAN[arm]
        if get(["git", "-C", repo, "rev-parse", f"{ref}^{{commit}}"]) != ref:
            raise RuntimeError(f"Unexpected source commit for {arm}.")
        side = work / arm
        source = side / "source"
        source.mkdir(parents=True)
        archive = side / "source.tar"
        run(["git", "-C", repo, "archive", "--format=tar", "-o", archive, ref])
        run(["tar", "-xf", archive, "-C", source])
        sdk[arm] = sdk_metadata(dotnet, source)
        harness = side / "harness"
        harness.mkdir()
        for name in FILES:
            shutil.copy2(HOME / name, harness / name)
        log = side / "build.log"
        with log.open("w") as stream:
            run([dotnet, "build", harness / FILES[0], "-c", "Release", "-m:1", "-nodeReuse:false",
                 "-p:NuGetAudit=true", "-p:NuGetAuditMode=all", "-p:UseSharedCompilation=false",
                 f"-p:PathMap={side}=/_/d03", f"-p:SharpLinkTree={source}", "-o", side / "bin"], cwd=source,
                stdout=stream, stderr=subprocess.STDOUT)
        execute(dotnet, work, arm, "emit", side / "wire")
        meta = json.loads(execute(dotnet, work, arm, "check", side / "wire"))
        if meta["runtime"] != PLAN["runtime"]:
            raise RuntimeError(f"Wrong runtime: {meta['runtime']}")
        runtime[arm] = meta
        artifacts[arm] = {
            path.name: sha(path)
            for path in sorted((side / "bin").iterdir())
            if path.is_file() and path.name.endswith((".dll", ".runtimeconfig.json", ".deps.json"))
        }
    if runtime["base"] != runtime["candidate"]:
        raise RuntimeError(f"Runtime/fixture mismatch: {runtime}")
    for shared in ("SharpLink.Abstractions.dll", "SharpLink.Runtime.dll", "SharpLink.Sdk.dll",
                   "D03Decode.runtimeconfig.json"):
        if artifacts["base"][shared] != artifacts["candidate"][shared]:
            raise RuntimeError(f"Unexpected difference in shared library or runtime defaults: {shared}.")
    directory = work / "wire"
    directory.mkdir()
    for name in PROFILES:
        filename = name + ".bin"
        baseline = work / "base" / "wire" / filename
        candidate = work / "candidate" / "wire" / filename
        if baseline.read_bytes() != candidate.read_bytes():
            raise RuntimeError(f"Wire fixture differs: {name}")
        shutil.copy2(baseline, directory / filename)
    for arm in ("base", "candidate"):
        execute(dotnet, work, arm, "check", directory)
    write(work / "manifest.json", {
        "sourceCommits": {arm: PLAN[arm] for arm in artifacts},
        "binaries": artifacts,
        "payloads": {p.name: sha(p) for p in directory.iterdir()},
        "harness": identities(), "sdk": sdk, "runtime": runtime,
        "dotnet": {"path": str(dotnet), "sha256": sha(dotnet)},
    })


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for name in ("dotnet", "repo", "work"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    a = parser.parse_args()
    prepare(a.repo.resolve(strict=True), a.work.resolve(), a.dotnet.resolve(strict=True))
