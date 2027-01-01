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
    import socket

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

            def command(action, *args, expect=0, target=address, stream=False, interrupt=None):
                argv = [cli, action, target, *args, "--auth-env", "SCHEMA_MODES_TOKEN", "--verbose"]
                if interrupt is None:
                    result = subprocess.run(argv, cwd=work, env=rpc_env, capture_output=True, text=True, timeout=45)
                else:
                    result = interrupt_after_prefix(argv, work, rpc_env, interrupt)
                if rpc_env["SCHEMA_MODES_TOKEN"] in result.stderr + result.stdout:
                    raise ValueError(f"CLI {action} disclosed credentials")
                if result.returncode != expect:
                    raise ValueError(f"CLI {action} returned {result.returncode}, expected {expect}")
                if ("Endpoint" not in result.stderr or target not in result.stderr or
                        (expect and not stream and result.stdout)):
                    raise ValueError(f"CLI {action} did not separate data and diagnostics")
                return result

            # Keeping the port bound avoids a race with other local listeners.
            with socket.socket() as unavailable:
                unavailable.bind(("127.0.0.1", 0))
                target = f"127.0.0.1:{unavailable.getsockname()[1]}"
                for args in (("get", target, " "), ("pull", target, "\t"), ("call", target, "IStore", "  ")):
                    invalid = subprocess.run([cli, *args, "--verbose"], cwd=work, env=rpc_env,
                                             capture_output=True, text=True, timeout=30)
                    if (invalid.returncode != 2 or invalid.stdout or "Invalid arguments." not in invalid.stderr
                            or "Endpoint " in invalid.stderr):
                        raise ValueError("Expected a blank selector to be rejected before connecting")
                if "Endpoint unavailable." not in command("list", target=target, expect=3).stderr:
                    raise ValueError("Missing unavailable endpoint diagnostic")

            descriptor = json.loads((work / "local.json").read_bytes())
            contract_id = str(descriptor["contractId"])
            methods = {entry["name"]: entry["methodId"] for entry in descriptor["methods"]}
            listing = json.loads(command("list").stdout)
            if listing != [dict(contractName="SchemaModes.IStore", contractId=contract_id, assemblyHash=fingerprint)]:
                raise ValueError("Discovered contract or owner differs from the producer")

            def invoke(method, *flags, expect=0, interrupt=None):
                stream = method in ("CombineAsync", "ProbeAsync")
                result = command("call", "IStore", method, *flags, expect=expect, stream=stream, interrupt=interrupt)
                shape = "NamedStream" if stream else "Unary"
                if (f"Contract {contract_id} owner {fingerprint}" not in result.stderr or
                        f"Method {methods[method]} shape {shape}" not in result.stderr):
                    raise ValueError("Missing contract or method diagnostic")
                if stream:
                    return result
                return [json.loads(line) for line in result.stdout.splitlines()]

            tiny = dict(A=2, B=-1, Timestamp=9007199254740993)
            if invoke("TinyAsync", "--json", json.dumps(dict(value=tiny))) != [dict(tiny, Timestamp=9007199254740994)]:
                raise ValueError("CLI lost Int64 precision")
            bulk = dict(Seq=-8000000001, Info=dict(Tag="cli", Revision=7), Payload="AQID")
            if invoke("BulkAsync", "--json", json.dumps(dict(value=bulk))) != [
                    dict(bulk, Info=dict(Tag="cli", Revision=8), Payload="AwIB")]:
                raise ValueError("CLI lost byte payload")
            invalid = command("call", "IStore", "CombineAsync", "--streams", '{"left":[],"other":[]}', expect=2)
            if "stream names do not match" not in invalid.stderr:
                raise ValueError("Expected invalid stream names to fail before invocation")
            streams = '{"right":[17,25],"left":[19,23]}'
            success = invoke("CombineAsync", "--streams", streams)
            check_stream(success, [19, 23, 17, 25], "ok")
            prefix = [19, 17]
            for status, exit_code, diagnostic in (
                ("error", 5, "Execution or output failed. (DataLoss)"),
                ("timeout", 6, "Timed out."),
                ("cancelled", 130, "Cancelled."),
            ):
                started = time.monotonic()
                result = invoke("ProbeAsync", "--json", json.dumps({"fail": status == "error"}),
                                "--streams", streams, "--timeout", "5" if status == "timeout" else "60",
                                expect=exit_code, interrupt=prefix if status == "cancelled" else None)
                elapsed = time.monotonic() - started
                if status == "timeout" and not 4 <= elapsed < 20:
                    raise ValueError(f"Five second timeout completed in {elapsed:.3f} seconds")
                check_stream(result, prefix, status)
                if diagnostic not in result.stderr or "private probe failure" in result.stderr:
                    raise ValueError(f"Wrong or unsafe diagnostic for {status}")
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
                  "list=1 unknown=4 int64=exact bytes=exact streams=4 terminal=ok stderr=isolated "
                  "input=2 unavailable=3 error=5 timeout=6 cancelled=130 prefix=2 uploads_cancelled=6", flush=True)
        finally:
            if server.poll() is None:
                server.kill()


def items(values):
    return "".join(f'{{"type":"item","seq":{i},"data":{n}}}\n' for i, n in enumerate(values))


def check_stream(result, values, status):
    terminal = f'{{"type":"terminal","count":{len(values)},"status":"{status}"}}\n'
    if result.stdout != items(values) + terminal:
        raise ValueError(f"Wrong stream prefix, count or terminal for {status}")
    uploads = sorted(line for line in result.stderr.splitlines() if line.startswith("Upload "))
    exit_state = "count=2 status=completed" if status == "ok" else "count=1 status=cancelled"
    if uploads != [f"Upload slot {slot} exited {exit_state}" for slot in (0, 1)]:
        raise ValueError(f"Missing or unexpected upload exits for {status}")


def interrupt_after_prefix(argv, work, env, prefix):
    import signal

    # Windows targets Ctrl+Break at a console process group. Allocate a temporary
    # shared console for a headless runner, never broadcast to the parent group.
    allocated = False
    if os.name == "nt":
        import ctypes
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        if not kernel.GetConsoleProcessList(ctypes.byref(ctypes.c_ulong()), 1):
            if not kernel.AllocConsole():
                raise ctypes.WinError(ctypes.get_last_error())
            allocated = True
    try:
        flags = (dict(creationflags=subprocess.CREATE_NEW_PROCESS_GROUP) if os.name == "nt"
                 else dict(start_new_session=True))
        stdout, stderr = work / "interrupt.out", work / "interrupt.err"
        # File capture avoids blocking on readline or filling either pipe. Wait
        # for complete flushed records, never guess a startup delay.
        with stdout.open("wb") as out, stderr.open("wb") as err, subprocess.Popen(
                argv, cwd=work, env=env, stdout=out, stderr=err, stdin=subprocess.DEVNULL, **flags) as process:
            try:
                deadline = time.monotonic() + 30
                while True:
                    data = stdout.read_bytes()
                    if data.count(b"\n") >= len(prefix):
                        if data.replace(b"\r\n", b"\n") != items(prefix).encode():
                            raise ValueError("Unexpected output before interrupt")
                        break
                    if process.poll() is not None:
                        raise RuntimeError(f"CLI exited before interrupt ({process.returncode})")
                    if time.monotonic() >= deadline:
                        raise TimeoutError("Timed out waiting for CLI stream prefix")
                    time.sleep(0.02)
                process.send_signal(signal.CTRL_BREAK_EVENT if os.name == "nt" else signal.SIGINT)
                process.wait(timeout=15)
            finally:
                if process.poll() is None:
                    process.kill()
        return subprocess.CompletedProcess(argv, process.returncode, stdout.read_text(encoding="utf-8"),
                                           stderr.read_text(encoding="utf-8"))
    finally:
        if allocated:
            kernel.FreeConsole()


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
