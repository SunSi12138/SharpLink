"""Replay the frozen RFC-517 through RFC-521 package evidence without rebuilding a consumer."""

import hashlib
from itertools import product
import json
from pathlib import Path
import re
import runpy

ENG = Path(__file__).resolve().parent
CODECS = runpy.run_path(str(ENG / "verify-v5-codecs.py"))
DYNAMIC = runpy.run_path(str(ENG / "verify-v5-dynamic.py"))
MATRIX = CODECS["MATRIX"]
TARGETS = CODECS["TARGETS"]
RIDS = {"ubuntu-24.04": "linux-x64", "macos-15": "osx-arm64"}
STEPS = {"codecs": "Exchange packaged wire vectors and projections on both runtimes",
         "dynamic": "Compare typed, emitted and contract-free NativeAOT pipe clients",
         "stream-matrix": "Replay one-credit faults and five backend rotations on the packaged clients"}
decode = runpy.run_path(str(ENG / "release_measurements.py"))["decode"]


def require(value, message):
    if not value:
        raise ValueError(f"Invalid packaged interop: {message}")


def check_projections(table):
    require(table.keys() == set(TARGETS) and len(set(table.values())) == 1, "cross-target projections")
    signature = table[TARGETS[0]]
    contract, *rows = signature.splitlines()
    methods = {"DoubleAsync", "SumAsync", "FollowAsync", "SplitAsync", "IdentifyAsync", "MergeAsync", "NotifyAsync"}

    # ProjectionProbe reads signed Int64 identifiers and a nonzero UInt64 signature.
    def identifier(value):
        return re.fullmatch(r"-?[0-9]+", value) and -2**63 <= int(value) < 2**63

    require(identifier(contract) and len(rows) == len(methods), "contract projection")
    ids = []
    for row in rows:
        name, method, fingerprint = row.split()
        require(name in methods and identifier(method) and re.fullmatch("[0-9]+", fingerprint)
                and 0 < int(fingerprint) < 2**64, "method projection")
        methods.remove(name)
        ids.append(int(method))
    require(ids == sorted(set(ids)), "method order")
    return signature


def check_codecs(data, rid):
    require(data["status"] == "passed" and data["rid"] == rid and data["peerBackends"] == ["interpreted", "emit"],
            f"{rid} codec run")
    signatures = check_projections(data["projections"])
    modes = ("jit", "nativeaot")
    expected = product(TARGETS, TARGETS, modes)
    reference = None
    for (peer, child, mode), row in zip(expected, data["results"], strict=True):
        require((row["peerFramework"], row["childFramework"], row["staticRuntime"], row["status"]) ==
                (peer, child, mode, "passed"), "codec exchange order or result")
        lines = [row["peer"], row["child"]]
        for key, vector in row["vectors"].items():
            lines.append(f'{key} layout={vector["layout"]} {vector["wire"]}')
        parsed = CODECS["parse"]("\n".join(lines), peer, child, rid)
        require(parsed["vectors"] == row["vectors"], "codec payload")
        if reference is None:
            reference = parsed["vectors"]
        require(reference == parsed["vectors"], f"{rid} wire drift")
    for (target, mode), row in zip(product(TARGETS, modes), data["singleService"], strict=True):
        line = " ".join(str(row[key]) for key in ("groupReads", "stubPrepared", "stubExecuted", "instanceCalls",
                                                  "controlReads", "assemblyControl"))
        require(CODECS["single_service"](line, target, mode) == row, "single service control")
    return dict(signatures=signatures, vectors=reference)


def read_cell(root, batch, jobs, kind, axis):
    name = f"v5-consumers (ubuntu-24.04, {axis})" if kind == "dynamic" else f"v5-{kind} ({axis})"
    (job,) = (j for j in jobs if j["name"] == name)
    (step,) = (s for s in job["steps"] if s["name"] == STEPS[kind])
    require(job["conclusion"] == step["conclusion"] == "success", name)
    raw = (root / axis / f"{kind}.json").read_bytes()
    data = decode(raw)
    if kind == "dynamic":
        # A dynamic report is written only on success. Reject appended failure diagnostics.
        require(type(data) is dict and set(data) == {
            "commit", "run", "attempt", "framework", "rid", "packages", "results"
        }, f"{name} report fields")
    for key in ("commit", "run", "attempt"):
        require(data.get(key) == str(batch[key]), f"{name} {key}")
    ids = {"codecs": CODECS["PEER"] + CODECS["STATIC"], "stream-matrix": (MATRIX["PACKAGE"],),
           "dynamic": DYNAMIC["ROLES"].values()}[kind]
    files = {item["file"]: item["sha256"] for item in batch["files"]}
    expected = {}
    for package in CODECS["CONSUMER"]["closure"](ids):
        filename = f'{package}.{batch["version"]}.nupkg'
        expected[filename] = files[filename]
    require(data["packages"] == expected, f"{name} package hashes")
    return data, hashlib.sha256(raw).hexdigest()


def verify_release(root, batch, jobs):
    directory = root / "interop"
    reference = None
    hashes = {}
    for axis, rid in RIDS.items():
        data, hashes[axis] = read_cell(directory, batch, jobs, "codecs", axis)
        current = check_codecs(data, rid)
        if reference is None:
            reference = current
        require(current == reference, "cross-architecture signature or wire drift")
    merge = None
    for framework in TARGETS:
        data, hashes[framework] = read_cell(directory, batch, jobs, "stream-matrix", framework)
        require((data["scope"], data["transport"], data["concurrency"]) ==
                ("5.0 JIT diagnostics only", "named pipe", 1), "stream matrix shape")
        MATRIX["validate_results"](data, framework, 1000, 100, 5)
        data, hashes[f"dynamic-{framework}"] = read_cell(directory, batch, jobs, "dynamic", framework)
        require(data["framework"] == framework and data["rid"] == RIDS["ubuntu-24.04"], "dynamic target")
        current = DYNAMIC["validate_results"](data["results"], framework, data["rid"])
        if merge is None:
            merge = current
        require(current == merge, "cross-target dynamic Merge projection")
    report = dict(commit=batch["commit"], run=batch["run"], attempt=batch["attempt"],
                  sha256=hashes, dynamicMerge=merge, **reference)
    (directory / "replay.json").write_text(json.dumps(report, indent=2, sort_keys=True) + "\n", encoding="utf-8")
