#!/usr/bin/env python3
"""Prelock and replay same-host feature batches. No workload execution or qualification."""

import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys

spec = importlib.util.spec_from_file_location("batches", Path(__file__).with_name("verify-feature-batches.py"))
batches = importlib.util.module_from_spec(spec)
spec.loader.exec_module(batches)
require = batches.require
canonical = batches.canonical
decode = batches.decode


def digest(data):
    return hashlib.sha256(data).hexdigest()


def check_hash(value, length=64):
    require(isinstance(value, str) and re.fullmatch(f"[0-9a-f]{{{length}}}", value), "invalid hash")


def exact_keys(value, names):
    require(isinstance(value, dict) and set(value) == set(names.split()), f"expected fields: {names}")


def plan(config):
    exact_keys(config, "schemaVersion profiles arms machine policySha256 aaPairs pairedBlocks")
    require(type(config["schemaVersion"]) is int and config["schemaVersion"] == 1, "invalid schema")
    check_hash(config["policySha256"])
    machine = config["machine"]
    exact_keys(machine, "hostId bootId os architecture cpu sdk runtimePatch resourceConfigSha256")
    require(all(isinstance(v, str) and v.strip() and v == v.strip() and v.lower() != "unknown"
                for v in machine.values()), "missing machine identity")
    check_hash(machine["resourceConfigSha256"])
    require(re.fullmatch(r"10\.\d+\.\d+", machine["runtimePatch"]), "expected .NET 10 runtime patch")
    exact_keys(config["arms"], "A B")
    for arm in config["arms"].values():
        exact_keys(arm, "commit dllSha256 bundleSha256")
        check_hash(arm["commit"], 40)
        check_hash(arm["dllSha256"])
        check_hash(arm["bundleSha256"])
    # Bundle, host and clock records are declarations, not independent attestations.
    evidence_keys = {(arm["commit"], arm["dllSha256"]) for arm in config["arms"].values()}
    require(len(evidence_keys) == 2, "comparison arms must have distinct commit/DLL evidence keys")
    counts = config["aaPairs"], config["pairedBlocks"]
    require(all(type(n) is int and 1 <= n <= 100 for n in counts), "invalid pair count")
    names = config["profiles"]
    require(isinstance(names, list) and names and all(isinstance(n, str) for n in names) and
            len(names) == len(set(names)), "expected distinct profile IDs")
    # One actual batch per position. Repetition must never be hidden in a batch's ID list.
    cells = {}
    positions = []
    pairs = ["AA"] * counts[0] + ["AB", "BA"] * counts[1]
    for name in names:
        cell = batches.matrix.make_plan(argparse.Namespace(mode="performance", feature_profile=[name]))
        require(cell["profiles"][0]["state"] == "planned", f"{name}: no timing profile")
        cells[name] = cell
        for number, pair in enumerate(pairs, start=1):
            for order, arm in enumerate(pair, start=1):
                positions.append(dict(cell=name, arm=arm, round=number, order=order))
    return dict(config=config, cells=cells, positions=positions)


def verify(locked, expected_sha256, ledger_path):
    # The trusted digest must come from outside the submitted evidence.
    check_hash(expected_sha256)
    require(digest(locked) == expected_sha256, "lock digest mismatch")
    lock = decode(locked)
    config = lock["config"]
    require(canonical(lock) == canonical(plan(config)), "lock does not reproduce")
    ledger_bytes = ledger_path.read_bytes()
    ledger = decode(ledger_bytes)
    exact_keys(ledger, "lockSha256 runs")
    require(ledger["lockSha256"] == expected_sha256, "ledger belongs to a different lock")
    rows = ledger["runs"]
    require(isinstance(rows, list) and len(rows) == len(lock["positions"]), "wrong run count")
    paths, raw_hashes, results = set(), set(), []
    previous_end = 0
    for index, (key, row) in enumerate(zip(lock["positions"], rows), start=1):
        exact_keys(row, "position machine artifact startNs endNs directory")
        require(canonical(row["position"]) == canonical(key), f"out-of-order run {index}")
        machine = config["machine"]
        arm = config["arms"][key["arm"]]
        require(canonical(row["machine"]) == canonical(machine), f"machine changed at run {index}")
        require(canonical(row["artifact"]) == canonical(arm), f"artifact changed at run {index}")
        start, end = row["startNs"], row["endNs"]
        require(type(start) is int and type(end) is int and previous_end <= start < end,
                f"overlapping or invalid run {index}")
        previous_end = end
        relative = row["directory"]
        require(isinstance(relative, str) and relative and not Path(relative).is_absolute(), "expected relative directory")
        root = ledger_path.resolve().parent
        directory = (root / relative).resolve(strict=True)
        require(root in directory.parents and directory.is_dir() and directory not in paths,
                "reused or invalid run directory")
        paths.add(directory)
        name = key["cell"]
        # Existing verifier owns plan, commit, DLL, raw and exact receipt verification.
        receipt = batches.verify(lock["cells"][name], None, [(directory, arm["dllSha256"])], arm["commit"])
        sha = receipt["rawSha256"][name]
        require(sha not in raw_hashes, "duplicate raw evidence")
        raw_hashes.add(sha)
        raw = batches.read(directory, lock["cells"][name]["profiles"][0]["rawReport"])
        require(digest(raw) == sha and decode(raw)["runtimePatch"] == machine["runtimePatch"],
                f"changed raw or runtime mismatch at run {index}")
        results.append(dict(position=key, rawSha256=sha))
    return dict(schemaVersion=1, verification="campaign-receipts-replayed", qualification="smoke-only",
                performanceDecision="not-assessed", lockSha256=expected_sha256,
                ledgerSha256=digest(ledger_bytes), runs=results)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    prepare = commands.add_parser("plan")
    prepare.add_argument("--spec", required=True, type=Path)
    replay = commands.add_parser("verify")
    replay.add_argument("--plan", required=True, type=Path)
    replay.add_argument("--sha256", required=True)
    replay.add_argument("--ledger", required=True, type=Path)
    args = parser.parse_args()
    try:
        if args.command == "plan":
            locked = (canonical(plan(decode(args.spec.read_bytes()))) + "\n").encode()
            sys.stdout.buffer.write(locked)
            print(f"lock SHA-256: {digest(locked)}", file=sys.stderr)
        else:
            result = verify(args.plan.read_bytes(), args.sha256, args.ledger)
            print(json.dumps(result, indent=2))
    except (OSError, ValueError, AttributeError, KeyError, TypeError, IndexError, ArithmeticError) as exc:
        print(f"campaign verification: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
