#!/usr/bin/env python3
"""Stage pinned published packages and external dependencies for verify-package-pairs.py."""

import argparse
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
GATE = ROOT / "eng/verify-package-pairs.py"
pairs = runpy.run_path(str(GATE))
require = pairs["require"]
HASHES = ROOT / "eng/package-hashes"
SOURCE = "https://api.nuget.org/v3-flatcontainer"
EXTERNAL = re.compile(r"(?:Microsoft|System)\.[a-zA-Z0-9_.-]+")
CONFIG = """<configuration>
  <packageSources><clear/>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3"/>
  </packageSources>
  <packageSourceMapping><packageSource key="nuget.org">
    <package pattern="Microsoft.*"/><package pattern="System.*"/>
  </packageSource></packageSourceMapping>
</configuration>"""


def download_published(directory, version, pins):
    directory.mkdir()
    inventory = {}
    for package in pairs["CORE"]:
        name = f"{package}.{version}.nupkg"
        url = f"{SOURCE}/{package.lower()}/{version}/{name.lower()}"
        path = directory / name
        with urllib.request.urlopen(url, timeout=60) as response:
            require(response.url == url, f"Unexpected NuGet redirect: {response.url}")
            with path.open("xb") as output:
                shutil.copyfileobj(response, output)
        inventory[name] = {"sha256": pairs["digest"](path).hex()}
    # Check the trusted pins before reading any package content. The gate independently
    # rechecks the bytes, nuspec identities and signatures before its local-only restores.
    pairs["check_pins"](pins, inventory)
    pairs["baseline_manifest"](directory, version, pairs["PUBLISHED"][version])


def direct_dependencies(directory, version):
    dependencies = {}
    for package in pairs["CORE"]:
        with ZipFile(directory / f"{package}.{version}.nupkg") as archive:
            spec = ET.fromstring(archive.read(f"{package}.nuspec"))
        for group in spec.findall("./{*}metadata/{*}dependencies"):
            groups = [group, *group.findall("./{*}group[@targetFramework='net10.0']")]
            for target in groups:
                for dependency in target.findall("./{*}dependency"):
                    name = dependency.get("id", "")
                    if name in pairs["CORE"]:
                        continue
                    require(EXTERNAL.fullmatch(name), f"Unexpected external dependency: {name}")
                    constraint = dependency.get("version", "")
                    require(re.fullmatch(r"\d+\.\d+\.\d+|\[\d+\.\d+\.\d+\]", constraint),
                            f"Unreviewed dependency version: {name} {constraint}")
                    require(dependencies.setdefault(name, constraint) == constraint,
                            f"Conflicting package requirements for {name}")
    require(dependencies, f"No net10.0 package dependencies for {version}")
    return dependencies


def stage_dependencies(assets, cache, feed, required):
    staged = set()
    for identity, library in assets["libraries"].items():
        name, version = identity.split("/")
        require(library["type"] == "package" and EXTERNAL.fullmatch(name)
                and re.fullmatch(r"\d+\.\d+\.\d+", version), f"Unexpected external asset: {identity}")
        filename = f"{name}.{version}.nupkg"
        source = cache / name.lower() / version / filename.lower()
        require(pairs["metadata"](source, name)[:2] == (name, version), f"Wrong external package: {identity}")
        destination = feed / filename
        if destination.exists():
            require(pairs["digest"](source) == pairs["digest"](destination), f"Conflicting bytes: {identity}")
        else:
            shutil.copyfile(source, destination)
        staged.add(name)
    require(set(required) <= staged, f"Missing dependencies: {sorted(set(required) - staged)}")


def restore_dependencies(work, feed, dependencies):
    # One fresh graph per SharpLink release. The bootstrap project contains only
    # external references, with no SharpLink packages or public SharpLink fallback.
    work.mkdir()
    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = ET.SubElement(project, "PropertyGroup")
    ET.SubElement(props, "TargetFramework").text = "net10.0"
    items = ET.SubElement(project, "ItemGroup")
    for name, version in sorted(dependencies.items()):
        ET.SubElement(items, "PackageReference", Include=name, Version=version)
    project_path = work / "External.csproj"
    ET.ElementTree(project).write(project_path, encoding="utf-8")
    config = work / "NuGet.config"
    config.write_text(CONFIG, encoding="utf-8")
    cache = work / "packages"
    env = dict(os.environ, NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(work / "http"),
               DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    subprocess.run([pairs["DOTNET"], "restore", project_path, "--configfile", config, "--no-cache",
                    "-p:DisableImplicitNuGetFallbackFolder=true", "-p:TreatWarningsAsErrors=true"],
                   env=env, cwd=work, check=True, timeout=180)
    assets = json.loads((work / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    stage_dependencies(assets, cache, feed, dependencies)


def verify(args):
    ledger = json.loads((ROOT / "eng/release-versions.json").read_text(encoding="utf-8"))
    candidate = ledger["release"]
    require(re.fullmatch("[a-f0-9]{40}", args.commit), "Expected the full source commit")
    packages = args.candidate.resolve()
    hashes = (args.candidate_hashes or packages / "SHA256SUMS").resolve(strict=True)
    manifest = pairs["smoke"]["package_manifest"](packages, candidate, args.commit)
    pairs["check_pins"](hashes, manifest)
    with tempfile.TemporaryDirectory(prefix="sharplink-release-boundary-") as temporary:
        work = Path(temporary).resolve()
        for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
            (work / name).write_text("<Project/>", encoding="utf-8")
        shutil.copyfile(ROOT / "global.json", work / "global.json")
        published = argparse.Namespace(
            baseline=work / "baseline", baseline_hashes=HASHES / "3.2.0.sha256",
            previous=work / "previous", previous_hashes=HASHES / "3.1.0.sha256",
            compatible=work / "compatible", compatible_hashes=HASHES / "3.0.0.sha256",
            legacy=work / "legacy", legacy_hashes=HASHES / "2.0.3.sha256")
        inputs = pairs["published_inputs"](published, ledger)
        feed = work / "dependencies"
        feed.mkdir()
        for version, directory, pins in inputs:
            download_published(directory, version, pins)
            restore_dependencies(work / version, feed, direct_dependencies(directory, version))
        restore_dependencies(work / candidate, feed, direct_dependencies(packages, candidate))
        command = [sys.executable, "-B", GATE, "--candidate", packages, "--candidate-hashes", hashes,
                   "--commit", args.commit, "--dependencies", feed,
                   "--baseline", published.baseline, "--baseline-hashes", published.baseline_hashes,
                   "--previous", published.previous, "--previous-hashes", published.previous_hashes,
                   "--compatible", published.compatible, "--compatible-hashes", published.compatible_hashes,
                   "--legacy", published.legacy, "--legacy-hashes", published.legacy_hashes]
        if args.unsigned_candidate:
            command.append("--unsigned-candidate")
        subprocess.run(command, cwd=ROOT, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--candidate", type=Path, default=ROOT / "artifacts/nuget",
                        help="Eight package and symbol pairs from the same build or signed release")
    parser.add_argument("--candidate-hashes", type=Path,
                        help="Trusted inventory for this exact batch (default: SHA256SUMS in candidate directory)")
    parser.add_argument("--commit", required=True, help="Full source SHA from the package nuspecs")
    parser.add_argument("--unsigned-candidate", action="store_true",
                        help="Prepublication only. Omit for signed downloads with their own inventory")
    verify(parser.parse_args())


if __name__ == "__main__":
    main()
