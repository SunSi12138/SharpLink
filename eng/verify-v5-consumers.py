#!/usr/bin/env python3
"""Compile and run isolated NuGet-only consumers against a single local release."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile

from package_inventory import DEPENDENCIES, TARGETS, consumer_config, is_product

CASES = {
    "Contracts": ("SharpLink.Sdk",),
    "Application": ("SharpLink",),
    "ExplicitSdk": ("SharpLink", "SharpLink.Sdk"),
    "Hosted": ("SharpLink.Hosting",),
    "Quic": ("SharpLink.Transport.Quic",),
}

PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{framework}</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
{references}
  </ItemGroup>
  <Target Name="VerifyOneGenerator" BeforeTargets="CoreCompile" DependsOnTargets="ResolvePackageAssets">
    <ItemGroup>
      <_Generator Include="@(Analyzer)" Condition="'%(Analyzer.Filename)' == 'SharpLink.Generator'" />
    </ItemGroup>
    <Error Condition="'@(_Generator->Count())' != '1'" Text="Expected exactly one SharpLink.Generator. Got @(_Generator)" />
  </Target>
</Project>
"""

CONTRACT = """using System.Net;
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.Sdk;

if (SharpLinkGeneratedSchemas.Get<IEcho>().IsEmpty)
    throw new InvalidOperationException("The generated schema is missing.");

{main}

[RpcContract, SharpLinkDiscoverable]
public interface IEcho : IService
{{
    ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken);
}}
"""

APPLICATION = """using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
await using var listener = SharpLinkNode.CreateBuilder()
    .ListenTcp("in", IPAddress.Loopback, 0).AllowAnonymous("in").Build();
await using var local = await listener.CreateServiceAsync<IEcho>(new Echo(), Expose.On("in"), token);
await listener.StartAsync(token);
var port = ((IPEndPoint)listener.GetLocalEndPoint("in")!).Port;
await using var dialer = SharpLinkNode.CreateBuilder()
    .DialTcp("out", "127.0.0.1", port).AllowAnonymous("out").Build();
await dialer.StartAsync(token);
await using var session = await dialer.OpenSessionAsync("out", token);
if (await session.GetProxy<IEcho>().EchoAsync(42, token) != 42)
    throw new InvalidOperationException("The generated proxy returned the wrong value.");

[RpcService]
public sealed class Echo : IEcho
{
    public ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken)
        => ValueTask.FromResult(value);
}
"""


def closure(references):
    names = set(references)
    for package in reversed(DEPENDENCIES):
        if package in names:
            names.update(DEPENDENCIES[package])
    return names


def verify_assets(assets, framework, references, version):
    expected = {f"{name}/{version}" for name in closure(references)}
    libraries = assets["targets"][framework]
    actual = {key for key in libraries if is_product(key.split("/")[0])}
    if actual != expected:
        raise ValueError(f"{references}: expected {sorted(expected)}, got {sorted(actual)}")
    if any(item["type"] != "package" for item in libraries.values()):
        raise ValueError("Consumer used a project reference")
    for key, item in libraries.items():
        if key.startswith(("Microsoft.AspNetCore.", "Microsoft.CodeAnalysis.")):
            raise ValueError(f"Unexpected consumer dependency: {key}")
        if "Microsoft.AspNetCore.App" in item.get("frameworkReferences", []):
            raise ValueError(f"Unexpected framework dependency from {key}")
        if any(asset.endswith("/SharpLink.Generator.dll") for asset in item.get("runtime", {})):
            raise ValueError("Generator leaked into runtime assets")


def run(feed, version):
    with tempfile.TemporaryDirectory(prefix="sharplink-consumer-") as temporary:
        root = Path(temporary)
        env = {**os.environ, "NUGET_PACKAGES": str(root / "packages")}
        config = root / "NuGet.config"
        consumer_config(feed).write(config, encoding="utf-8")
        for framework in TARGETS:
            for name, references in CASES.items():
                project = root / framework / name
                project.mkdir(parents=True)
                items = "\n".join(f'    <PackageReference Include="{package}" Version="[{version}]" />'
                                  for package in references)
                (project / "Consumer.csproj").write_text(PROJECT.format(framework=framework, references=items))
                program = CONTRACT.format(main="" if name == "Contracts" else APPLICATION)
                (project / "Program.cs").write_text(program)
                print(f"Checking {framework} {name} {references}", flush=True)
                subprocess.run(["dotnet", "restore", "--configfile", config, "--no-http-cache"],
                               check=True, cwd=project, env=env)
                verify_assets(json.loads((project / "obj/project.assets.json").read_text()),
                              framework, references, version)
                subprocess.run(["dotnet", "run", "-c", "Release", "--no-restore"],
                               check=True, cwd=project, env=env, timeout=120)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--version", default=json.loads(Path(__file__).with_name("release-versions.json").read_text())["release"])
    options = parser.parse_args()
    run(options.feed, options.version)
