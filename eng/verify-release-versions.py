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


def verify(root):
    manifest = json.loads((root / "eng/release-versions.json").read_text(encoding="utf-8"))
    if manifest["schemaVersion"] != 1:
        raise ValueError("Unknown version-calibration manifest schema")
    version = ET.parse(root / "Directory.Build.props").findtext(".//VersionPrefix")
    if version != manifest["release"]:
        raise ValueError(f"Release version {version} needs an explicitly reviewed calibration manifest")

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
    print(f"Verified {len(observed)} declarations against released {manifest['publishedBaseline']['version']} "
          "using published version boundaries.")


if __name__ == "__main__":
    verify(Path(__file__).resolve().parent.parent)
