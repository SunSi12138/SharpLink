#!/usr/bin/env python3
"""Exchange RFC-518 wire fixtures between .NET 10 and 11 consumers of one package batch."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import tempfile

from package_inventory import TARGETS, consumer_config

ENG = Path(__file__).resolve().parent
TEST = ENG.parent / "test"
MATRIX = runpy.run_path(str(ENG / "verify-v5-matrix.py"))
CONSUMER = MATRIX["CONSUMER"]
TRIM = runpy.run_path(str(ENG / "run-packaged-trim-smoke.py"))
PEER = ("SharpLink.DynamicClient.Emit",)
STATIC = ("SharpLink.Core", "SharpLink.Serializer.SharpPack")
# The shared C# fixtures assert the bytes. Pin the schema-v1 physical kinds and
# fixture names separately so losing a nullable state cannot shorten the gate.
KINDS = {
    "aligned": 9, "aligned-null": 9, "fixed": 30, "fixed-null": 30,
    "optional-absent": 27, "optional-default": 27, "optional-empty": 27, "optional-value": 27,
    "uuid": 21, "guid": 29, "timestamp": 20, "datetime": 28, "minimum": 18, "maximum": 18,
    "utf8": 5, "utf16": 24, "strings": 25, "strings-empty": 25, "nested": 25,
    "bytes-empty": 6, "bytes": 6, "packed-map": 19, "framed-map": 26,
}

# Reviewed schema-v1 bytes from CodecVectorExchange.cs. Replay must reject
# uniform drift even if every runtime on both architectures agrees.
WIRE = {
    "aligned": "0100000007000000", "aligned-null": "0000000000000000",
    "fixed": "0107000000", "fixed-null": "0000000000",
    "optional-absent": "00", "optional-default": "01FFFFFFFF", "optional-empty": "0100000000",
    "optional-value": "010100000007000000",
    "uuid": "00112233445566778899AABBCCDDEEFF", "guid": "33221100554477668899AABBCCDDEEFF",
    "timestamp": "0100000000000000", "datetime": "0100000000000040",
    "minimum": "00000080", "maximum": "FFFFFF7F",
    "utf8": "F7FFFFFF0400000041E88CB6F09F8D8E", "utf16": "08000000410036833CD84EDF",
    "strings": "04040000000000000004000000FFFFFFFF06000000020000004100", "strings-empty": "01",
    "nested": "0304000000000000000C0000000200000000000080FFFFFF7F",
    "bytes-empty": "00000000", "bytes": "0300000000FF10",
    "packed-map": "02000000FEFFFFFF010000004B00000000FEFFFFFF010000006BFCFFFFFF01000000E88CB6",
    "framed-map": "0306000000020000007A00080000000100000007000000060000000200000061000400000000000000",
}


def publish(root, framework, role, rid, feed, version, env):
    project = root / framework / role
    project.mkdir(parents=True)
    print(f"Publishing {role} for {framework}/{rid}", flush=True)
    references = PEER if role == "peer" else STATIC
    items = "\n".join(f'    <PackageReference Include="{name}" Version="[{version}]" />' for name in references)
    (project / "Consumer.csproj").write_text(CONSUMER["PROJECT"].format(
        framework=framework, case=role.upper(), references=items))
    sources = [ENG / "v5-consumers/CodecPeer.cs", TEST / "Shared/CodecVectorChecks.cs"]
    if role == "peer":
        sources.append(TEST / "SharpLink.IntegrationTests/CodecVectorExchange.cs")
    else:
        sources.append(ENG / "v5-consumers/SingleServiceProbe.cs")
        sources.extend(TEST / "SharpLink.AotSmoke" / name for name in ("LayoutEcho.cs", "GlobalUsings.cs"))
    for source in sources:
        shutil.copyfile(source, project / source.name)

    flags = ["-p:Configuration=Release", "-r", rid, *TRIM["WARNINGS"]]
    if role == "nativeaot":
        flags.extend(["-p:SelfContained=true", "-p:PublishAot=true"])
    subprocess.run(["dotnet", "restore", "--configfile", root / "NuGet.config", "--no-http-cache", *flags],
                   check=True, cwd=project, env=env)
    assets = json.loads((project / "obj/project.assets.json").read_text())
    for target in (framework, f"{framework}/{rid}"):
        CONSUMER["verify_assets"](assets, target, references, version, feed, root / "packages")
    output = project / "published"
    subprocess.run(["dotnet", "publish", "--no-restore", "-o", output, *flags], check=True, cwd=project, env=env)
    if role == "nativeaot":
        if any(output.glob("*.dll")):
            raise ValueError(f"Unexpected managed output at {output}")
    else:
        MATRIX["verify_binaries"](output, framework, feed, version, references)
    return output / ("Consumer.exe" if rid.startswith("win-") else "Consumer")


def parse(log, peer, child, rid):
    parent_tag, child_tag, *lines = log.splitlines()
    architecture = rid.split("-")[-1].upper()
    suffix = f" ARCH={architecture} SCHEMA=1"
    descriptions = []
    for tag, framework in ((parent_tag, peer), (child_tag, child)):
        prefix = f"TFM=.NETCoreApp,Version=v{framework[3:]} OS="
        description = tag[len(prefix):-len(suffix)]
        if not (tag.startswith(prefix) and tag.upper().endswith(suffix) and description.strip()):
            raise ValueError(f"Unexpected runtime for {framework}/{rid}: {tag}")
        descriptions.append(description)
    # CodecVectorExchange validates the child's OSDescription against the parent at launch.
    if descriptions[0] != descriptions[1]:
        raise ValueError(f"Codec processes reported different operating systems: {descriptions}")
    rows = {}
    for line in lines:
        name, layout, wire = line.split()
        if (name not in KINDS or name in rows or layout != f"layout={256 + KINDS[name]}" or
                not re.fullmatch(r"(?:[0-9A-F]{2})+", wire)):
            raise ValueError(f"Unexpected codec vector: {line}")
        if wire != WIRE[name]:
            raise ValueError(f"Wire drift in {name}: {wire}")
        rows[name] = dict(layout=int(layout[7:]), wire=wire)
    if rows.keys() != KINDS.keys():
        raise ValueError(f"Missing codec vectors: {sorted(KINDS.keys() - rows.keys())}")
    return dict(peer=parent_tag, child=child_tag, vectors=rows)


def single_service(line, framework, runtime):
    *counts, control = line.split()
    reads, prepared, executed, calls, control_reads = map(int, counts)
    if ((reads, prepared, executed, calls) != (0, 1, 1, 1) or
            (runtime == "jit" and (control != "Created" or control_reads <= 0)) or
            (runtime == "nativeaot" and (control != "PlatformNotSupported" or control_reads != 0))):
        raise ValueError(f"Unexpected {framework} {runtime} single service observations: {line}")
    return dict(framework=framework, runtime=runtime, groupReads=reads, stubPrepared=prepared,
                stubExecuted=executed, instanceCalls=calls, assemblyControl=control, controlReads=control_reads)


def diagnostic(value):
    # TimeoutExpired may carry bytes even in text mode.
    return value.decode("utf-8", "replace") if isinstance(value, bytes) else value or ""


def exchange(binaries, rid, results=None):
    if results is None:
        results = []
    reference = None
    failures = []
    for peer in TARGETS:
        for child in TARGETS:
            for mode in ("jit", "nativeaot"):
                command = [binaries[peer, "peer"], peer, "jit", binaries[child, mode], child, mode]
                row = dict(peerFramework=peer, childFramework=child, staticRuntime=mode, status="failed")
                results.append(row)
                stdout = stderr = ""
                try:
                    process = subprocess.run(command, text=True, encoding="utf-8", timeout=70,
                                             capture_output=True, check=True)
                    stdout, stderr = process.stdout, process.stderr
                    row.update(parse(stdout, peer, child, rid))
                    if reference is None:
                        reference = row["vectors"]
                    for name, vector in row["vectors"].items():
                        if vector != reference[name]:
                            raise ValueError(f"Wire drift in {name}: {vector}")
                    row["status"] = "passed"
                except (subprocess.SubprocessError, OSError, ValueError) as error:
                    row.update(error=str(error), stdout=diagnostic(getattr(error, "output", stdout)),
                               stderr=diagnostic(getattr(error, "stderr", stderr)))
                    failures.append(f"{peer} vs {child} {mode}: {error}")
    if failures:
        raise ValueError("\n".join(failures))
    return results


def collect(feed, evidence):
    rid = TRIM["native_rid"]()
    version = json.loads((ENG / "release-versions.json").read_text())["release"]
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ENG, text=True).strip()
    packages = {}
    evidence.update(commit=commit, rid=rid, packages=packages, run=os.getenv("GITHUB_RUN_ID"),
                    attempt=os.getenv("GITHUB_RUN_ATTEMPT"))
    feed = feed.resolve(strict=True)
    for name in sorted(CONSUMER["closure"](PEER + STATIC)):
        path = feed / f"{name}.{version}.nupkg"
        if MATRIX["METADATA"](path, name) != (name, version, commit):
            raise ValueError(f"Unexpected package identity: {path}")
        packages[path.name] = hashlib.sha256(path.read_bytes()).hexdigest()
    with tempfile.TemporaryDirectory(prefix="sharplink-codecs-") as temporary:
        root = Path(temporary)
        shutil.copyfile(ENG.parent / "global.json", root / "global.json")
        consumer_config(feed).write(root / "NuGet.config", encoding="utf-8")
        env = {**os.environ, "NUGET_PACKAGES": str(root / "packages")}
        evidence["projections"] = {target: CONSUMER["check_projections"](root, target, feed, version, env)
                                   for target in TARGETS}
        if len(set(evidence["projections"].values())) != 1:
            raise ValueError("Packaged method signatures differ across target frameworks")
        binaries = {(framework, role): publish(root, framework, role, rid, feed, version, env)
                    for framework in TARGETS for role in ("peer", "jit", "nativeaot")}
        exchange(binaries, rid, evidence["results"])
        evidence["singleService"] = []
        for framework in TARGETS:
            for runtime in ("jit", "nativeaot"):
                binary = binaries[framework, runtime]
                line = subprocess.check_output([binary, framework, runtime, "--single-service"], timeout=30, text=True)
                evidence["singleService"].append(single_service(line, framework, runtime))
    if any(hashlib.sha256((feed / name).read_bytes()).hexdigest() != digest for name, digest in packages.items()):
        raise ValueError("The package batch changed during execution")


def verify(feed, output):
    evidence = dict(status="failed", peerBackends=["interpreted", "emit"], results=[])
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open("x", encoding="utf-8") as file:
        try:
            collect(feed, evidence)
            evidence["status"] = "passed"
        except Exception as error:
            evidence["error"] = str(error)
            raise
        finally:
            json.dump(evidence, file, indent=2)
            file.write("\n")
    print(f"Verified {len(evidence['results'])} exchanges of {len(KINDS)} codec vectors on {evidence['rid']}: {output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    verify(**vars(parser.parse_args()))
