#!/usr/bin/env python3
"""Exercise promotion decisions offline using the actual candidate and a temporary unsigned mirror."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile


def offline_only(event, _):
    if event.startswith(("socket.", "subprocess.", "os.exec", "os.spawn", "os.posix_spawn", "os.system")):
        raise RuntimeError(f"Offline rehearsal forbids {event}")


if __name__ == "__main__":
    sys.addaudithook(offline_only)

from release_promotion import TOOL, digest, plan, require, verified_archives


def provenance(commit, env):
    origin = dict(kind="local", commit=commit, scriptSha256=digest(Path(__file__)),
                  promotionSha256=digest(Path(__file__).with_name("release_promotion.py")))
    if env.get("GITHUB_ACTIONS") == "true":
        require(env["GITHUB_SHA"] == commit and re.fullmatch("[1-9][0-9]*", env["GITHUB_RUN_ID"])
                and re.fullmatch("[1-9][0-9]*", env["GITHUB_RUN_ATTEMPT"]), "Unexpected packaging job identity")
        origin.update(kind="github-actions", workflow=env["GITHUB_WORKFLOW_REF"], job=env["GITHUB_JOB"],
                      runId=env["GITHUB_RUN_ID"], runAttempt=env["GITHUB_RUN_ATTEMPT"])
    return origin


def rejected(check, reason):
    try:
        check()
    except ValueError as failure:
        require(reason in str(failure), f"Expected {reason!r}, received {failure!r}")
        return str(failure)
    raise ValueError(f"Accepted an invalid batch, expected {reason!r}")


def different_hex(value):
    return ("0" if value[0] != "0" else "1") + value[1:]


def exercise(candidate, mirror, commit, cli_sha):
    version = TOOL["VERSION"]

    def verify(v=version, sha=commit):
        return verified_archives(candidate, v, sha, cli_sha)

    frozen = verify()
    TOOL["verify_libraries"](TOOL["candidate"](candidate / "cli", version), candidate / "nuget",
                             version, commit, candidate)
    items = frozen["files"]
    paths = [("cli/" if item["kind"] == "tool" else "nuget/") + item["file"] for item in items]
    require(len(paths) == len(set(paths)) and len(paths) >= 3, "Incomplete or duplicate batch")
    wrong_version = version.rsplit(".", 1)[0] + "." + str(int(version.rsplit(".", 1)[1]) + 1)
    checks = {
        "prerelease": rejected(lambda: verify(version + "-rc.1"), "Expected stable"),
        "wrongVersion": rejected(lambda: verify(wrong_version), "Version does not match"),
        "wrongCommit": rejected(lambda: verify(sha=different_hex(commit)), "repository commit does not match").replace(
            str(candidate), "<candidate>"),
        "wrongToolDigest": rejected(lambda: verified_archives(candidate, version, commit, different_hex(cli_sha)),
                                    "Candidate SHA-256 mismatch"),
        "missingArchives": {},
        "interruptedAfter": [],
        "conflicts": {},
    }
    pins = candidate / "packages.sha256"
    original = pins.read_bytes()
    pins.write_text(different_hex(original.decode("utf-8-sig")), encoding="utf-8")
    try:
        checks["wrongLibraryDigest"] = rejected(verify, "Hash inventory mismatch").replace(str(candidate), "<candidate>")
    finally:
        pins.write_bytes(original)
    for name in paths:
        archive = candidate / name
        hidden = archive.with_suffix(".omitted")
        archive.rename(hidden)
        try:
            checks["missingArchives"][name] = rejected(verify, archive.name)
        finally:
            hidden.rename(archive)

    def local_copy(item, observed_version, path):
        require(observed_version == version and item["file"] == path.name, "Unexpected lookup")
        copy = mirror / path.name
        if not copy.exists():
            return None
        observed = digest(copy)
        require(observed == item["sha256"], f"Local mirror conflict: {path.name}")
        return observed

    def inspect(expected):
        # Always inject the local observer. These hashes are not NuGet signatures.
        rows = plan(candidate, frozen, observe=local_copy)
        require([row["file"] for row in rows] == paths, "The plan omitted or reordered an archive")
        missing = [row["file"] for row in rows if row["action"] == "missing"]
        present = [row["file"] for row in rows if row["action"] == "present"]
        require(missing == expected and present == [name for name in paths if name not in expected],
                f"Unexpected retry set: {missing}")
        return missing

    checks["emptyMirror"] = inspect(paths)
    for count, name in enumerate(paths, 1):
        shutil.copyfile(candidate / name, mirror / Path(name).name)
        missing = inspect(paths[count:])
        if count < len(paths):
            checks["interruptedAfter"].append(dict(archive=name, retry=missing))
    checks["duplicate"] = inspect([])
    # Omit one library, symbol archive or tool independently of publication order.
    checks["singleGap"] = []
    for item, name in zip(items, paths):
        copy = mirror / item["file"]
        copy.unlink()
        checks["singleGap"].extend(inspect([name]))
        if item["kind"] not in checks["conflicts"]:
            copy.write_bytes(b"conflicting local archive")
            checks["conflicts"][item["kind"]] = rejected(lambda: inspect([]), f"Local mirror conflict: {copy.name}")
        shutil.copyfile(candidate / name, copy)
    require(verify() == frozen and not inspect([]), "Batch changed during rehearsal")
    return dict(mode="offline-unsigned-mirror", releaseEvidence=False, candidate=frozen, checks=checks)


def rehearse(root, hashes, commit, cli_sha):
    source = provenance(commit, os.environ)
    require(hashes.is_file() and not hashes.is_symlink(), "Expected the original package inventory")
    inventory = digest(hashes)
    with tempfile.TemporaryDirectory(prefix="sharplink-rehearsal-") as temporary:
        candidate = Path(temporary)
        # Retain stray names, duplicates and symlinks so verification fails on them.
        for directory in ("nuget", "cli"):
            shutil.copytree(root / directory, candidate / directory, symlinks=True)
        shutil.copyfile(hashes, candidate / "packages.sha256")
        mirror = candidate / "mirror"
        mirror.mkdir()
        report = exercise(candidate, mirror, commit, cli_sha)
        require(report["candidate"]["inventory"] == inventory == digest(hashes),
                "Package inventory changed during rehearsal")
        report["source"] = source
        return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path("artifacts"))
    parser.add_argument("--hashes", type=Path, required=True)
    parser.add_argument("--commit", required=True)
    parser.add_argument("--cli-sha256", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    report = rehearse(args.root, args.hashes, args.commit, args.cli_sha256)
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(report, output, indent=2, sort_keys=True)
        output.write("\n")
    print(f"Offline rehearsal passed for {len(report['candidate']['files'])} archives at {args.commit}")
