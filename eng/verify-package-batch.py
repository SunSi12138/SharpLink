#!/usr/bin/env python3
"""Check the complete package and symbols batch against the original build inventory."""

import argparse
from pathlib import Path
import re
import runpy
import xml.etree.ElementTree as ET


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("packages", type=Path)
    parser.add_argument("--hashes", required=True, type=Path)
    parser.add_argument("--commit", required=True)
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-f]{40}", args.commit):
        parser.error("Expected the full source commit")
    root = Path(__file__).resolve().parents[1]
    version = ET.parse(root / "Directory.Build.props").findtext(".//VersionPrefix")
    pairs = runpy.run_path(str(root / "eng/verify-package-pairs.py"))
    manifest = pairs["smoke"]["package_manifest"](args.packages, version, args.commit)
    pairs["check_pins"](args.hashes, manifest)
    print(f"Verified {len(manifest)} frozen package and symbol hashes for {version} at {args.commit}")


if __name__ == "__main__":
    main()
