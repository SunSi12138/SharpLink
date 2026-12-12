#!/usr/bin/env python3
"""Probe local 2.0.3 and 3.0 packages, never source projects or a public package feed."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import tempfile
from xml.sax.saxutils import quoteattr

ROOT = Path(__file__).resolve().parents[1]
FIXTURE = ROOT / "test/fixtures/protocol-v2-cross-version"
CORE = ("SharpLink.Abstractions", "SharpLink.Client", "SharpLink.Runtime", "SharpLink.Sdk", "SharpLink.Server")
# Share the release package inventory, nuspec validation and hashing.
smoke = runpy.run_path(str(ROOT / "eng/run-packaged-trim-smoke.py"))
digest = smoke["digest"]
metadata = smoke["_identities"].metadata
DOTNET = os.environ.get("DOTNET", "dotnet")
TEXT = dict(text=True, encoding="utf-8", errors="replace")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def baseline_manifest(directory, version, commit):
    expected = {f"{name}.{version}.nupkg" for name in CORE}
    require({p.name for p in directory.glob("*.nupkg")} == expected, "Expected exactly five baseline packages")
    manifest = {}
    for name in CORE:
        path = directory / f"{name}.{version}.nupkg"
        require(metadata(path, name) == (name, version, commit), f"Wrong baseline nuspec: {path}")
        manifest[path.name] = {"sha256": digest(path).hex()}
    return manifest


def check_pins(path, manifest):
    pins = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        match = re.fullmatch(r"([0-9a-fA-F]{64}) [ *]([^/\\]+)", line)
        require(match and match[2] not in pins, f"Invalid or duplicate SHA256 entry: {line!r}")
        pins[match[2]] = match[1].lower()
    require(pins == {name: value["sha256"] for name, value in manifest.items()}, f"Hash inventory mismatch: {path}")


def verify_assets(assets, cache, manifest, version, expected=CORE):
    # NuGet SHA512 in assets excludes the repository signature. Pin the full restored archive instead.
    consumed = set()
    for identity, library in assets["libraries"].items():
        require(library["type"] == "package", f"Non-package dependency: {identity}")
        name, resolved = identity.split("/")
        if name.casefold().startswith("sharplink."):
            require(name in expected and resolved == version, f"Unexpected package: {identity}")
            filename = f"{name}.{version}.nupkg"
            archive = cache / name.lower() / version / filename.lower()
            require(digest(archive).hex() == manifest[filename]["sha256"], f"Restored bytes differ: {identity}")
            consumed.add(name)
    require(consumed == set(expected), f"Missing packages: {set(expected) - consumed}")


def build(folder, feed, version, manifest, deps, baseline):
    folder.mkdir()
    cache = folder / "packages"
    env = dict(os.environ, NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(folder / "http"),
               DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    config = folder / "NuGet.config"
    config.write_text(f"""<configuration>
  <packageSources><clear/>
    <add key="pinned" value={quoteattr(str(feed))}/>
    <add key="deps" value={quoteattr(str(deps))}/>
  </packageSources>
  <packageSourceMapping>
    <packageSource key="pinned"><package pattern="SharpLink.*"/></packageSource>
    <packageSource key="deps"><package pattern="Microsoft.*"/><package pattern="System.*"/></packageSource>
  </packageSourceMapping>
</configuration>""", encoding="utf-8")
    project = folder / "Fixture.csproj"
    shutil.copyfile(FIXTURE / "SharpLink.ProtocolV2CrossVersion.csproj", project)
    shutil.copyfile(FIXTURE / "Program.cs", folder / "Program.cs")
    props = [f"-p:SharpLinkVersion={version}", f"-p:AssemblyName=Check.{folder.name}",
             "-p:TreatWarningsAsErrors=true", "-p:DisableImplicitNuGetFallbackFolder=true"]
    if baseline:
        props.append("-p:DefineConstants=SHARPLINK_BASELINE")
    subprocess.run([DOTNET, "restore", project, "--configfile", config, "--no-cache", *props],
                   env=env, cwd=folder, check=True, timeout=180)
    assets = json.loads((folder / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    verify_assets(assets, cache, manifest, version)
    subprocess.run([DOTNET, "build", project, "--no-restore", "-c", "Release", *props],
                   env=env, cwd=folder, check=True, timeout=180)
    return folder / "bin/Release/net10.0" / f"Check.{folder.name}.dll"


def verify_pair(server, client):
    reject = server != client
    print(f"server={server.name} client={client.name}", flush=True)
    mode = "reject-server" if reject else "server"
    with subprocess.Popen([DOTNET, server, mode], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT, **TEXT) as process, ThreadPoolExecutor(1) as reader:
        try:
            ready = reader.submit(process.stdout.readline).result(timeout=20)
            match = re.fullmatch(r"SERVER_READY (\d+)\s*", ready)
            require(match, f"Server did not start: {ready}")
            peer = subprocess.run([DOTNET, client, "client", match[1]], stdout=subprocess.PIPE,
                                  timeout=20, **TEXT)
            output, _ = process.communicate(input="STOP\n" if reject else None, timeout=15)
            print(f"client exit={peer.returncode}\n{peer.stdout}server exit={process.returncode}\n{output}")
            require(process.returncode == 0 and output.splitlines() ==
                    [f"SERVER_CALLS {0 if reject else 5}", "SERVER_PASS"], "Unexpected dispatch count or shutdown")
            if reject:
                require(peer.returncode == 12 and peer.stdout.splitlines() == ["CONNECT_REJECT Unimplemented"],
                        "Expected explicit connection rejection, not timeout, RPC failure or successful connect")
            else:
                require(peer.returncode == 0 and peer.stdout.splitlines() == ["CONNECT_OK", "CLIENT_PASS"],
                        "Same-version positive control failed")
        finally:
            if process.poll() is None:
                process.kill()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("baseline", "baseline-hashes", "candidate", "candidate-hashes", "dependencies"):
        parser.add_argument("--" + option, type=Path, required=True)
    parser.add_argument("--commit", required=True, help="Exact 40-hex candidate package source commit")
    parser.add_argument("--unsigned-candidate", action="store_true", help="Precheck only; baseline must still be signed")
    args = parser.parse_args()
    ledger = json.loads((ROOT / "eng/release-versions.json").read_text(encoding="utf-8"))
    before = ledger["publishedBaseline"]
    require(re.fullmatch("[a-f0-9]{40}", args.commit), "Invalid candidate commit")
    require(args.dependencies.is_dir(), "Local dependency directory required")
    old = baseline_manifest(args.baseline, before["version"], before["commit"])
    new = smoke["package_manifest"](args.candidate, ledger["release"], args.commit)
    check_pins(args.baseline_hashes, old)
    check_pins(args.candidate_hashes, new)
    label = "PRECHECK (unsigned candidate)" if args.unsigned_candidate else "Signed-package boundary"
    print(label, before["commit"], args.commit, flush=True)
    for directory, inventory in ((args.baseline, old), (args.candidate, new)):
        files = [directory.resolve() / name for name in inventory if name.endswith(".nupkg")]
        if directory == args.baseline or not args.unsigned_candidate:
            subprocess.run([DOTNET, "nuget", "verify", "--all", *files], cwd=ROOT, check=True, timeout=180)

    with tempfile.TemporaryDirectory(prefix="sharplink-pairs-") as tmp:
        work = Path(tmp).resolve()
        for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
            (work / name).write_text("<Project/>", encoding="utf-8")
        shutil.copyfile(ROOT / "global.json", work / "global.json")
        deps = args.dependencies.resolve()
        legacy = build(work / "baseline", args.baseline.resolve(), before["version"], old, deps, True)
        current = build(work / "candidate", args.candidate.resolve(), ledger["release"], new, deps, False)
        for server, client in ((legacy, legacy), (current, current), (legacy, current), (current, legacy)):
            verify_pair(server, client)
        abi = subprocess.run([DOTNET, current, "abi", legacy], stdout=subprocess.PIPE, timeout=20, **TEXT)
        print(f"ABI exit={abi.returncode}\n{abi.stdout}")
        require(abi.returncode == 0 and abi.stdout.startswith("ABI IncompatibleManifest: ") and
                "API 4/5" in abi.stdout and "sharplink-3.0-api5-prepared-contract-v1" in abi.stdout,
                "Expected the baseline generated manifest to be rejected by the candidate")
    print(label + ": 2 same-version controls + 2 cross-version rejections + 1 generated ABI rejection passed")


if __name__ == "__main__":
    main()
