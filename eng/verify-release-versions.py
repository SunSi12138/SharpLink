#!/usr/bin/env python3
"""Enforce the reviewed version calibration against the reviewed published release boundary."""

import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET

def verify_transition(entry, observed, *, new_protocol_major=False):
    before, after, policy = entry["published"], entry["current"], entry["policy"]
    # Only published versions define migration boundaries.
    if "reservedDraftVersions" in entry or type(after) is not int:
        raise ValueError(f"Invalid release calibration for {entry['name']}: {policy}")

    if policy == "initial":
        valid = before is None and after == 1
    elif type(before) is not int:
        valid = False
    elif policy == "unchanged":
        valid = after == before
    elif policy == "increment":
        valid = after == before + 1
    elif policy == "major-reset":
        valid = (new_protocol_major and after == 0 and
                 (entry["name"] == "Protocol minor" or
                  entry["name"] == "Minimum compatible minor" and observed.get("Protocol minor") == 0))
    elif policy == "floor":
        valid = after == before + 1 and after == observed.get("Protocol minor")
    else:
        valid = False
    if not valid:
        raise ValueError(f"Invalid release calibration for {entry['name']}: {policy}")


def verify_install_pin(location, package, actual, version):
    if package.casefold() == "sharplink" and int(version.split(".")[0]) >= 5:
        raise ValueError(f"{location}: SharpLink belongs to a different project. Use SharpLink.Core.")
    if actual != version:
        raise ValueError(f"{location}: {package} expected {version}, found {actual}")


def verify_install_examples(path, version):
    # Only the current installation snippets are release pins. Migration examples
    # and the generated ABI identifier can legitimately contain older versions.
    pins = []
    for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        if line.lstrip().startswith("<PackageReference "):
            reference = ET.fromstring(line.strip())
            package = reference.get("Include", "")
            if package.casefold() == "sharplink" or package.startswith("SharpLink."):
                pins.append((number, package, reference.get("Version")))
        for command in re.finditer(
                r"\bdotnet (?:add (?:[\w./-]+ )?package|tool install(?: --global)?) "
                r"(SharpLink(?:\.[\w.]+)?)\b(?: --version ([\w.+-]+))?", line, re.IGNORECASE):
            pins.append((number, *command.groups()))
    if not pins:
        raise ValueError(f"{path}: no SharpLink installation examples found")
    for number, package, actual in pins:
        verify_install_pin(f"{path}:{number}", package, actual, version)


def verify_example_versions(root, version):
    for example in ("README.md", "doc/getting-started.md", "doc/cli.md", "doc/dynamic-client-emit.md",
                    "doc/json-rpc.md", "doc/schema-dynamic-client.md"):
        verify_install_examples(root / example, version)

    # The package smoke overrides this property, but consumers use the default.
    for path in (root / "samples").glob("*/*.csproj"):
        project = ET.parse(path)
        for reference in project.findall(".//PackageReference"):
            package = reference.get("Include", "")
            if package.casefold() != "sharplink" and not package.startswith("SharpLink."):
                continue
            actual = reference.get("Version")
            if actual == "$(SharpLinkPackageVersion)":
                actual = project.findtext(".//SharpLinkPackageVersion")
            verify_install_pin(path, package, actual, version)


def verify_generated_bindings(root, release, observed):
    shared = root / "src/SharpLink.Shared/GeneratedContractVersion.cs"
    revision = ".".join(release.split(".")[:2])
    identity = (f"sharplink-{revision}-api{observed['Generated ABI']}-protocol{observed['Protocol major']}"
                f"-schema-v{observed['Generated schema format']}")
    if f'const string AbiIdentity = "{identity}";' not in shared.read_text(encoding="utf-8-sig"):
        raise ValueError("Generated ABI identity does not reflect the release, API, protocol and schema")
    for project, source, aliases in (
        ("Abstractions", "SharpLinkGeneratedAssemblyManifest.cs",
         {"Api": "Api", "Protocol": "Protocol", "Schema": "Schema", "AbiIdentity": "AbiIdentity",
          "ProtocolMinor": "MinorVersion", "MinimumCompatibleMinor": "MinimumCompatibleMinorVersion"}),
        ("Generator", "RpcGenerator.ManifestEmitter.cs",
         {"GeneratedManifestApi": "Api", "GeneratedProtocolVersion": "Protocol",
          "GeneratedSchemaVersion": "Schema", "GeneratedAbiIdentity": "AbiIdentity"}),
    ):
        directory = root / f"src/SharpLink.{project}"
        csproj = ET.parse(directory / f"SharpLink.{project}.csproj")
        if not any((directory / item.get("Include", "").replace("\\", "/")).resolve() == shared.resolve()
                   for item in csproj.findall(".//Compile")):
            raise ValueError(f"{project} must compile the shared generated version constants")
        code = (directory / source).read_text(encoding="utf-8-sig")
        for name, target in aliases.items():
            if not re.search(rf"\bconst \w+ {name} = GeneratedContractVersion[.]{target};", code):
                raise ValueError(f"{project}.{name} must use GeneratedContractVersion.{target}")


def verify(root):
    manifest = json.loads((root / "eng/release-versions.json").read_text(encoding="utf-8"))
    if manifest["schemaVersion"] != 1:
        raise ValueError("Unknown version-calibration manifest schema")
    version = ET.parse(root / "Directory.Build.props").findtext(".//VersionPrefix")
    if version != manifest["release"]:
        raise ValueError(f"Release version {version} needs an explicitly reviewed calibration manifest")

    verify_example_versions(root, version)

    observed = {}
    new_protocol_major = False
    for entry in manifest["versions"]:
        matches = re.findall(entry["pattern"], (root / entry["path"]).read_text(encoding="utf-8-sig"))
        if len(matches) != 1 or int(matches[0]) != entry["current"]:
            raise ValueError(f"{entry['name']}: expected {entry['current']}, found {matches}")
        verify_transition(entry, observed, new_protocol_major=new_protocol_major)
        if entry["name"] == "Protocol major":
            new_protocol_major = entry["policy"] == "increment"
        observed[entry["name"]] = entry["current"]
    verify_generated_bindings(root, version, observed)
    print(f"Verified {len(observed)} declarations against released {manifest['publishedBaseline']['version']} "
          "using published version boundaries.")


if __name__ == "__main__":
    verify(Path(__file__).resolve().parent.parent)
