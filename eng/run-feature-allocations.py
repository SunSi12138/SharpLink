#!/usr/bin/env python3
"""Collect and replay all supported allocation profiles from the current checkout."""

import argparse
import hashlib
from pathlib import Path
import runpy
import subprocess
import sys


def collect(batches, commit, output):
    matrix = batches["matrix"]
    manifest = batches["decode"](matrix.MANIFEST.read_bytes())
    args = argparse.Namespace(mode="allocation", feature_profile=list(manifest["profiles"]),
                              output=output / "batch", dotnet="dotnet")
    catalog = matrix.make_plan(args)
    matrix.write_new(output / "catalog.json", catalog)
    args.feature_profile = [p["featureProfile"] for p in catalog["profiles"] if p["state"] == "planned"]
    matrix.require(args.feature_profile, "no supported allocation profiles")
    expected = matrix.make_plan(args)
    matrix.write_new(output / "expected.json", expected)
    digest = hashlib.sha256(matrix.BENCHMARK.read_bytes()).hexdigest()
    matrix.write_new(output / "build.json", {"checkoutCommit": commit, "benchmarkDllSha256": digest})
    print(f"Allocation source {commit}, benchmark DLL SHA-256 {digest}", flush=True)
    if matrix.run(args, expected):
        return 1
    replay = batches["verify"](expected, None, [(args.output, digest)], commit)
    matrix.write_new(output / "verified.json", replay)
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--commit", required=True, help="expected full checkout SHA")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip() != args.commit:
        parser.error("checkout differs from the requested commit")
    args.output.mkdir(parents=True, exist_ok=True)
    # Use the subject revision's manifest, runner and receipt format, including on historical runs.
    return collect(runpy.run_path("eng/verify-feature-batches.py"), args.commit, args.output)


if __name__ == "__main__":
    sys.exit(main())
