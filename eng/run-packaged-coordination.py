#!/usr/bin/env python3
"""Compile the public coordination smoke and its plugins with an isolated release package feed."""

import argparse
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
HOST = "SharpLink.VersionInventorySmoke"
CONTRACT = "SharpLink.DynamicPlugin.Contracts"
SERVICE = "SharpLink.DynamicPlugin.Services"

spec = importlib.util.spec_from_file_location("packaged_smoke", ROOT / "eng/run-packaged-trim-smoke.py")
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)


def stage_project(work, source_name, name, packages, *, host=False, project_reference=None, directory=None,
                  release_variant=False):
    source = ROOT / "test" / source_name
    dest = work / (directory or name)
    dest.mkdir()
    for file in sorted(source.glob("*.cs")):
        shutil.copyfile(file, dest / file.name)
    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = ET.SubElement(project, "PropertyGroup")
    for key, value in {
        "TargetFramework": "net10.0", "AssemblyName": name, "ImplicitUsings": "enable",
        "Nullable": "enable", "TreatWarningsAsErrors": "true", "IsPackable": "false",
        "OutputType": "Exe" if host else "Library",
    }.items():
        ET.SubElement(props, key).text = value
    if release_variant:
        ET.SubElement(props, "DefineConstants").text = "$(DefineConstants);SHARPLINK_PACKAGED_COORDINATION_R2"
    references = ET.SubElement(project, "ItemGroup")
    for package, version in packages.items():
        ET.SubElement(references, "PackageReference", Include=package, Version=version)
    if project_reference:
        ET.SubElement(references, "ProjectReference", Include=f"../{project_reference}/{project_reference}.csproj")
    output = dest / f"{name}.csproj"
    ET.indent(project)
    ET.ElementTree(project).write(output, encoding="utf-8")
    return output


def verify_assets(assets, cache, manifest, version, expected_project):
    references, packages = set(), {}
    for identity, library in assets["libraries"].items():
        name, resolved_version = identity.split("/", 1)
        if library["type"] == "project":
            references.add(name)
            continue
        if library["type"] != "package":
            raise ValueError(f"Unexpected dependency type: {identity}")
        if name != "SharpLink" and not name.startswith("SharpLink."):
            continue
        filename = f"{name}.{resolved_version}.nupkg"
        if resolved_version != version or filename not in manifest:
            raise ValueError(f"Out-of-closure product dependency: {identity}")
        expected = manifest[filename]
        resolved = cache / library["path"] / filename.lower()
        if library["sha512"] != expected["sha512"] or smoke.digest(resolved).hex() != expected["sha256"]:
            raise ValueError(f"Restored package differs from the release gate: {identity}")
        packages[name] = resolved_version
    expected_references = {expected_project} if expected_project else set()
    if references != expected_references or "SharpLink.Sdk" not in packages:
        raise ValueError(f"Unexpected project and package ownership: {references}, {packages}")
    return packages


def run_process_pair(host, plugins, handoff, output, env, evidence, transport="tcp", initiator=None):
    handoff.mkdir()
    inputs = ["dotnet", str(host), "process-coordination"]
    suffix = [str(plugins), str(handoff)]
    label = ""
    if initiator:
        suffix.extend([transport, initiator])
        label = f"-{transport}-{initiator}"
    server_args, client_args = [*inputs, "server", *suffix], [*inputs, "client", *suffix]
    server_log, client_log = output / f"server-process{label}.log", output / f"client-process{label}.log"
    with server_log.open("w") as server_file, client_log.open("w") as client_file:
        server = subprocess.Popen(server_args, env=env, cwd=ROOT, stdout=server_file, stderr=subprocess.STDOUT)
        try:
            client = subprocess.run(client_args, env=env, cwd=ROOT, stdout=client_file,
                                    stderr=subprocess.STDOUT, timeout=40)
            evidence["commands"].append(dict(argv=client_args, exitCode=client.returncode, log=client_log.name))
            if client.returncode:
                raise RuntimeError(f"Packaged client returned {client.returncode}; see {client_log.name}")
            server.wait(timeout=10)
        finally:
            if server.poll() is None:
                server.kill()
                server.wait()
            evidence["commands"].append(dict(argv=server_args, exitCode=server.returncode, log=server_log.name))
    markers = [
        (server_log, "PACKAGE_COORDINATION_PROCESS_R1_UNLOADED same-session=true"),
        (server_log, "PACKAGE_COORDINATION_PROCESS_SERVER_PASS original-drained=true"),
        (client_log, "PACKAGE_COORDINATION_PROCESS_CLIENT_PASS same-session=true different-implementation=true"),
    ]
    if server.returncode or any(log.read_text().splitlines().count(marker) != 1 for log, marker in markers):
        raise RuntimeError("Missing either independent endpoint's verified completion")
    case = dict(name="tcp-two-process-r2", status="passed", markers=[marker for _, marker in markers])
    if initiator:
        prefix = f"PACKAGE_COORDINATION_APPROVED transport={transport} initiator={initiator} "
        votes = [[line for line in log.read_text().splitlines() if line.startswith("PACKAGE_COORDINATION_APPROVED ")]
                 for log in (server_log, client_log)]
        if len(votes[0]) != 1 or votes[0] != votes[1] or not votes[0][0].startswith(prefix):
            raise RuntimeError(f"Expected one matching approval at each endpoint: {votes}")
        case.update(name=f"{transport}-{initiator}-two-process-r2", approval=votes[0][0])
    evidence["cases"].append(case)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package-directory", type=Path, required=True)
    parser.add_argument("--pack-revision", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--cross-process", action="store_true", help="Run only the independently built R1-to-R2 deployment")
    parser.add_argument("--transport", choices=("tcp", "shared-memory", "both"),
                        help="Opt in to explicit two-process approvals (default transport: tcp)")
    parser.add_argument("--initiator", choices=("server", "client", "both"),
                        help="Opt in to explicit two-process approvals (default initiator: server)")
    parser.add_argument("--dependencies", type=Path, help="Use only a local directory for non-product packages")
    args = parser.parse_args()
    if (args.transport or args.initiator) and not args.cross_process:
        parser.error("--transport and --initiator require --cross-process")
    if args.dependencies is not None and not args.dependencies.is_dir():
        parser.error("--dependencies must be a local package directory")
    evidence_dir = args.output.resolve()
    evidence_dir.mkdir(parents=True)
    work = evidence_dir.parent / (evidence_dir.name + "-projects")
    work.mkdir()
    evidence = dict(status="failed", pack_revision=args.pack_revision, commands=[], graphs={}, cases=[])
    try:
        version = json.loads((ROOT / "eng/release-versions.json").read_text())["release"]
        evidence.update(version=version, rid=smoke.native_rid())
        feed = args.package_directory.resolve()
        manifest = smoke.package_manifest(feed, version, args.pack_revision)
        if args.dependencies is None:
            config = smoke.consumer_config(feed)
        else:
            config = ET.ElementTree(ET.fromstring("""<configuration>
              <packageSources><clear/></packageSources>
              <packageSourceMapping>
                <packageSource key="product"><package pattern="SharpLink"/><package pattern="SharpLink.*"/></packageSource>
                <packageSource key="deps"><package pattern="Microsoft.*"/><package pattern="System.*"/>
                  <package pattern="SharpPack*"/></packageSource>
              </packageSourceMapping>
            </configuration>"""))
            sources = config.find("./packageSources")
            ET.SubElement(sources, "add", key="product", value=str(feed))
            ET.SubElement(sources, "add", key="deps", value=str(args.dependencies.resolve()))
        config.write(work / "NuGet.config", encoding="utf-8", xml_declaration=True)
        cache = work / "packages"
        env = os.environ | dict(NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(work / "http"))

        def run(command, log):
            return smoke.run(command, evidence_dir / log, env, evidence)

        def released(*names):
            return {"SharpLink." + name: f"[{version}]" for name in names}

        props = ET.parse(ROOT / "Directory.Packages.props")
        sharp_pack = props.find(".//PackageVersion[@Include='SharpPack']").get("Version")
        container = "Microsoft.Extensions.DependencyInjection"
        di_version = props.find(f".//PackageVersion[@Include='{container}']").get("Version")
        projects = [
            stage_project(work, "SharpLink.DynamicContracts", CONTRACT,
                          released("Sdk", "Serializer.SharpPack") | {"SharpPack": sharp_pack}),
            stage_project(work, "SharpLink.DynamicServices", SERVICE, released("Sdk"), project_reference=CONTRACT),
            stage_project(work, HOST, HOST, released("Core", "Sdk", "Serializer.SharpPack") |
                          {container: f"[{di_version}]"}, host=True),
        ]
        r2 = None
        if args.cross_process:
            r2 = stage_project(work, "SharpLink.DynamicServices", SERVICE, released("Sdk"),
                               project_reference=CONTRACT, directory="r2", release_variant=True)
            projects.append(r2)
        run(["dotnet", "--info"], "sdk.log")
        for project in projects:
            name = project.stem
            label = name + ".r2" if project == r2 else name
            run(["dotnet", "restore", project, "--force", "--no-cache", "--configfile", work / "NuGet.config"],
                label + ".restore.log")
            assets = json.loads((project.parent / "obj/project.assets.json").read_text())
            smoke.write_json(evidence_dir / (label + ".assets.json"), assets)
            evidence["graphs"][label] = verify_assets(assets, cache, manifest, version,
                                                        CONTRACT if name == SERVICE else None)
            run(["dotnet", "build", project, "-c", "Release", "--no-restore", "--disable-build-servers"], label + ".build.log")
        if "SharpLink.Core" not in evidence["graphs"][HOST]:
            raise ValueError("The host did not restore the SharpLink.Core application package")
        plugins = work / "deployment"
        plugins.mkdir()
        for name in (CONTRACT, SERVICE):
            shutil.copyfile(work / name / "bin/Release/net10.0" / (name + ".dll"), plugins / (name + ".dll"))
        host = work / HOST / "bin/Release/net10.0" / (HOST + ".dll")
        host_deps = json.loads(host.with_suffix(".deps.json").read_text())
        if {CONTRACT, SERVICE} & {key.split("/", 1)[0] for key in host_deps["libraries"]}:
            raise ValueError("The application statically references a dynamic plugin")

        if r2 is not None:
            (plugins / "r1").mkdir()
            (plugins / "r2").mkdir()
            (plugins / (SERVICE + ".dll")).rename(plugins / "r1" / (SERVICE + ".dll"))
            shutil.copyfile(r2.parent / "bin/Release/net10.0" / (SERVICE + ".dll"),
                            plugins / "r2" / (SERVICE + ".dll"))
            if args.transport or args.initiator:
                transports = ("tcp", "shared-memory") if args.transport == "both" else (args.transport or "tcp",)
                initiators = ("client", "server") if args.initiator == "both" else (args.initiator or "server",)
                for transport in transports:
                    for initiator in initiators:
                        handoff = work / f"handoff-{transport}-{initiator}"
                        run_process_pair(host, plugins, handoff, evidence_dir, env, evidence, transport, initiator)
                if len(evidence["cases"]) != len(transports) * len(initiators):
                    raise RuntimeError("Incomplete deployment matrix")
            else:
                run_process_pair(host, plugins, work / "handoff", evidence_dir, env, evidence)
            evidence["status"] = "passed"
            return 0

        cases = [
            ("tcp-manual", ("coordinate", "tcp", "manual"), (
                "VERSION_DEFERRAL_PASS transport=tcp distinct=true client=true server=true fresh-retry=true",
                "VERSION_COORDINATION_PASS transport=tcp mode=manual exact=true original-drained=true",
            )),
            ("shm-automatic", ("coordinate", "shared-memory", "automatic"), (
                "VERSION_COORDINATION_PASS transport=shared-memory mode=automatic exact=true original-drained=true",
            )),
            ("tcp-independent-endpoints", ("independent-endpoints", "tcp", "static"), (
                "VERSION_INDEPENDENT_ENDPOINTS_PASS transport=tcp topology=static isolated=true refreshed=true",
            )),
        ]
        for name, argv, markers in cases:
            output = run(["dotnet", host, *argv, plugins], name + ".log")
            if any(output.splitlines().count(marker) != 1 for marker in markers):
                raise ValueError(f"{name}: missing exact public API success marker")
            evidence["cases"].append(dict(name=name, status="passed", markers=markers))
        evidence["status"] = "passed"
    finally:
        smoke.write_json(evidence_dir / "evidence.json", evidence)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
