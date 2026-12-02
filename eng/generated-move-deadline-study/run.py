#!/usr/bin/env python3
"""Compile exact-ref source snapshots and run a small allocation attribution study.

This does not build the repository or replace its normal gates. The Roslyn path
is useful in constrained executors where NuGet/MSBuild cannot initialize.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess


ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
COMMON = (
    "src/SharpLink.Abstractions/RpcDeadline.cs",
    "src/SharpLink.Abstractions/SharpLinkTime.cs",
    "src/SharpLink.Abstractions/SharpLinkTimer.cs",
    "src/SharpLink.Abstractions/SharpLinkTimer.GeneratedMove.cs",
)
SCOPE = "src/SharpLink.Abstractions/GeneratedMoveDeadlineScope.cs"
BRIDGE = "src/SharpLink.Runtime/RpcSession.GeneratedServerBridge.cs"


def invoke(command, directory, log):
    result = subprocess.run(command, cwd=directory, text=True, capture_output=True, timeout=180)
    log.with_suffix(".command.json").write_text(json.dumps(command, indent=2) + "\n")
    log.with_suffix(".stdout.txt").write_text(result.stdout)
    log.with_suffix(".stderr.txt").write_text(result.stderr)
    if result.returncode:
        raise RuntimeError(f"exit {result.returncode}: {command!r}\n{result.stdout}\n{result.stderr}")
    return result


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default=shutil.which("dotnet"))
    parser.add_argument("--sdk-root", type=Path, required=True)
    parser.add_argument("--runtime-version", default="10.0.2")
    parser.add_argument("--ref", action="append", required=True, help="LABEL=COMMIT")
    parser.add_argument("--order", required=True, help="Comma-separated labels; supply A/A before paired comparisons")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--streams", type=int, default=1024)
    parser.add_argument("--items", type=int, default=32)
    parser.add_argument("--source", choices=("task", "source"), default="source")
    parser.add_argument("--completion", choices=("pending", "completed"), default="pending")
    parser.add_argument("--deadline", choices=("timed", "untimed"), default="timed")
    args = parser.parse_args()
    if not args.dotnet:
        parser.error("dotnet host is required")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    compiler = args.sdk_root.resolve() / "Roslyn/bincore/csc.dll"
    dotnet_root = args.sdk_root.resolve().parents[1]
    references = sorted((dotnet_root / "packs/Microsoft.NETCore.App.Ref" / args.runtime_version / "ref/net10.0").glob("*.dll"))
    if not compiler.is_file() or not references:
        raise RuntimeError("Expected the specified SDK compiler and exact runtime reference pack")

    binaries = {}
    manifests = []
    program = HERE / "Program.cs"
    for specification in args.ref:
        label, requested = specification.split("=", 1)
        if not label.replace("-", "").replace("_", "").isalnum() or label in binaries:
            raise ValueError("Labels must be unique simple path names")
        commit = git("rev-parse", "--verify", requested + "^{commit}").decode().strip()
        tree = git("rev-parse", commit + "^{tree}").decode().strip()
        target = output / label
        target.mkdir()
        snapshots = []
        for relative in (*COMMON, SCOPE, BRIDGE):
            exists = subprocess.run(["git", "cat-file", "-e", f"{commit}:{relative}"], cwd=ROOT, capture_output=True).returncode == 0
            if not exists and relative == SCOPE:
                continue
            data = git("show", f"{commit}:{relative}")
            path = target / Path(relative).name
            path.write_bytes(data)
            snapshots.append({"repositoryPath": relative, "file": str(path), "compiled": relative != BRIDGE,
                              "sha256": hashlib.sha256(data).hexdigest()})
        scope = target / Path(SCOPE).name
        symbols = []
        if scope.exists():
            symbols.append("CANDIDATE")
            if "WaitForReadyAsync" in scope.read_text():
                symbols.append("REUSABLE")
            bridge = (target / Path(BRIDGE).name).read_text()
            close_index = bridge.index("moveDeadline?.Dispose();")
            cancel_index = bridge.index("TryCancelGeneratedLifetime(lifetimeCancellation);", bridge.index("            finally"))
            if close_index < cancel_index:
                symbols.append("EARLY_CLOSE")
        assembly = target / "MoveDeadlineStudy.dll"
        rsp = target / "compile.rsp"
        options = ["/nologo", "/target:exe", "/langversion:latest", "/nullable:enable", "/optimize+", "/warnaserror+", "/deterministic+", f'/out:"{assembly}"']
        if symbols:
            options.append("/define:" + ";".join(symbols))
        options.extend(f'/reference:"{reference}"' for reference in references)
        options.extend(f'"{entry["file"]}"' for entry in snapshots if entry["compiled"])
        options.append(f'"{program}"')
        rsp.write_text("\n".join(options) + "\n")
        invoke([args.dotnet, str(compiler), "/noconfig", "@" + str(rsp)], ROOT, target / "compile")
        assembly.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
            "tfm": "net10.0", "rollForward": "Disable",
            "framework": {"name": "Microsoft.NETCore.App", "version": args.runtime_version},
            "configProperties": {"System.Runtime.TieredCompilation": False, "System.GC.Server": False},
        }}, indent=2) + "\n")
        manifest = {"label": label, "commit": commit, "tree": tree, "symbols": symbols, "sources": snapshots,
                    "probeSha256": hashlib.sha256(program.read_bytes()).hexdigest(), "sdkRoot": str(args.sdk_root),
                    "runtimeVersion": args.runtime_version, "fullRepositoryBuild": "NOT_RUN", "generatedTcp": "NOT_RUN"}
        (target / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
        manifests.append(manifest)
        binaries[label] = assembly

    samples = []
    for index, label in enumerate(args.order.split(",")):
        assembly = binaries[label]
        sample = output / f"{index:02d}-{label}.json"
        result = invoke([args.dotnet, str(assembly), str(sample), str(args.streams), str(args.items), args.source,
                         args.completion, args.deadline], ROOT, output / f"run-{index:02d}-{label}")
        samples.append({"index": index, "label": label, "result": json.loads(sample.read_text())})
        print(f"{index:02d} {label}: {result.stdout.strip()}", flush=True)
    (output / "summary.json").write_text(json.dumps({"manifests": manifests, "samples": samples,
        "notice": "All-process component attribution only; no subtraction of fixture costs and no TCP/QPS/P99/0GC qualification."}, indent=2) + "\n")


if __name__ == "__main__":
    main()
