"""Controlled .NET 11 QUIC stream priority comparison and admission diagnostics."""

from bisect import bisect_left
from collections import defaultdict
from copy import copy
import json
import re


QUANTA = {"quic:default": 0, "quic:q64": 64 << 10, "quic:backlog": 64 << 10, "quic-split:default": 0}
SIBLING_MS = {arm: (2 if arm == "quic:backlog" else 0) for arm in QUANTA}
ARMS = tuple(QUANTA)
COMPARISONS = [(arm, reference) for arm in ARMS[:3] for reference in (ARMS[0], ARMS[-1]) if arm != reference]
WORKLOAD = dict(mode="p99", rounds=8, sessions=3, count=3000, warmup=30, delay_ms=20, loss_pct=0.1)


def valid_workload(args):
    return args.concurrency in (16, 64) and all(getattr(args, k) == v for k, v in WORKLOAD.items())


def arm_options(args, arm):
    if arm not in QUANTA or not valid_workload(args):
        raise RuntimeError("wrong priority arm or workload")
    result = copy(args)
    result.arm = arm
    return result


def quantum(args, transport, window=None):
    if window is not None or args.arm not in QUANTA or transport != args.arm.split(":")[0]:
        raise RuntimeError("wrong priority transport or window")
    return QUANTA[args.arm]


def check_updates(streams, expected, wait, begin, end, hz):
    total = measured = checked = 0
    for stream in streams:
        configured, updates = stream["quantum"], stream["priorityUpdates"]
        flushed, count = stream["flushedBytes"], stream["flushWait"]["count"]
        delay, checks = stream["siblingWaitMs"], stream["priorityChecks"]
        if (any(type(n) is not int for n in (configured, updates, flushed, count, delay, stream["priorityFailures"]))
                or configured != expected or delay != wait or stream["priorityFailures"] != 0
                or not isinstance(checks, list) or not 0 <= updates <= len(checks) <= 4096
                or len(checks) > (min(count - 1, flushed // expected) if expected else 0)):
            raise RuntimeError("incorrect stream priority or update count")
        previous, applied = stream["opened"], 0
        for check in checks:
            t, age, changed = check["at"], check["siblingTicks"], check["updated"]
            if (type(t) is not int or type(age) is not int or type(changed) is not bool
                    or not previous <= t <= stream["lastFlush"] or age < 0 or age > t
                    or (not wait and age) or changed != (age * 1000 >= wait * hz)):
                raise RuntimeError("invalid priority decision")
            previous = t
            applied += changed
            if begin <= t <= end:
                checked += 1
                measured += changed
        if updates != applied:
            raise RuntimeError("priority setters disagree with observations")
        total += updates
    if expected and not checked:
        raise RuntimeError("no priority checks during the measured calls on this peer")
    return total, measured, checked


def admission(data, report, quantiles):
    # Receipt order follows completion, which can differ from both invocation and dispatch order.
    measured = {c["id"]: c for c in report["calls"] if c["id"] >= 0}
    if set(measured) != set(range(data["count"])):
        raise RuntimeError("incomplete admission timeline")
    starts = defaultdict(list)
    for call in measured.values():
        starts[call["sessionId"]].append(call["started"])
    for times in starts.values():
        times.sort()

    waits, others = [], []
    by_method = defaultdict(list)
    for i, start in enumerate(data["started"]):
        call = measured[i]
        admitted = call["started"]
        if not start <= admitted <= data["finished"][i]:
            raise RuntimeError("dispatch outside measured call")
        waits.append((admitted - start) * 1e6 / data["clockHz"])
        by_method[call["method"]].append(waits[-1])
        # Half-open interval: exclude equal-time admissions and all calls on this stream.
        others.append(sum(bisect_left(times, admitted) - bisect_left(times, start)
                          for session, times in starts.items() if session != call["sessionId"]))

    def describe(values):
        worst = max(range(len(values)), key=values.__getitem__)
        return quantiles(values, True) | dict(maxUs=values[worst], worstId=worst)

    summary = describe(waits)
    summary.update(maxOtherStreamStarts=max(others), maxOtherStreamStartsId=others.index(max(others)),
                   otherStreamStartsAtWorst=others[summary["worstId"]],
                   byMethod={method: quantiles(values, True) for method, values in by_method.items()})
    return dict(admission=summary, endToEnd=describe(data["latencyUs"]))


def observations(data, report, args, quantiles):
    expected = quantum(args, data["transport"])
    if (not re.fullmatch(r"11\.0\.\d+(?:\.\d+)?", data["runtime"]) or report["runtime"] != data["runtime"]
            or type(report["clockHz"]) is not int or data["clockHz"] != report["clockHz"]):
        raise RuntimeError("priority requires the same .NET 11 runtime and clock on both peers")
    begin, end = min(data["started"]), max(data["finished"])
    updates, measured, checks = {}, {}, {}
    wait = SIBLING_MS[args.arm]
    for name, peer in (("client", data), ("server", report)):
        updates[name], measured[name], checks[name] = check_updates(
            peer["io"], expected, wait, begin, end, data["clockHz"])
    return dict(quantum=expected, siblingWaitMs=wait, priorityUpdates=updates, measuredPriorityUpdates=measured,
                measuredPriorityChecks=checks, **admission(data, report, quantiles))


def check_link(tx, protocol):
    if (tx["bytes"] <= 0 or tx["packets"] <= 0 or tx["errors"] != 0 or tx["dropped"] < 0
            or protocol["UdpOutDatagrams"] <= 0):
        raise RuntimeError("invalid priority link traffic or errors")


def check_results(rows):
    if len({(r["probeSha256"], r["runtime"], r["cipherSuite"], r["concurrency"]) for r in rows}) != 1:
        raise RuntimeError("priority probe, runtime, cipher or concurrency changed")
    for row in rows:
        arm, transport = row["arm"], row["transport"]
        if (arm not in QUANTA or transport != arm.split(":")[0] or row["quantum"] != QUANTA[arm]
                or type(row["siblingWaitMs"]) is not int or row["siblingWaitMs"] != SIBLING_MS[arm]
                or not re.fullmatch(r"11\.0\.\d+(?:\.\d+)?", row["runtime"])
                or row["physicalConnections"] != (1 if transport == "quic" else 3)
                or row["pool"]["sessions"] != 3 or row["streamsOpened"] != 3 or row["dialAttempts"] != 3):
            raise RuntimeError("priority result does not match its arm")
        for side in ("client", "server"):
            updates = row["priorityUpdates"][side]
            measured = row["measuredPriorityUpdates"][side]
            checked = row["measuredPriorityChecks"][side]
            if (any(type(n) is not int for n in (updates, measured, checked))
                    or not 0 <= measured <= min(updates, checked)
                    or (checked <= 0 if QUANTA[arm] else checked != 0 or updates != 0)
                    or (not SIBLING_MS[arm] and checked != measured)):
                raise RuntimeError("missing or unexpected priority updates")
        overflows = dropped = 0
        for direction in ("serverToClient", "clientToServer"):
            net = row["network"][direction]
            udp, tx = net["protocol"], net["linkTx"]
            check_link(tx, udp)
            if (net["dropped"] <= 0 or udp["UdpSndbufErrors"] or udp["UdpRcvbufErrors"] < 0
                    or udp["UdpInErrors"] != udp["UdpRcvbufErrors"]):
                raise RuntimeError("invalid priority traffic or loss counters")
            overflows += udp["UdpRcvbufErrors"]
            dropped += tx["dropped"]
        if (overflows, dropped) != (row["receiveBufferOverflows"], row["deviceDrops"]):
            raise RuntimeError("priority pressure totals disagree")


def timing_metrics(row):
    result = {name + label: row[name][key] for name in ("admission", "endToEnd")
              for label, key in (("P50", "p50Us"), ("P95", "p95Us"), ("P99", "p99Us"), ("Max", "maxUs"))}
    for kind in ("unary", "named", "duplex"):
        for p in (50, 95, 99):
            result[f"{kind}AdmissionP{p}"] = row["admission"]["byMethod"][kind][f"p{p}Us"]
            if p != 99:  # The common runner already includes per-method P99.
                result[f"{kind}P{p}"] = row["metrics"][kind][f"p{p}Us"]
    return result


def under_pressure(row):
    return row["receiveBufferOverflows"] > 0 or row["deviceDrops"] > 0


def pressure_arms(rows):
    return [dict(round=r["round"], arm=r["arm"], deviceDrops=r["deviceDrops"],
                 receiveBufferOverflows=r["receiveBufferOverflows"]) for r in rows if under_pressure(r)]


def can_continue(folder, error):
    # Continue only after the link was configured, both snapshots were taken and cleanup succeeded.
    if not isinstance(error, (RuntimeError, ValueError, LookupError, TypeError, ArithmeticError,
                              TimeoutError, FileNotFoundError)):
        return False
    if not all((folder / f"qdisc-{phase}.json").is_file() for phase in ("before", "after")):
        return False
    cleanup = folder / "cleanup.json"
    return cleanup.is_file() and json.loads(cleanup.read_text())["errors"] == []
