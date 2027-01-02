#!/usr/bin/env python3
"""Compare each shipped target's packed API with the reviewed release-line surface."""

import argparse
import difflib
import hashlib
import json
import re
import runpy
import uuid
from pathlib import Path
import subprocess
import tempfile
import zipfile

build_dir = runpy.run_path(str(Path(__file__).with_name("build_layout.py")))["build_dir"]
_inventory = runpy.run_path(str(Path(__file__).with_name("package_inventory.py")))
PACKAGES = _inventory["PACKAGES"]
LEGACY_PACKAGES = _inventory["LEGACY_PACKAGES"]
packages_for_version = _inventory["packages_for_version"]
FRAMEWORKS = {"net10.0": "10.0.0", "net11.0": "11.0.0"}
FORWARDERS = "SharpLink.Sdk.forwarders.txt"


# Unique assembly-level friend grants on the reviewed 3.0 line, not a source/API rebaseline.
LEGACY_FRIENDS = {
    "Abstractions": "Benchmarks Client Runtime Server UnitTests",
    "Client": "Benchmarks Hosting IntegrationTests UnitTests",
    "Compression.Zstd": "",
    "Hosting": "UnitTests",
    "Runtime": "Benchmarks ChaosTests Client CodecCompatibility IntegrationTests Server UnitTests",
    "Sdk": "",
    "Serializer.SharpPack": "UnitTests",
    "Server": "Benchmarks ChaosTests Hosting IntegrationTests UnitTests",
    "Generator": "",
}
V40_FRIENDS = {
    **LEGACY_FRIENDS,
    "Abstractions": "Benchmarks Client IntegrationTests Interop.JsonRpc Runtime Server UnitTests",
    "Client": "Benchmarks DynamicClient Hosting IntegrationTests Server UnitTests",
    "Server": "Benchmarks ChaosTests Hosting IntegrationTests Interop.JsonRpc UnitTests",
    "DynamicClient": "",
    "Schema": "",
    # JsonRpcGatewayTests drives admission expiry and stream write ordering directly.
    "Interop.JsonRpc": "IntegrationTests",
}
V41_FRIENDS = {
    **V40_FRIENDS,
    "Runtime": "Benchmarks ChaosTests Client CodecCompatibility IntegrationTests Interop.JsonRpc Server UnitTests",
    "Client": "Benchmarks DynamicClient Hosting IntegrationTests Interop.JsonRpc Server UnitTests",
    "DynamicClient": "DynamicClient.Emit",
    "DynamicClient.Emit": "",
}
FRIENDS = {
    **V41_FRIENDS,
    "Runtime": V41_FRIENDS["Runtime"] + " QuicTests",
    # RcSoak waits for physical session tails. NodeTelemetryProbe measures the
    # internal disabled instrumentation path in a process without test listeners.
    "Server": V41_FRIENDS["Server"] + " NodeTelemetryProbe RcSoak",
    "Transport.Quic": "QuicTests",
}
GENERATOR = "analyzers/dotnet/cs/SharpLink.Generator.dll"


def shipped_assets(package):
    for tfm in FRAMEWORKS:
        for assembly in _inventory["assemblies"](package):
            yield assembly, tfm, f"lib/{tfm}/{assembly}.dll"
    if package == "SharpLink.Sdk":
        yield "SharpLink.Generator", "netstandard2.0", GENERATOR


def build_path(name, tfm):
    return Path("src") / name / "bin/Release" / tfm / f"{name}.dll"


def validate_layout(package, names):
    assets = [n for n in names if n.lower().endswith(".dll") and
              (n.lower().startswith(("lib/", "ref/", "runtimes/"))
               or n.rsplit("/", 1)[-1].lower() == "sharplink.generator.dll")]
    expected = [asset for _, _, asset in shipped_assets(package)]
    if sorted(assets) != sorted(expected):
        raise ValueError(f"{package}: unexpected package assembly layout {assets}")


def archive_build(root, packages, version, commit, output):
    # The Release Gate pack job owns both the original bin files and this feed.
    if not re.fullmatch("[0-9a-f]{40}", commit or "") or commit != subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=root, text=True).strip():
        raise ValueError("Archive commit must match the actual checkout")
    smoke = runpy.run_path(str(Path(__file__).with_name("run-packaged-trim-smoke.py")))
    manifest = smoke["package_manifest"](packages, version, commit)
    binaries, rows = {}, []
    shipping = packages_for_version(version)
    for package in shipping:
        filename = f"{package}.{version}.nupkg"
        with zipfile.ZipFile(packages / filename) as archive:
            validate_layout(package, archive.namelist())
            for name, tfm, asset in shipped_assets(package):
                relative = build_path(name, tfm)
                # Keep evidence paths stable when reading relocated build products.
                binary = build_dir(root.resolve(), f"src/{name}", tfm=tfm) / relative.name
                if binary.resolve(strict=True) != binary or not binary.is_file():
                    raise ValueError(f"Expected a regular build output at {relative}")
                data = binary.read_bytes()
                if not data or data != archive.read(asset):
                    raise ValueError(f"Build output differs from {filename}:{asset}")
                binaries[relative.as_posix()] = data
                rows.append(dict(path=relative.as_posix(), package=filename, asset=asset,
                                 sha256=hashlib.sha256(data).hexdigest()))
    # Every separately trimmable assembly and the SDK's embedded compiler asset.
    expected = sum(1 for package in shipping for _ in shipped_assets(package))
    if len(binaries) != expected or len(rows) != expected or len(manifest) != 2 * len(shipping):
        raise ValueError(f"Expected {expected} shipping assemblies and {len(shipping)} package/symbol pairs")
    if smoke["package_manifest"](packages, version, commit) != manifest:
        raise ValueError("The package batch changed during capture")
    provenance = dict(commit=commit, version=version, packages=manifest, assemblies=rows)
    pins = "".join(f"{record['sha256']}  {name}\n" for name, record in sorted(manifest.items()))
    # Write only the allowlist, never build directories or package-cache contents.
    with zipfile.ZipFile(output, "x") as evidence:
        for path, data in binaries.items():
            evidence.writestr(path, data)
        evidence.writestr("packages.sha256", pins)
        evidence.writestr("provenance.json", json.dumps(provenance, indent=2) + "\n")


def validate_identity(row, assembly, tfm, version, commit, build_hash, inventory):
    target = ".NETStandard,Version=v2.0" if tfm == "netstandard2.0" else f".NETCoreApp,Version=v{tfm[3:]}"
    if (row["Name"] != assembly or row["Version"] != version.split("-")[0] + ".0"
            or row["TargetFramework"] != target or row["InformationalVersion"] != f"{version}+{commit}"
            or row["Sha256"] != build_hash or not uuid.UUID(row["ModuleVersionId"]).int):
        raise ValueError(f"{assembly}/{tfm}: build or identity mismatch")
    if inventory is not None and any(row[k] != inventory[k] for k in
                                     ("Name", "Version", "InformationalVersion", "ModuleVersionId")):
        raise ValueError(f"{assembly}/{tfm}: API inventory identity mismatch")


def validate_metadata(row, assembly, tfm, version, commit, build_hash, inventory=None):
    validate_identity(row, assembly, tfm, version, commit, build_hash, inventory)
    packages = packages_for_version(version)
    grants = LEGACY_FRIENDS if packages == LEGACY_PACKAGES else FRIENDS
    if packages == _inventory["V40_PACKAGES"]:
        grants = V40_FRIENDS
    if packages == _inventory["V41_PACKAGES"]:
        grants = V41_FRIENDS
    friends = sorted("SharpLink." + x for x in grants[assembly.removeprefix("SharpLink.")].split())
    if row["Grants"] != friends or row["Forwarders"]:
        raise ValueError(f"{assembly}/{tfm}: unreviewed friend or forwarder change. "
                         f"Expected friends {friends!r} and no forwarders, "
                         f"found friends {row['Grants']!r} and forwarders {row['Forwarders']!r}")


def read_metadata(emitter, paths):
    return json.loads(subprocess.check_output(["dotnet", str(emitter), "--metadata", *paths]))


def audit_packages(options, emitter, temporary, pairs, manifest):
    entries = []
    for package in packages_for_version(options.version):
        path = options.packages / f"{package}.{options.version}.nupkg"
        with zipfile.ZipFile(path) as archive:
            validate_layout(package, archive.namelist())
            for name, tfm, asset in shipped_assets(package):
                path = temporary / tfm / f"{name}.dll"
                if asset == GENERATOR:
                    path = temporary / "SharpLink.Generator.dll"
                    path.write_bytes(archive.read(asset))
                entries.append((name, tfm, asset, path))

    rows = read_metadata(emitter, [path for _, _, _, path in entries])
    for row, (name, tfm, asset, path) in zip(rows, entries, strict=True):
        binary = build_dir(options.build_root, f"src/{name}", tfm=tfm) / f"{name}.dll"
        build_hash = hashlib.sha256(binary.read_bytes()).hexdigest()
        inventory = None
        if tfm in FRAMEWORKS:
            directory = options.output / tfm
            inventory = json.loads((directory / f"{name}.assembly.json").read_text(encoding="utf-8"))
            if (directory / f"{name}.forwarders.txt").read_text(encoding="utf-8").splitlines() != row["Forwarders"]:
                raise ValueError(f"{asset}: forwarder inventory mismatch")
            row["ApiSha256"] = hashlib.sha256((directory / f"{name}.api.txt").read_bytes()).hexdigest()
        validate_metadata(row, name, tfm, options.version, options.commit, build_hash, inventory)
        row["Asset"] = asset
    if pairs["smoke"]["package_manifest"](options.packages, options.version, options.commit) != manifest:
        raise ValueError("The package batch changed during inspection")
    return {"commit": options.commit, "packages": manifest, "assemblies": rows}


def extract_assemblies(packages, version, framework, assemblies):
    assemblies.mkdir()
    for package in packages_for_version(version):
        with zipfile.ZipFile(packages / f"{package}.{version}.nupkg") as archive:
            names = archive.namelist()
            for assembly in _inventory["assemblies"](package):
                asset = f"lib/{framework}/{assembly}.dll"
                if names.count(asset) != 1:
                    raise ValueError(f"{package} must contain exactly one {asset}")
            validate_layout(package, names)
            for assembly in _inventory["assemblies"](package):
                expected = f"lib/{framework}/{assembly}.dll"
                (assemblies / f"{assembly}.dll").write_bytes(archive.read(expected))


def emit_inventory(emitter, assemblies, output, framework):
    # Keep one tool binary, but reflect over each group on its own runtime.
    runtimeconfig = assemblies.parent / f"{framework}.runtimeconfig.json"
    frameworks = ["Microsoft.NETCore.App"]
    if (assemblies / "SharpLink.Interop.JsonRpc.dll").is_file():
        frameworks.append("Microsoft.AspNetCore.App")
    runtimeconfig.write_text(json.dumps({"runtimeOptions": {
        "tfm": framework,
        "frameworks": [{"name": name, "version": FRAMEWORKS[framework]} for name in frameworks],
        "rollForward": "LatestPatch",
    }}), encoding="utf-8")
    subprocess.run(["dotnet", "exec", "--runtimeconfig", str(runtimeconfig),
                    str(emitter), str(assemblies), str(output)], check=True)


def read_inventory(directory, packages=PACKAGES):
    expected = {f"{assembly}.api.txt" for package in packages for assembly in _inventory["assemblies"](package)}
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


def compare_inventories(inventories, baseline, output, update=False, packages=PACKAGES):
    if update:
        first = next(iter(FRAMEWORKS))
        reference = inventories[first]
        source = f"packed/{first}"
        comparisons = {tfm: inventory for tfm, inventory in inventories.items() if tfm != first}
    else:
        reference = read_inventory(baseline, packages)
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
    release = json.loads((root / "eng/release-versions.json").read_text(encoding="utf-8"))["release"]
    parser.add_argument("--version", default=release)
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", release):
        parser.error("Expected a numeric release inventory version")
    reviewed = root / "eng/public-api" / release
    parser.add_argument("--baseline", type=Path, default=reviewed)
    parser.add_argument("--output", type=Path, default=root / "artifacts/public-api/current")
    parser.add_argument("--update", action="store_true", help="Write a shared candidate baseline if both targets agree")
    parser.add_argument("--audit-hashes", type=Path, help="Trusted package/symbol SHA256SUMS; pass --commit and fresh --output")
    parser.add_argument("--commit", help="Full source SHA of this batch")
    parser.add_argument("--build-root", type=Path, default=root, help="Checkout with the same Release build outputs")
    parser.add_argument("--archive-build", type=Path, help="Capture same-build DLLs before further builds; requires --commit")
    options = parser.parse_args()
    if options.archive_build:
        if options.update or options.audit_hashes or options.build_root != root:
            parser.error("Capture must use the current checkout and cannot update or audit")
        archive_build(root, options.packages, options.version, options.commit, options.archive_build)
        return
    if options.update and options.baseline.resolve().is_relative_to((root / "eng/public-api").resolve()):
        parser.error("Published and reviewed API baselines are frozen. To propose a change to the candidate surface, "
                     "write a new --baseline elsewhere and review its diff.")
    if options.audit_hashes or options.commit is not None or options.build_root != root:
        if options.update or not options.audit_hashes or not re.fullmatch("[0-9a-f]{40}", options.commit or ""):
            parser.error("Audit requires --audit-hashes, --commit, fresh --output and no --update")
    options.output.mkdir(parents=True, exist_ok=not options.audit_hashes)
    (options.output / "public-api.diff").unlink(missing_ok=True)

    emitter = build_dir(root, "eng/SharpLink.PublicApi") / "SharpLink.PublicApi.dll"
    shipping = packages_for_version(options.version)
    inventories = {}
    with tempfile.TemporaryDirectory(prefix="sharplink-public-api-") as directory:
        temporary = Path(directory)
        if options.audit_hashes:
            pairs = runpy.run_path(str(root / "eng/verify-package-pairs.py"))
            pinned = pairs["smoke"]["package_manifest"](options.packages, options.version, options.commit)
            pairs["check_pins"](options.audit_hashes, pinned)
        for framework in FRAMEWORKS:
            assemblies, output = temporary / framework, options.output / framework
            extract_assemblies(options.packages, options.version, framework, assemblies)
            emit_inventory(emitter, assemblies, output, framework)
            inventories[framework] = read_inventory(output, shipping)

        if options.audit_hashes:
            report = audit_packages(options, emitter, temporary, pairs, pinned)

    compare_inventories(inventories, options.baseline, options.output, options.update, shipping)
    if options.audit_hashes:
        (options.output / "package-audit.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    if not options.update:
        print(f"Verified {len(shipping)} packed public/protected APIs and SDK forwarders for net10.0 and net11.0.")


if __name__ == "__main__":
    main()
