#!/usr/bin/env python3
"""Compare each shipped target's packed API with the reviewed release-line surface."""

import argparse
import difflib
import json
from pathlib import Path
import subprocess
import tempfile
import zipfile

PACKAGES = (
    "SharpLink.Abstractions",
    "SharpLink.Runtime",
    "SharpLink.Client",
    "SharpLink.Server",
    "SharpLink.Hosting",
    "SharpLink.Sdk",
    "SharpLink.Serializer.SharpPack",
    "SharpLink.Compression.Zstd",
)
FRAMEWORKS = {"net10.0": "10.0.0", "net11.0": "11.0.0"}
FORWARDERS = "SharpLink.Sdk.forwarders.txt"


def extract_assemblies(packages, version, framework, assemblies):
    assemblies.mkdir()
    for package in PACKAGES:
        with zipfile.ZipFile(packages / f"{package}.{version}.nupkg") as archive:
            expected = f"lib/{framework}/{package}.dll"
            if archive.namelist().count(expected) != 1:
                raise ValueError(f"{package} must contain exactly one {expected}")
            (assemblies / f"{package}.dll").write_bytes(archive.read(expected))


def read_inventory(directory):
    expected = {f"{package}.api.txt" for package in PACKAGES}
    actual = {path.name for path in directory.glob("*.api.txt")}
    if actual != expected:
        raise ValueError(f"{directory}: API inventory mismatch: {sorted(actual ^ expected)}")
    if not (directory / FORWARDERS).is_file():
        raise ValueError(f"{directory}: missing SDK ExportedType forwarding inventory")
    return {name: (directory / name).read_text(encoding="utf-8")
            for name in sorted(expected | {FORWARDERS})}


def inventory_diff(expected, actual, source, target):
    # Forwarders in these inventories lock the target assembly's simple name.
    for name, original in expected.items():
        candidate = actual[name]
        if original != candidate:
            yield from difflib.unified_diff(original.splitlines(keepends=True),
                                            candidate.splitlines(keepends=True),
                                            fromfile=f"{source}/{name}",
                                            tofile=f"{target}/{name}")


def compare_inventories(inventories, baseline, output, update=False):
    if update:
        first = next(iter(FRAMEWORKS))
        reference = inventories[first]
        source = f"packed/{first}"
        comparisons = {tfm: inventory for tfm, inventory in inventories.items() if tfm != first}
    else:
        reference = read_inventory(baseline)
        source = "reviewed"
        comparisons = inventories
    differences = [line for tfm, inventory in comparisons.items()
                   for line in inventory_diff(reference, inventory, source, f"packed/{tfm}")]
    diff = output / "public-api.diff"
    if differences:
        diff.write_text("".join(differences), encoding="utf-8")
        raise ValueError(f"Unreviewed public API or type-forwarding identity changes; inspect {diff}")
    if update:
        baseline.mkdir(parents=True, exist_ok=True)
        for name, content in reference.items():
            (baseline / name).write_text(content, encoding="utf-8")
        print("Wrote the common candidate API baselines and SDK forwarders; review before committing.")


def main():
    root = Path(__file__).resolve().parent.parent
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("packages", type=Path)
    parser.add_argument("--version", default="3.0.0")
    parser.add_argument("--baseline", type=Path, default=root / "eng/public-api/3.0.0")
    parser.add_argument("--output", type=Path, default=root / "artifacts/public-api/current")
    parser.add_argument("--update", action="store_true", help="Write a shared candidate baseline if both targets agree")
    options = parser.parse_args()
    options.output.mkdir(parents=True, exist_ok=True)
    (options.output / "public-api.diff").unlink(missing_ok=True)

    emitter = root / "eng/SharpLink.PublicApi/bin/Release/net10.0/SharpLink.PublicApi.dll"
    inventories = {}
    with tempfile.TemporaryDirectory(prefix="sharplink-public-api-") as directory:
        temporary = Path(directory)
        for framework, version in FRAMEWORKS.items():
            assemblies, output = temporary / framework, options.output / framework
            extract_assemblies(options.packages, options.version, framework, assemblies)
            # Keep one tool binary, but reflect over each group on its own runtime.
            runtimeconfig = temporary / f"{framework}.runtimeconfig.json"
            runtimeconfig.write_text(json.dumps({"runtimeOptions": {
                "tfm": framework,
                "framework": {"name": "Microsoft.NETCore.App", "version": version},
                "rollForward": "LatestPatch",
            }}), encoding="utf-8")
            subprocess.run(["dotnet", "exec", "--runtimeconfig", str(runtimeconfig),
                            str(emitter), str(assemblies), str(output)], check=True)
            inventories[framework] = read_inventory(output)

    compare_inventories(inventories, options.baseline, options.output, options.update)
    if not options.update:
        print("Verified eight packed public/protected APIs and SDK forwarders for net10.0 and net11.0.")


if __name__ == "__main__":
    main()
