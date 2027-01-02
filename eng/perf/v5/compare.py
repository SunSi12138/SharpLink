#!/usr/bin/env python3
"""Build, interleave and audit SharpLink v3.3.0 and 5.0 loopback workloads."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import time

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
from baseline import COMMIT, ROOT, TAG, VERSION, git, resolve, verify_version

PROJECT = Path("test/SharpLink.LoadTest")
ROLES = ("baseline", "candidate")
# One operation is a complete RPC or one pair of simultaneous callback chains.
CASES = {
    "unary": ((1, 8, 128), 8192, 2000),
    "bidi": ((1, 8, 128), 8192, 2000),
    "callback": ((8,), 2048, 500),
    "output": ((8,), 1024, 250),
    "duplex": ((8,), 256, 50),
    "bulk": ((1,), 128, 25),
    "queue": ((8,), 4096, 1000),
    "slow": ((1,), 128, 25),
    "idle": ((1, 1000, 10000), 0, 0),
}
UNSUPPORTED = {
    "bidi": "v3.3.0 has no reverse service publication on the same session",
    "callback": "v3.3.0 has no simultaneous peer callback",
    "queue": "v3.3.0 has no equivalent Node byte-reserve configuration",
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def write(path, obj):
    with path.open("x", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=2, allow_nan=False)
        f.write("\n")


def digest(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


def plan(profile):
    result = []
    for shape, (widths, count, rate) in CASES.items():
        if profile == "smoke" and shape != "unary":
            continue
        if profile == "standard" and shape == "idle":
            continue
        for width in widths:
            if profile == "smoke" and width != 8:
                continue
            for arrival in ([0, rate] if rate else [0]):
                result.append(dict(shape=shape, workers=width, operations=128 if profile == "smoke" else count,
                                   rate=arrival))
    return result


def order(cell, index):
    if cell["shape"] in UNSUPPORTED:
        return ["candidate"]
    return list(ROLES if index % 2 == 0 else reversed(ROLES))


def build(tree, role, identity, output, env):
    tree.mkdir()
    with tempfile.TemporaryFile() as archive:
        subprocess.run(["git", "archive", identity["commit"], "Directory.Build.props", "Directory.Packages.props",
                        "global.json", "src", str(PROJECT), "test/SharpLink.LoadTestBase"],
                       cwd=ROOT, stdout=archive, check=True)
        archive.seek(0)
        subprocess.run(["tar", "-xf", "-"], cwd=tree, stdin=archive, check=True)
    project = tree / PROJECT
    source = (HERE / "Workload.cs").read_bytes()
    (project / "Workload.cs").write_bytes((b"#define BASELINE\n" if role == "baseline" else b"") + source)
    (project / "Directory.Build.targets").write_text(
        "<Project><PropertyGroup><StartupObject>SharpLink.Performance.Workload</StartupObject>"
        "</PropertyGroup></Project>")
    command = ["dotnet", "build", str(PROJECT), "-c", "Release", "-f", "net10.0", "--nologo",
               "-p:SharpLinkBuildRoot=", "-p:EnableSourceLink=false", "-p:ContinuousIntegrationBuild=false",
               "-p:EnableSourceControlManagerQueries=false"]
    sdk = subprocess.check_output(["dotnet", "--version"], cwd=tree, env=env, text=True).strip()
    with (output / (role + ".build.log")).open("x") as log:
        subprocess.run(command, cwd=tree, env=env, stdout=log, stderr=subprocess.STDOUT, check=True, timeout=900)
    binary = PROJECT / "bin/Release/net10.0/SharpLink.LoadTest.dll"
    files = sorted((tree / binary.parent).glob("SharpLink.*.dll"))
    return dict(**identity, sdk=sdk, command=command, dll=str(binary),
                binaries={f.name: digest(f) for f in files}, workload=digest(HERE / "Workload.cs"))


def minimum_closed_ticks(times, workers):
    # Window(..., 0) measures serial calls on each worker. The span must
    # fit the longest call and the total work spread over all workers.
    return max(max(times), (sum(times) + workers - 1) // workers)


def sample(cell, data, version):
    require(data["clientVersion"] == data["serverVersion"] == version, "endpoint version mismatch")
    require(all(data[k] == v for k, v in cell.items()), "workload mismatch")
    require(data["runtime"].startswith("10.") and data["serverGC"] is False, "unexpected runtime or GC")
    require(data["errors"] == 0, "business validation failed")
    n = cell["operations"]
    count = 1 if n else cell["workers"]
    client_contexts = math.ceil(count / 64) if version == VERSION else 1
    require(data["sessions"] == data["clientSessions"] == count and
            data["contextCount"] == client_contexts + 1, "session/context mismatch")
    freq = data["frequency"]
    require(type(freq) is int and freq > 0 and type(data["connectTicks"]) is int and data["connectTicks"] > 0,
            "invalid timing")
    require(data["rss"] > 0 and data["emptyRss"] > 0 and data["readyRss"] > 0, "invalid RSS")
    require(all(type(x) is int and x > 0 for x in data["samples"] + data["warm"]), "invalid sample")
    require(len(data["samples"]) == n and len(data["warm"]) == (max(16, cell["workers"] * 2) if n else 0),
            "missing or extra samples")
    result = {"setupMs": data["connectTicks"] * 1000 / freq, "residentBytes": data["rss"],
              "contexts": data["contextCount"], "errors": data["errors"]}
    if not n:
        client = data["idleClient"]
        require(client["Sessions"] == count and client["Contexts"] == client_contexts and
                client["Version"] == version, "idle client receipt mismatch")
        require(min(client["ReadyRss"], client["EmptyRss"], data["serverReadyRss"], data["serverEmptyRss"]) > 0 and
                data["readyRss"] == data["rss"] == client["ReadyRss"] + data["serverReadyRss"] and
                data["emptyRss"] == client["EmptyRss"] + data["serverEmptyRss"], "idle RSS mismatch")
        result["residentDeltaPerSession"] = (data["readyRss"] - data["emptyRss"]) / count
        result["serverDeltaPerSession"] = (data["serverReadyRss"] - data["serverEmptyRss"]) / count
        result["clientDeltaPerSession"] = (client["ReadyRss"] - client["EmptyRss"]) / count
        return result
    require(type(data["firstCallTicks"]) is int and data["firstCallTicks"] > 0, "missing cold call")
    result["firstCallUs"] = data["firstCallTicks"] * 1e6 / freq
    result["warmMedianUs"] = statistics.median(data["warm"]) * 1e6 / freq
    require(type(data["elapsedTicks"]) is int and data["elapsedTicks"] > 0 and data["allocated"] >= 0 and
            math.isfinite(data["cpuMs"]) and data["cpuMs"] >= 0, "invalid resource or timing counters")
    seconds = data["elapsedTicks"] / freq
    samples = sorted(data["samples"])
    if cell["rate"]:
        # Scheduled latency includes backlog before a worker becomes available.
        require(all(i * freq // cell["rate"] + ticks <= data["elapsedTicks"]
                    for i, ticks in enumerate(data["samples"])), "completion outside planned window")
    else:
        require(minimum_closed_ticks(samples, cell["workers"]) <= data["elapsedTicks"],
                "sample outside timing window or total exceeds available worker time")
    for name, percentile in [("p50Us", .5), ("p99Us", .99), ("p999Us", .999)]:
        result[name] = samples[math.ceil(n * percentile) - 1] * 1e6 / freq
    result.update(throughput=n / seconds, cpuMs=data["cpuMs"], allocatedBytesPerOperation=data["allocated"] / n)
    return result


def summarize(rows):
    return {name: {"median": statistics.median(values), "min": min(values), "max": max(values)}
            for name in rows[0] for values in [[row[name] for row in rows]]}


def runtime_knobs(affinity):
    return {"DOTNET_gcServer": "0", "DOTNET_TieredPGO": "1", "DOTNET_PROCESSOR_COUNT": str(len(affinity))}


def review(output):
    require(not (output / "failure.json").exists(), "failed collection")
    manifest = json.loads((output / "manifest.json").read_text())
    builds = manifest["builds"]
    affinity = manifest["affinity"]
    require(affinity and all(type(i) is int and i >= 0 for i in affinity) and sorted(set(affinity)) == affinity and
            manifest["environment"] == runtime_knobs(affinity), "invalid affinity or GC configuration")
    require(manifest["host"] and manifest["cpu"], "missing machine metadata")
    for role in ROLES:
        build_info = builds[role]
        verify_version(build_info["commit"], build_info["version"], role == "baseline")
        require(build_info["workload"] == digest(HERE / "Workload.cs"), "different workload")
        require(re.fullmatch(r"[a-f0-9]{40}", build_info["commit"]), "invalid build identity")
        require({"SharpLink.LoadTest.dll", "SharpLink.Runtime.dll", "SharpLink.Server.dll"} <= build_info["binaries"].keys()
                and all(re.fullmatch(r"[a-f0-9]{64}", value) for value in build_info["binaries"].values()),
                "missing or invalid binary digest")
    require(builds["candidate"]["sdk"] == builds["baseline"]["sdk"], "SDK mismatch")
    rounds = manifest["rounds"]
    require(type(rounds) is int and 5 <= rounds <= 30, "need 5 to 30 interleaved repetitions")
    profile = manifest["profile"]
    require(profile in ("smoke", "standard", "full"), "unknown profile")
    cells = plan(profile)
    require(cells == manifest["cells"], "modified plan")
    observed = set()
    results = []
    runtime = None
    needs_review = False
    previous_end = 0
    for i, cell in enumerate(cells):
        shape = cell["shape"]
        rows = {role: [] for role in ROLES}
        for r in range(rounds):
            for j, role in enumerate(order(cell, r)):
                name = f"c{i:02}-r{r:02}-{j}-{role}.json"
                observed.add(name)
                receipt = json.loads((output / "raw" / name).read_text())
                require(receipt["commit"] == builds[role]["commit"] and receipt["exit"] == 0, "failed or wrong build")
                require(receipt["command"] == command(builds[role], cell), "invocation mismatch")
                start, end = receipt["startNs"], receipt["endNs"]
                require(type(start) is int and type(end) is int and previous_end <= start < end,
                        "measurements overlap or are out of order")
                previous_end = end
                data = receipt["data"]
                require(receipt["affinity"] == affinity and data["cores"] == len(affinity), "core binding mismatch")
                info = (data["runtime"], data["frequency"], data["cores"])
                require(runtime in (None, info), "runtime or core count mismatch")
                runtime = info
                rows[role].append(sample(cell, data, builds[role]["version"]))
                measured = data["connectTicks"]
                if cell["operations"]:
                    # First call, closed warmup and measurement run consecutively.
                    # Only the last Window returns its elapsed time in the receipt.
                    warm = minimum_closed_ticks(data["warm"], cell["workers"])
                    measured += data["firstCallTicks"] + warm + data["elapsedTicks"]
                require(measured * 10**9 <= (end - start) * data["frequency"], "impossible process duration")
        item = {"cell": cell, "candidate": summarize(rows["candidate"])}
        if shape in UNSUPPORTED:
            item.update(status="Unsupported", reason=UNSUPPORTED[shape])
        else:
            item.update(status="Passed", baseline=summarize(rows["baseline"]))
            if shape != "idle":
                changes = {key: statistics.median(100 * (b[key] / a[key] - 1)
                           for a, b in zip(rows["baseline"], rows["candidate"]))
                           for key in ("throughput", "p99Us")}
                item["pairedMedianChangePercent"] = changes
                if round(changes["throughput"], 10) < -5 or round(changes["p99Us"], 10) > 10:
                    item["status"] = "Review"
                    needs_review = True
        results.append(item)
    require(observed == {p.name for p in (output / "raw").iterdir()}, "extra samples")
    return {"baseline": builds["baseline"]["commit"], "baselineTag": TAG, "candidate": builds["candidate"]["commit"],
            "runtime": runtime[0], "profile": profile, "rounds": rounds, "results": results,
            "status": "Review" if needs_review else "Measured",
            "skipped": [c for c in plan("full") if c not in cells]}


def check(output):
    report = review(output)
    summary = json.loads((output / "summary.json").read_text(encoding="utf-8"))
    require(json.dumps(report, sort_keys=True) == json.dumps(summary, sort_keys=True),
            "summary differs from raw samples")
    return report


def command(build_info, cell):
    return ["dotnet", build_info["dll"], cell["shape"], str(cell["workers"]),
            str(cell["operations"]), str(cell["rate"])]


def run(args):
    require(platform.system() == "Linux", "use one Linux host for both workers")
    require(5 <= args.rounds <= 30, "run 5 to 30 interleaved repetitions")
    require(shutil.which("dotnet"), "dotnet is required")
    identities = {"baseline": resolve(TAG, True), "candidate": resolve("HEAD")}
    require(not git(ROOT, "status", "--porcelain", "--untracked-files=normal"), "use a clean checkout")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    (output / "raw").mkdir()
    affinity = sorted(os.sched_getaffinity(0))
    os.sched_setaffinity(0, affinity)
    knobs = runtime_knobs(affinity)
    env = dict(os.environ, **knobs)
    with tempfile.TemporaryDirectory() as tmp:
        builds = {role: build(Path(tmp) / role, role, identities[role], output, env) for role in ROLES}
        require(builds["candidate"]["sdk"] == builds["baseline"]["sdk"], "SDK mismatch")
        cells = plan(args.profile)
        write(output / "manifest.json", dict(builds=builds, rounds=args.rounds, cells=cells,
              profile=args.profile, affinity=affinity, environment=knobs, host=platform.platform(),
              cpu=Path("/proc/cpuinfo").read_text().split("\n\n")[0]))
        for i, cell in enumerate(cells):
            for r in range(args.rounds):
                for j, role in enumerate(order(cell, r)):
                    argv = command(builds[role], cell)
                    print(i, r, role, *argv, flush=True)
                    require(sorted(os.sched_getaffinity(0)) == affinity, "CPU affinity changed")
                    path = output / "raw" / f"c{i:02}-r{r:02}-{j}-{role}.json"
                    receipt = dict(command=argv, commit=builds[role]["commit"], affinity=affinity,
                                   startNs=time.monotonic_ns())
                    try:
                        p = subprocess.run(argv, cwd=Path(tmp) / role, env=env, text=True,
                                           capture_output=True, timeout=900)
                    except subprocess.TimeoutExpired as error:
                        write(path, dict(**receipt, endNs=time.monotonic_ns(), exit=None,
                                         stderr=(error.stderr or b"").decode(errors="replace"), timeout=error.timeout))
                        raise
                    receipt.update(endNs=time.monotonic_ns(), exit=p.returncode, stderr=p.stderr)
                    if p.returncode:
                        write(path, dict(**receipt, stdout=p.stdout))
                        raise ValueError(f"{path.name} failed")
                    try:
                        data = json.loads(p.stdout)
                    except json.JSONDecodeError:
                        write(path, dict(**receipt, stdout=p.stdout))
                        raise
                    write(path, dict(**receipt, data=data))
                    sample(cell, data, builds[role]["version"])
    report = review(output)
    write(output / "summary.json", report)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("plan", "run", "check"))
    parser.add_argument("--profile", choices=("smoke", "standard", "full"), default="standard")
    parser.add_argument("--rounds", type=int, default=6)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.action == "plan":
        print(json.dumps({"baseline": VERSION, "commit": COMMIT, "cells": plan(args.profile),
                          "unsupported": UNSUPPORTED}, indent=2))
        return
    if not args.output:
        parser.error("--output is required")
    if args.action == "check":
        report = check(args.output)
    else:
        try:
            report = run(args)
        except Exception as error:
            if (args.output / "raw").is_dir() and not isinstance(error, FileExistsError):
                write(args.output / "failure.json", {"status": "Failed", "reason": str(error)})
            raise
    print(json.dumps(report, indent=2))
    # A review signal requires another independent run and investigation.
    if report["status"] == "Review":
        raise SystemExit(2)


if __name__ == "__main__":
    main()
