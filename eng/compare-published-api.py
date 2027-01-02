#!/usr/bin/env python3
"""Gate 4.x and 5.0 targets against signed NuGet 4.1.0. Retain review-only 2.0.3 evidence for 3.0.0 candidates."""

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
PACKAGES = reviewed["packages_for_version"]("4.1.0")
assembly_names = reviewed["_inventory"]["assemblies"]
CANDIDATE_FRAMEWORKS = tuple(reviewed["FRAMEWORKS"])
COMPARISON_FRAMEWORK = "net10.0"  # The only shipping target in the published 2.0.3 packages.
# Keep the historical shipping set independent of newly introduced packages.
HISTORICAL_PUBLISHED_PACKAGES = (
    "SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Client", "SharpLink.Server",
    "SharpLink.Hosting", "SharpLink.Sdk", "SharpLink.Serializer.SharpPack", "SharpLink.Compression.Zstd",
)
PUBLISHED_VERSION = "2.0.3"  # Historical review only.
HISTORICAL_CANDIDATE = "3.0.0"
BASELINE = pairs["BASELINE"]
PUBLISHED_PACKAGES = (*HISTORICAL_PUBLISHED_PACKAGES, "SharpLink.Schema", "SharpLink.DynamicClient",
                      "SharpLink.Interop.JsonRpc", "SharpLink.DynamicClient.Emit")
HISTORICAL_PACKAGES = reviewed["LEGACY_PACKAGES"]

NUGET_SOURCE = "https://api.nuget.org/v3-flatcontainer"


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def published_packages(version):
    return HISTORICAL_PUBLISHED_PACKAGES if version == PUBLISHED_VERSION else PUBLISHED_PACKAGES


def candidate_packages(version):
    if version.startswith("5."):
        return reviewed["packages_for_version"](version)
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
        names_for_package = assembly_names(package)
        expected = [f"lib/{tfm}/{name}.dll" for tfm in frameworks for name in names_for_package]
        # Compare complete lists, not sets: even a duplicate of an expected entry is invalid.
        # The SDK's analyzer DLLs are not shipping assemblies.
        shipping_dlls = [name for name in names
                         if name.lower().startswith(("lib/", "ref/", "runtimes/"))
                         and name.lower().endswith(".dll")]
        if sorted(shipping_dlls) != sorted(expected):
            raise ValueError(f"{path}: expected exactly these shipping DLLs: {expected}; found {shipping_dlls}")
        records = []
        for name in names_for_package:
            compared = f"lib/{target or COMPARISON_FRAMEWORK}/{name}.dll"
            dll = archive.read(compared)
            (assemblies / f"{name}.dll").write_bytes(dll)
            record = {
                "id": name, "package_id": package, "version": version, "source": source,
                "package_sha256": sha256(data), "repository_commit": commit,
                "assembly_path": compared, "assembly_sha256": sha256(dll),
            }
            if target is None:
                additional = {item: sha256(archive.read(item)) for item in expected if item != compared}
                if additional:
                    record["additional_shipping_assembly_sha256"] = additional
            records.append(record)
    return records[0] if len(records) == 1 else records


def generate_inventory(assemblies, output, records, version, tool, expected_commit=None, packages=PACKAGES, target=None):
    if target is None:
        subprocess.run(["dotnet", str(tool), str(assemblies), str(output)], check=True)
    else:
        reviewed["emit_inventory"](tool, assemblies, output, target)
    expected_names = {f"{name}.{suffix}" for package in packages for name in assembly_names(package)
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
    shipping = tuple(name for package in candidate_packages(current_version) for name in assembly_names(package))
    previous_version = BASELINE if target else PUBLISHED_VERSION
    previous = published_packages(previous_version)
    differences = output / "diffs"
    differences.mkdir()
    changed = []
    if target is not None:
        lines = [f"# Published {BASELINE} → candidate {current_version} ({target})", "",
                 ("Every API removal requires an exact entry in the major-version migration inventory."
                  if current_version.startswith("5.") else
                  "Only reviewed API additions are allowed. All ExportedType forwarders must be unchanged."), "",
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
    for package in sorted(set(previous) | set(shipping)):
        added_package = package not in previous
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
                      f"Scope: {len(previous)} published and {len(shipping)} candidate net10.0 shipping assemblies.",
                      "The SDK's analyzer implementation,",
                      "generated consumer compatibility, behavioral/wire compatibility, symbol classification,",
                      "and human approval of each breaking change remain separate release checks.", ""])
    (output / "README.md").write_text("\n".join(lines), encoding="utf-8")
    return changed


def declarations(text):
    """Read PublicApiGenerator's indented inventory, preserving complete declarations in file order."""
    # Only a line containing a lone brace opens/closes a scope. Braces in
    # attributes, default strings, properties and empty bodies are literal.
    rows = text.splitlines()
    stack = []
    result = {}
    index = 0
    while index < len(rows):
        if rows[index] == "" and len(rows) == 1:  # Empty SDK surface
            break
        if stack and rows[index] == "    " * (len(stack) - 1) + "}":
            stack.pop()
            index += 1
            continue
        start = index
        prefix = "    " * len(stack)
        while index < len(rows) and rows[index].startswith(prefix + "["):
            index += 1
        if index == len(rows) or not rows[index].startswith(prefix):
            raise ValueError(f"Missing declaration at inventory line {start + 1}")
        head = rows[index][len(prefix):]
        if not head or head[0] in " {}\t":
            raise ValueError(f"Unexpected declaration at inventory line {index + 1}")
        index += 1
        # Type and method constraints and wrapped constructor parameters
        # are indented relative to the first line of their declaration.
        while index < len(rows) and rows[index].startswith(prefix + " "):
            index += 1
        signature = "\n".join(row[len(prefix):] for row in rows[start:index])
        opens = index < len(rows) and rows[index] == prefix + "{"
        if opens:
            index += 1

        parent, scope = stack[-1] if stack else ("", "namespace")
        if head.startswith("namespace ") and opens and not stack:
            stack.append((head.removeprefix("namespace "), "namespace"))
            continue
        owner = parent
        type_name = re.match(r"(?:public|protected)(?: \w+)*? (?:class|interface|struct|enum) "
                             r"(@?\w+(?:<[^>]+>)?)(?= |$)", head)
        delegate = re.match(r"(?:public|protected) delegate .+? (@?\w+(?:<[^>]+>)?)\(", head)
        if type_name or delegate:
            separator = "." if scope == "namespace" else "+"
            owner = (parent + separator if parent else "") + (type_name or delegate)[1]
            if not opens and not (delegate or re.search(r" \{ ?\}$", signature)):
                raise ValueError(f"Missing body of {owner}")
        elif head.startswith("extension(") and opens and scope == "type":
            owner = parent + "::" + head
        elif opens or scope == "namespace" or not signature.endswith((";", "}", ",")):
            raise ValueError(f"Unsupported inventory declaration at line {start + 1}: {head}")
        if opens:
            stack.append((owner, "type"))
        key = (owner, signature)
        if key in result:
            raise ValueError(f"Duplicate declaration in {owner}: {signature}")
        result[key] = None
    if stack:
        raise ValueError(f"Unclosed inventory scope {stack[-1][0]}")
    return result


def removal_groups(old, new):
    """Bind replacements (including a changed base list) to the removed signatures of that type."""
    before, after = declarations(old), declarations(new)
    if [key for key in before if key in after] != [key for key in after if key in before]:
        raise ValueError("Retained API declarations changed order")
    groups = {}
    for owner, signature in before:
        if (owner, signature) not in after:
            groups.setdefault(owner, {"removed": [], "added": []})["removed"].append(signature)
    for owner, signature in after:
        if owner in groups and (owner, signature) not in before:
            groups[owner]["added"].append(signature)
    if not groups:
        # Keep the original additive-only line check for all untouched surfaces.
        remaining = iter(new.splitlines(keepends=True))
        if not all(line in remaining for line in old.splitlines(keepends=True)):
            raise ValueError("Non-additive change without a removed declaration")
    return groups


def major_migration(frozen, candidate):
    """Compute exact source-visible changes for independent review of the 5.0 transition."""
    changes = {}
    for package in PUBLISHED_PACKAGES:
        key = f"{package}.api.txt"
        delta = removal_groups(frozen[key], candidate[key])
        if delta:
            changes[package] = delta
    return {"published": BASELINE, "candidate": "5.0.0", "changes": changes}


def unreviewed_changes(output, frozen, candidate, migration=None):
    """The 4.0 to 4.1 migration ledger cannot authorize changes to the published 4.1 contract."""
    unexpected = []
    details = {}
    assemblies = {name.removesuffix(".api.txt") for name in candidate if name.endswith(".api.txt")}
    if migration is not None and major_migration(frozen, candidate) != migration:
        unexpected.append("4.1.0-to-5.0.0.removals.json")
    for package in sorted(assemblies):
        for suffix in ("api.txt", "forwarders.txt"):
            name = f"{package}.{suffix}"
            old = (output / "published" / name).read_text(encoding="utf-8") if package in PACKAGES else ""
            new = (output / "candidate" / name).read_text(encoding="utf-8")
            if old != frozen.get(name, "") or new != candidate.get(name, ""):
                unexpected.append(name)
            elif suffix == "forwarders.txt":
                if old != new:
                    unexpected.append(name)
            elif package in PACKAGES:
                try:
                    actual = removal_groups(old, new)
                except ValueError as error:
                    details[package] = {"error": str(error)}
                    unexpected.append(name)
                    continue
                if actual:
                    details[package] = {"actual": actual}
                    if migration is None or migration["changes"].get(package) != actual:
                        unexpected.append(name)
    (output / "removals.json").write_text(json.dumps(details, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return unexpected


def download_published(staging, version):
    paths = {}
    for package in published_packages(version):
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
    # Historical 4.x API evidence remains replayable only against its own checkout.
    # A 5.x checkout always goes through the current candidate validator.
    if re.fullmatch(r"4\.[1-9][0-9]*\.(?:0|[1-9][0-9]*)", ledger["release"]):
        version = ET.parse(ROOT / "Directory.Build.props").findtext(".//VersionPrefix")
        if version != ledger["release"]:
            raise ValueError("Expected the reviewed candidate to match the historical VersionPrefix")
    else:
        version = pairs["reviewed_candidate"](ROOT, ledger)
    if (candidate != version or baseline["version"] != BASELINE
            or baseline["commit"] != pairs["PUBLISHED"][BASELINE]):
        raise ValueError(f"Expected the reviewed candidate and published {BASELINE} source commit")
    if (sorted(PACKAGES) != sorted(PUBLISHED_PACKAGES)
            or CANDIDATE_FRAMEWORKS != ("net10.0", "net11.0")):
        raise ValueError("Expected all reviewed published and candidate package IDs on both targets")
    return BASELINE, baseline["commit"]


def published_hashes():
    # The wire checks consume the five core packages alone. API checks need all twelve.
    directory = ROOT / "eng/package-hashes"
    core = set(pairs["CORE"])
    hashes = {}
    for suffix, names in (("", core), ("-additional", set(PUBLISHED_PACKAGES) - core)):
        path = directory / f"{BASELINE}{suffix}.sha256"
        pins = pairs["read_pins"](path)
        if pins.keys() != {f"{name}.{BASELINE}.nupkg" for name in names}:
            raise ValueError(f"Published package hash inventory mismatch: {path}")
        hashes.update({name: pins[f"{name}.{BASELINE}.nupkg"] for name in names})
    return hashes


def collect_inventories(label, version, commit, packages, staging, report, tool, strict):
    hashes = {}
    if label == "published":
        paths = download_published(staging, version)
        if strict:
            hashes = published_hashes()
            for package, (path, _) in paths.items():
                if sha256(path.read_bytes()) != hashes[package]:
                    raise ValueError(f"Published package hash mismatch: {package}")
            pairs["verify_signatures"](staging, [path.name for path, _ in paths.values()])
    else:
        paths = {}
        for package in candidate_packages(version):
            path = (packages / f"{package}.{version}.nupkg").resolve()
            paths[package] = path, path.as_uri()
    frameworks = (COMPARISON_FRAMEWORK,) if version == PUBLISHED_VERSION else CANDIDATE_FRAMEWORKS
    by_target = {}
    for target in CANDIDATE_FRAMEWORKS if strict else (None,):
        assemblies = staging / label / (target or COMPARISON_FRAMEWORK)
        assemblies.mkdir(parents=True)
        records = []
        for package, (path, source) in paths.items():
            record = extract_package(path, package, version, assemblies, source, frameworks=frameworks,
                                     expected_commit=commit, target=target)
            for entry in record if isinstance(record, list) else [record]:
                if strict and hashes.setdefault(package, entry["package_sha256"]) != entry["package_sha256"]:
                    raise ValueError(f"{package}: package changed after verification or between targets")
                records.append(entry)
        destination = (report / target if target else report) / label
        destination.parent.mkdir(exist_ok=True)
        generate_inventory(assemblies, destination, records, version, tool, commit, packages=paths, target=target)
        by_target[target] = records
    return by_target if strict else by_target[None]


def compare(packages, output, current_version, current_commit, tool):
    if not re.fullmatch(r"[345]\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", current_version):
        raise ValueError("Expected a reviewed NuGet candidate version")
    if not re.fullmatch(r"[0-9a-f]{40}", current_commit):
        raise ValueError("Expected a full candidate source commit SHA")
    if output.exists():
        raise ValueError(f"Output already exists; choose a fresh evidence directory: {output}")
    if not tool.is_file():
        raise ValueError(f"Build eng/SharpLink.PublicApi in Release first: {tool}")
    published_version, published_commit = release_boundary(current_version)
    shipping = candidate_packages(current_version)
    previous = published_packages(published_version)
    strict = published_version == BASELINE
    if strict:
        expected = {f"{package}.{current_version}.nupkg" for package in shipping}
        actual = {path.name for path in packages.glob("*.nupkg")}
        if actual != expected:
            raise ValueError(f"Candidate package mismatch: {sorted(actual ^ expected)}")
    output.parent.mkdir(parents=True, exist_ok=True)
    # Publish the report only after every download, validation and extraction succeeds.
    with tempfile.TemporaryDirectory(prefix="sharplink-published-api-", dir=output.parent) as temporary:
        staging = Path(temporary)
        report = staging / "report"
        report.mkdir()
        provenance = {"schema_version": 3 if strict else 1, "published_version": published_version,
                      "candidate_version": current_version, "candidate_source_commit": current_commit,
                      "generator": "eng/SharpLink.PublicApi (PublicApiGenerator)",
                      "generator_sha256": sha256(tool.read_bytes()),
                      "package_sets": {"published": list(previous), "candidate": list(shipping),
                                       "added": sorted(set(shipping) - set(previous)),
                                       "removed": sorted(set(previous) - set(shipping))},
                      "packages": {}}
        for label, version, commit in (("candidate", current_version, current_commit),
                                       ("published", published_version, published_commit)):
            provenance["packages"][label] = collect_inventories(
                label, version, commit, packages, staging, report, tool, strict)

        if strict:
            changes = {tfm: write_differences(report / tfm, current_version, tfm) for tfm in CANDIDATE_FRAMEWORKS}
            frozen = reviewed["read_inventory"](ROOT / "eng/public-api" / BASELINE, PUBLISHED_PACKAGES)
            release = current_version.split("-", 1)[0]
            root = ROOT / "eng/public-api"
            candidate = reviewed["read_inventory"](root / release, shipping)
            migration = None
            if release == "5.0.0":
                migration = json.loads((root / "4.1.0-to-5.0.0.removals.json").read_bytes())
            unexpected = {tfm: unreviewed_changes(report / tfm, frozen, candidate, migration)
                          for tfm in CANDIDATE_FRAMEWORKS}
            provenance.update(published_source_commit=published_commit, changed_inventories=changes,
                              unreviewed_inventories=unexpected)
            lines = [f"# Published {published_version} → candidate {current_version}", "",
                     f"Checked assembly versions {published_version}.0 → {current_version.split('-', 1)[0]}.0.",
                     f"Published commit `{published_commit}`, candidate commit `{current_commit}`.",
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
        print(f"Verified {len(previous)} signed {published_version} package APIs and forwarders against {current_version} on both targets.")
    else:
        print(f"Recorded historical {published_version} API and forwarder inventories in {output}. Differences require human review.")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("packages", type=Path, help="Directory containing every candidate nupkg from the reviewed package inventory")
    parser.add_argument("--version", default=ET.parse(ROOT / "Directory.Build.props").findtext(".//VersionPrefix"))
    parser.add_argument("--current-commit", required=True, help="Full source SHA embedded in candidate nuspecs")
    parser.add_argument("--output", type=Path, required=True, help="New report directory (must not exist)")
    options = parser.parse_args()
    tool = reviewed["build_dir"](ROOT, "eng/SharpLink.PublicApi") / "SharpLink.PublicApi.dll"
    compare(options.packages, options.output.resolve(), options.version, options.current_commit, tool)


if __name__ == "__main__":
    main()
