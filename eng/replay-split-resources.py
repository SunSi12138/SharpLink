#!/usr/bin/env python3
"""Replay opt-in split Unary working-set reports. No workload or performance decision."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
from uuid import UUID

OFF = "tcp-unary-idempotent-off-split"
RECOVERED = "tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique(pairs):
    data = dict(pairs)
    require(len(data) == len(pairs), "duplicate JSON field")
    return data


def same(actual, expected, label):
    # Reject type coercion (True == 1, 1.0 == 1), missing fields and non-finite values.
    require(json.dumps(actual, sort_keys=True, allow_nan=False) ==
            json.dumps(expected, sort_keys=True, allow_nan=False), label)


def positive(value):
    require(type(value) is int and 0 < value < 2**63, "expected positive Int64")
    return value


def digest(value):
    require(isinstance(value, str) and re.fullmatch("[a-fA-F0-9]{64}", value), "expected SHA-256")
    return value.lower()


def check_rpc(rpc, profile):
    n = 1024
    retry = n if profile == RECOVERED else 0
    require(re.fullmatch(r"10\.\d+\.\d+", rpc["runtimePatch"]) and UUID(rpc["physicalSession"]).int,
            "invalid runtime or session")

    def counters(ok, failed=0):
        total = ok + failed
        result = dict(started=total, completed=ok, activeAdded=total, activeRemoved=total, duration=ok)
        if failed:
            result.update(failedUnavailable=failed, unavailableDuration=failed)
        return result

    expected = dict(schemaVersion=1, mode="resource", featureProfile=profile, configuration="Release",
                    runtimePatch=rpc["runtimePatch"], serverRuntimePatch=rpc["runtimePatch"], jit=True,
                    runtimeProfile="Balanced", transport="tcp-loopback-two-process", concurrency=1,
                    accounting="client-server-separate-processes", shape="prepared-generated-unary-int32-to-int32",
                    method="RetryAsync(int)", physicalSession=rpc["physicalSession"],
                    serverPhysicalSession=rpc["physicalSession"], sameSessionReused=True, clientDrained=True,
                    serverDrained=True, warmupOperations=512, logicalCompleted=n, verifiedKeys=n,
                    attempts=n+retry, unavailable=retry, latencyTicks=None)
    for side in ("client", "server"):
        local = side == "client"
        meter = dict(client=counters(retry if local else 0), server=counters(0) if local else counters(retry, retry),
                     attempts=2 * retry if local else 0, unexpected=0)
        if local and retry:
            meter["retries"] = retry
        deadline = side + "CanaryDeadlineTicks"
        if retry:
            require(positive(rpc[deadline]) <= 50_000_000, "bad deadline")
        expected[deadline] = rpc[deadline] if retry else None
        expected[side + "Pid"] = positive(rpc[side + "Pid"])
        expected[side + "TypedHits"] = retry
        expected[side] = dict(frequency=None, elapsedTicks=None, cpuTicks=None, meterReceipt=meter)
    same(rpc, expected, "wrong RPC, attempts, Meter, timing or drain")


def check_binding(rpc, resources, dll):
    raw = resources["raw"]
    first = raw["binding"]
    same(first, resources["finalBinding"], "endpoint identity changed")
    require(first["profile"] == rpc["featureProfile"], "profile changed")
    pids = [positive(resources["observerPid"]), rpc["clientPid"], rpc["serverPid"]]
    require(len(set(pids)) == 3 and max(pids) < 2**31, "invalid process identities")
    for side in ("client", "server"):
        who = first[side]
        require(digest(who["entrySha256"]) == digest(dll), "entry DLL differs from external pin")
        digest(who["loadedClosureSha256"])
        same(who, dict(pid=rpc[side + "Pid"], startUtcTicks=positive(who["startUtcTicks"]),
                       session=rpc["physicalSession"], runtimePatch=rpc["runtimePatch"],
                       entrySha256=who["entrySha256"], loadedClosureSha256=who["loadedClosureSha256"],
                       frequency=positive(raw["frequency"])), "endpoint not bound to RPC")


def recompute(raw):
    w = raw["window"]
    require(positive(raw["periodMs"]) == 10 and positive(raw["settleMs"]) == 250, "wrong sampler settings")
    begin, logical = positive(w["begin"]), positive(w["logical"])
    client, server = positive(w["clientDrained"]), positive(w["serverDrained"])
    require(begin < logical <= min(client, server) and positive(w["drain"]) == max(client, server),
            "invalid logical or physical boundary")
    previous = positive(w["ready"])

    def pair(p):
        nonlocal previous
        require(previous <= positive(p["start"]) <= positive(p["clientAt"]) <= positive(p["end"]),
                "unordered sample")
        require(positive(p["clientBytes"]) + positive(p["serverBytes"]) < 2**63, "pair sum overflow")
        previous = p["end"]

    pair(raw["baseline"])
    require(previous <= begin and isinstance(raw["samples"], list), "missing window or late baseline")
    valid = []
    for p in raw["samples"]:
        pair(p)
        if begin <= p["start"] and p["end"] <= logical:
            valid.append(p)
    pair(raw["drained"])
    pair(raw["settled"])
    require(raw["drained"]["start"] >= w["drain"] and
            (raw["settled"]["start"] - raw["drained"]["end"]) * 1000 >= raw["settleMs"] * raw["frequency"],
            "early drain or settled sample")
    if not valid:
        return None

    def largest_gap(field):
        times = [begin] + [p[field] for p in valid] + [logical]
        return max(b - a for a, b in zip(times, times[1:]))

    return dict(count=len(valid), clientBytes=max(p["clientBytes"] for p in valid),
                serverBytes=max(p["serverBytes"] for p in valid),
                pairedSumBytes=max(p["clientBytes"] + p["serverBytes"] for p in valid),
                firstGapTicks=valid[0]["end"] - begin, tailGapTicks=logical - valid[-1]["clientAt"],
                maxGapTicks=max(largest_gap("clientAt"), largest_gap("end")),
                maxReadSpanTicks=max(p["end"] - p["start"] for p in valid))


def replay(data, profile, dll):
    report = json.loads(data, object_pairs_hook=unique)
    json.dumps(report, allow_nan=False)
    require(profile in (OFF, RECOVERED) and positive(report["schemaVersion"]) == 1 and
            report["mode"] == "resource" and report["featureProfile"] == profile and
            report["instrumented"] is True and report["measure"] == "working-set-bytes",
            "wrong split resource pass")
    rpc, resources = report["rpc"], report["resources"]
    check_rpc(rpc, profile)
    check_binding(rpc, resources, dll)
    raw = resources["raw"]
    peaks = recompute(raw)
    status = "DESCRIPTIVE" if peaks and peaks["count"] >= 2 else "INCONCLUSIVE"
    same(resources["sampledPeaks"], peaks, "pair, peak or coverage not reproducible")
    require(resources["status"] == status, "wrong sampling status")
    return dict(featureProfile=profile, rawSha256=hashlib.sha256(data).hexdigest(), status=status,
                sampledPeaks=peaks, observerPid=resources["observerPid"], binding=raw["binding"],
                frequency=raw["frequency"], periodMs=raw["periodMs"], settleMs=raw["settleMs"],
                window=raw["window"], baseline=raw["baseline"], drained=raw["drained"], settled=raw["settled"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll-sha256", required=True, help="trusted external SharpLink.Benchmarks.dll SHA-256")
    parser.add_argument("--report", nargs=2, action="append", required=True, metavar=("PROFILE", "RAW_JSON"))
    args = parser.parse_args()
    try:
        require(len({n for n, _ in args.report}) == len(args.report), "duplicate profile")
        results = [replay(Path(path).read_bytes(), name, args.dll_sha256) for name, path in args.report]
        print(json.dumps(dict(verification="resource-replay-only", provenance="not-attested",
                              performanceDecision="not-assessed", results=results), indent=2))
    except (ValueError, OSError, TypeError, KeyError, AttributeError) as error:
        sys.exit(f"Invalid resource evidence: {error}")


if __name__ == "__main__":
    main()
