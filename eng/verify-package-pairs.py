#!/usr/bin/env python3
"""Test signed 3.2.0, 3.1.0 and 3.0.0 interoperability and 2.0.3 rejection using isolated local package feeds."""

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
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
FIXTURE = ROOT / "test/fixtures/protocol-v2-cross-version"
ABI_HOST = ROOT / "test/fixtures/protocol-v2-abi-host"
BASELINE = "3.2.0"
PREVIOUS = "3.1.0"
COMPATIBLE = "3.0.0"
LEGACY = "2.0.3"
PUBLISHED = {
    LEGACY: "4f9295ffb37ce68985051c11bfd9afc0e23166f3",
    COMPATIBLE: "9b081c916e062c252767a556a8eda52b38ed8913",
    BASELINE: "c549dbce3131400aa7c4e2de63ee7b5656efea59",
    PREVIOUS: "de394a5bc5ab996c6d53462eb5f6a56d641cd5c5",
}
ABI = "sharplink-3.0-api5-prepared-contract-v1"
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


def verify_binaries(output, feed, version):
    # A successful restore alone does not prove which DLLs the executable will load.
    for name in CORE:
        asset = f"lib/net10.0/{name}.dll"
        with ZipFile(feed / f"{name}.{version}.nupkg") as archive:
            require(archive.namelist().count(asset) == 1, f"Missing or duplicate {asset}")
            require((output / f"{name}.dll").read_bytes() == archive.read(asset),
                    f"Built {name}.dll differs from {version} package")


def build(folder, feed, version, manifest, deps, *, host=False):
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
    shutil.copyfile((ABI_HOST if host else FIXTURE) / "Program.cs", folder / "Program.cs")
    # The assembly simple name is part of RpcAssemblyHash. Only the packages change
    # between peers, while their build directories and global caches remain distinct.
    assembly = "Check.AbiHost" if host else "Check.Contracts"
    props = [f"-p:SharpLinkVersion={version}", f"-p:AssemblyName={assembly}",
             "-p:TreatWarningsAsErrors=true", "-p:DisableImplicitNuGetFallbackFolder=true",
             "-p:UseSharedCompilation=false"]
    if version == LEGACY:
        props.append("-p:DefineConstants=SHARPLINK_BASELINE")
    subprocess.run([DOTNET, "restore", project, "--configfile", config, "--no-cache", *props],
                   env=env, cwd=folder, check=True, timeout=180)
    assets = json.loads((folder / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    verify_assets(assets, cache, manifest, version)
    subprocess.run([DOTNET, "build", project, "--no-restore", "-c", "Release", *props],
                   env=env, cwd=folder, check=True, timeout=180)
    output = folder / "bin/Release/net10.0"
    verify_binaries(output, feed, version)
    return output / f"{assembly}.dll"


def verify_pair(server, client, *, reject):
    print(f"server={server} client={client} reject={reject}", flush=True)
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
                        "Expected a successful connection and all five RPCs")
        finally:
            if process.poll() is None:
                process.kill()


def verify_abi(host, plugin, version, candidate):
    abi = subprocess.run([DOTNET, host, plugin, version, candidate], stdout=subprocess.PIPE, timeout=20, **TEXT)
    print(f"ABI exit={abi.returncode}\n{abi.stdout}")
    if version == LEGACY:
        require(abi.returncode == 0 and abi.stdout.startswith("ABI IncompatibleManifest: ") and
                "API 4/5" in abi.stdout and ABI in abi.stdout,
                "Expected the candidate to reject the 2.0.3 generated manifest")
    else:
        require(abi.returncode == 0 and abi.stdout.splitlines() == [f"ABI Registered {version} {ABI}"],
                "Expected the candidate to register the published generated manifest")


def published_inputs(args, ledger):
    before = ledger["publishedBaseline"]
    version = before["version"]
    require(version == BASELINE and before["commit"] == PUBLISHED[version],
            f"Expected the reviewed {BASELINE} baseline and source commit")
    candidate = ledger["release"]
    require(re.fullmatch(r"3(?:\.(?:0|[1-9][0-9]*)){2}", candidate) and
            tuple(map(int, candidate.split("."))) > tuple(map(int, BASELINE.split("."))),
            "Expected a newer stable 3.x candidate")
    require(bool(args.previous) == bool(args.previous_hashes),
            "Supply --previous and --previous-hashes together")
    require(bool(args.compatible) == bool(args.compatible_hashes),
            "Supply --compatible and --compatible-hashes together")
    require(bool(args.legacy) == bool(args.legacy_hashes), "Supply --legacy and --legacy-hashes together")
    # Only the original two-directory CLI can use the baseline slot for the negative control.
    if not (args.previous or args.compatible or args.legacy) and (
            args.baseline / f"SharpLink.Sdk.{LEGACY}.nupkg").is_file():
        version = LEGACY
    inputs = [(version, args.baseline, args.baseline_hashes)]
    if args.previous:
        inputs.append((PREVIOUS, args.previous, args.previous_hashes))
    if args.compatible:
        inputs.append((COMPATIBLE, args.compatible, args.compatible_hashes))
    if args.legacy:
        inputs.append((LEGACY, args.legacy, args.legacy_hashes))
    return inputs


def verify_signatures(directory, inventory):
    files = [directory.resolve() / name for name in inventory if name.endswith(".nupkg")]
    subprocess.run([DOTNET, "nuget", "verify", "--all", *files], cwd=ROOT, check=True, timeout=180)


def exercise(current, host, published, candidate):
    verify_pair(current, current, reject=False)
    for version, peer in published.items():
        reject = version == LEGACY
        verify_pair(peer, peer, reject=False)
        verify_pair(peer, current, reject=reject)
        verify_pair(current, peer, reject=reject)
        verify_abi(host, peer, version, candidate)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("baseline", "baseline-hashes", "candidate", "candidate-hashes", "dependencies"):
        parser.add_argument("--" + option, type=Path, required=True)
    parser.add_argument("--previous", type=Path, help="Additional signed 3.1.0 interoperability control")
    parser.add_argument("--previous-hashes", type=Path, help="Trusted SHA256SUMS for the five 3.1.0 packages")
    parser.add_argument("--compatible", type=Path, help="Additional signed 3.0.0 interoperability control")
    parser.add_argument("--compatible-hashes", type=Path, help="Trusted SHA256SUMS for the five 3.0.0 packages")
    parser.add_argument("--legacy", type=Path, help="Additional signed 2.0.3 negative control")
    parser.add_argument("--legacy-hashes", type=Path, help="Trusted SHA256SUMS for the five 2.0.3 packages")
    parser.add_argument("--commit", required=True, help="Exact 40-hex candidate package source commit")
    parser.add_argument("--unsigned-candidate", action="store_true", help="Precheck only; published packages must be signed")
    args = parser.parse_args()
    ledger = json.loads((ROOT / "eng/release-versions.json").read_text(encoding="utf-8"))
    candidate = ledger["release"]
    require(re.fullmatch("[a-f0-9]{40}", args.commit), "Invalid candidate commit")
    require(args.dependencies.is_dir(), "Local dependency directory required")
    inputs = published_inputs(args, ledger)
    new = smoke["package_manifest"](args.candidate, candidate, args.commit)
    check_pins(args.candidate_hashes, new)
    label = "PRECHECK (unsigned candidate)" if args.unsigned_candidate else "Signed-package boundary"
    print(label, candidate, args.commit, flush=True)
    if not args.unsigned_candidate:
        verify_signatures(args.candidate, new)
    published = {}
    for version, directory, hashes in inputs:
        print("Published", version, PUBLISHED[version], flush=True)
        inventory = baseline_manifest(directory, version, PUBLISHED[version])
        check_pins(hashes, inventory)
        verify_signatures(directory, inventory)
        published[version] = (directory.resolve(), inventory)

    with tempfile.TemporaryDirectory(prefix="sharplink-pairs-") as tmp:
        work = Path(tmp).resolve()
        for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
            (work / name).write_text("<Project/>", encoding="utf-8")
        shutil.copyfile(ROOT / "global.json", work / "global.json")
        deps = args.dependencies.resolve()
        peers = {version: build(work / version, feed, version, inventory, deps)
                 for version, (feed, inventory) in published.items()}
        current = build(work / candidate, args.candidate.resolve(), candidate, new, deps)
        host = build(work / "abi-host", args.candidate.resolve(), candidate, new, deps, host=True)
        exercise(current, host, peers, candidate)
    print(f"{label}: {candidate} self-pair passed")
    for version in published:
        result = "rejected" if version == LEGACY else "accepted"
        print(f"{label}: {version} self-pair passed, both mixed directions and generated ABI {result}")


if __name__ == "__main__":
    main()
