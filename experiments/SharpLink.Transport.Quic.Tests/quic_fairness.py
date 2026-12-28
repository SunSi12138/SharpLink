"""Replay the shared QUIC admission experiment from client events and server receipts."""

from bisect import bisect_left, bisect_right
from collections import deque
import math


ARMS = ("quic:rolling", "quic:drain", "quic:balanced", "quic-split:balanced")
COMPARISONS = [(ARMS[1], ARMS[0]), (ARMS[0], ARMS[2]), (ARMS[1], ARMS[2]), (ARMS[1], ARMS[3])]
WORKLOAD = dict(mode="p99", rounds=8, sessions=3, concurrency=64, count=3000, warmup=30,
                delay_ms=20, loss_pct=0.1)
BYTES, CALLS = 256 << 10, 8
INPUT = {"unary": 0, "named": 64 << 10, "duplex": 32 << 10}


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def check_arm(args, transport, window=None):
    require(window is None and f"{transport}:{args.policy}" in ARMS and
            all(getattr(args, k) == v for k, v in WORKLOAD.items()), "invalid fairness arm or workload")


def replay(data, policy):
    """Each enqueue or release must be followed by all immediately feasible grants."""
    trace = data["fairness"]
    count = data["count"]
    controlled = policy in ("drain", "rolling")
    limits = (trace["byteLimit"], trace["callLimit"])
    require(trace["policy"] == policy and all(type(v) is int for v in limits)
            and limits == ((BYTES, CALLS) if controlled else (0, 0)), "wrong admission policy")
    events = trace["events"]
    require(type(events) is list and len(events) == (3 * count if controlled else 0),
            "incomplete admission trace")
    if not controlled:
        return data["started"], {}

    costs = [INPUT[k] for k in data["operations"]]
    active = [set() for _ in range(3)]
    spent = [0] * 3
    calls = [0] * 3
    generations = [0] * 3
    sealed = set()
    queued = set()
    waiting = deque()
    admitted = [0] * count
    cursor = peak = peak_bytes = peak_waiting = 0
    previous = trace["measuredStarted"]
    for e in events:
        i, action, at, lane, gen = (e[k] for k in ("id", "action", "at", "lane", "generation"))
        require(all(type(v) is int for v in (i, at, lane, gen)) and 0 <= i < count and
                previous <= at <= trace["measuredFinished"], "invalid admission event")
        previous = at
        chosen = None
        if waiting:
            for step in range(3):
                j = (cursor + step) % 3
                if j in sealed:
                    continue
                if calls[j] < CALLS and spent[j] < BYTES and spent[j] + costs[waiting[0]] <= BYTES:
                    chosen = j
                    break
                if policy == "drain":
                    sealed.add(j)
        if chosen is not None:
            require(action == "admit" and lane == chosen and i == waiting.popleft()
                    and at <= trace["invoked"][i], "skipped FIFO head, wrong lane or delayed grant")
            if not active[lane]:
                generations[lane] += 1
            require(gen == generations[lane] and data["serverSessionIds"][i].endswith(f"/{4 * lane}"),
                    "wrong generation or server route")
            cursor = (lane + 1) % 3
            active[lane].add(i)
            spent[lane] += costs[i]
            calls[lane] += 1
            admitted[i] = at
            peak = max(peak, len(active[lane]))
            peak_bytes = max(peak_bytes, spent[lane])
        elif action == "queue":
            require(i not in queued and (lane, gen) == (-1, 0) and at >= data["started"][i],
                    "duplicate or invalid enqueue")
            queued.add(i)
            waiting.append(i)
            peak_waiting = max(peak_waiting, len(waiting))
            require(len(waiting) + sum(map(len, active)) <= data["concurrency"], "too many outstanding workers")
        else:
            require(action == "release" and lane in range(3) and i in active[lane] and gen == generations[lane]
                    and at >= data["finished"][i] and data["failures"][i] is None, "premature or invalid release")
            active[lane].remove(i)
            if not active[lane]:
                spent[lane] = calls[lane] = 0
                sealed.discard(lane)
            elif policy == "rolling":
                spent[lane] -= costs[i]
                calls[lane] -= 1
    require(len(queued) == count and not waiting and not any(active) and all(generations),
            "incomplete admission coverage")
    return admitted, dict(generations=generations, peakPermitsPerSession=peak, peakBudgetBytes=peak_bytes,
                          peakWaiting=peak_waiting)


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
    for call in report["calls"]:
        i = call["id"]
        if i < 0:
            require(call["started"] < start, "setup overlapped measured calls")
            if args.policy != "balanced":
                n = max(0, -2 - i)
                require(call["sessionId"].endswith(f"/{4 * ((n + n // 3) % 3)}"), "wrong warmup lane")
        else:
            arrivals[i] = call["started"]
    for i, t in enumerate(invoked):
        a, b = data["started"][i], data["finished"][i]
        require(type(t) is int and start <= a <= t <= arrivals[i] <= b <= end and b - a < 15 * hz,
                f"dispatch outside admission window or deadline at {i}")
    if args.policy != "balanced":
        require(all(v.endswith(f"/{4 * i}") for i, v in enumerate(data["sessionIds"])), "wrong client lane order")
    admitted, stats = replay(data, args.policy)
    queue = [(t - a) * 1e6 / hz for t, a in zip(admitted, data["started"], strict=True)]
    before_service = [(s - t) * 1e6 / hz for s, t in zip(arrivals, invoked, strict=True)]
    # Count other lanes entering service while an already invoked call is waiting.
    routes = data["serverSessionIds"]
    others = {lane: sorted(t for t, r in zip(arrivals, routes, strict=True) if r != lane) for lane in set(routes)}
    overtaken = [max(0, bisect_left(others[r], s) - bisect_right(others[r], t))
                 for r, s, t in zip(routes, arrivals, invoked, strict=True)]
    return dict(policy=args.policy, queueUs=quantiles(queue, True), maxQueueUs=max(queue),
                beforeServiceUs=quantiles(before_service, True), maxBeforeServiceUs=max(before_service),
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
                and r["physicalConnections"] == (1 if r["transport"] == "quic" else 3)
                and r["pool"]["sessions"] == r["dialAttempts"] == r["streamsOpened"] == 3
                and r["concurrency"] == 64 and r["errors"] == r["receiveBufferOverflows"] == 0
                and r["authenticated"] is True and r["topologyValid"] is True,
                "unexpected fairness result")
        check_network(r["network"])
