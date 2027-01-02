#!/usr/bin/env python3
"""Verify RFC-510 replay and RFC-520 type parity, then measure RFC-520/521 on one 5.0 package batch."""

import argparse
import asyncio
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import re
import runpy
import shutil
from statistics import median
from struct import pack
import subprocess
import sys
import tempfile
import uuid
from zipfile import ZipFile

from package_inventory import TARGETS, assemblies, consumer_config, is_product

ENG = Path(__file__).resolve().parent
CONSUMER = runpy.run_path(str(ENG / "verify-v5-consumers.py"))
METADATA = runpy.run_path(str(ENG / "verify-package-identities.py"))["metadata"]
PACKAGE = "SharpLink.DynamicClient.Emit"
BACKENDS = ("static", "interpreted", "emit")
METHODS = {"ProductAsync": 0, "RowsAsync": 16, "SumAsync": 0, "PostAsync": 0, "JoinAsync": 16}
TRACES = ["uploads", "fault-before", "fault-after", "oversize", "single-reader-empty", "producer-before",
          "half-close", "producer-fault", "cancel", "dispose", "credit-race", "cancel-before-credit", "retire"]


def verify_binaries(output, framework, feed, version, references=(PACKAGE,)):
    # Restore verifies archives, but the client and host load the build output.
    expected = set()
    for name in CONSUMER["closure"](references):
        with ZipFile(feed / f"{name}.{version}.nupkg") as package:
            for assembly in assemblies(name):
                dll = output / f"{assembly}.dll"
                expected.add(dll.name)
                asset = f"lib/{framework}/{dll.name}"
                if (package.namelist().count(asset) != 1 or not dll.is_file() or
                        dll.read_bytes() != package.read(asset)):
                    raise ValueError(f"Built {dll.name} differs from {name}/{version} {asset}")
    actual = {path.name for path in output.glob("*.dll") if is_product(path.stem)}
    if actual != expected:
        raise ValueError(f"Unexpected SharpLink assemblies: {sorted(actual ^ expected)}")


def build(root, framework, feed, version):
    cache = root / "packages"
    config = root / "NuGet.config"
    consumer_config(feed).write(config, encoding="utf-8")
    shutil.copyfile(ENG.parent / "global.json", root / "global.json")
    for source in (ENG / "dynamic-matrix").glob("*.cs"):
        shutil.copyfile(source, root / source.name)
    reference = f'    <PackageReference Include="{PACKAGE}" Version="[{version}]" />'
    (root / "Matrix.csproj").write_text(CONSUMER["PROJECT"].format(
        framework=framework, case="MATRIX", references=reference))
    env = {**os.environ, "NUGET_PACKAGES": str(cache)}
    flags = ["--disable-build-servers", "-m:1"]
    subprocess.run(["dotnet", "restore", "--configfile", config, "--no-http-cache", *flags],
                   check=True, cwd=root, env=env)
    CONSUMER["verify_assets"](json.loads((root / "obj/project.assets.json").read_text()),
                              framework, (PACKAGE,), version, feed, cache)
    subprocess.run(["dotnet", "build", "-c", "Release", "--no-restore", *flags], check=True, cwd=root, env=env)
    output = root / "bin/Release" / framework
    verify_binaries(output, framework, feed, version)
    return output / "Matrix.dll"


def exact(actual, wanted):
    # Python numeric equality accepts true and 1.0 as a single terminal.
    if type(actual) is not type(wanted):
        return False
    if isinstance(wanted, dict):
        return actual.keys() == wanted.keys() and all(exact(actual[k], v) for k, v in wanted.items())
    if isinstance(wanted, list):
        return len(actual) == len(wanted) and all(exact(a, b) for a, b in zip(actual, wanted))
    return actual == wanted


def validate_matrix(result):
    rows = result["results"]
    if set(rows) != set(BACKENDS) or result["disconnects"] != list(BACKENDS):
        raise ValueError("Incomplete replay")
    slots = dict(left=dict(Items=2, Ends=1, Cancellations=0, Disposals=1),
                 right=dict(Items=1, Ends=0, Cancellations=1, Disposals=1),
                 output=dict(Items=2, Ends=0, Cancellations=1, Disposals=1))
    race = dict(inputBytes=65536, outputBytes=65536, pausedCancellations=0, server=slots, **slots)
    # With no grant the sender is between pulls. Only the cancelled disposal
    # is observable there. The server must still see the cancelled right read.
    before = dict(race, inputBytes=0, pausedCancellations=1, right=dict(slots["right"], Cancellations=0))
    counts = dict(Products=2, Rows=4, Sums=1, Posts=1, ValidPosts=1, Joins=8, JoinExits=8)
    expected = dict(traces=TRACES, creditRace=race, cancelBeforeCredit=before, counts=counts,
                    Active=0, Queued=0, ReservedStreamBytes=0, remoteBytes=0)
    for backend, row in rows.items():
        if not exact(row, expected):
            raise ValueError(f"Unexpected {backend} replay: {row}")
    unload = result["unload"]
    cycles = unload["cycles"]
    if (type(cycles) is not int or not 0 <= cycles <= 20 or
            not exact(unload, dict(generations=8, cycles=cycles, types=0, assemblies=0, contexts=0))):
        raise ValueError(f"Invalid Emit unload: {unload}")


def type_vectors():
    """Independent tagged wire fixtures for the generator's Catalog contract."""
    def frame(data):
        return pack("<I", len(data)) + data

    # All counts fit a single varint. A generated string has its own length
    # inside the map's per-key frame. The two dictionaries preserve insertion order.
    def entries(items):
        return bytes([len(items) + 1]) + b"".join(
            frame(frame(key.encode("utf-16le"))) + frame(value) for key, value in items.items())

    # GeneratedNullable<Listing> followed by Stock and Label tags and a terminator.
    listings = entries({"": b"\x00", "a": b"\x01\x08\x16" + frame("茶".encode("utf-16le")) + b"\x00",
                        "A": b"\x01\x0b" + pack("<i", 0) + b"\x10\x00",
                        "z": b"\x01\x0b" + pack("<i", 7) + b"\x16" + frame(b"") + b"\x00"})
    stores = entries({"": b"\x00", "empty": entries({}), "茶": listings})
    prefix = b"\x01\x0e" + frame(stores) + bytes.fromhex(
        "15 33221100554477668899AABBCCDDEEFF 1D 00112233445566778899AABBCCDDEEFF 24")
    arrays = {"absent": b"\x00", "default": b"\x01" + pack("<i", -1), "empty": b"\x01" + pack("<i", 0),
              "items": b"\x01" + pack("<iiii", 3, -(2**31), 0, 2**31 - 1)}
    for flags, kind in enumerate(("Unspecified", "Utc", "Local")):
        stamp = pack("<Q", 621355968000000007 | (flags << 62))
        for state, array in arrays.items():
            wire = (prefix + stamp + b"\x2e" + frame(array) + b"\x00").hex().upper()
            yield f"{kind}/{state}", {"static": wire, "emit": wire,
                                      "interpreted": wire if flags != 2 else "InvalidArgument/ProtocolViolation"}


def validate_types(service, client):
    # Schema v1, including both GeneratedMap and both GeneratedNullable nodes.
    kinds = [2, 8, 10, 21, 22, 23, 24, 26, 26, 27, 27, 28, 29, 30]
    if not exact(service, {"Calls": 32}) or not exact(client["layouts"], [256 + kind for kind in kinds]):
        raise ValueError(f"Unexpected corpus dispatch or layout: {service} {client['layouts']}")
    expected = dict(type_vectors())
    if client["rows"].keys() != expected.keys():
        raise ValueError("Incomplete type corpus")
    for name, row in expected.items():
        if client["rows"][name] != row:
            raise ValueError(f"Unexpected corpus wire bytes or interpreter outcome for {name}")


async def run(binary, *args):
    return await asyncio.create_subprocess_exec("dotnet", str(binary), *map(str, args),
                                                stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)


async def stop(process):
    if process is not None and process.returncode is None:
        process.kill()
        await process.wait()


async def read(process, data=None):
    stdout, _ = await asyncio.wait_for(process.communicate(data), 100)
    if process.returncode:
        raise RuntimeError(f"Matrix exited with {process.returncode}")
    return json.loads(stdout)


def finite(value):
    # JSON booleans compare equal to 0 and 1 in Python.
    return type(value) in (int, float) and math.isfinite(value)


def positive(values):
    if any(not finite(value) or value <= 0 for value in values):
        raise ValueError("Invalid measurement")


def positive_bytes(*values):
    if any(type(value) is not int or value <= 0 for value in values):
        raise ValueError("Invalid byte count")


def distribution(values, n):
    if not isinstance(values, list) or len(values) != n:
        raise ValueError("Incomplete samples")
    positive(values)
    samples = sorted(values)
    return {key: samples[math.ceil(n * fraction) - 1]
            for key, fraction in (("p50", .5), ("p99", .99), ("p999", .999))}


def summarize(result, backend, calls):
    setup = result["setup"]
    expected = {"proxy", "prepare"} if backend == "static" else {"discover", "prepare", "plan", "bindMethods"}
    cold, hot = (result["samples"][k] for k in ("cold", "hot"))
    if (result["backend"] != backend or set(setup) != expected or
            set(cold) != set(METHODS) or set(hot) != set(METHODS)):
        raise ValueError(f"Incomplete {backend} measurements")
    metrics = {}
    for name, stage in setup.items():
        positive((stage["Us"],))
        positive_bytes(stage["Bytes"])
        metrics[name] = dict(us=stage["Us"], bytes=stage["Bytes"])
    for name, outputs in METHODS.items():
        first, batch = cold[name], hot[name]
        positive((first["Us"], batch["batchUs"]))
        positive_bytes(first["Bytes"], batch["Bytes"], batch["rssBytes"])
        if (type(batch["Outputs"]) is not int or batch["Outputs"] != outputs or
                not finite(batch["cpuMs"]) or batch["cpuMs"] < 0):
            raise ValueError(f"Wrong {name} workload")
        metrics[name] = value = dict(coldUs=first["Us"], coldBytes=first["Bytes"],
                                     callsPerSecond=calls * 1e6 / batch["batchUs"],
                                     bytesPerCall=batch["Bytes"] / calls,
                                     cpuMs=batch["cpuMs"], rssBytes=batch["rssBytes"])
        value.update({k + "Us": v for k, v in distribution(batch["latenciesUs"], calls).items()})
        # Profile.Measure awaits each call before starting the next one. Allow
        # one floating-point step for summing decimal microseconds from JSON.
        if math.fsum(batch["latenciesUs"]) > math.nextafter(batch["batchUs"], math.inf):
            raise ValueError(f"Serial {name} latencies exceed the measured batch")
        if outputs:
            positive([first["firstUs"]])
            value.update(coldFirstUs=first["firstUs"], bytesPerOutput=batch["Bytes"] / (calls * outputs),
                         outputsPerSecond=value["callsPerSecond"] * outputs)
            value.update({k + "FirstUs": v for k, v in distribution(batch["firstUs"], calls).items()})
            if first["firstUs"] > first["Us"] or any(a > b for a, b in zip(batch["firstUs"], batch["latenciesUs"], strict=True)):
                raise ValueError("First output occurred after completion")
        elif first["firstUs"] is not None or batch["firstUs"] is not None:
            raise ValueError("Only output streams have first-item latency")
    return metrics


async def exchange(binary, host_args, client_args):
    pipe = uuid.uuid4().hex
    host = await run(binary, host_args[0], pipe, *host_args[1:])
    peer = None
    try:
        if (await asyncio.wait_for(host.stdout.readline(), 30)).strip() != b"ready":
            raise RuntimeError("Matrix host did not start")
        peer = await run(binary, client_args[0], pipe, *client_args[1:])
        result = await read(peer)
        service = await read(host, b"done\n")
        return service, result
    finally:
        await stop(peer)
        await stop(host)


def rotations(rounds):
    for i in range(rounds):
        offset = i % len(BACKENDS)
        for backend in BACKENDS[offset:] + BACKENDS[:offset]:
            yield i + 1, backend


def check_workload(framework, calls, warmup, rounds):
    if (framework not in TARGETS or any(type(n) is not int for n in (calls, warmup, rounds)) or
            calls < 100 or warmup < 1 or rounds < 5):
        raise ValueError("A supported target and at least 100 samples after warmup and five rounds are required")


def summarize_results(data, framework, calls, warmup, rounds):
    check_workload(framework, calls, warmup, rounds)
    runtime = data["matrix"]["runtime"]
    if not re.fullmatch(rf"\.NET {re.escape(framework[3:])}\.\d+", runtime):
        raise ValueError("Runtime differs from the requested target")
    pipes = set()

    def payload(row, host=None):
        pipe = row["pipe"]
        if row["runtime"] != runtime or type(row["serverGC"]) is not bool:
            raise ValueError("Mismatched runtime or missing GC mode")
        if host is None:
            if not re.fullmatch("[0-9a-f]{32}", pipe) or pipe in pipes:
                raise ValueError("Missing or reused matrix pipe")
            pipes.add(pipe)
        elif pipe != host["pipe"]:
            raise ValueError("Mismatched client and host pipes")
        return row["result"]

    validate_matrix(payload(data["matrix"]))
    host = data["types"]["host"]
    validate_types(payload(host), payload(data["types"]["client"], host))
    raw = data["raw"]
    if not isinstance(raw, list) or len(raw) != rounds * len(BACKENDS):
        raise ValueError("Incomplete measurement rotations")
    metrics = {name: [] for name in BACKENDS}
    counts = dict.fromkeys(("Products", "Rows", "Sums", "Posts", "ValidPosts", "Joins", "JoinExits"),
                           calls + warmup + 1)
    for row, (number, backend) in zip(raw, rotations(rounds), strict=True):
        if not exact(row["round"], number) or not exact(payload(row["host"]), counts):
            raise ValueError(f"Wrong round or dispatch counts for round {number} {backend}")
        client = payload(row["client"], row["host"])
        metrics[backend].append(summarize(client, backend, calls))

    def bounds(values):
        return dict(min=min(values), median=median(values), max=max(values))

    return {backend: {stage: {key: bounds([row[stage][key] for row in rows]) for key in fields}
                      for stage, fields in rows[0].items()} for backend, rows in metrics.items()}


def validate_results(data, framework, calls, warmup, rounds):
    """Recheck a saved report against the caller's workload and recompute all bounds."""
    try:
        if any(not exact(data[key], value) for key, value in
               dict(framework=framework, calls=calls, warmup=warmup, rounds=rounds).items()):
            raise ValueError("Unexpected matrix workload")
        if not exact(data["summary"], summarize_results(data, framework, calls, warmup, rounds)):
            raise ValueError("Matrix summary differs from raw samples")
    except (KeyError, TypeError, AttributeError, OverflowError) as error:
        raise ValueError("Malformed matrix results") from error


async def exercise(binary, framework, calls, warmup, rounds):
    replay = await run(binary, "matrix", uuid.uuid4().hex)
    try:
        matrix = await read(replay)
    finally:
        await stop(replay)
    type_host, type_client = await exchange(binary, ("type-host",), ("types",))
    raw = []
    for number, backend in rotations(rounds):
        host, client = await exchange(binary, ("host", calls + warmup + 1), ("profile", backend, warmup, calls))
        raw.append(dict(round=number, host=host, client=client))
    data = dict(matrix=matrix, types=dict(host=type_host, client=type_client), raw=raw)
    data["summary"] = summarize_results(data, framework, calls, warmup, rounds)
    return data


def verify(feed, framework, output, calls, warmup, rounds):
    check_workload(framework, calls, warmup, rounds)
    version = json.loads((ENG / "release-versions.json").read_text())["release"]
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ENG, text=True).strip()
    feed = feed.resolve(strict=True)
    packages = {}
    for name in sorted(CONSUMER["closure"]((PACKAGE,))):
        path = feed / f"{name}.{version}.nupkg"
        if METADATA(path, name) != (name, version, commit):
            raise ValueError(f"Unexpected package identity: {path}")
        packages[path.name] = hashlib.sha256(path.read_bytes()).hexdigest()
    with tempfile.TemporaryDirectory(prefix="sharplink-matrix-") as temporary:
        binary = build(Path(temporary), framework, feed, version)
        data = asyncio.run(exercise(binary, framework, calls, warmup, rounds))
    if any(hashlib.sha256((feed / name).read_bytes()).hexdigest() != digest for name, digest in packages.items()):
        raise ValueError("Packages changed during measurement")
    evidence = dict(scope="5.0 JIT diagnostics only", transport="named pipe", concurrency=1,
                    commit=commit, framework=framework, packages=packages, command=sys.argv,
                    run=os.getenv("GITHUB_RUN_ID"), attempt=os.getenv("GITHUB_RUN_ATTEMPT"),
                    sdk=subprocess.check_output(["dotnet", "--version"], cwd=ENG, text=True).strip(),
                    platform=platform.platform(), affinity=sorted(os.sched_getaffinity(0)) if hasattr(os, "sched_getaffinity") else None,
                    calls=calls, warmup=warmup, rounds=rounds, **data)
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open("x", encoding="utf-8") as stream:
        json.dump(evidence, stream, allow_nan=False, separators=(",", ":"))
        stream.write("\n")
    print(f"Verified {framework} replay, type corpus, measurements and multi-generation unload: {output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--framework", required=True, choices=TARGETS)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--calls", type=int, default=1000)
    parser.add_argument("--warmup", type=int, default=100)
    parser.add_argument("--rounds", type=int, default=5)
    verify(**vars(parser.parse_args()))
