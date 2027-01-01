#!/usr/bin/env python3
"""Compile and run isolated NuGet-only consumers against a single local release."""

import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from package_inventory import DEPENDENCIES, TARGETS, consumer_config, is_product

ROOT = Path(__file__).resolve().parents[1]
# SharpPack is a meta-package. Its core and generator can also leak separately
# into a restore graph without an explicit SharpPack dependency.
OPTIONAL_PACKAGES = {
    "SharpLink.Serializer.SharpPack": {"sharppack", "sharppack.core", "sharppack.generator"},
    "SharpLink.Compression.Zstd": {"zstdsharp.port"},
}

PROJECT_TEMPLATE = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{framework}</TargetFramework>
    <DefineConstants>$(DefineConstants);{case}</DefineConstants>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
{references}
  </ItemGroup>
  <Target Name="VerifyGeneratorCount" BeforeTargets="CoreCompile" DependsOnTargets="ResolvePackageAssets">
    <ItemGroup>
      <_Generator Include="@(Analyzer)" Condition="'%(Analyzer.Filename)' == 'SharpLink.Generator'" />
    </ItemGroup>
    <Error Condition="'@(_Generator->Count())' != '{generators}'" Text="Expected {generators} SharpLink.Generator instances. Got @(_Generator)" />
  </Target>
</Project>
"""
# The footprint and dynamic publishers all consume Core and require one generator.
PROJECT = PROJECT_TEMPLATE.replace("{generators}", "1")


def closure(references):
    names = set(references)
    for package in reversed(DEPENDENCIES):
        if package in names:
            names.update(DEPENDENCIES[package])
    return names


def verify_assets(assets, framework, references, version, feed, cache):
    # Core-only and Core+Sdk have identical transitive graphs. Check the actual
    # entry points as well so an implicit SDK reference cannot mask a broken Core.
    project = assets["project"]["frameworks"][framework.partition("/")[0]]
    direct = {name for name in project["dependencies"] if is_product(name)}
    if direct != set(references):
        raise ValueError(f"Expected direct references {references}, got {sorted(direct)}")
    expected = {f"{name}/{version}" for name in closure(references)}
    libraries = assets["targets"][framework]
    actual = {key for key in libraries if is_product(key.split("/")[0])}
    if actual != expected:
        raise ValueError(f"{references}: expected {sorted(expected)}, got {sorted(actual)}")
    if any(item["type"] != "package" for item in libraries.values()):
        raise ValueError("Consumer used a project reference")
    for key in expected:
        name = key.split("/")[0]
        record = assets["libraries"][key]
        local = feed / f"{name}.{version}.nupkg"
        restored = cache / record["path"] / local.name.lower()
        digest = hashlib.sha512(local.read_bytes()).digest()
        if (record["sha512"] != base64.b64encode(digest).decode() or
                hashlib.sha512(restored.read_bytes()).digest() != digest):
            raise ValueError(f"Package bytes differ from local feed: {key}")
    web = {key for key, item in libraries.items() if "Microsoft.AspNetCore.App" in item.get("frameworkReferences", [])}
    expected_web = {f"SharpLink.Interop.JsonRpc/{version}"} if "SharpLink.Interop.JsonRpc" in references else set()
    if web != expected_web:
        raise ValueError(f"Unexpected web framework dependency: {web}")
    packages = {key.partition("/")[0].casefold() for key in libraries}
    if ("microsoft.extensions.dependencyinjection" in packages) != ("SharpLink.Hosting" in references):
        raise ValueError(f"{references}: only SharpLink.Hosting should restore the DI container")
    optional = {name for name in packages if name.partition(".")[0] in {"sharppack", "zstdsharp"}}
    required = {name for adapter in references for name in OPTIONAL_PACKAGES.get(adapter, ())}
    if optional != required:
        raise ValueError(f"{references}: expected optional dependencies {sorted(required)}, got {sorted(optional)}")
    for key, item in libraries.items():
        if key.casefold().startswith(("microsoft.aspnetcore.", "microsoft.codeanalysis.")):
            raise ValueError(f"Unexpected consumer dependency: {key}")
        if any(Path(asset).name.casefold() == "sharplink.generator.dll" for group in ("runtime", "runtimeTargets")
               for asset in item.get(group, {})):
            raise ValueError("Generator leaked into runtime assets")


CASES = {
    "Abstractions": ("SharpLink.Abstractions",),
    "Runtime": ("SharpLink.Runtime",),
    "Schema": ("SharpLink.Schema",),
    "SharpPack": ("SharpLink.Serializer.SharpPack",),
    "Zstd": ("SharpLink.Compression.Zstd",),
    "Dynamic": ("SharpLink.DynamicClient",),
    "Emit": ("SharpLink.DynamicClient.Emit",),
    "Contracts": ("SharpLink.Sdk",),
    "Application": ("SharpLink.Core",),
    "ExplicitSdk": ("SharpLink.Core", "SharpLink.Sdk"),
    "Hosted": ("SharpLink.Hosting",),
    "Gateway": ("SharpLink.Interop.JsonRpc",),
    "Quic": ("SharpLink.Transport.Quic",),
}


def run(feed, version, *, quic_only=False, frameworks=TARGETS):
    with tempfile.TemporaryDirectory(prefix="sharplink-consumer-") as temporary:
        root = Path(temporary)
        shutil.copyfile(ROOT / "global.json", root / "global.json")
        cache = root / "packages"
        env = {**os.environ, "NUGET_PACKAGES": str(cache)}
        config = root / "NuGet.config"
        consumer_config(feed).write(config, encoding="utf-8")
        for framework in frameworks:
            for name, references in CASES.items():
                if quic_only and name != "Quic":
                    continue
                project = root / framework / name
                project.mkdir(parents=True)
                items = "\n".join(f'    <PackageReference Include="{package}" Version="[{version}]" />'
                                  for package in references)
                generated = "SharpLink.Sdk" in closure(references)
                (project / "Consumer.csproj").write_text(PROJECT_TEMPLATE.format(
                    framework=framework, references=items, case=name.upper(), generators=int(generated)))
                source = "Program.cs" if generated else "Standalone.cs"
                shutil.copyfile(ROOT / "eng/v5-consumers" / source, project / "Program.cs")
                if name == "Quic":
                    shutil.copyfile(ROOT / "experiments/SharpLink.Transport.Quic.Tests/TestCertificates.cs",
                                    project / "TestCertificates.cs")
                print(f"Checking {framework} {name} {references}", flush=True)
                subprocess.run(["dotnet", "restore", "--configfile", config, "--no-http-cache"],
                               check=True, cwd=project, env=env)
                verify_assets(json.loads((project / "obj/project.assets.json").read_text()),
                              framework, references, version, feed, cache)
                subprocess.run(["dotnet", "run", "-c", "Release", "--no-restore"],
                               check=True, cwd=project, env=env, timeout=120)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--version", default=json.loads(Path(__file__).with_name("release-versions.json").read_text())["release"])
    parser.add_argument("--quic-only", action="store_true", help="Only run the additional QUIC platform check")
    parser.add_argument("--framework", choices=TARGETS, help="Select one target for a platform matrix job")
    options = parser.parse_args()
    run(options.feed, options.version, quic_only=options.quic_only,
        frameworks=[options.framework] if options.framework else TARGETS)
