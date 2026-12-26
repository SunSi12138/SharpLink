#!/usr/bin/env python3
"""Build two pinned checkouts and run isolated feature allocation pairs on the current host."""

import argparse
import ctypes
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import runpy
import shutil
import struct
import subprocess
import sys

sys.dont_write_bytecode = True
from summarize import (ERRORS, canonical, digest, feature_plan, hashes, inspect_slot, matrix, positions,
                       read, replay, require, selection, summarize)

PROJECT = "test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj"


def check_physical16():
    """Read the launcher's inherited mask. Never set affinity or machine policy."""
    require(sys.platform == "win32" and ctypes.sizeof(ctypes.c_void_p) == 8, "--physical16 requires 64-bit Windows")
    from ctypes import wintypes as w
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetCurrentProcess.restype = w.HANDLE
    kernel.GetProcessAffinityMask.argtypes = [w.HANDLE, ctypes.POINTER(ctypes.c_size_t),
                                              ctypes.POINTER(ctypes.c_size_t)]
    mask, system = ctypes.c_size_t(), ctypes.c_size_t()
    if not kernel.GetProcessAffinityMask(kernel.GetCurrentProcess(), ctypes.byref(mask), ctypes.byref(system)):
        raise ctypes.WinError(ctypes.get_last_error())
    require(mask.value == 0x55555555, f"unexpected inherited affinity: {hex(mask.value)}")
    info = kernel.GetLogicalProcessorInformationEx
    info.argtypes = [w.DWORD, ctypes.c_void_p, ctypes.POINTER(w.DWORD)]
    length = w.DWORD()
    if info(0, None, ctypes.byref(length)) or ctypes.get_last_error() != 122:
        raise ctypes.WinError(ctypes.get_last_error())
    buf = ctypes.create_string_buffer(length.value)
    if not info(0, buf, ctypes.byref(length)):
        raise ctypes.WinError(ctypes.get_last_error())
    offset, used, cores = 0, 0, []
    while offset < length.value:
        relation, size = struct.unpack_from("<II", buf, offset)
        require(relation == 0 and size >= 48 and offset + size <= length.value, "invalid topology record")
        count, core, group = struct.unpack_from("<HQH", buf, offset + 30)
        require(count == 1 and group == 0 and not core & used and core.bit_count() == 2
                and (core & mask.value).bit_count() == 1, "expected one sibling per physical core")
        used |= core
        cores.append(hex(core))
        offset += size
    require(len(cores) == 16, "expected 16 physical cores")
    return dict(launcherMask=hex(mask.value), coreMasks=sorted(cores))


def check_source(path, sha):
    def git(*args):
        return subprocess.check_output(["git", "-C", path, *args], text=True).strip()

    require(re.fullmatch("[0-9a-f]{40}", sha) and Path(git("rev-parse", "--show-toplevel")).resolve() == path
            and git("rev-parse", "HEAD") == sha, f"{path}: expected checkout root at {sha}")
    require(not git("status", "--porcelain", "--untracked-files=normal"), f"{path}: dirty checkout")


def describe_arm(path, sha, dotnet, log, build_args, resume):
    sdk = subprocess.check_output([dotnet, "--version"], text=True, cwd=path).strip()
    properties = log.with_suffix(".json")
    if not resume:
        with log.open("xb") as stream:
            subprocess.run([dotnet, *build_args, f"-getResultOutputFile:{properties}"], cwd=path,
                           stdout=stream, stderr=subprocess.STDOUT, check=True)
    check_source(path, sha)
    build_dir = runpy.run_path(str(path / "eng/build_layout.py"))["build_dir"]
    binary = build_dir(path, PROJECT) / "SharpLink.Benchmarks.dll"
    # Read post-target properties from the build itself. A successful redirected
    # build must not certify an old DLL still present at the matrix's lookup path.
    result = read(properties)["Properties"]
    target = Path(result["TargetPath"])
    require(result["NETCoreSdkVersion"] == sdk, f"{path}: build SDK differs from dotnet --version")
    require(target.is_absolute() and target.is_file() and target.resolve() == binary.resolve(),
            f"{path}: build TargetPath {target} does not match matrix binary {binary}")
    bundle = {f.name: digest(f) for f in binary.parent.iterdir()
              if f.suffix.lower() in (".dll", ".json", ".so") and f.is_file()}
    return dict(path=str(path), commit=sha, sdk=sdk, targetPath=str(target), dllSha256=digest(binary),
                buildPropertiesSha256=digest(properties),
                bundleSha256=hashlib.sha256(canonical(bundle).encode()).hexdigest(), buildLogSha256=digest(log),
                runnerSha256=digest(path / "eng/feature-matrix.py"))


def prepare(args, schedule):
    require(args.baseline and args.candidate and args.output, "provide --baseline, --candidate and --output")
    require(os.environ.get("SHARPLINK_MATRIX_PLAN_ONLY", "0") == "0", "use --plan-only on this script")
    dotnet = shutil.which(args.dotnet)
    require(dotnet, f"host not found: {args.dotnet}")
    dotnet = str(Path(dotnet).absolute())
    root = args.output.resolve()
    sources = {k: (Path(p).resolve(strict=True), sha)
               for k, (p, sha) in zip("AB", [args.baseline, args.candidate])}
    require(sources["A"][0] != sources["B"][0], "use separate worktrees")
    machine = dict(host=platform.node(), platform=sys.platform, os=platform.platform(), arch=platform.machine(),
                   cpu=platform.processor(), python=sys.version, dotnet=dotnet,
                   affinity=check_physical16() if args.physical16 else None,
                   overrides={k: os.environ.get(k) for k in ("DOTNET_PROCESSOR_COUNT", "COMPlus_ProcessorCount",
                              "DOTNET_GCHeapCount", "COMPlus_GCHeapCount", "SharpLinkBuildRoot")})
    for path, sha in sources.values():
        require(not root.is_relative_to(path), "output must be outside both checkouts")
        check_source(path, sha)
    manifest = digest(sources["A"][0] / "eng/perf/feature-profiles.json")
    require(manifest == digest(sources["B"][0] / "eng/perf/feature-profiles.json"), "manifests differ")
    for name in schedule["features"]:
        feature_plan(name, manifest)
    if not args.resume:
        root.mkdir(parents=True, exist_ok=False)
    # -getProperty without an explicit target would only evaluate the project.
    build = ["build", PROJECT, "-c", "Release", "-f", "net10.0", "-t:Rebuild",
             "-nodeReuse:false", "-p:UseSharedCompilation=false", "-getProperty:TargetPath,NETCoreSdkVersion"]
    if args.no_restore:
        build.append("--no-restore")
    arms = {k: describe_arm(path, sha, dotnet, root / f"{k}-build.log", build, args.resume)
            for k, (path, sha) in sources.items()}
    require(arms["A"]["sdk"] == arms["B"]["sdk"], "different .NET SDKs")
    require(Path(arms["A"]["targetPath"]).resolve() != Path(arms["B"]["targetPath"]).resolve(),
            "both worktrees use the same benchmark output")
    config = dict(schemaVersion=1, machine=machine, schedule=schedule, arms=arms, build=build,
                  manifestSha256=manifest, runnerSha256=digest(Path(__file__)),
                  summarySha256=digest(Path(__file__).with_name("summarize.py")))
    if args.resume:
        require(canonical(config) == canonical(read(root / "campaign.json")), "changed campaign or binary")
    else:
        matrix.write_new(root / "campaign.json", config)
    return root, config


def collect(directory, key, name, config):
    arm = config["arms"][key]
    source = Path(arm["path"])
    machine = config["machine"]
    if machine["affinity"]:
        require(check_physical16() == machine["affinity"], "launcher affinity changed")
    target = directory / key
    command = [sys.executable, "-B", "eng/feature-matrix.py", "--mode", "allocation", "--feature-profile", name,
               "--dotnet", machine["dotnet"], "--output", str(target)]
    row = dict(arm=key, command=command, started=datetime.now(timezone.utc).isoformat())
    try:
        with (directory / f"{key}.log").open("xb") as log:
            subprocess.run(command, cwd=source, stdout=log, stderr=subprocess.STDOUT, check=True)
        replay(target, name, arm, config["manifestSha256"])
        row.update(state="passed")
    except ERRORS + (subprocess.CalledProcessError,) as exc:
        row.update(state="failed", reason=str(exc))
    row.update(hashes=hashes(target, name), finished=datetime.now(timezone.utc).isoformat())
    return row


def run(root, config):
    for slot, name, order in positions(config["schedule"]):
        base = root / slot
        match, _ = inspect_slot(base, name, order, config)
        if match:
            continue
        base.mkdir(exist_ok=True)
        attempt = base / f"{1 + max((int(p.name) for p in base.iterdir()), default=0):04}"
        attempt.mkdir()
        print(slot, name, order, attempt.name, flush=True)
        results = [collect(attempt, k, name, config) for k in order]
        record = attempt / "pair.json"
        matrix.write_new(record.with_suffix(".tmp"), dict(name=name, order=order, results=results))
        record.with_suffix(".tmp").rename(record)
        for row in results:
            if row["state"] != "passed":
                print(slot, row["arm"], row["reason"], file=sys.stderr, flush=True)
    report = summarize([root])
    print(f"{report['complete']}/{report['selected']} selected profiles complete")
    return int(bool(report["missingPairs"]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for arm in ("baseline", "candidate"):
        parser.add_argument("--" + arm, nargs=2, metavar=("CHECKOUT", "FULL_SHA"))
    parser.add_argument("--output", type=Path)
    parser.add_argument("--features", nargs="+", help="space-separated profile IDs, default all supported")
    parser.add_argument("--orders", nargs="+", choices=("AB", "BA"), default=["AB", "BA"])
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--physical16", action="store_true", help="verify inherited Windows process mask")
    parser.add_argument("--no-restore", action="store_true")
    parser.add_argument("--resume", action="store_true", help="rerun failed or interrupted pairs without building")
    parser.add_argument("--plan-only", action="store_true", help="print supported selection without builds or writes")
    args = parser.parse_args()
    try:
        schedule = selection(sys.platform, args.features, args.orders)
        if args.plan_only:
            for name in schedule["features"]:
                feature_plan(name, digest(matrix.MANIFEST))
            affinity = check_physical16() if args.physical16 else None
            print(json.dumps(dict(platform=sys.platform, selected=len(schedule["features"]),
                                  affinity=affinity, **schedule), indent=2))
            return 0
        return run(*prepare(args, schedule))
    except ERRORS + (subprocess.CalledProcessError, struct.error) as exc:
        print(f"allocation runner: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
