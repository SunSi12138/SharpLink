#!/usr/bin/env python3
"""Check the complete package and symbols batch against the original build inventory."""

import argparse
from pathlib import Path
import re
import runpy
import xml.etree.ElementTree as ET


def publication_order(manifest, packages, version):
    """Select verified libraries in dependency order. Promotion checks each matching symbol archive separately."""
    names = [f"{package}.{version}" for package in packages]
    expected = {f"{name}.{suffix}" for name in names for suffix in ("nupkg", "snupkg")}
    if not names or len(expected) != 2 * len(names) or set(manifest) != expected:
        raise ValueError("Publication plan differs from the verified package and symbol inventory")
    return [name + ".nupkg" for name in names]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("packages", type=Path)
    parser.add_argument("--hashes", required=True, type=Path)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--publish-list", type=Path, help="Write the verified library push order to a new file")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-f]{40}", args.commit):
        parser.error("Expected the full source commit")
    root = Path(__file__).resolve().parents[1]
    version = ET.parse(root / "Directory.Build.props").findtext(".//VersionPrefix")
    pairs = runpy.run_path(str(root / "eng/verify-package-pairs.py"))
    manifest = pairs["smoke"]["package_manifest"](args.packages, version, args.commit)
    pairs["check_pins"](args.hashes, manifest)
    if args.publish_list is not None:
        order = publication_order(manifest, pairs["smoke"]["packages_for_version"](version), version)
        with args.publish_list.open("x", encoding="utf-8", newline="\n") as output:
            print(*order, sep="\n", file=output)
        print(f"Prepared {len(order)} verified libraries for publication")
    print(f"Verified {len(manifest)} frozen package and symbol hashes for {version} at {args.commit}")


if __name__ == "__main__":
    main()
