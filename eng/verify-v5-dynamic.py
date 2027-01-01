#!/usr/bin/env python3
"""Compare Node proxies, NativeAOT interpretation and JIT Emit on an authenticated local pipe."""

import argparse
import asyncio
import hashlib
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import tempfile
import uuid

from package_inventory import TARGETS, consumer_config

ENG = Path(__file__).resolve().parent
MATRIX = runpy.run_path(str(ENG / "verify-v5-matrix.py"))
CONSUMER = MATRIX["CONSUMER"]
TRIM = runpy.run_path(str(ENG / "run-packaged-trim-smoke.py"))
METADATA = MATRIX["METADATA"]
REFERENCE = "茶 29 6,7,-2,-1"
ROLES = {"host": "SharpLink.Core", "emitted": "SharpLink.DynamicClient.Emit", "aot": "SharpLink.DynamicClient"}
TIMINGS = ("discovery", "create", "prepare", "plan", "bindMethods", "coldUnary")
WARMUP, CALLS = 100, 100


def publish(root, role, framework, rid, feed, version, env):
    project = root / role
    project.mkdir()
    package = ROLES[role]
    definition = CONSUMER["PROJECT"].format(framework=framework, case=role.upper(),
        references=f'    <PackageReference Include="{package}" Version="[{version}]" />')
    (project / "Consumer.csproj").write_text(definition)
    source = "DynamicHost.cs" if role == "host" else "DynamicPeer.cs"
    shutil.copyfile(ENG / "v5-consumers" / source, project / "Program.cs")
    output = project / "published"
    flags = ["-p:Configuration=Release", "-r", rid, *TRIM["WARNINGS"]]
    if role == "aot":
        flags.extend(["-p:SelfContained=true", "-p:PublishAot=true"])
    subprocess.run(["dotnet", "restore", "--configfile", root / "NuGet.config", "--no-http-cache", *flags],
                   cwd=project, env=env, check=True)
    assets = json.loads((project / "obj/project.assets.json").read_text())
    for target in (framework, f"{framework}/{rid}"):
        CONSUMER["verify_assets"](assets, target, (package,), version, feed, root / "packages")
    subprocess.run(["dotnet", "publish", "--no-restore", "-o", output, *flags],
                   cwd=project, env=env, check=True)
    binary = output / ("Consumer.exe" if rid.startswith("win-") else "Consumer")
    if not binary.is_file() or (role == "aot" and any(output.glob("*.dll"))):
        raise ValueError(f"Unexpected publish layout at {output}")
    if role != "aot":
        MATRIX["verify_binaries"](output, framework, feed, version, (package,))
    return binary


def projection(line):
    contract, method, signature, unweighted, weighted = map(int, line.split())
    if (not all(-2**63 <= n < 2**63 for n in (contract, method)) or
            not 0 < signature < 2**64 or (unweighted, weighted) != (73, 64)):
        raise ValueError(f"Invalid Merge projection: {line}")
    # Keep the 64-bit identities exact even in JSON tools backed by doubles.
    return dict(contractId=str(contract), methodId=str(method), signatureHash=str(signature),
                unweighted=unweighted, weighted=weighted)


async def exercise(binaries):
    pipe = "sl-dynamic-" + uuid.uuid4().hex
    host = await asyncio.create_subprocess_exec(binaries["host"], pipe, stdin=asyncio.subprocess.PIPE,
                                                 stdout=asyncio.subprocess.PIPE)
    results = {}
    runtimes = {}
    peer = None
    try:
        expected = (await asyncio.wait_for(host.stdout.readline(), timeout=25)).decode().strip()
        if expected != REFERENCE:
            raise ValueError(f"Incorrect static output: {expected}")
        reference = projection((await asyncio.wait_for(host.stdout.readline(), timeout=25)).decode())
        for role in ("emitted", "aot"):
            peer = await asyncio.create_subprocess_exec(binaries[role], pipe, stdout=asyncio.subprocess.PIPE)
            data, _ = await asyncio.wait_for(peer.communicate(), timeout=50)
            if peer.returncode:
                raise RuntimeError(f"{role} exited with {peer.returncode}")
            result, merge, elapsed, latencies, runtimes[role] = data.decode().splitlines()
            observed = projection(merge)
            if observed != reference:
                raise ValueError(f"{role} disagrees with the generated Merge manifest: {observed}")
            if result != expected:
                raise ValueError(f"{role} disagrees with the static proxy: {result}")
            results[role] = {"result": result, "merge": observed, **measurements(role, elapsed, latencies)}
        counts, _ = await asyncio.wait_for(host.communicate(b"done\n"), timeout=15)
        if host.returncode:
            raise RuntimeError(f"Host exited with {host.returncode}")
        counts, runtimes["host"] = counts.decode().splitlines()
        return {"static": expected, "merge": reference, "dispatches": dispatches(counts),
                "runtimes": runtimes, **results}
    finally:
        for process in (peer, host):
            if process and process.returncode is None:
                process.kill()
                await process.wait()


def measurements(role, elapsed, latencies):
    backend, *fields = elapsed.split()
    frequency, *stages, warmup, batch = map(int, fields)
    ticks = dict(zip(TIMINGS, stages, strict=True))
    samples = list(map(int, latencies.split()))
    if (backend != {"emitted": "Emit", "aot": "Interpreted"}[role] or
            warmup != WARMUP or len(samples) != CALLS or
            any(not 0 < n < 2**63 for n in (frequency, *stages, batch, *samples)) or
            sum(samples) > batch):
        raise ValueError(f"Invalid {role} ProductAsync timings: {elapsed}")
    # Derive the original microsecond fields from the same clock as the raw
    # serial samples. The batch includes the loop and timestamp overhead.
    timings = {stage + "Us": value * 1_000_000 / frequency for stage, value in ticks.items()}
    return dict(backend=backend, method="ProductAsync", warmup=warmup, calls=len(samples),
                frequencyHz=frequency, ticks=dict(**ticks, batch=batch, latencies=samples),
                meanUnaryUs=batch * 1_000_000 / frequency / len(samples), **timings)


def dispatches(line):
    counts = dict(zip(("ProductAsync", "SumAsync", "JoinAsync", "Merge"), map(int, line.split()), strict=True))
    # One static call and the cold, warmup and timed calls of each dynamic peer.
    if counts != dict(ProductAsync=1 + 2 * (1 + WARMUP + CALLS), SumAsync=3, JoinAsync=3, Merge=6):
        raise ValueError(f"Unexpected invocation counts: {counts}")
    return counts


def validate_results(results, framework, rid):
    """Rebuild both peer summaries and compare each observation with the static host."""
    def fields(row, keys):
        return " ".join(str(row[key]) for key in keys)

    try:
        merge = projection(fields(results["merge"], ("contractId", "methodId", "signatureHash", "unweighted", "weighted")))
        counts = dispatches(fields(results["dispatches"], ("ProductAsync", "SumAsync", "JoinAsync", "Merge")))
        runtimes = {role: f"{framework} {rid} {'nativeaot' if role == 'aot' else 'jit'}" for role in ROLES}
        expected = dict(static=REFERENCE, merge=merge, dispatches=counts, runtimes=runtimes)
        for role in ("emitted", "aot"):
            peer = results[role]
            ticks = peer["ticks"]
            elapsed = f'{peer["backend"]} {peer["frequencyHz"]} {fields(ticks, TIMINGS)} {peer["warmup"]} {ticks["batch"]}'
            timing = measurements(role, elapsed, " ".join(map(str, ticks["latencies"])))
            expected[role] = dict(result=REFERENCE, merge=merge, **timing)
        if not MATRIX["exact"](results, expected):
            raise ValueError("Dynamic results, runtimes or timing summaries differ from observations")
        return merge
    except (KeyError, TypeError, AttributeError, OverflowError) as error:
        raise ValueError("Malformed dynamic results") from error


def verify(feed, framework, output):
    rid = TRIM["native_rid"]()
    version = json.loads((ENG / "release-versions.json").read_text())["release"]
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ENG, text=True).strip()
    feed = feed.resolve(strict=True)
    packages = {}
    for name in sorted(CONSUMER["closure"](ROLES.values())):
        path = feed / f"{name}.{version}.nupkg"
        if METADATA(path, name) != (name, version, commit):
            raise ValueError(f"Unexpected package identity: {path}")
        packages[path.name] = hashlib.sha256(path.read_bytes()).hexdigest()
    with tempfile.TemporaryDirectory(prefix="sharplink-dynamic-") as temporary:
        root = Path(temporary)
        shutil.copyfile(ENG.parent / "global.json", root / "global.json")
        consumer_config(feed).write(root / "NuGet.config", encoding="utf-8")
        env = {**os.environ, "NUGET_PACKAGES": str(root / "packages")}
        binaries = {role: publish(root, role, framework, rid, feed, version, env) for role in ROLES}
        results = asyncio.run(exercise(binaries))
    if any(hashlib.sha256((feed / name).read_bytes()).hexdigest() != digest for name, digest in packages.items()):
        raise ValueError("The package batch changed during execution")
    validate_results(results, framework, rid)
    evidence = dict(commit=commit, framework=framework, rid=rid, packages=packages, results=results,
                    run=os.getenv("GITHUB_RUN_ID"), attempt=os.getenv("GITHUB_RUN_ATTEMPT"))
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open("x", encoding="utf-8") as file:
        json.dump(evidence, file, indent=2)
        file.write("\n")
    print(f"Verified static, interpreted AOT and emitted calls over a named pipe: {output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--framework", required=True, choices=TARGETS)
    parser.add_argument("--output", type=Path, required=True)
    options = parser.parse_args()
    verify(options.feed, options.framework, options.output)
