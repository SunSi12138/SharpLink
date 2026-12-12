#!/usr/bin/env python3
"""Verify a preselected feature plan across batches. Never start a workload."""

import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys


spec = importlib.util.spec_from_file_location("feature_matrix", Path(__file__).with_name("feature-matrix.py"))
matrix = importlib.util.module_from_spec(spec)
spec.loader.exec_module(matrix)
require = matrix.require


def canonical(data):
    return json.dumps(data, sort_keys=True, allow_nan=False)


def decode(data):
    def unique(pairs):
        obj = dict(pairs)
        require(len(obj) == len(pairs), "duplicate JSON key")
        return obj
    result = json.loads(data, object_pairs_hook=unique)
    canonical(result)  # Reject non-finite values, including in fields not used for arithmetic.
    return result


def read(root, name):
    target = root / name
    require(target.resolve().is_relative_to(root.resolve()), f"file outside batch: {name}")
    return target.read_bytes()


def check_evidence(root, plan, commit, dll, *, describe=None):
    require(re.fullmatch("[0-9a-f]{64}", dll), "expected a lowercase DLL SHA-256")
    summary = decode(read(root, "summary.json"))
    entries = plan["profiles"]
    expected = dict(schemaVersion=1, qualification="smoke-only", performanceDecision="not-assessed",
                    mode=plan["mode"], manifestSha256=plan["manifestSha256"], benchmarkDllSha256=dll,
                    checkoutCommit=commit, checkoutDirty=False, selected=len(entries),
                    passed=len(entries), failed=0, notRun=0)
    require(canonical({k: summary[k] for k in expected}) == canonical(expected),
            f"{root}: inconsistent provenance, totals or unsuccessful batch")
    results = summary["results"]
    require(isinstance(results, list) and len(results) == len(entries), f"{root}: missing or extra result")
    planned = {f"{e['featureProfile']}/{name}.json" for e in entries for name in ("raw", "receipt")}
    actual = {p.relative_to(root).as_posix() for name in ("raw", "receipt") for p in root.glob(f"*/{name}.json")}
    require(actual == planned, f"{root}: missing or extra artifacts")
    hashes = {}
    for entry, row in zip(entries, results):
        name = entry["featureProfile"]
        receipt_path = f"{name}/receipt.json"
        require(row["featureProfile"] == name and row["state"] == "passed" and
                row["rawReport"] == entry["rawReport"] and row["receipt"] == receipt_path,
                f"{name}: wrong result, order or artifact")
        raw = read(root, entry["rawReport"])
        digest = hashlib.sha256(raw).hexdigest()
        receipt = decode(read(root, receipt_path))
        require(receipt["rawSha256"] == digest, f"{name}: raw SHA-256 mismatch")
        report = decode(raw)
        measurement = matrix.validate_raw(entry, report)
        expected = dict(schemaVersion=1, configuration=entry, state="passed",
                        manifestSha256=plan["manifestSha256"], rawSha256=digest)
        if measurement is not None:
            expected["measurement"] = measurement
        require(canonical(receipt) == canonical(expected), f"{name}: receipt does not reproduce")
        if describe is not None:
            describe(name, report)
        hashes[name] = digest
    return hashes


def verify(expected, plans, batches, commit, *, describe_latency=False):
    mode = expected["mode"]
    require(mode in ("allocation", "performance"), "invalid mode")
    names = [item["featureProfile"] for item in expected["profiles"]]
    require(names and all(item["state"] == "planned" for item in expected["profiles"]),
            "empty or unsupported expected selection")
    reference = matrix.make_plan(argparse.Namespace(mode=mode, feature_profile=names))
    require(canonical(reference) == canonical(expected), "expected plan differs from the local runner or platform")
    require(bool(plans) != bool(batches), "supply plans or evidence, not both")
    descriptions = {}
    describe = None
    if describe_latency:
        require(mode == "performance" and batches, "--describe-latency requires performance --batch")
        latency_spec = importlib.util.spec_from_file_location("feature_latency", Path(__file__).with_name("feature_latency.py"))
        latency = importlib.util.module_from_spec(latency_spec)
        latency_spec.loader.exec_module(latency)

        def describe(name, report):
            if name in ("tcp-named-stream-credit512", "tcp-oneway-plain"):
                descriptions[name] = latency.describe_feature_latency(report)
            else:
                descriptions[name] = {"featureProfile": name, "latency": "unsupported"}

    if batches:
        require(commit and re.fullmatch("[0-9a-f]{40}", commit), "expected a full checkout commit")
    else:
        require(commit is None, "plan-only does not attest a checkout")
    selected = set(names)
    seen = set()
    hashes = {}
    inputs = [(p, None) for p in plans] if plans else [(Path(root), dll) for root, dll in batches]
    for path, dll in inputs:
        plan = decode(path.read_bytes() if plans else read(path, "plan.json"))
        ids = [entry["featureProfile"] for entry in plan["profiles"]]
        require(ids and selected.issuperset(ids), f"{path}: empty or unexpected selection")
        require(not seen.intersection(ids), f"{path}: duplicate profile across batches")
        regenerated = matrix.make_plan(argparse.Namespace(mode=mode, feature_profile=ids))
        require(canonical(plan) == canonical(regenerated), f"{path}: batch plan does not reproduce")
        seen.update(ids)
        if batches:
            hashes.update(check_evidence(path, plan, commit, dll, describe=describe))
    require(seen == selected, f"missing profiles: {sorted(selected - seen)}")
    result = dict(qualification="smoke-only", performanceDecision="not-assessed", mode=mode,
                  verification="plans-only" if plans else "receipts-replayed", checkoutCommit=commit,
                  manifestSha256=expected["manifestSha256"], selected=len(names), profiles=names, rawSha256=hashes)
    if describe_latency:
        result["latencyDescriptions"] = {name: descriptions[name] for name in names}
    return result


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--expected", type=Path, required=True, help="preselected full plan, not a union of results")
    group = p.add_mutually_exclusive_group(required=True)
    group.add_argument("--plan", type=Path, action="append", help="plan-only JSON, repeat per batch")
    group.add_argument("--batch", nargs=2, action="append", metavar=("DIRECTORY", "DLL_SHA256"))
    p.add_argument("--commit", help="required with --batch; full trusted checkout SHA")
    p.add_argument("--describe-latency", action="store_true",
                   help="describe verified performance samples, without changing any receipt")
    args = p.parse_args()
    try:
        result = verify(decode(args.expected.read_bytes()), args.plan, args.batch, args.commit,
                        describe_latency=args.describe_latency)
        print(json.dumps(result, indent=2))
    except (OSError, ValueError, AttributeError, KeyError, TypeError, IndexError, ArithmeticError) as exc:
        print(f"feature verification: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
