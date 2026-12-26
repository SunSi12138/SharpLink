#!/usr/bin/env python3
"""Replay feature allocation receipts and compare complete pairs, with no benchmark execution."""

import argparse
import csv
import hashlib
import importlib.util
import json
from pathlib import Path
import re
from statistics import median
import sys

sys.dont_write_bytecode = True
ENG = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("batches", ENG / "verify-feature-batches.py")
batches = importlib.util.module_from_spec(spec)
spec.loader.exec_module(batches)
matrix = batches.matrix
require = batches.require
canonical = batches.canonical
ERRORS = (OSError, KeyError, ValueError, IndexError, TypeError, AttributeError, ArithmeticError)


def read(path):
    return batches.decode(path.read_bytes())


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def catalog():
    profiles = read(matrix.MANIFEST)["profiles"]
    timing = [k for k, v in profiles.items() if v["adapter"] == "unary-split"]
    uds = [k for k, v in profiles.items() if v.get("transport") == "uds"]
    require(len(profiles) == 50 and len(timing) == len(uds) == 2, "review changed feature manifest")
    return [k for k in profiles if k not in timing], timing, uds


def selection(system, features, orders):
    allocation, timing, uds = catalog()
    require(system in ("linux", "win32"), "requires Linux or Windows")
    available = [k for k in allocation if system == "linux" or k not in uds]
    selected = available if features is None else features
    require(selected and len(selected) == len(set(selected)), "expected distinct features")
    require(set(selected) <= set(available), f"unsupported features: {sorted(set(selected) - set(available))}")
    require(orders and set(orders) <= {"AB", "BA"}, "expected AB or BA")
    return dict(features=selected, orders=orders, timingOnly=timing,
                unsupported=[k for k in allocation if k not in available],
                unselected=[k for k in available if k not in selected])


def feature_plan(name, manifest):
    plan = matrix.make_plan(argparse.Namespace(feature_profile=[name], mode="allocation"))
    require(plan["profiles"][0]["state"] == "planned", f"{name} unavailable on replay platform")
    # A copied Windows campaign can have a CRLF checkout and be replayed on Linux.
    lf = matrix.MANIFEST.read_bytes().replace(b"\r\n", b"\n")
    require(manifest in {hashlib.sha256(b).hexdigest() for b in (lf, lf.replace(b"\n", b"\r\n"))},
            "feature manifest mismatch")
    plan["manifestSha256"] = manifest
    return plan


def positions(schedule):
    for i, name in enumerate(schedule["features"], 1):
        for j, order in enumerate(schedule["orders"], 1):
            yield f"{i:02}-{j:02}", name, order


def metrics(entry, raw, measurement):
    """Keep window sizes and units separate. All rates use drained bytes unless specified."""
    result = {}

    def add(key, value):
        result.setdefault(key, []).append(value)

    def sides(unit, values):
        for side in ("client", "server"):
            add(side + "." + unit, values[side])
        add("sum." + unit, values["client"] + values["server"])

    if entry["adapter"] == "prepared-unary":
        for w in raw["samples"]:
            if w["kind"] == "rpc":
                add(f"bytesPerLogicalRpc@{w['completed']}",
                    (w["drainedAllocatedBytes"] - w["startAllocatedBytes"]) / w["completed"])
    elif "rounds" in measurement:
        for row in measurement["rounds"]:
            for key in row["client"]:
                if key != "controlBytes":
                    sides(key, {side: row[side][key] for side in row})
    elif "bytesPerOperation" in measurement:
        unit = "bytesPerTerminal" if measurement["denominator"] == "terminal" else "bytesPerLogicalRpc"
        sides(unit, measurement["bytesPerOperation"])
    elif "bytesPerTerminal" in measurement:
        sides("bytesPerTerminal", measurement["bytesPerTerminal"])
    elif entry["adapter"] == "oneway":
        for w in measurement["windows"]:
            if w["kind"] == "rpc":
                sides(f"drainedBytesPerRpc@{w['calls']}",
                      {s: w[s]["drainedBytesPerRpc"] for s in ("client", "server")})
    else:
        for w in measurement["windows"]:
            for key, value in w.items():
                if key.startswith("bytesPer"):
                    size = w.get("requested", w.get("requestedIterations", w.get("count")))
                    require(size, "missing window size")
                    add(f"{key}@{size}", value)
    require(result, "empty measurement")
    return {k: median(values) for k, values in result.items()}


def hashes(directory, name):
    return {f: digest(directory / name / f) for f in ("raw.json", "receipt.json")
            if (directory / name / f).is_file()}


def replay(directory, name, arm, manifest):
    plan = feature_plan(name, manifest)
    require(canonical(read(directory / "plan.json")) == canonical(plan), f"{directory}: invalid plan")
    batches.check_evidence(directory, plan, arm["commit"], arm["dllSha256"])
    raw = read(directory / name / "raw.json")
    entry = plan["profiles"][0]
    measurement = matrix.validate_raw(entry, raw, fresh=True)
    return dict(runtime=raw["runtimePatch"], metrics=metrics(entry, raw, measurement))


def pair_result(directory, record, name, order, config):
    require((record["name"], record["order"]) == (name, order), f"{directory}: wrong pair")
    results = record["results"]
    require([r["arm"] for r in results] == list(order), f"{directory}: wrong arm order")
    for row in results:
        require(row["state"] in ("passed", "failed"), f"{directory}: unknown state")
        require(row["hashes"] == hashes(directory / row["arm"], name), f"{directory}: artifact hash mismatch")
    if not all(r["state"] == "passed" for r in results):
        return None
    values = {k: replay(directory / k, name, config["arms"][k], config["manifestSha256"]) for k in order}
    a, b = values["A"], values["B"]
    require(a["runtime"] == b["runtime"] and a["metrics"].keys() == b["metrics"].keys(),
            f"{directory}: incomparable pair")
    return values


def inspect_slot(slot, name, order, config):
    """Only failed or interrupted pairs can be superseded. Never pick a best run."""
    found, history = None, []
    if not slot.exists():
        return found, history
    for attempt in sorted(slot.iterdir(), key=lambda path: int(path.name)):
        require(attempt.is_dir() and attempt.name.isdecimal(), f"unexpected attempt: {attempt}")
        require(found is None, f"attempt after successful pair: {attempt}")
        item = dict(path=attempt.relative_to(slot.parent).as_posix(), feature=name, order=order)
        if not (attempt / "pair.json").is_file():
            history.append(dict(**item, state="interrupted", results=[]))
            continue
        record = read(attempt / "pair.json")
        values = pair_result(attempt, record, name, order, config)
        item["results"] = record["results"]
        if values is None:
            history.append(dict(**item, state="failed"))
        else:
            found = dict(**item, values=values)
    return found, history


def compare(name, pairs):
    rows = []
    for key in sorted(pairs[0]["A"]["metrics"]):
        a, b = ([v[k]["metrics"][key] for v in pairs] for k in "AB")
        before, after = median(a), median(b)
        delta = after - before
        rows.append(dict(feature=name, metric=key, pairs=len(pairs), baseline=before, candidate=after,
                         delta=delta, percent=100 * delta / before if before > 0 else None,
                         pairedDelta=median(y - x for x, y in zip(a, b))))
    return rows


def summarize(roots):
    rows, campaigns, missing = [], [], []
    selected, seen = set(), set()
    commits = None
    for root in roots:
        config = read(root / "campaign.json")
        schedule = config["schedule"]
        require(config["schemaVersion"] == 1 and schedule == selection(
            config["machine"]["platform"], schedule["features"], schedule["orders"]), "invalid schedule")
        subjects = {k: config["arms"][k]["commit"] for k in "AB"}
        require(all(re.fullmatch("[a-f0-9]{40}", x) for x in subjects.values()), "invalid SHA")
        require(commits in (None, subjects), "cannot combine different commits")
        commits = subjects
        require(selected.isdisjoint(schedule["features"]), "overlapping campaigns")
        selected.update(schedule["features"])
        accepted, unsuccessful = {}, []
        groups = {name: [] for name in schedule["features"]}
        for slot, name, order in positions(schedule):
            match, history = inspect_slot(root / slot, name, order, config)
            unsuccessful.extend(history)
            if not match:
                state = history[-1]["state"] if history else "not-run"
                missing.append(dict(root=str(root), slot=slot, feature=name, order=order, state=state))
                continue
            for row in match["results"]:
                sha = row["hashes"]["raw.json"]
                require(sha not in seen, f"{root / slot}: duplicate raw evidence")
                seen.add(sha)
            accepted[slot] = match
            groups[name].append(match["values"])
        campaigns.append(dict(root=str(root), config=config, accepted=accepted, unsuccessful=unsuccessful))
        for name, pairs in groups.items():
            if len(pairs) == len(schedule["orders"]):
                require(len({p["A"]["runtime"] for p in pairs}) == 1, f"{name}: differing runtime patches")
                for row in compare(name, pairs):
                    rows.append(dict(platform=config["machine"]["platform"], host=config["machine"]["host"], **row))
    allocation, timing, _ = catalog()
    complete = {r["feature"] for r in rows}
    return dict(mode="allocation", qualification="smoke-only", performanceDecision="not-assessed",
                commits=commits, campaigns=campaigns, timingOnly=timing, selected=len(selected),
                complete=len(complete), unselected=[k for k in allocation if k not in selected],
                missingPairs=missing, comparisons=rows)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directories", type=Path, nargs="+")
    parser.add_argument("--output", required=True, type=Path, help="new report directory")
    args = parser.parse_args()
    try:
        report = summarize(args.directories)
        args.output.mkdir(parents=True, exist_ok=False)
        matrix.write_new(args.output / "summary.json", report)
        with (args.output / "comparison.csv").open("x", newline="", encoding="utf-8") as stream:
            columns = "platform host feature metric pairs baseline candidate delta percent pairedDelta".split()
            writer = csv.DictWriter(stream, fieldnames=columns)
            writer.writeheader()
            writer.writerows(report["comparisons"])
        print(f"{report['complete']}/{report['selected']} selected profiles complete, "
              f"{len(report['unselected'])} unselected out of 48")
        return int(bool(report["missingPairs"]))
    except ERRORS as exc:
        print(f"allocation summary: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
