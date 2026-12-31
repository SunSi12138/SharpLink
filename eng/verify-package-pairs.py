#!/usr/bin/env python3
"""Verify isolated 5.0 and historical package self-pairs, mixed wire compatibility and generated ABI admission."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import socket
import struct
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from xml.sax.saxutils import quoteattr
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
FIXTURE = ROOT / "test/fixtures/protocol-v2-cross-version"
ABI_HOST = ROOT / "test/fixtures/protocol-v2-abi-host"
BASELINE = "4.1.0"
ROLES = {"baseline": BASELINE, "v33": "3.3.0", "v32": "3.2.0", "previous": "3.1.0", "compatible": "3.0.0", "legacy": "2.0.3"}
# Cross-check the version ledger with the actual release commits before fetching packages.
PUBLISHED = {
    "2.0.3": "4f9295ffb37ce68985051c11bfd9afc0e23166f3",
    "3.0.0": "9b081c916e062c252767a556a8eda52b38ed8913",
    "3.1.0": "de394a5bc5ab996c6d53462eb5f6a56d641cd5c5",
    "3.2.0": "c549dbce3131400aa7c4e2de63ee7b5656efea59",
    "3.3.0": "a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867",
    "4.1.0": "9843ec73ea195db8022a07ba0d90cbc73ca35ca6",
}
ABI = "sharplink-5.0-api7-protocol4-schema-v1"
OLD_ABI = {
    "4": (6, "sharplink-4.0-api6-route64-schema-v1"),
    "2": (4, "sharplink-2.0-api4-rpcchannel-codec-provider-v1"),
    "3": (5, "sharplink-3.0-api5-prepared-contract-v1"),
}
CORE = ("SharpLink.Abstractions", "SharpLink.Client", "SharpLink.Runtime", "SharpLink.Sdk", "SharpLink.Server")
NODE_CORE = ("SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Sdk", "SharpLink.Core")


def core_for(version):
    return NODE_CORE if version.startswith("5.") else CORE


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


def read_pins(path):
    pins = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        match = re.fullmatch(r"([0-9a-fA-F]{64}) [ *]([^/\\]+)", line)
        require(match and match[2] not in pins, f"Invalid or duplicate SHA256 entry: {line!r}")
        pins[match[2]] = match[1].lower()
    return pins


def check_pins(path, manifest):
    pins = read_pins(path)
    require(pins == {name: value["sha256"] for name, value in manifest.items()}, f"Hash inventory mismatch: {path}")


def verify_assets(assets, cache, manifest, version, expected=None):
    if expected is None:
        expected = core_for(version)
    # NuGet SHA512 in assets excludes the repository signature. Pin the full restored archive instead.
    consumed = set()
    for identity, library in assets["libraries"].items():
        require(library["type"] == "package", f"Non-package dependency: {identity}")
        name, resolved = identity.split("/")
        if name.casefold() == "sharplink" or name.casefold().startswith("sharplink."):
            require(name in expected and resolved == version, f"Unexpected package: {identity}")
            filename = f"{name}.{version}.nupkg"
            archive = cache / name.lower() / version / filename.lower()
            require(digest(archive).hex() == manifest[filename]["sha256"], f"Restored bytes differ: {identity}")
            consumed.add(name)
    require(consumed == set(expected), f"Missing packages: {set(expected) - consumed}")


def verify_binaries(output, feed, version):
    # A successful restore alone does not prove which DLLs the executable will load.
    for name in core_for(version):
        with ZipFile(feed / f"{name}.{version}.nupkg") as archive:
            for assembly in (("SharpLink.Server", "SharpLink.Client") if name == "SharpLink.Core" else (name,)):
                asset = f"lib/net10.0/{assembly}.dll"
                require(archive.namelist().count(asset) == 1, f"Missing or duplicate {asset}")
                require((output / f"{assembly}.dll").read_bytes() == archive.read(asset),
                        f"Built {assembly}.dll differs from {version} package")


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
    <packageSource key="pinned"><package pattern="SharpLink"/><package pattern="SharpLink.*"/></packageSource>
    <packageSource key="deps"><package pattern="Microsoft.*"/><package pattern="System.*"/></packageSource>
  </packageSourceMapping>
</configuration>""", encoding="utf-8")
    project = folder / "Fixture.csproj"
    shutil.copyfile(FIXTURE / "SharpLink.ProtocolV2CrossVersion.csproj", project)
    shutil.copyfile((ABI_HOST if host else FIXTURE) / "Program.cs", folder / "Program.cs")
    # Compile the same discoverable contract into the API 6 and 7 binaries, never into the ABI host.
    major = version.split(".")[0]
    if not host and major in ("4", "5"):
        shutil.copyfile(ROOT / "eng/package-pairs/SchemaProbe.cs", folder / "SchemaProbe.cs")
    # The assembly simple name is part of RpcAssemblyHash. Only the packages change
    # between peers, while their build directories and global caches remain distinct.
    assembly = "Check.AbiHost" if host else "Check.Contracts"
    props = [f"-p:SharpLinkVersion={version}", f"-p:AssemblyName={assembly}",
             "-p:TreatWarningsAsErrors=true", "-p:DisableImplicitNuGetFallbackFolder=true",
             "-p:UseSharedCompilation=false"]
    if major in OLD_ABI:
        props.append(f"-p:DefineConstants=SHARPLINK_{major}")
    subprocess.run([DOTNET, "restore", project, "--configfile", config, "--no-cache", *props],
                   env=env, cwd=folder, check=True, timeout=180)
    assets = json.loads((folder / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    verify_assets(assets, cache, manifest, version)
    subprocess.run([DOTNET, "build", project, "--no-restore", "-c", "Release", *props],
                   env=env, cwd=folder, check=True, timeout=180)
    output = folder / "bin/Release/net10.0"
    verify_binaries(output, feed, version)
    return output / f"{assembly}.dll"


def receive_exact(connection, count):
    result = bytearray()
    while len(result) < count:
        data = connection.recv(count - len(result))
        require(data, "Truncated handshake")
        result.extend(data)
    return bytes(result)


def observe_v3_rejection(listener, port):
    # A v2 parser only reports bad magic. Record the actual v3 response on the
    # loopback connection so any other v3 packet cannot satisfy this control.
    client, _ = listener.accept()
    with client, socket.create_connection(("127.0.0.1", port), timeout=8) as server:
        client.settimeout(8)
        header = receive_exact(client, 15)
        magic, length, kind, flags, request = struct.unpack("<BIBBQ", header)
        require((magic, kind, flags, request) == (0x89, 0, 0, 0) and 0 < length <= 65536,
                "Expected a bounded Protocol v2 HandshakeRequest")
        server.sendall(header + receive_exact(client, length))
        header = receive_exact(server, 16)
        magic, kind, flags, priority, length, request = struct.unpack("<BBBBIQ", header)
        require((magic, kind, flags, priority, request) == (0x8A, 1, 1, 0, 0) and 5 <= length <= 4096,
                "Expected a Protocol v3 HandshakeResponse with Error")
        payload = receive_exact(server, length)
        message = b"Peer sent Protocol v2 (0x89). Protocol v3 (0x8A) is required."
        # Unimplemented (20), no detail, single-byte varuint message length.
        require(payload == struct.pack("<HHB", 20, 0, len(message)) + message,
                "Expected an explicit v2-to-v3 Unimplemented rejection")
        client.sendall(header + payload)
        print("WIRE_REJECT v3 HandshakeResponse Unimplemented", flush=True)


def observe_handshake_closure(listener, port, offered):
    """Check both endpoints on the same loopback exchange before counting a rejection."""
    client, _ = listener.accept()
    with client, socket.create_connection(("127.0.0.1", port), timeout=8) as server:
        client.settimeout(8)
        header = receive_exact(client, 15 if offered == 2 else 16)
        if offered == 2:
            magic, length, kind, flags, request = struct.unpack("<BIBBQ", header)
            priority = 0
        else:
            magic, kind, flags, priority, length, request = struct.unpack("<BBBBIQ", header)
        require((magic, kind, flags, priority, request) == (0x87 + offered, 0, 0, 0, 0)
                and 0 < length <= 65536, f"Expected Protocol v{offered} handshake")
        payload = receive_exact(client, length)
        if offered == 4:
            require(len(payload) >= 32 and struct.unpack_from("<HQQ", payload) == (0, 1, 1),
                    "Missing v4 Hello features")
        server.sendall(header + payload)
        try:
            require(server.recv(1) == b"", "Mixed protocols must close before acknowledgement")
        except ConnectionResetError:
            pass
        client.shutdown(socket.SHUT_WR)
        print(f"WIRE_REJECT v{offered} handshake closed before acknowledgement", flush=True)


def run_client(client, port, rejection):
    def invoke(target):
        return subprocess.run([DOTNET, client, "client", str(target)], stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, timeout=20, **TEXT)

    if not rejection:
        return invoke(port)
    with socket.socket() as listener, ThreadPoolExecutor(1) as reader:
        listener.bind(("127.0.0.1", 0))
        listener.settimeout(12)
        listener.listen(1)
        if rejection == "v3-server":
            observation = reader.submit(observe_v3_rejection, listener, port)
        else:
            offered = {"v2-server": 4, "v3-reject-v4": 4, "v4-reject-v2": 2, "v4-reject-v3": 3}[rejection]
            observation = reader.submit(observe_handshake_closure, listener, port, offered)
        result = invoke(listener.getsockname()[1])
        observation.result(timeout=12)
        return result


def verify_capabilities(line):
    prefix = "CAPABILITIES "
    require(line.startswith(prefix), "Missing negotiated capability evidence")
    flags = set(line[len(prefix):].split(", "))
    required = {"ContractManifest", "FlowControl", "GoAwayRequestBound", "BootstrapBindWindow"}
    require(required <= flags, f"Missing 4.1 TCP capabilities: {required - flags}")


def verify_pair(server, client, *, rejection=None, check_capabilities=False):
    require(rejection in (None, "v2-server", "v3-server", "v3-reject-v4", "v4-reject-v2", "v4-reject-v3"), "Unknown rejection direction")
    print(f"server={server} client={client} rejection={rejection}", flush=True)
    mode = "reject-server" if rejection else "server"
    with subprocess.Popen([DOTNET, server, mode], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT, **TEXT) as process, ThreadPoolExecutor(1) as reader:
        try:
            ready = reader.submit(process.stdout.readline).result(timeout=20)
            match = re.fullmatch(r"SERVER_READY (\d+)\s*", ready)
            require(match and 0 < int(match[1]) <= 65535, f"Server did not start: {ready}")
            peer = run_client(client, int(match[1]), rejection)
            output, _ = process.communicate(input="STOP\n" if rejection else None, timeout=15)
            print(f"client exit={peer.returncode}\n{peer.stdout}server exit={process.returncode}\n{output}")
            evidence = ["SERVER_REJECT invalid_magic"] if rejection == "v2-server" else []
            require(process.returncode == 0 and output.splitlines() ==
                    [*evidence, f"SERVER_CALLS {0 if rejection else 5}", "SERVER_PASS"],
                    "Unexpected server rejection evidence, dispatch count or shutdown")
            if rejection:
                expected = ("ConnectionClosed handshake" if rejection != "v3-server"
                            else "ProtocolViolation 0x8A")
                require(peer.returncode == 12 and peer.stdout.splitlines() == [f"CONNECT_REJECT {expected}"],
                        "Expected a version-specific connection rejection")
            else:
                lines = peer.stdout.splitlines()
                if check_capabilities == "v4":
                    require(len(lines) == 3 and lines.pop(1) == "SESSION Protocol4 Active",
                            "Missing active Protocol v4 peer")
                elif check_capabilities:
                    require(len(lines) == 3, "Expected negotiated capability evidence")
                    verify_capabilities(lines.pop(1))
                require(peer.returncode == 0 and lines == ["CONNECT_OK", "CLIENT_PASS"],
                        "Expected a successful connection and all five RPCs")
        finally:
            if process.poll() is None:
                process.kill()


def verify_abi(host, plugin, version, candidate):
    abi = subprocess.run([DOTNET, host, plugin, version, candidate], stdout=subprocess.PIPE,
                         stderr=subprocess.STDOUT, timeout=20, **TEXT)
    print(f"ABI exit={abi.returncode}\n{abi.stdout}")
    if version == candidate:
        expected = [f"ABI Registered {version} {ABI}", f"ABI Schema {version} enriched portable=True rpc=42"]
    else:
        require(version in ROLES.values(), f"Unknown historical version {version}")
        api, identity = OLD_ABI[version.split(".")[0]]
        expected = [f"ABI IncompatibleManifest: Manifest compatibility mismatch: API {api}/7, Protocol {3 if api == 6 else 2}/4, "
                    f"ABI '{identity}'/{ABI}, Generator '{version}'. "
                    "Action: delete stale generated outputs, then regenerate and rebuild this assembly "
                    "with the SharpLink SDK version that matches the current Runtime."]
    require(abi.returncode == 0 and abi.stdout.splitlines() == expected,
            f"Expected exact generated ABI decision for {version} on {candidate}")


def reviewed_candidate(root, ledger):
    """Only the jointly reviewed project and release versions select the candidate."""
    version = ledger["release"]
    prefix = ET.parse(root / "Directory.Build.props").findtext(".//VersionPrefix")
    require(isinstance(version, str) and re.fullmatch(r"5\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)", version)
            and version == prefix, "Expected the reviewed candidate to match a stable 5.x VersionPrefix")
    return version


def published_inputs(args, ledger, root):
    before = ledger["publishedBaseline"]
    commit = before["commit"]
    require(before["version"] == BASELINE and re.fullmatch("[a-f0-9]{40}", commit)
            and commit == PUBLISHED[BASELINE],
            f"Expected the signed {BASELINE} baseline and its own published source commit")
    reviewed_candidate(root, ledger)
    inputs = []
    for role, version in ROLES.items():
        directory = getattr(args, role, None)
        hashes = getattr(args, role + "_hashes", None)
        require(directory and hashes, f"Supply --{role} and --{role}-hashes together for {version}")
        inputs.append((version, PUBLISHED[version], directory, hashes))
    return inputs


def verify_signatures(directory, inventory):
    files = [directory.resolve() / name for name in inventory if name.endswith(".nupkg")]
    subprocess.run([DOTNET, "nuget", "verify", "--all", *files], cwd=ROOT, check=True, timeout=180)


def exercise(current, host, published, candidate):
    require(set(published) == set(ROLES.values()), "Incomplete historical package matrix")
    require(len({current, host, *published.values()}) == len(published) + 2,
            "Expected distinct candidate, ABI host and published fixture paths")
    verify_pair(current, current, check_capabilities="v4")
    verify_abi(host, current, candidate, candidate)
    for version, peer in published.items():
        verify_pair(peer, peer, check_capabilities=version == BASELINE)
    for version, peer in published.items():
        verify_pair(peer, current, rejection="v3-reject-v4" if version == BASELINE else "v2-server")
        verify_pair(current, peer, rejection="v4-reject-v3" if version == BASELINE else "v4-reject-v2")
        verify_abi(host, peer, version, candidate)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("candidate", "candidate-hashes", "dependencies"):
        parser.add_argument("--" + option, type=Path, required=True)
    for role, version in ROLES.items():
        parser.add_argument("--" + role, type=Path, required=True, help=f"Signed {version} core package feed")
        parser.add_argument("--" + role + "-hashes", type=Path, required=True, help=f"Trusted {version} hashes")
    parser.add_argument("--commit", required=True, help="Exact 40-hex candidate package source commit")
    parser.add_argument("--unsigned-candidate", action="store_true", help="Precheck only; published packages must be signed")
    args = parser.parse_args()
    ledger = json.loads((ROOT / "eng/release-versions.json").read_text(encoding="utf-8"))
    candidate = ledger["release"]
    require(re.fullmatch("[a-f0-9]{40}", args.commit), "Invalid candidate commit")
    require(args.dependencies.is_dir(), "Local dependency directory required")
    inputs = published_inputs(args, ledger, ROOT)
    new = smoke["package_manifest"](args.candidate, candidate, args.commit)
    check_pins(args.candidate_hashes, new)
    label = "PRECHECK (unsigned candidate)" if args.unsigned_candidate else "Signed-package boundary"
    print(label, candidate, args.commit, flush=True)
    if not args.unsigned_candidate:
        verify_signatures(args.candidate, new)
    published = {}
    for version, commit, directory, hashes in inputs:
        print("Published", version, commit, flush=True)
        inventory = baseline_manifest(directory, version, commit)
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
        current = build(work / "candidate", args.candidate.resolve(), candidate, new, deps)
        host = build(work / "abi-host", args.candidate.resolve(), candidate, new, deps, host=True)
        exercise(current, host, peers, candidate)
    print(f"{label}: candidate {candidate} self-pair passed")
    for version in published:
        print(f"{label}: published {version} self-pair passed, both mixed directions and generated ABI rejected")


if __name__ == "__main__":
    main()
