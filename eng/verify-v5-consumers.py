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

from package_inventory import DEPENDENCIES, TARGETS, assemblies, consumer_config, is_product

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
    tfm = framework.partition("/")[0]
    project = assets["project"]["frameworks"][tfm]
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
        # Each archive contains both TFMs. NativeAOT consumes these selections
        # before publishing a single executable with no managed DLLs to compare.
        selected = libraries[key]
        paths = {f"lib/{tfm}/{dll}.dll" for dll in assemblies(name)}
        for group in ("compile", "runtime"):
            entries = selected.get(group)
            if not isinstance(entries, dict) or entries.keys() != paths:
                raise ValueError(f"Unexpected {group} assets for {key} on {framework}: {entries}")
        if selected.get("runtimeTargets"):
            raise ValueError(f"Unexpected RID-specific assets for {key} on {framework}")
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


def check_legacy_diagnostic(result):
    errors = {line.split("error ", 1)[1] for line in result.stdout.splitlines() if "error " in line}
    diagnostic = next(iter(errors)) if len(errors) == 1 else ""
    if (result.returncode != 1 or not diagnostic.startswith("SHARPLINK068: Assembly 'Api6Plugin,") or
            "Rebuild/regenerate" not in diagnostic or "API 7, Protocol 4" not in diagnostic):
        raise ValueError(f"Expected only the packaged API 6 rejection:\n{result.stdout}")
    print(diagnostic, flush=True)


def check_projections(root, framework, feed, version, env):
    """Compile the SDK-only contract once and consume its binary from a Core application."""
    fixtures = ROOT / "test"
    examples = ROOT / "eng/v5-consumers"
    sources = {
        "ProjectionContracts": [fixtures / "SharpLink.ReferenceRooting.PackageContracts/IReferencedPackageService.cs"],
        "Api6Plugin": [examples / "Api6Plugin.cs"],
        "ProjectionConsumer": [
            examples / "ProjectionConsumer.cs",
            fixtures / "SharpLink.ReferenceRooting.PackageServices/ReferencedPackageService.cs",
            fixtures / "SharpLink.ReferenceRooting.PackageClient/ProjectionChannel.cs",
            fixtures / "SharpLink.ReferenceRooting.PackageClient/ProjectionProbe.cs",
        ],
    }
    build = ["dotnet", "build", "-c", "Release", "--no-restore"]
    for name, package in (("ProjectionContracts", "SharpLink.Sdk"), ("Api6Plugin", None),
                          ("ProjectionConsumer", "SharpLink.Core")):
        project = root / framework / name
        project.mkdir(parents=True)
        for source in sources[name]:
            shutil.copyfile(source, project / source.name)
        items = f'    <PackageReference Include="{package}" Version="[{version}]" />' if package else ""
        if name == "ProjectionConsumer":
            items += """
    <Reference Include="ProjectionContracts" HintPath="../ProjectionContracts/bin/Release/$(TargetFramework)/ProjectionContracts.dll" />
    <Reference Include="Api6Plugin" HintPath="../Api6Plugin/bin/Release/$(TargetFramework)/Api6Plugin.dll"
               Aliases="legacy" Condition="'$(CheckLegacy)' == 'true'" />"""
        template = PROJECT_TEMPLATE if name == "ProjectionConsumer" else PROJECT_TEMPLATE.replace(
            "<OutputType>Exe", "<OutputType>Library")
        (project / f"{name}.csproj").write_text(template.format(
            framework=framework, references=items, case=name.upper(), generators=int(package is not None)))
        subprocess.run(["dotnet", "restore", "--configfile", root / "NuGet.config", "--no-http-cache"],
                       check=True, cwd=project, env=env)
        if package:
            verify_assets(json.loads((project / "obj/project.assets.json").read_text()),
                          framework, (package,), version, feed, root / "packages")
        subprocess.run(build, check=True, cwd=project, env=env, timeout=120)

    project = root / framework / "ProjectionConsumer"
    output = subprocess.check_output(["dotnet", f"bin/Release/{framework}/ProjectionConsumer.dll"],
                                     cwd=project, env=env, timeout=45, text=True)
    print(output, end="", flush=True)
    runtime, _, signatures = output.partition(" ")
    if runtime != framework or len(signatures.splitlines()) != 8:
        raise ValueError(f"Incomplete or wrong-runtime projection for {framework}: {output}")
    # Recompile the same successful consumer with only the earlier locator added.
    result = subprocess.run([*build, "--no-incremental", "--tl:off", "-p:CheckLegacy=true"], cwd=project,
                            env={**env, "DOTNET_CLI_UI_LANGUAGE": "en-US"}, timeout=120,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    check_legacy_diagnostic(result)
    return signatures


def run(feed, version, *, quic_only=False, frameworks=TARGETS):
    with tempfile.TemporaryDirectory(prefix="sharplink-consumer-") as temporary:
        root = Path(temporary)
        shutil.copyfile(ROOT / "global.json", root / "global.json")
        cache = root / "packages"
        env = {**os.environ, "NUGET_PACKAGES": str(cache)}
        config = root / "NuGet.config"
        consumer_config(feed).write(config, encoding="utf-8")
        reference = None
        for framework in frameworks:
            if not quic_only:
                signatures = check_projections(root, framework, feed, version, env)
                if reference is not None and signatures != reference:
                    raise ValueError(f"Contract or method signatures changed across frameworks:\n{reference}\n{signatures}")
                reference = signatures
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
