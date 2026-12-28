"""Replay the shared QUIC admission experiment from client events and server receipts."""

from bisect import bisect_left, bisect_right
from collections import deque
import math


ARMS = ("quic:window64", "quic:window128", "quic:balanced", "quic-split:balanced")
COMPARISONS = [(top, ref) for top in ARMS[:2] for ref in ARMS[2:]] + [(ARMS[0], ARMS[1])]
WINDOWS = {"balanced": 0, "window64": 64, "window128": 128}
WORKLOAD = dict(mode="p99", rounds=8, sessions=3, concurrency=64, count=3000, warmup=30,
                delay_ms=20, loss_pct=0.1)


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def check_arm(args, transport, window=None):
    require(window is None and f"{transport}:{args.policy}" in ARMS and
            all(getattr(args, k) == v for k, v in WORKLOAD.items()), "invalid fairness arm or workload")


def replay(data, policy):
    """Rebuild the oldest unfinished sequence independently from active grants."""
    trace = data["fairness"]
    count = data["count"]
    window = WINDOWS[policy]
    require(trace["policy"] == policy and type(trace["window"]) is int and trace["window"] == window
            and type(trace["clientCount"]) is int and trace["clientCount"] == 1, "wrong admission configuration")
    events = trace["events"]
    require(type(events) is list and len(events) == (3 * count if window else 0), "incomplete admission trace")
    if not window:
        return data["started"], {}

    queued = set()
    waiting = deque()
    admitted = [0] * count
    active = {}
    next_seq = oldest = peak_span = peak_active = peak_waiting = blocked = 0
    previous = trace["measuredStarted"]
    for event in events:
        i, action, at, seq, floor = (event[k] for k in ("id", "action", "at", "sequence", "oldest"))
        require(all(type(v) is int for v in (i, at, seq, floor)) and 0 <= i < count and
                previous <= at <= trace["measuredFinished"], "invalid admission event")
        previous = at
        # A free position and a waiter imply an immediate grant in the same
        # critical section. No new queue or release event may intervene.
        if waiting and next_seq - oldest < window:
            require(action == "admit" and i == waiting[0] and seq == next_seq and at <= trace["invoked"][i],
                    "skipped FIFO head, changed sequence or delayed grant")
            waiting.popleft()
            active[seq] = i
            admitted[i] = at
            next_seq += 1
            peak_span = max(peak_span, next_seq - oldest)
            peak_active = max(peak_active, len(active))
        elif action == "queue":
            require(i not in queued and seq == -1 and at >= data["started"][i], "duplicate or invalid enqueue")
            queued.add(i)
            waiting.append(i)
            if next_seq - oldest == window:
                blocked += 1
                peak_waiting = max(peak_waiting, len(waiting))
            require(len(waiting) + len(active) <= data["concurrency"], "too many outstanding workers")
        else:
            require(action == "release" and active.get(seq) == i and at >= data["finished"][i]
                    and data["failures"][i] is None, "window overrun or invalid release")
            del active[seq]
            oldest = min(active, default=next_seq)
        require(floor == oldest, "oldest unverified request skipped")
    require(len(queued) == next_seq == oldest == count and not waiting and not active, "incomplete admission coverage")
    return admitted, dict(peakSpan=peak_span, peakActive=peak_active, peakWaiting=peak_waiting,
                          blockedAdmissions=blocked)


def validate(data, report, args, quantiles):
    trace = data.get("fairness")
    require(isinstance(trace, dict) and data["errors"] == 0 and not any(data["failures"]),
            "missing fairness report or failed calls")
    invoked = trace["invoked"]
    start, end = trace["measuredStarted"], trace["measuredFinished"]
    hz = data["clockHz"]
    require(type(start) is type(end) is int and 0 < start < end and len(invoked) == args.count and
            math.isclose(data["elapsedSeconds"], (end - start) / hz, rel_tol=0, abs_tol=1.1e-7),
            "invalid fairness measurement window")
    arrivals = [0] * args.count
    setup = [0] * (args.warmup + 1)
    for call in report["calls"]:
        i = call["id"]
        if i < 0:
            setup[-1 - i] = call["started"]
        else:
            arrivals[i] = call["started"]
    require(0 < setup[0] and all(a < b for a, b in zip(setup, setup[1:] + [start])),
            "setup calls out of order or overlapping measurement")
    for i, t in enumerate(invoked):
        a, b = data["started"][i], data["finished"][i]
        require(type(t) is int and start <= a <= t <= arrivals[i] <= b <= end and b - a < 15 * hz,
                f"dispatch outside admission window or deadline at {i}")
    admitted, stats = replay(data, args.policy)
    queue = [(t - a) * 1e6 / hz for t, a in zip(admitted, data["started"], strict=True)]
    before_service = [(s - t) * 1e6 / hz for s, t in zip(arrivals, invoked, strict=True)]
    start_to_service = [(s - t) * 1e6 / hz for s, t in zip(arrivals, data["started"], strict=True)]
    # Count other lanes entering service while an already invoked call is waiting.
    routes = data["serverSessionIds"]
    others = {lane: sorted(t for t, r in zip(arrivals, routes, strict=True) if r != lane) for lane in set(routes)}
    overtaken = [max(0, bisect_left(others[r], s) - bisect_right(others[r], t))
                 for r, s, t in zip(routes, arrivals, invoked, strict=True)]
    return dict(policy=args.policy, window=trace["window"], clientCount=trace["clientCount"],
                queueUs=quantiles(queue, True), maxQueueUs=max(queue),
                beforeServiceUs=quantiles(before_service, True), maxBeforeServiceUs=max(before_service),
                startToServiceUs=quantiles(start_to_service, True), maxStartToServiceUs=max(start_to_service),
                maxOtherDispatches=max(overtaken), **stats)


def check_network(network):
    for direction in ("serverToClient", "clientToServer"):
        stats = network[direction]
        udp = stats["protocol"]
        require(stats["dropped"] > 0 and stats["linkTx"]["dropped"] == stats["linkTx"]["errors"] == 0
                and udp["UdpOutDatagrams"] > 0 and
                udp["UdpSndbufErrors"] == udp["UdpRcvbufErrors"] == udp["UdpInErrors"] == 0,
                "missing netem drops or unexpected link or UDP errors in fairness control")


def check_results(rows):
    require(len({(r["probeSha256"], r["runtime"], r["cipherSuite"]) for r in rows}) == 1,
            "probe, runtime or cipher changed during fairness comparison")
    for r in rows:
        require(r["arm"] in ARMS and r["arm"] == f'{r["transport"]}:{r["fairness"]["policy"]}'
                and r["fairness"]["clientCount"] == 1 and r["fairness"]["window"] == WINDOWS[r["fairness"]["policy"]]
                and r["physicalConnections"] == (1 if r["transport"] == "quic" else 3)
                and r["pool"]["sessions"] == r["dialAttempts"] == r["streamsOpened"] == 3
                and r["concurrency"] == 64 and r["errors"] == r["receiveBufferOverflows"] == 0
                and r["authenticated"] is True and r["topologyValid"] is True,
                "unexpected fairness result")
        check_network(r["network"])
