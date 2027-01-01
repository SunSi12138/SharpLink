#!/usr/bin/env python3
"""Run one authenticated server and independent clients against installed SharpLink packages."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from zipfile import ZipFile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
VERSION = ET.parse(ROOT / "Directory.Build.props").findtext(".//VersionPrefix")
CONTRACTS = "SchemaModes.Contracts"


def isolate(work):
    env = os.environ.copy()
    for key in ("NUGET_FALLBACK_PACKAGES", "NUGET_PLUGIN_PATHS", "RestoreSources", "RestoreAdditionalProjectSources",
                "RestoreFallbackFolders", "DOTNET_ADDITIONAL_DEPS", "DOTNET_STARTUP_HOOKS", "DOTNET_SHARED_STORE"):
        env.pop(key, None)
    env.update(DOTNET_CLI_HOME=str(work / "home"), DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true", NUGET_PACKAGES=str(work / "packages"),
               NUGET_SCRATCH=str(work / "scratch"), NUGET_HTTP_CACHE_PATH=str(work / "http"))
    shutil.copyfile(ROOT / "global.json", work / "global.json")
    return env


def install(work, options, run):
    feed = work / "tool-feed"
    feed.mkdir()
    name = f"SharpLink.Cli.{VERSION}.nupkg"
    archive = feed / name
    shutil.copyfile(options.tools / name, archive)
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    if options.sha256 and digest != options.sha256:
        raise ValueError("CLI package digest mismatch")
    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    ET.SubElement(sources, "add", key="cli", value=str(feed))
    ET.ElementTree(config).write(work / "tool.config", encoding="utf-8", xml_declaration=True)
    tools = work / "tools"
    run("dotnet", "tool", "install", "SharpLink.Cli", "--version", VERSION, "--tool-path", tools,
        "--configfile", work / "tool.config")
    installed, = tools.rglob("SharpLink.Cli.dll")
    with ZipFile(archive) as package:
        if installed.read_bytes() != package.read("tools/net10.0/any/SharpLink.Cli.dll"):
            raise ValueError("CLI does not match the installed candidate")
    return tools / ("sharplink.exe" if os.name == "nt" else "sharplink")


def build(work, options, run, folder, assembly, sources, packages):
    project = work / folder
    project.mkdir(exist_ok=True)
    for name in ("Inputs", *sources):
        shutil.copyfile(HERE / f"{name}.cs", project / f"{name}.cs")
    root = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = ET.SubElement(root, "PropertyGroup")
    for key, value in dict(TargetFramework=options.framework, AssemblyName=assembly, OutputType="Exe",
                           ImplicitUsings="enable", Nullable="enable", UseAppHost="false",
                           UseSharedCompilation="false").items():
        ET.SubElement(props, key).text = value
    group = ET.SubElement(root, "ItemGroup")
    for name in packages:
        ET.SubElement(group, "PackageReference", Include="SharpLink." + name, Version=f"[{VERSION}]")
    path = project / "Sample.csproj"
    ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)
    run("dotnet", "build", path, "-c", "Release", "-v", "minimal", "-p:RestoreConfigFile=" + str(work / "NuGet.Config"))
    output = project / "bin" / "Release" / options.framework
    # Prove the actual runtime DLLs came from this batch, including transitive references.
    for dll in output.glob("SharpLink.*.dll"):
        package_id = "SharpLink.Core" if dll.stem in ("SharpLink.Server", "SharpLink.Client") else dll.stem
        with ZipFile(options.libraries / f"{package_id}.{VERSION}.nupkg") as package:
            if dll.read_bytes() != package.read(f"lib/{options.framework}/{dll.name}"):
                raise ValueError(f"{folder} loaded a different {dll.name}")
    if assembly != CONTRACTS:
        excluded = [CONTRACTS, "SharpLink.Generator", "SharpLink.Transport.Quic", "SharpLink.Compression.Zstd"]
        if "DynamicClient.Emit" not in packages:
            excluded.append("SharpLink.DynamicClient.Emit")
        if any((output / f"{name}.dll").exists() for name in excluded):
            raise ValueError(f"Unexpected assembly in {folder}")
    return output / f"{assembly}.dll"


def ready(work, server):
    deadline = time.monotonic() + 60
    while not (work / "ready").exists():
        if server.poll() is not None:
            raise RuntimeError(f"Server exited during startup ({server.returncode})")
        if time.monotonic() > deadline:
            raise TimeoutError("Server did not finish the baseline calls")
        time.sleep(0.1)
    return (work / "ready").read_text(encoding="utf-8").splitlines()


def exercise(work, options):
    env = isolate(work)
    rpc_env = dict(env, SCHEMA_MODES_TOKEN=secrets.token_hex(32))

    def run(*args, rpc=False):
        subprocess.run(args, cwd=work, env=rpc_env if rpc else env, check=True, timeout=240)

    run(sys.executable, "-B", ROOT / "eng/package_inventory.py", "--consumer-config",
        options.libraries.resolve(strict=True), work / "NuGet.Config")
    cli = install(work, options, run)
    host = build(work, options, run, "host", CONTRACTS, ["Contract", "Typed", "Host"], ["Core", "Schema"])
    interpreted = build(work, options, run, "json", "Interpreted", ["Discovery", "Interpreted"], ["DynamicClient"])
    emitted = build(work, options, run, "emit", "Emitted", ["Discovery", "Emitted"], ["DynamicClient.Emit"])

    with subprocess.Popen(["dotnet", host], cwd=work, env=rpc_env, stdin=subprocess.PIPE, text=True) as server:
        try:
            port, fingerprint = ready(work, server)
            address = f"127.0.0.1:{port}"

            def command(action, *args, expect=0):
                result = subprocess.run([cli, action, address, *args, "--auth-env", "SCHEMA_MODES_TOKEN", "--verbose"],
                                        cwd=work, env=rpc_env, capture_output=True, text=True, timeout=45)
                if result.returncode != expect or rpc_env["SCHEMA_MODES_TOKEN"] in result.stderr + result.stdout:
                    raise ValueError(f"CLI {action} returned an unexpected status or disclosed credentials")
                if "Endpoint" not in result.stderr or address not in result.stderr or (expect and result.stdout):
                    raise ValueError(f"CLI {action} did not separate data and diagnostics")
                return result

            descriptor = json.loads((work / "local.json").read_bytes())
            contract_id = str(descriptor["contractId"])
            methods = {entry["name"]: entry["methodId"] for entry in descriptor["methods"]}
            listing = json.loads(command("list").stdout)
            if listing != [dict(contractName="SchemaModes.IStore", contractId=contract_id, assemblyHash=fingerprint)]:
                raise ValueError("Discovered contract or owner differs from the producer")

            def invoke(method, *flags):
                result = command("call", "IStore", method, *flags)
                shape = "NamedStream" if method == "CombineAsync" else "Unary"
                if (f"Contract {contract_id} owner {fingerprint}" not in result.stderr or
                        f"Method {methods[method]} shape {shape}" not in result.stderr):
                    raise ValueError("Missing contract or method diagnostic")
                return [json.loads(line) for line in result.stdout.splitlines()]

            tiny = dict(A=2, B=-1, Timestamp=9007199254740993)
            if invoke("TinyAsync", "--json", json.dumps(dict(value=tiny))) != [dict(tiny, Timestamp=9007199254740994)]:
                raise ValueError("CLI lost Int64 precision")
            bulk = dict(Seq=-8000000001, Info=dict(Tag="cli", Revision=7), Payload="AQID")
            if invoke("BulkAsync", "--json", json.dumps(dict(value=bulk))) != [
                    dict(bulk, Info=dict(Tag="cli", Revision=8), Payload="AwIB")]:
                raise ValueError("CLI lost byte payload")
            records = invoke("CombineAsync", "--streams", '{"right":[17,25],"left":[19,23]}')
            items = [dict(type="item", seq=i, data=n) for i, n in enumerate([19, 23, 17, 25])]
            if records != [*items, dict(type="terminal", count=4, status="ok")]:
                raise ValueError("Wrong named stream or missing terminal")
            schema = work / "schema.json"
            if command("get", "SchemaModes.IStore", "--output", schema).stdout:
                raise ValueError("File output unexpectedly wrote to stdout")
            previous = schema.read_bytes()
            rejected = command("get", "SchemaModes.IMissing", "--output", schema, "--force", expect=4)
            if "NotFound" not in rejected.stderr or schema.read_bytes() != previous:
                raise ValueError("An unknown contract modified the schema or lost the rejection diagnostic")
            if schema.read_bytes() != (work / "local.json").read_bytes():
                raise ValueError("Refusing to compile a schema different from this sample's local contract")
            print("Canonical schema SHA-256", hashlib.sha256(schema.read_bytes()).hexdigest(), flush=True)
            pulled = work / "pulled"
            pulled.mkdir()
            run(cli, "pull", "--schema", schema, "--output", pulled / "Contract.cs")
            typed = build(work, options, run, "pulled", CONTRACTS, ["Typed", "Pulled"], ["Core"])
            run("dotnet", typed, port, fingerprint, rpc=True)
            for mode in ("2a", "2b"):
                run("dotnet", interpreted, port, fingerprint, mode, rpc=True)
            run("dotnet", emitted, port, fingerprint, rpc=True)
            server.communicate("verify\n", timeout=45)
            if server.returncode != 0:
                raise RuntimeError(f"Server verification failed ({server.returncode})")
            print(f"CLI_PACKAGE_LIVE_PASS framework={options.framework} owner={fingerprint} "
                  "list=1 unknown=4 int64=exact bytes=exact streams=4 terminal=ok stderr=isolated", flush=True)
        finally:
            if server.poll() is None:
                server.kill()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--libraries", type=Path, default=ROOT / "artifacts/nuget")
    parser.add_argument("--tools", type=Path, default=ROOT / "artifacts/cli")
    parser.add_argument("--sha256", help="Expected digest of the candidate CLI archive")
    parser.add_argument("--framework", choices=["net10.0", "net11.0"], default="net10.0")
    with tempfile.TemporaryDirectory(prefix="sharplink-schema-") as directory:
        exercise(Path(directory).resolve(), parser.parse_args())


if __name__ == "__main__":
    main()
