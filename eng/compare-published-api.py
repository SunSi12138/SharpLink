#!/usr/bin/env python3
"""Gate both 4.0 targets against signed NuGet 3.3.0. Retain review-only 2.0.3 evidence for 3.0.0 candidates."""

import argparse
from datetime import datetime, timezone
import difflib
import hashlib
import io
import json
from pathlib import Path
import re
import runpy
import subprocess
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parent.parent
reviewed = runpy.run_path(str(ROOT / "eng/verify-public-api.py"))
pairs = runpy.run_path(str(ROOT / "eng/verify-package-pairs.py"))
PACKAGES = reviewed["PACKAGES"]
CANDIDATE_FRAMEWORKS = tuple(reviewed["FRAMEWORKS"])
COMPARISON_FRAMEWORK = "net10.0"  # The only shipping target in the published 2.0.3 packages.
# Keep the historical shipping set independent of newly introduced packages.
PUBLISHED_PACKAGES = (
    "SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Client", "SharpLink.Server",
    "SharpLink.Hosting", "SharpLink.Sdk", "SharpLink.Serializer.SharpPack", "SharpLink.Compression.Zstd",
)
PUBLISHED_VERSION = "2.0.3"  # Historical review only.
HISTORICAL_CANDIDATE = "3.0.0"
BASELINE = "3.3.0"
REVIEWED_CANDIDATE = "4.0.0"
NEW_PACKAGES = ("SharpLink.Schema", "SharpLink.DynamicClient", "SharpLink.Interop.JsonRpc")
HISTORICAL_PACKAGES = reviewed["LEGACY_PACKAGES"]

# Reviewed breaking transitions in doc/migration.md, bound to BOTH complete surfaces.
# Recreate a pair digest using transition_digest on the frozen and proposed UTF-8 files.
# Ordinary additions still have to match the candidate inventory exactly.
MAJOR_TRANSITIONS = {
    "SharpLink.Abstractions.api.txt": "d44108832f7b4527a7c4c3525ce2a902fb9b880ccee233ae17b18365bb872fa7",
    "SharpLink.Client.api.txt": "fca2f65b78599b1796a66e352b9ae099d59415b750d7350db18ce6da5ebee1b3",
    "SharpLink.Hosting.api.txt": "1c4c0a1a6bd80d77b44e61395672fc6793a1177feaeb3ecab73fe4da46ef895f",
    "SharpLink.Runtime.api.txt": "efe393b29ad6f2cda9f77ca6e2f81cb286fbd0cb26f4a940c557b9fad9179830",
    "SharpLink.Server.api.txt": "45f1d94e39462af51055e54e092671ba6086a7e713779af481fd63e48171748e",
}
NUGET_SOURCE = "https://api.nuget.org/v3-flatcontainer"


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def transition_digest(previous, current):
    return sha256((previous + "\0" + current).encode("utf-8"))


def candidate_packages(version):
    return HISTORICAL_PACKAGES if version.split("-", 1)[0] == HISTORICAL_CANDIDATE else PACKAGES


def extract_package(path, package, version, assemblies, source, *, frameworks, expected_commit=None, target=None):
    """Validate the full shipping layout, then extract the requested comparison target."""
    data = path.read_bytes()  # Missing input must fail, never reuse an old inventory.
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        names = archive.namelist()
        nuspecs = [name for name in names if name.lower().endswith(".nuspec")]
        if nuspecs != [f"{package}.nuspec"]:
            raise ValueError(f"{path}: expected exactly one root {package}.nuspec")
        metadata = ET.fromstring(archive.read(nuspecs[0])).find("./{*}metadata")
        if metadata is None:
            raise ValueError(f"{path}: missing nuspec metadata")
        actual_id = metadata.findtext("./{*}id")
        actual_version = metadata.findtext("./{*}version")
        if (actual_id, actual_version) != (package, version):
            raise ValueError(f"{path}: nuspec identity {actual_id}/{actual_version} != {package}/{version}")
        repository = metadata.find("./{*}repository")
        commit = repository.get("commit") if repository is not None else None
        if expected_commit is not None and commit != expected_commit:
            raise ValueError(f"{path}: repository commit {commit} != {expected_commit}")
        expected = [f"lib/{tfm}/{package}.dll" for tfm in frameworks]
        # Compare complete lists, not sets: even a duplicate of an expected entry is invalid.
        # The SDK's analyzer DLLs are not shipping assemblies.
        shipping_dlls = [name for name in names
                         if name.lower().startswith(("lib/", "ref/", "runtimes/"))
                         and name.lower().endswith(".dll")]
        if sorted(shipping_dlls) != sorted(expected):
            raise ValueError(f"{path}: expected exactly these shipping DLLs: {expected}; found {shipping_dlls}")
        compared = f"lib/{target or COMPARISON_FRAMEWORK}/{package}.dll"
        dll = archive.read(compared)
        additional = {name: sha256(archive.read(name)) for name in expected if target is None and name != compared}
    (assemblies / f"{package}.dll").write_bytes(dll)
    record = {
        "id": package, "version": version, "source": source,
        "package_sha256": sha256(data), "repository_commit": commit,
        "assembly_path": compared, "assembly_sha256": sha256(dll),
    }
    if additional:
        record["additional_shipping_assembly_sha256"] = additional
    return record


def generate_inventory(assemblies, output, records, version, tool, expected_commit=None, packages=PACKAGES, target=None):
    if target is None:
        subprocess.run(["dotnet", str(tool), str(assemblies), str(output)], check=True)
    else:
        reviewed["emit_inventory"](tool, assemblies, output, target)
    expected_names = {f"{package}.{suffix}" for package in packages
                      for suffix in ("api.txt", "forwarders.txt", "assembly.json")}
    actual_names = {path.name for path in output.iterdir() if path.is_file()}
    if actual_names != expected_names:
        raise ValueError(f"Generated inventory mismatch: {actual_names ^ expected_names}")
    assembly_version = version.split("-", 1)[0] + ".0"
    for record in records:
        package = record["id"]
        identity = json.loads((output / f"{package}.assembly.json").read_text(encoding="utf-8"))
        if identity.get("Name") != package or identity.get("Version") != assembly_version:
            raise ValueError(f"{package}: unexpected assembly identity: {identity}")
        if expected_commit is not None and identity.get("InformationalVersion") != f"{version}+{expected_commit}":
            raise ValueError(f"{package}: assembly build identity does not match package version/commit")
        record["assembly_identity"] = identity
        record["inventory_sha256"] = {
            suffix: sha256((output / f"{package}.{suffix}").read_bytes())
            for suffix in ("api.txt", "forwarders.txt")
        }

    if target is not None:
        # The folder name alone cannot establish the DLL's actual target framework.
        paths = [assemblies / f"{record['id']}.dll" for record in records]
        rows = reviewed["read_metadata"](tool, paths)
        for record, row in zip(records, rows, strict=True):
            identity = record["assembly_identity"]
            name = record["id"]
            reviewed["validate_identity"](row, name, target, version, expected_commit,
                                          record["assembly_sha256"], identity)
            if identity["FullName"] != f"{name}, Version={assembly_version}, Culture=neutral, PublicKeyToken=null":
                raise ValueError(f"{name}/{target}: unexpected assembly full name")
            forwarders = (output / f"{name}.forwarders.txt").read_text(encoding="utf-8").splitlines()
            if forwarders != row["Forwarders"]:
                raise ValueError(f"{name}/{target}: inconsistent forwarder inventory")
            record["target_framework"] = row["TargetFramework"]


def write_differences(output, current_version, target=None):
    shipping = candidate_packages(current_version)
    previous_version = BASELINE if target else PUBLISHED_VERSION
    differences = output / "diffs"
    differences.mkdir()
    changed = []
    if target is not None:
        lines = [f"# Published {BASELINE} → candidate {current_version} ({target})", "",
                 "Only reviewed API changes are allowed. All ExportedType forwarders must be unchanged.", "",
                 "See [provenance.json](../provenance.json) for hashes and assembly identities.", ""]
    else:
        lines = ["# Published 2.0.3 → candidate " + current_version + " API evidence", "",
                 "These are textual public/protected API and ExportedType forwarding differences,",
                 "not a semantic compatibility verdict or approval of breaking changes.",
                 "Only net10.0 has a published counterpart. Other candidate target DLLs are validated",
                 "as package assets, not diffed against 2.0.3. The separate verify-public-api gate checks",
                 "each candidate target against the reviewed 3.0 API and SDK forwarder inventory.", ""]
    lines.extend(["| Assembly | Package status | API removed / added lines | Forwarders removed / added lines |",
                  "| --- | --- | ---: | ---: |"])
    for package in sorted(set(PUBLISHED_PACKAGES) | set(shipping)):
        added_package = package not in PUBLISHED_PACKAGES
        removed_package = package not in shipping
        status = f"Added package (no {previous_version} release)" if added_package else "Removed package" if removed_package else "Existing package"
        counts = []
        for suffix in ("api.txt", "forwarders.txt"):
            name = f"{package}.{suffix}"
            old = "" if added_package else (output / "published" / name).read_text(encoding="utf-8")
            new = "" if removed_package else (output / "candidate" / name).read_text(encoding="utf-8")
            diff = list(difflib.unified_diff(old.splitlines(keepends=True), new.splitlines(keepends=True),
                                            fromfile="/dev/null" if added_package else f"published/{name}",
                                            tofile="/dev/null" if removed_package else f"candidate/{name}"))
            if diff:
                changed.append(name)
            (differences / f"{name}.diff").write_text("".join(diff), encoding="utf-8")
            removed = sum(line.startswith("-") and not line.startswith("---") for line in diff)
            added = sum(line.startswith("+") and not line.startswith("+++") for line in diff)
            counts.append(f"[{removed} / {added}](diffs/{name}.diff)")
        lines.append(f"| {package} | {status} | {' | '.join(counts)} |")
    if target is None:
        lines.extend(["", "Package sources, SHA-256 hashes, repository commits, assembly identities/MVIDs,",
                      "and inventory hashes are recorded in [provenance.json](provenance.json).",
                      "Each release's actual inventories are retained beside this report; no historical",
                      "inventory is fabricated for an added package. Its complete API and forwarders",
                      "are retained in candidate/ and represented as additions from /dev/null.", "",
                      f"Scope: {len(PUBLISHED_PACKAGES)} published and {len(shipping)} candidate net10.0 shipping assemblies.",
                      "The SDK's analyzer implementation,",
                      "generated consumer compatibility, behavioral/wire compatibility, symbol classification,",
                      "and human approval of each breaking change remain separate release checks.", ""])
    (output / "README.md").write_text("\n".join(lines), encoding="utf-8")
    return changed


def unreviewed_changes(output, frozen, candidate):
    unexpected = []
    for package in sorted(PACKAGES):
        for suffix in ("api.txt", "forwarders.txt"):
            name = f"{package}.{suffix}"
            # New packages have no historical assembly. Never invent a published file.
            old = ((output / "published" / name).read_text(encoding="utf-8")
                   if package in PUBLISHED_PACKAGES else "")
            new = (output / "candidate" / name).read_text(encoding="utf-8")
            if old != frozen.get(name, "") or new != candidate.get(name, ""):
                unexpected.append(name)
            elif old != new:
                remaining = iter(new.splitlines(keepends=True))
                additive = all(line in remaining for line in old.splitlines(keepends=True))
                if suffix == "forwarders.txt" or (
                        not additive and MAJOR_TRANSITIONS.get(name) != transition_digest(old, new)):
                    unexpected.append(name)
    return unexpected


def download_published(staging, version):
    paths = {}
    for package in PUBLISHED_PACKAGES:
        filename = f"{package.lower()}.{version}.nupkg"
        source = f"{NUGET_SOURCE}/{package.lower()}/{version}/{filename}"
        path = staging / filename
        with urllib.request.urlopen(source, timeout=60) as response:
            if response.url != source:
                raise ValueError(f"Unexpected NuGet redirect: {response.url}")
            path.write_bytes(response.read())
        paths[package] = path, source
    return paths


def release_boundary(current_version):
    candidate = current_version.split("-", 1)[0]
    if candidate == HISTORICAL_CANDIDATE:
        return PUBLISHED_VERSION, None
    ledger = json.loads((ROOT / "eng/release-versions.json").read_text(encoding="utf-8"))
    baseline = ledger["publishedBaseline"]
    if (candidate != ledger["release"] or candidate != REVIEWED_CANDIDATE or baseline["version"] != BASELINE
            or baseline["commit"] != pairs["PUBLISHED"][BASELINE]):
        raise ValueError(f"Expected the reviewed candidate and published {BASELINE} source commit")
    if (sorted(PACKAGES) != sorted(PUBLISHED_PACKAGES + NEW_PACKAGES)
            or CANDIDATE_FRAMEWORKS != ("net10.0", "net11.0")):
        raise ValueError("Expected eight historical and three new package IDs on both reviewed targets")
    return BASELINE, baseline["commit"]


def collect_inventories(label, version, commit, packages, staging, report, tool, strict):
    if label == "published":
        paths = download_published(staging, version)
        if strict:
            pairs["verify_signatures"](staging, [path.name for path, _ in paths.values()])
    else:
        paths = {}
        for package in candidate_packages(version):
            path = (packages / f"{package}.{version}.nupkg").resolve()
            paths[package] = path, path.as_uri()
    frameworks = (COMPARISON_FRAMEWORK,) if version == PUBLISHED_VERSION else CANDIDATE_FRAMEWORKS
    hashes = {}
    by_target = {}
    for target in CANDIDATE_FRAMEWORKS if strict else (None,):
        assemblies = staging / label / (target or COMPARISON_FRAMEWORK)
        assemblies.mkdir(parents=True)
        records = []
        for package, (path, source) in paths.items():
            record = extract_package(path, package, version, assemblies, source, frameworks=frameworks,
                                     expected_commit=commit, target=target)
            if strict and hashes.setdefault(package, record["package_sha256"]) != record["package_sha256"]:
                raise ValueError(f"{package}: package changed between targets")
            records.append(record)
        destination = (report / target if target else report) / label
        destination.parent.mkdir(exist_ok=True)
        generate_inventory(assemblies, destination, records, version, tool, commit, packages=paths, target=target)
        by_target[target] = records
    return by_target if strict else by_target[None]


def compare(packages, output, current_version, current_commit, tool):
    if not re.fullmatch(r"[34]\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", current_version):
        raise ValueError("Expected a reviewed NuGet candidate version")
    if not re.fullmatch(r"[0-9a-f]{40}", current_commit):
        raise ValueError("Expected a full candidate source commit SHA")
    if output.exists():
        raise ValueError(f"Output already exists; choose a fresh evidence directory: {output}")
    if not tool.is_file():
        raise ValueError(f"Build eng/SharpLink.PublicApi in Release first: {tool}")
    published_version, published_commit = release_boundary(current_version)
    shipping = candidate_packages(current_version)
    strict = published_version == BASELINE
    if strict:
        expected = {f"{package}.{current_version}.nupkg" for package in PACKAGES}
        actual = {path.name for path in packages.glob("*.nupkg")}
        if actual != expected:
            raise ValueError(f"Candidate package mismatch: {sorted(actual ^ expected)}")
    output.parent.mkdir(parents=True, exist_ok=True)
    # Publish the report only after every download, validation and extraction succeeds.
    with tempfile.TemporaryDirectory(prefix="sharplink-published-api-", dir=output.parent) as temporary:
        staging = Path(temporary)
        report = staging / "report"
        report.mkdir()
        provenance = {"schema_version": 2 if strict else 1, "published_version": published_version,
                      "candidate_version": current_version, "candidate_source_commit": current_commit,
                      "generator": "eng/SharpLink.PublicApi (PublicApiGenerator)",
                      "generator_sha256": sha256(tool.read_bytes()),
                      "package_sets": {"published": list(PUBLISHED_PACKAGES), "candidate": list(shipping),
                                       "added": sorted(set(shipping) - set(PUBLISHED_PACKAGES)),
                                       "removed": sorted(set(PUBLISHED_PACKAGES) - set(shipping))},
                      "packages": {}}
        for label, version, commit in (("candidate", current_version, current_commit),
                                       ("published", published_version, published_commit)):
            provenance["packages"][label] = collect_inventories(
                label, version, commit, packages, staging, report, tool, strict)

        if strict:
            changes = {tfm: write_differences(report / tfm, current_version, tfm) for tfm in CANDIDATE_FRAMEWORKS}
            frozen = reviewed["read_inventory"](ROOT / "eng/public-api" / BASELINE, PUBLISHED_PACKAGES)
            candidate = reviewed["read_inventory"](ROOT / "eng/public-api" / REVIEWED_CANDIDATE)
            unexpected = {tfm: unreviewed_changes(report / tfm, frozen, candidate) for tfm in CANDIDATE_FRAMEWORKS}
            provenance.update(published_source_commit=published_commit, changed_inventories=changes,
                              unreviewed_inventories=unexpected)
            lines = [f"# Published {published_version} → candidate {current_version}", "",
                     f"Checked assembly versions {published_version}.0 → {current_version.split('-', 1)[0]}.0.",
                     "See [provenance.json](provenance.json) for package and assembly identities.", ""]
            for tfm, files in changes.items():
                lines.append(f"- [{tfm}]({tfm}/README.md) — {len(files)} changed API or forwarder inventories, "
                             f"{len(unexpected[tfm])} unreviewed inventories")
            (report / "README.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
        else:
            write_differences(report, current_version)
        provenance["completed_at_utc"] = datetime.now(timezone.utc).isoformat()
        (report / "provenance.json").write_text(json.dumps(provenance, indent=2) + "\n", encoding="utf-8")
        report.rename(output)
    if strict:
        if any(unexpected.values()):
            raise ValueError(f"Published API or forwarder drift: {unexpected}. Inspect {output}")
        print(f"Verified eight signed {published_version} package APIs and forwarders against {current_version} on both targets.")
    else:
        print(f"Recorded historical {published_version} API and forwarder inventories in {output}. Differences require human review.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("packages", type=Path, help="Directory containing every candidate nupkg from the reviewed package inventory")
    parser.add_argument("--version", default=ET.parse(ROOT / "Directory.Build.props").findtext(".//VersionPrefix"))
    parser.add_argument("--current-commit", required=True, help="Full source SHA embedded in candidate nuspecs")
    parser.add_argument("--output", type=Path, required=True, help="New report directory (must not exist)")
    options = parser.parse_args()
    tool = reviewed["build_dir"](ROOT, "eng/SharpLink.PublicApi") / "SharpLink.PublicApi.dll"
    compare(options.packages, options.output.resolve(), options.version, options.current_commit, tool)


if __name__ == "__main__":
    main()
