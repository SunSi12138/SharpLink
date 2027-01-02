#!/usr/bin/env python3
"""Publish three NuGet-only Node applications and record cold TCP calls and footprint."""

import argparse
import asyncio
import json
import math
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import tempfile
import time

from package_inventory import TARGETS, consumer_config, is_product

ENG = Path(__file__).resolve().parent
CONSUMER = runpy.run_path(str(ENG / "verify-v5-consumers.py"))
TRIM = runpy.run_path(str(ENG / "run-packaged-trim-smoke.py"))
METADATA = runpy.run_path(str(ENG / "verify-package-identities.py"))["metadata"]
ROLES = ("outbound", "inbound", "bidirectional")


async def call(listener, dialer):
    """Use separate processes so the pure dialer cannot root the listener implementation."""
    server = await asyncio.create_subprocess_exec(listener, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
    client = None
    try:
        port = int(await asyncio.wait_for(server.stdout.readline(), timeout=30))
        if not 0 < port <= 65535:
            raise ValueError("Invalid ephemeral port")
        client = await asyncio.create_subprocess_exec(dialer, str(port), stdout=asyncio.subprocess.PIPE)
        output, _ = await asyncio.wait_for(client.communicate(), timeout=45)
        if client.returncode:
            raise RuntimeError(f"{dialer} failed ({client.returncode})")
        received, _ = await asyncio.wait_for(server.communicate(b"done\n"), timeout=15)
        if server.returncode:
            raise RuntimeError(f"{listener} failed ({server.returncode})")
        micros, resident = output.split()
        first, sender, receiver = float(micros), int(resident), int(received)
        if not math.isfinite(first) or min(first, sender, receiver) <= 0:
            raise ValueError("Invalid first-call time or working set")
        return {"firstRoundTripUs": first, "dialerWorkingSetBytes": sender, "listenerWorkingSetBytes": receiver}
    finally:
        for process in (client, server):
            if process and process.returncode is None:
                process.kill()
                await process.wait()


def publish(root, role, framework, aot, rid, feed, version, env):
    project = root / ("aot" if aot else "untrimmed") / role
    project.mkdir(parents=True)
    definition = CONSUMER["PROJECT"].format(framework=framework, case=role.upper(),
        references=f'    <PackageReference Include="SharpLink.Core" Version="[{version}]" />')
    (project / "Consumer.csproj").write_text(definition)
    shutil.copyfile(ENG / "v5-consumers/Roles.cs", project / "Program.cs")
    output = project / "published"
    flags = ["-r", rid, "-p:Configuration=Release", "-p:SelfContained=true",
             f"-p:PublishAot={str(aot).lower()}", f"-p:PublishTrimmed={str(aot).lower()}", *TRIM["WARNINGS"]]
    subprocess.run(["dotnet", "restore", "--configfile", root / "NuGet.config", "--no-http-cache", *flags],
                   cwd=project, env=env, check=True)
    assets = json.loads((project / "obj/project.assets.json").read_text())
    for target in (framework, f"{framework}/{rid}"):
        CONSUMER["verify_assets"](assets, target, ("SharpLink.Core",), version, feed, root / "packages")
    subprocess.run(["dotnet", "publish", "--no-restore", "-o", output, *flags],
                   cwd=project, env=env, check=True)
    binary = output / ("Consumer.exe" if rid.startswith("win-") else "Consumer")
    if not binary.is_file() or (output / "Consumer.dll").exists() == aot:
        raise ValueError(f"Unexpected publish layout at {output}")
    files = {path.relative_to(output).as_posix(): path.stat().st_size for path in output.rglob("*")
             if path.is_file() and path.suffix not in (".dbg", ".pdb")
             and not any(p.endswith(".dSYM") for p in path.parts)}
    managed = {path: TRIM["digest"](output / path).hex() for path in files
               if path == "Consumer.dll" or (path.lower().endswith(".dll") and is_product(Path(path).stem))}
    graph = {name: spec.get("dependencies", {}) for name, spec in assets["targets"][f"{framework}/{rid}"].items()}
    return binary, {"deployedBytesExcludingSymbols": sum(files.values()), "files": files, "dependencies": graph,
                    "managedSha256": managed, "executableSha256": TRIM["digest"](binary).hex()}


def measure(feed, version, framework, output):
    started = time.time_ns() // 1_000_000
    rid = TRIM["native_rid"]()
    feed = feed.resolve(strict=True)
    packages = {}
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    for name in sorted(CONSUMER["closure"](("SharpLink.Core",))):
        path = feed / f"{name}.{version}.nupkg"
        if METADATA(path, name) != (name, version, commit):
            raise ValueError(f"Package does not match the checked-out commit: {path}")
        packages[path.name] = {"bytes": path.stat().st_size, "sha256": TRIM["digest"](path).hex()}
    evidence = {"commit": commit, "version": version, "framework": framework, "rid": rid, "packages": packages,
                "sdk": subprocess.check_output(["dotnet", "--version"], text=True, cwd=ENG).strip()}
    with tempfile.TemporaryDirectory(prefix="sharplink-footprint-") as temporary:
        root = Path(temporary)
        shutil.copyfile(ENG.parent / "global.json", root / "global.json")
        consumer_config(feed).write(root / "NuGet.config", encoding="utf-8")
        env = {**os.environ, "NUGET_PACKAGES": str(root / "packages")}
        for mode in ("untrimmed", "aot"):
            binaries, results = {}, {}
            for role in ROLES:
                binaries[role], results[role] = publish(root, role, framework, mode == "aot", rid, feed, version, env)
            evidence[mode] = {"applications": results,
                              "forwardUnary": asyncio.run(call(binaries["inbound"], binaries["outbound"])),
                              "withCallback": asyncio.run(call(binaries["bidirectional"], binaries["bidirectional"]))}
    if any(TRIM["digest"](feed / name).hex() != record["sha256"] for name, record in packages.items()):
        raise ValueError("The package batch changed during measurement")
    evidence.update(run=os.environ.get("GITHUB_RUN_ID"), attempt=os.environ.get("GITHUB_RUN_ATTEMPT"),
                    startedMs=started, completedMs=time.time_ns() // 1_000_000)
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open("x", encoding="utf-8") as file:
        json.dump(evidence, file, indent=2)
        file.write("\n")
    print(f"Measured packaged {framework} Node applications: {output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--framework", required=True, choices=TARGETS)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--version", default=json.loads((ENG / "release-versions.json").read_text())["release"])
    options = parser.parse_args()
    measure(options.feed, options.version, options.framework, options.output)
