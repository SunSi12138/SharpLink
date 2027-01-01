#!/usr/bin/env python3
"""List regular SharpLink packages in publish order and check their packed assets."""

import argparse
from pathlib import Path
import xml.etree.ElementTree as ET
from zipfile import ZipFile


# Only direct product dependencies belong here. The SDK embeds its private generator.
V41_DEPENDENCIES = {
    "SharpLink.Abstractions": (),
    "SharpLink.Runtime": ("SharpLink.Abstractions",),
    "SharpLink.Sdk": ("SharpLink.Abstractions",),
    "SharpLink.Serializer.SharpPack": ("SharpLink.Abstractions",),
    "SharpLink.Client": ("SharpLink.Abstractions", "SharpLink.Runtime"),
    "SharpLink.Compression.Zstd": ("SharpLink.Runtime",),
    "SharpLink.Server": ("SharpLink.Abstractions", "SharpLink.Client", "SharpLink.Runtime"),
    "SharpLink.Hosting": ("SharpLink.Abstractions", "SharpLink.Client", "SharpLink.Runtime", "SharpLink.Server"),
    "SharpLink.Schema": ("SharpLink.Abstractions",),
    "SharpLink.DynamicClient": ("SharpLink.Client", "SharpLink.Schema"),
    "SharpLink.Interop.JsonRpc": ("SharpLink.Schema", "SharpLink.Server"),
    "SharpLink.DynamicClient.Emit": ("SharpLink.DynamicClient",),
}
V41_PACKAGES = tuple(V41_DEPENDENCIES)
LEGACY_PACKAGES = V41_PACKAGES[:8]
V40_PACKAGES = V41_PACKAGES[:11]
DEPENDENCIES = {
    "SharpLink.Abstractions": (),
    "SharpLink.Runtime": ("SharpLink.Abstractions",),
    "SharpLink.Sdk": ("SharpLink.Abstractions",),
    "SharpLink.Serializer.SharpPack": ("SharpLink.Abstractions",),
    "SharpLink.Compression.Zstd": ("SharpLink.Runtime",),
    "SharpLink.Core": ("SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Sdk"),
    "SharpLink.Hosting": ("SharpLink.Core",),
    "SharpLink.Schema": ("SharpLink.Abstractions",),
    "SharpLink.DynamicClient": ("SharpLink.Core", "SharpLink.Schema"),
    "SharpLink.Interop.JsonRpc": ("SharpLink.Core", "SharpLink.Schema"),
    "SharpLink.DynamicClient.Emit": ("SharpLink.DynamicClient",),
    "SharpLink.Transport.Quic": ("SharpLink.Core",),
}
PACKAGES = tuple(DEPENDENCIES)


def assemblies(package):
    return ("SharpLink.Server", "SharpLink.Client") if package == "SharpLink.Core" else (package,)


def is_product(name):
    return name.casefold() == "sharplink" or name.casefold().startswith("sharplink.")


TARGETS = ("net10.0", "net11.0")


def packages_for_version(version):
    major, minor, _ = version.split(".", 2)
    if int(major) < 4:
        return LEGACY_PACKAGES
    if int(major) == 4:
        return V40_PACKAGES if int(minor) == 0 else V41_PACKAGES
    return PACKAGES


def dependencies_for_version(version):
    packages = packages_for_version(version)
    if packages == PACKAGES:
        return DEPENDENCIES
    graph = {name: V41_DEPENDENCIES[name] for name in packages}
    if packages == LEGACY_PACKAGES:
        graph["SharpLink.Server"] = ("SharpLink.Abstractions", "SharpLink.Runtime")
    return graph


def dependency_groups(metadata, name, section):
    groups = metadata.findall(f"./{{*}}{section}/{{*}}group")
    targets = [group.get("targetFramework", "") for group in groups]
    if sorted(targets) != sorted(TARGETS):
        raise ValueError(f"{name}: expected {section} groups for {TARGETS}, got {targets}")
    return groups


def verify_dependencies(metadata, name, version):
    expected = dependencies_for_version(version)[name]

    for item in metadata.findall("./{*}packageTypes/{*}packageType"):
        if item.get("name", "").casefold() == "dotnettool":
            raise ValueError(f"{name}: a regular library cannot declare DotnetTool")
    if metadata.findall("./{*}dependencies/{*}dependency"):
        raise ValueError(f"{name}: unexpected ungrouped dependency")
    for group in dependency_groups(metadata, name, "dependencies"):
        target = group.get("targetFramework")
        actual = []
        for dependency in group.findall("./{*}dependency"):
            product = dependency.get("id", "")
            if (packages_for_version(version) == PACKAGES and name != "SharpLink.Hosting" and
                    product.casefold() == "microsoft.extensions.dependencyinjection"):
                raise ValueError(f"{name}/{target}: the DI container belongs in SharpLink.Hosting")
            if name == "SharpLink.DynamicClient.Emit" and product != "SharpLink.DynamicClient":
                raise ValueError(f"{name}/{target}: unexpected dependency {product}")
            if is_product(product):
                if dependency.get("version") not in (version, f"[{version}]"):
                    raise ValueError(f"{name}/{target}: wrong dependency version for {product}")
                actual.append(product)
        if sorted(actual) != sorted(expected):
            raise ValueError(f"{name}/{target}: expected dependencies {expected}, got {actual}")

    if name == "SharpLink.Core" and metadata.findall("./{*}frameworkReferences//{*}frameworkReference"):
        raise ValueError("SharpLink.Core must not require a shared web framework")
    if name == "SharpLink.Interop.JsonRpc":
        for group in dependency_groups(metadata, name, "frameworkReferences"):
            frameworks = [item.get("name") for item in group.findall("./{*}frameworkReference")]
            if frameworks != ["Microsoft.AspNetCore.App"]:
                raise ValueError(f"{name}/{group.get('targetFramework')}: expected Microsoft.AspNetCore.App")


def verify_assets(name, entries, symbols, version=None):
    extensions = (".pdb",) if symbols else (".dll", ".xml")
    expected = [f"lib/{tfm}/{assembly}{extension}" for tfm in TARGETS
                for assembly in assemblies(name) for extension in extensions]
    # A tool or compiler binary outside lib can be invisible in the restore
    # graph. Only use today's analyzer list when inspecting current packages.
    current = version is None or packages_for_version(version) == PACKAGES
    if current and name == "SharpLink.Sdk" and not symbols:
        source = Path(__file__).resolve().parents[1] / "src/SharpLink.Generator"
        props = ET.parse(source / "SharpLink.Generator.AnalyzerDependencies.props")
        analyzers = ["SharpLink.Generator"]
        for item in props.findall(".//_SharpLinkAnalyzerDependencyName"):
            analyzers.extend(item.attrib["Include"].split(";"))
        expected.extend(f"analyzers/dotnet/cs/{assembly}.dll" for assembly in analyzers)
    actual = []
    for item in entries:
        path = item.casefold()
        if path.startswith(("lib/", "ref/", "runtimes/")) and path.endswith((".dll", ".pdb", ".xml")):
            actual.append(item)
        elif current and (path.endswith((".dll", ".exe", ".pdb")) or path.startswith("tools/")):
            actual.append(item)
    if sorted(actual) != sorted(expected):
        raise ValueError(f"{name}: expected {expected}, got {actual}")


def verify_contents(directory, version):
    for name in packages_for_version(version):
        with ZipFile(directory / f"{name}.{version}.nupkg") as package:
            verify_assets(name, package.namelist(), symbols=False, version=version)
            metadata = ET.fromstring(package.read(f"{name}.nuspec")).find("./{*}metadata")
            if metadata is None:
                raise ValueError(f"{name}: missing nuspec metadata")
            verify_dependencies(metadata, name, version)
        with ZipFile(directory / f"{name}.{version}.snupkg") as symbols:
            verify_assets(name, symbols.namelist(), symbols=True, version=version)


def consumer_config(feed):
    # Keep SharpLink.* pinned to this batch even when the same version is public.
    template = Path(__file__).resolve().parents[1] / "test/SharpLink.PackageSmoke/NuGet.config"
    config = ET.parse(template)
    key = "SharpLink package smoke feed"
    local = config.findall(f"./packageSources/add[@key='{key}']")
    rules = config.findall(f"./packageSourceMapping/packageSource[@key='{key}']/package")
    if len(local) != 1 or [rule.get("pattern") for rule in rules] != ["SharpLink", "SharpLink.*"]:
        raise ValueError("Expected the local SharpLink package source mapping")
    local[0].set("value", str(feed.resolve(strict=True)))
    return config


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", help="Select a release line (default: current)")
    actions = parser.add_mutually_exclusive_group()
    actions.add_argument("--verify", type=Path, help="Check archives from this directory")
    actions.add_argument("--consumer-config", type=Path, nargs=2, metavar=("FEED", "CONFIG"),
                         help="Write a NuGet.config bound to this feed")
    options = parser.parse_args()
    if options.verify:
        if not options.version:
            parser.error("--verify requires --version")
        verify_contents(options.verify, options.version)
    elif options.consumer_config:
        feed, output = options.consumer_config
        consumer_config(feed).write(output, encoding="utf-8", xml_declaration=True)
    else:
        packages = packages_for_version(options.version) if options.version else PACKAGES
        print(*packages, sep="\n")


if __name__ == "__main__":
    main()
